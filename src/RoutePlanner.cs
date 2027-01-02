using System.Numerics;
using System.Reflection;

namespace NavexBridge;

// Capture live state on the framework thread. Retrying a ground/flight request
// after an await must never call PlanAsync, which now reads the player even for ground.
internal sealed class RoutePlanner
{
    private static readonly string[] Modes = ["Ground", "Flight", "Hybrid"];
    private readonly object service;
    private readonly Func<bool> allowFlight, allowDive;
    private readonly RecordShape constraint;
    private readonly Dictionary<string, MethodInfo> methods = [];
    private readonly Dictionary<string, RecordShape> requests = [];
    private readonly IUnifiedQueries? unified;
    private readonly Func<object?>? activeLinks;
    public bool Unified => unified != null;
    public bool FlightAllowed => allowFlight();

    public RoutePlanner(object data, object service, object control, Func<Type, object?> resolve)
    {
        this.service = service;
        allowFlight = control.GetType().Method("IsFlightZoneAllowed").CreateDelegate<Func<bool>>(control);
        allowDive = control.GetType().Method("IsDiveUnlocked").CreateDelegate<Func<bool>>(control);
        var type = service.GetType();
        if (type.GetMethod("PlanGroundAsync") != null)
        {
            foreach (var mode in Modes)
            {
                methods[mode] = type.GetMethod($"Plan{mode}Async") ?? throw new MissingMethodException(type.Name, mode);
                requests[mode] = Request(mode, methods[mode].GetParameters()[0].ParameterType);
            }
        }
        else
        {
            var dataType = data.GetType().Property("Current").PropertyType;
            var pathType = (type.GetMethod("PlanAsync") ?? throw new MissingMethodException(type.Name, "PlanAsync"))
                .ReturnType.GetGenericArguments().Single();
            var adapter = typeof(UnifiedQueries<,>).MakeGenericType(dataType, pathType);
            unified = (IUnifiedQueries)Activator.CreateInstance(adapter, BindingFlags.DoNotWrapExceptions, null,
                [service, resolve], null)!;
            foreach (var mode in Modes) requests[mode] = Request(mode, unified.RequestType(mode));
            // Newer Navex removed the condition mask. Its callers now drop links the
            // character cannot use, such as dive points before diving is unlocked.
            if (data.GetType().GetProperty("CurrentLinkCatalog") is { } catalog)
            {
                var filter = catalog.PropertyType.GetMethod("FilterActive")
                    ?? throw new MissingMethodException(catalog.PropertyType.Name, "FilterActive");
                var state = filter.GetParameters().Select(p => resolve(p.ParameterType)
                    ?? throw new InvalidOperationException($"Missing Navex service {p.ParameterType}")).ToArray();
                activeLinks = () => filter.Invoke(catalog.GetValue(data), state);
            }
        }
        var avoidance = requests["Ground"].TypeOf("Avoidance");
        constraint = new(Nullable.GetUnderlyingType(avoidance) ?? avoidance, ["Center", "Radius"]);
    }

    private RecordShape Request(string mode, Type type)
    {
        string[] common = ["Start", "Destination", "DestinationTolerance", "Avoidance"];
        if (mode != "Hybrid") return new(type, common);
        // The start state only refines the plan. Navex infers it from the position when it is absent.
        return new(type, Unified ? [.. common, "Mode", "AllowFlight", "AllowDive"] : [.. common, "PreferFlight", "AllowDive"],
            "StartInDive", "StartInFlight");
    }

    // Reads the character's state. Call on the framework thread, then reuse the
    // result for retries that continue on a worker. Null means Navex has no filter.
    public object? CaptureLinks() => activeLinks?.Invoke();

    public Task Start(Vector3 from, Vector3 to, object mode, float range, AvoidZone? zone, object? links,
        CancellationToken token, bool? diving = null, bool? flying = null)
    {
        var avoid = zone is { } z ? constraint.Create(("Center", z.Center), ("Radius", z.Radius)) : null;
        var name = mode.ToString()!;
        List<(string, object?)> values = [("Start", from), ("Destination", to), ("DestinationTolerance", range), ("Avoidance", avoid)];
        if (name == "Hybrid")
        {
            var flight = allowFlight();
            values.AddRange([("Mode", mode), ("AllowFlight", flight), ("PreferFlight", flight), ("AllowDive", allowDive()),
                ("StartInDive", diving), ("StartInFlight", flying)]);
        }
        var request = requests[name].Create([.. values]);
        return unified != null ? unified.Start(name, request, links, token)
            : (Task)methods[name].Invoke(service, [request, token])!;
    }

    private interface IUnifiedQueries
    {
        Type RequestType(string mode);
        Task Start(string mode, object request, object? active, CancellationToken token);
    }

    // 1.0 removed the three typed async entry points. Use the registered planners
    // inside Navex's own scheduler to retain snapshot, timeout and cancellation semantics.
    // Pure flight must not synthesize a landing when a radius was explicitly requested.
    private sealed class UnifiedQueries<TData, TPath> : IUnifiedQueries
    {
        private delegate object? Argument(TData data, object request, object? active, CancellationToken cancel);
        private sealed record Planner(object? Target, MethodInfo Plan, Type Request, Argument[] Arguments);

        private readonly Func<Func<TData, CancellationToken, TPath>, CancellationToken, Task<TPath>> run;
        private readonly Dictionary<string, Planner> planners = [];
        private readonly PropertyInfo links = typeof(TData).Property("Links");
        private readonly MethodInfo? withLinks = typeof(TData).GetMethod("WithLinks");

        public UnifiedQueries(object service, Func<Type, object?> resolve)
        {
            // The scheduler is private, so its signature identifies it better than its name.
            Type[] signature = [typeof(Func<TData, CancellationToken, TPath>), typeof(CancellationToken)];
            var schedulers = service.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(m => m.ReturnType == typeof(Task<TPath>) &&
                    m.GetParameters().Select(p => p.ParameterType).SequenceEqual(signature)).ToArray();
            if (schedulers is not [var scheduler])
                throw new MissingMethodException(service.GetType().Name, "query scheduler");
            run = scheduler.CreateDelegate<Func<Func<TData, CancellationToken, TPath>, CancellationToken, Task<TPath>>>(service);
            foreach (var mode in Modes)
            {
                // Refactored builds register Ground/Hybrid directly and expose Flight as a static class.
                // They can share an assembly version with releases that still register the interfaces.
                var core = typeof(TData).Assembly;
                var type = core.GetType($"Navex.Core.Query.I{mode}Planner") ??
                    core.Require($"Navex.Core.Query.{mode}.{mode}Planner");
                var plan = type.GetMethod("Plan") ?? throw new MissingMethodException(type.Name, "Plan");
                var planner = plan.IsStatic ? null :
                    resolve(type) ?? throw new InvalidOperationException($"Missing Navex service {type}");
                var request = plan.GetParameters().SingleOrDefault(p => p.ParameterType.Name == $"{mode}QueryRequest" ||
                    mode != "Hybrid" && p.ParameterType.Name == "PathQueryRequest")?.ParameterType
                    ?? throw new MissingMethodException(type.Name, $"Plan({mode}QueryRequest)");
                planners[mode] = new(planner, plan, request, [.. plan.GetParameters().Select(p => Bind(p, request, resolve))]);
            }
        }

        // Planners take whichever parts of the snapshot they need, in an order that changes between releases.
        private Argument Bind(ParameterInfo parameter, Type requestType, Func<Type, object?> resolve)
        {
            var type = parameter.ParameterType;
            if (type == typeof(CancellationToken)) return (_, _, _, cancel) => cancel;
            if (type == requestType) return (_, request, _, _) => request;
            if (type == links.PropertyType) return (data, _, active, _) => active ?? links.GetValue(data);
            if (type == typeof(TData)) return (data, _, active, _) => active == null ? data : withLinks!.Invoke(data, [active]);
            if (!type.IsValueType && type.Assembly == typeof(TData).Assembly &&
                typeof(TData).GetProperties().SingleOrDefault(p => p.PropertyType == type) is { } part)
                return (data, _, _, _) => part.GetValue(data) ?? throw new InvalidOperationException($"{part.Name} data not ready");
            if (parameter.HasDefaultValue) return (_, _, _, _) => parameter.DefaultValue;
            var value = resolve(type) ?? throw new MissingMethodException($"Unsupported planner input {type} {parameter.Name}");
            return (_, _, _, _) => value;
        }

        public Type RequestType(string mode) => planners[mode].Request;

        public Task Start(string mode, object request, object? active, CancellationToken token)
        {
            var planner = planners[mode];
            return run((data, cancel) => (TPath)planner.Plan.Invoke(planner.Target, BindingFlags.DoNotWrapExceptions, null,
                [.. planner.Arguments.Select(argument => argument(data, request, active, cancel))], null)!, token);
        }
    }
}
