using System.Numerics;
using System.Reflection;

namespace NavexBridge;

// Capture live state on the framework thread. Retrying a ground/flight request
// after an await must never call PlanAsync, which now reads the player even for ground.
internal sealed class RoutePlanner
{
    private readonly object service;
    private readonly Func<bool> allowFlight, allowDive;
    private readonly Type constraint;
    private readonly Dictionary<string, MethodInfo> methods = [];
    private readonly IUnifiedQueries? unified;
    private readonly Func<object?>? activeLinks;
    public bool Unified => unified != null;

    public RoutePlanner(object data, object service, object control, Func<Type, object?> resolve)
    {
        this.service = service;
        allowFlight = control.GetType().Method("IsFlightZoneAllowed").CreateDelegate<Func<bool>>(control);
        allowDive = control.GetType().Method("IsDiveUnlocked").CreateDelegate<Func<bool>>(control);
        var type = service.GetType();
        if (type.GetMethod("PlanGroundAsync") != null)
        {
            foreach (var mode in new[] { "Ground", "Flight", "Hybrid" })
                methods[mode] = type.GetMethod($"Plan{mode}Async") ?? throw new MissingMethodException(type.Name, mode);
            constraint = methods["Ground"].GetParameters()[0].ParameterType.Assembly.Require("Navex.Core.Query.AvoidanceConstraint");
        }
        else
        {
            var run = type.GetMethod("RunQueryAsync", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new MissingMethodException(type.Name, "RunQueryAsync");
            var signature = run.GetParameters()[0].ParameterType.GetGenericArguments();
            var adapter = typeof(UnifiedQueries<,>).MakeGenericType(signature[0], signature[2]);
            unified = (IUnifiedQueries)Activator.CreateInstance(adapter, service, run, resolve)!;
            constraint = signature[0].Assembly.Require("Navex.Core.Query.AvoidanceConstraint");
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
    }

    // Reads the character's state. Call on the framework thread, then reuse the
    // result for retries that continue on a worker. Null means Navex has no filter.
    public object? CaptureLinks() => activeLinks?.Invoke();

    public Task Start(Vector3 from, Vector3 to, object mode, float range, AvoidZone? zone, object? links,
        CancellationToken token, bool? diving = null, bool? flying = null)
    {
        var avoid = zone is { } z ? Activator.CreateInstance(constraint, z.Center, z.Radius) : null;
        var name = mode.ToString()!;
        object?[] args = name switch
        {
            "Ground" => [from, to, range, avoid, 0u],
            "Flight" => [from, to, range, avoid],
            "Hybrid" when Unified => [from, to, mode, allowFlight(), allowDive(), range, avoid, 0u, diving, flying],
            "Hybrid" => [from, to, allowFlight(), range, avoid, 0u, allowDive(), diving ?? false],
            _ => throw new NotSupportedException(name)
        };
        if (unified != null) return unified.Start(name, args, links, token);
        var method = methods[name];
        var request = Activator.CreateInstance(method.GetParameters()[0].ParameterType, args);
        return (Task)method.Invoke(service, [request, token])!;
    }

    private interface IUnifiedQueries
    {
        Task Start(string mode, object?[] args, object? active, CancellationToken token);
    }

    // 1.0 removed the three typed async entry points. Use the registered planners
    // inside Navex's own scheduler to retain snapshot, timeout and cancellation semantics.
    // Pure flight must not synthesize a landing when a radius was explicitly requested.
    private sealed class UnifiedQueries<TData, TPath> : IUnifiedQueries
    {
        private readonly Func<Func<TData, CancellationToken, TPath>, CancellationToken, Task<TPath>> run;
        private readonly Dictionary<string, (object Planner, MethodInfo Plan, ConstructorInfo Request)> planners = [];
        private readonly PropertyInfo ground = typeof(TData).Property("Ground");
        private readonly PropertyInfo flight = typeof(TData).Property("Flight");
        private readonly PropertyInfo links = typeof(TData).Property("Links");
        private readonly MethodInfo? withLinks = typeof(TData).GetMethod("WithLinks");
        private readonly bool flightUsesLinks;

        public UnifiedQueries(object service, MethodInfo scheduler, Func<Type, object?> resolve)
        {
            run = scheduler.CreateDelegate<Func<Func<TData, CancellationToken, TPath>, CancellationToken, Task<TPath>>>(service);
            foreach (var mode in new[] { "Ground", "Flight", "Hybrid" })
            {
                var type = typeof(TData).Assembly.Require($"Navex.Core.Query.I{mode}Planner");
                var planner = resolve(type) ?? throw new InvalidOperationException($"Missing Navex service {type}");
                var plan = type.GetMethod("Plan") ?? throw new MissingMethodException(type.Name, "Plan");
                var signature = plan.GetParameters();
                if (mode == "Flight") flightUsesLinks = signature[1].ParameterType == links.PropertyType;
                var request = signature[^2].ParameterType.GetConstructors().Single();
                planners[mode] = (planner, plan, request);
            }
        }

        public Task Start(string mode, object?[] args, object? active, CancellationToken token)
        {
            var (planner, plan, constructor) = planners[mode];
            // Navex adds and removes the optional ActiveConditionMask between releases.
            // It is the only uint, so match it by type and keep the other arguments in order.
            var values = new Queue<object?>(args.Where(a => a is not uint));
            var request = constructor.Invoke([.. constructor.GetParameters().Select(p =>
                p.ParameterType == typeof(uint) ? 0u : values.Dequeue())]);
            if (values.Count > 0) throw new MissingMethodException($"Unsupported {mode} request");
            return run((data, cancel) =>
            {
                object?[] parameters = mode switch
                {
                    "Ground" => [ground.GetValue(data) ?? throw new InvalidOperationException("Ground mesh not ready"),
                        active ?? links.GetValue(data), request, cancel],
                    "Flight" when flightUsesLinks => [flight.GetValue(data) ?? throw new InvalidOperationException("Flight volume not ready"),
                        active ?? links.GetValue(data), request, cancel],
                    "Flight" => [flight.GetValue(data) ?? throw new InvalidOperationException("Flight volume not ready"), request, cancel],
                    _ => [active == null ? data : withLinks!.Invoke(data, [active]), request, cancel]
                };
                return (TPath)plan.Invoke(planner, BindingFlags.DoNotWrapExceptions, null, parameters, null)!;
            }, token);
        }
    }
}
