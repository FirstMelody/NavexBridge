using System.Collections;
using System.Numerics;
using System.Reflection;

namespace NavexBridge;

// Resolve every Navex type via the running plugin's signatures, never via a second copy of Navex.Core.
internal sealed class PathCodec
{
    private readonly object store;
    private readonly MethodInfo create, complete;
    private readonly Type stepType;
    private readonly ConstructorInfo stepCtor, pathCtor;
    private readonly object walk, fly, dive, groundMode, flightMode, success;
    private readonly PropertyInfo succeeded, steps, end;
    private readonly Action<ulong> release;

    public PathCodec(object store)
    {
        this.store = store;
        var t = store.GetType();
        create = t.Method("CreatePending", typeof(CancellationTokenSource), typeof(Vector3?), typeof(long).MakeByRefType());
        complete = t.GetMethod("CompletePlanning") ?? throw new MissingMethodException("CompletePlanning");
        release = t.Method("Release", typeof(ulong)).CreateDelegate<Action<ulong>>(store);
        var pathType = complete.GetParameters()[2].ParameterType;
        succeeded = pathType.Property("Succeeded");
        steps = pathType.Property("Steps");
        stepType = steps.PropertyType.GetGenericArguments().Single();
        end = stepType.Property("End");
        var action = stepType.Property("Action").PropertyType;
        var mode = pathType.Property("RequestedMode").PropertyType;
        var status = pathType.Property("Status").PropertyType;
        walk = Enum.Parse(action, "Walk");
        fly = Enum.Parse(action, "Fly");
        dive = Enum.Parse(action, "DiveMove");
        success = Enum.Parse(status, "Complete");
        groundMode = Enum.Parse(mode, "Ground");
        flightMode = Enum.Parse(mode, "Flight");
        stepCtor = stepType.GetConstructor([action, typeof(Vector3), typeof(Vector3), typeof(float), typeof(int)])
            ?? throw new MissingMethodException("NavigationStep constructor");
        pathCtor = pathType.GetConstructor([status, mode, typeof(Vector3), typeof(Vector3), typeof(float), steps.PropertyType])
            ?? throw new MissingMethodException("NavigationPath constructor");
    }

    public Vector3[] Export(object path)
    {
        if (!(bool)succeeded.GetValue(path)!) return [];
        return ((IEnumerable)steps.GetValue(path)!).Cast<object>().Select(s => (Vector3)end.GetValue(s)!).ToArray();
    }

    // vnavmesh exposes partial ground corridors. A Navex Partial cannot be executed as-is.
    // Keep the original steps and actions, ending at the reachable point, never at the obstacle.
    public Route Decode(object path, Vector3? groundStart, Func<Vector3, bool>? isAetheryte = null)
    {
        if ((bool)succeeded.GetValue(path)!) return new(path, Export(path));

        object Read(string name) => path.GetType().Property(name).GetValue(path)!;
        var status = Read("Status").ToString();
        var mode = Read("RequestedMode");
        var target = (Vector3)Read("RequestedDestination");
        var last = (Vector3)Read("FinalDestination");
        var source = steps.GetValue(path)!;
        var points = ((IEnumerable)source).Cast<object>().Select(s => (Vector3)end.GetValue(s)!).ToArray();
        var detail = $"{mode} {status}, requested={target}, final={last}, steps={points.Length}";
        var delta = last - target;
        // IPC does not carry the interaction radius. Questionable targets the center of a
        // large aetheryte but stops within 10m in 3D, often well outside the usual 5m limit.
        if (groundStart is { } start && status == "Partial" && mode.Equals(groundMode) &&
            points.Length > 0 && points[^1] == last &&
            Vector3.DistanceSquared(start, last) > 0.01f && delta.LengthSquared() < Vector3.DistanceSquared(start, target))
        {
            var near = delta.X * delta.X + delta.Z * delta.Z <= 5f * 5f && MathF.Abs(delta.Y) <= 2f;
            if (near || (delta.LengthSquared() < 10f * 10f && MathF.Abs(delta.Y) <= 1.95f &&
                         isAetheryte?.Invoke(target) == true))
            {
                var segment = pathCtor.Invoke([success, groundMode, last, last, 0f, source]);
                return new(segment, points, $"{detail}, using reachable endpoint" + (near ? "" : " near large aetheryte"));
            }
        }
        return new(path, [], $"{detail}, rejected");
    }

    public Route Join(Route a, Route b, Vector3 destination, bool flying, float range)
    {
        var array = Array.CreateInstance(stepType, a.Ends.Length + b.Ends.Length);
        int i = 0;
        foreach (var path in new[] { a.Path, b.Path })
            foreach (var step in (IEnumerable)steps.GetValue(path)!) array.SetValue(step, i++);
        var combined = pathCtor.Invoke([success, flying ? flightMode : groundMode, destination,
            b.Ends[^1], range, array]);
        return new(combined, [.. a.Ends, .. b.Ends]);
    }

    public object WithTolerance(object path, float tolerance)
    {
        // NavigationStep is a value type. Edit boxed copies so the cached native plan stays untouched.
        var source = ((IEnumerable)steps.GetValue(path)!).Cast<object>().ToArray();
        var adjusted = Array.CreateInstance(stepType, source.Length);
        var action = stepType.Property("Action");
        var radius = stepType.Property("Tolerance");
        for (int i = 0; i < source.Length; i++)
        {
            var step = source[i];
            if (action.GetValue(step)?.ToString() is "Walk" or "Fly" or "DiveMove")
                radius.SetValue(step, tolerance);
            adjusted.SetValue(step, i);
        }
        object Read(string key) => path.GetType().Property(key).GetValue(path)!;
        return pathCtor.Invoke([Read("Status"), Read("RequestedMode"), Read("RequestedDestination"),
            Read("FinalDestination"), Read("DestinationTolerance"), adjusted]);
    }

    public object Import(Vector3 start, List<Vector3> points, bool flying, bool diving, float tolerance)
    {
        var array = Array.CreateInstance(stepType, points.Count);
        var action = flying ? (diving ? dive : fly) : walk;
        for (var i = 0; i < points.Count; ++i)
        {
            array.SetValue(stepCtor.Invoke([action, start, points[i], tolerance, 0]), i);
            start = points[i];
        }
        return pathCtor.Invoke([success, flying ? flightMode : groundMode, points[^1], points[^1], tolerance, array]);
    }

    // Use a real plan ID so the regular Move and Plan IPC state stays consistent.
    public ulong Execute(object path, Vector3 dest, long epoch, Func<ulong, bool> execute)
    {
        object?[] args = [null, dest, 0L];
        var id = (ulong)create.Invoke(store, args)!;
        var accepted = false;
        try
        {
            if ((long)args[2]! != epoch) return 0;
            complete.Invoke(store, [id, epoch, path]);
            accepted = execute(id);
            return accepted ? id : 0;
        }
        finally
        {
            if (!accepted) release(id);
        }
    }
}
