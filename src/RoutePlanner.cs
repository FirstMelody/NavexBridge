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
    public bool Unified => unified != null;

    public RoutePlanner(object service, object control, Func<Type, object?> resolve)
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
        }
    }

    public Task Start(Vector3 from, Vector3 to, object mode, float range, AvoidZone? zone,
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
        if (unified != null) return unified.Start(name, args, token);
        var method = methods[name];
        var request = Activator.CreateInstance(method.GetParameters()[0].ParameterType, args);
        return (Task)method.Invoke(service, [request, token])!;
    }

    private interface IUnifiedQueries
    {
        Task Start(string mode, object?[] args, CancellationToken token);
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

        public Task Start(string mode, object?[] args, CancellationToken token)
        {
            var (planner, plan, constructor) = planners[mode];
            // Newer Navex adds an optional ActiveConditionMask to FlightQueryRequest.
            // Let the constructor supply defaults for trailing optional parameters only.
            var parameters = constructor.GetParameters();
            if (args.Length < parameters.Length)
                args = [.. args, .. parameters.Skip(args.Length).Select(p => p.HasDefaultValue
                    ? p.DefaultValue : throw new MissingMethodException($"Required {mode} parameter {p.Name}"))];
            var request = constructor.Invoke(args);
            return run((data, cancel) =>
            {
                object?[] parameters = mode switch
                {
                    "Ground" => [ground.GetValue(data) ?? throw new InvalidOperationException("Ground mesh not ready"),
                        links.GetValue(data), request, cancel],
                    "Flight" when flightUsesLinks => [flight.GetValue(data) ?? throw new InvalidOperationException("Flight volume not ready"),
                        links.GetValue(data), request, cancel],
                    "Flight" => [flight.GetValue(data) ?? throw new InvalidOperationException("Flight volume not ready"), request, cancel],
                    _ => [data, request, cancel]
                };
                return (TPath)plan.Invoke(planner, BindingFlags.DoNotWrapExceptions, null, parameters, null)!;
            }, token);
        }
    }
}
