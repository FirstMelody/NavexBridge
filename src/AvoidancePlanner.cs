using System.Numerics;
using System.Reflection;

namespace NavexBridge;

internal readonly record struct AvoidZone(Vector3 Center, float Radius)
{
    public IEnumerable<Vector3> Detours(Vector3 from, Vector3 to, bool flight)
    {
        var line = to - from;
        var side = new Vector3(-line.Z, 0, line.X);
        side = side.LengthSquared() > 1e-6f ? Vector3.Normalize(side) : Vector3.UnitX;
        var center = Center;
        if (!flight)
        {
            line.Y = 0;
            float t = Math.Clamp(Vector3.Dot(center - from, line) / Math.Max(line.LengthSquared(), 1e-6f), 0, 1);
            center.Y = from.Y + (to.Y - from.Y) * t;
        }
        foreach (var scale in new[] { 1.5f, 2.5f })
        {
            var offset = side * (Radius * scale + 0.25f);
            yield return center + offset;
            yield return center - offset;
        }
    }

    public bool Clear(Vector3 from, Vector3[] ends, bool flight)
    {
        // A caller inside the zone may exit it, but never move deeper inside.
        var center = Center;
        Vector3 Offset(Vector3 point)
        {
            var d = point - center;
            if (!flight) d.Y = 0;
            return d;
        }

        var a = Offset(from);
        foreach (var end in ends)
        {
            var b = Offset(end);
            var ab = b - a;
            var length = ab.LengthSquared();
            float t = length > 0 ? Math.Clamp(-Vector3.Dot(a, ab) / length, 0, 1) : 0;
            if ((a + t * ab).LengthSquared() + 1e-4f < Math.Min(Radius * Radius, a.LengthSquared()))
                return false;
            a = b;
        }
        return true;
    }
}

// Use explicit requests for mesh and volume queries. Navex 0.9.5 PlanAsync also
// reads live player state, even for a ground retry running on a worker thread.
internal sealed class RoutePlanner(object service, object control)
{
    private readonly Type constraint = service.GetType().MethodForRequest("PlanGroundAsync")
        .GetParameters()[0].ParameterType.Assembly.Require("Navex.Core.Query.AvoidanceConstraint");

    public Task Start(Vector3 from, Vector3 to, object mode, float range, AvoidZone? zone, bool diving, CancellationToken token)
    {
        var avoid = zone is { } z ? Activator.CreateInstance(constraint, z.Center, z.Radius) : null;
        var method = service.GetType().MethodForRequest($"Plan{mode}Async");
        var requestType = method.GetParameters()[0].ParameterType;
        object?[] args;
        switch (mode.ToString())
        {
            case "Ground": args = [from, to, range, avoid, 0u]; break;
            case "Flight": args = [from, to, range, avoid]; break;
            case "Hybrid":
                args = [from, to, control.GetType().Method("IsFlightZoneAllowed").Invoke(control, null),
                        range, avoid, 0u, control.GetType().Method("IsDiveUnlocked").Invoke(control, null), diving];
                break;
            default: throw new NotSupportedException(mode.ToString());
        }
        var request = Activator.CreateInstance(requestType, args);
        return (Task)method.Invoke(service, [request, token])!;
    }
}

internal static class PlannerMethods
{
    public static MethodInfo MethodForRequest(this Type type, string name) =>
        type.GetMethod(name) ?? throw new MissingMethodException(type.Name, name);
}
