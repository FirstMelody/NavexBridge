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
    private readonly object walk, fly, dive, land, groundMode, flightMode, success;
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
        land = Enum.Parse(action, "Land");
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
    public Route Decode(object path, Vector3? groundStart)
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
        // The caller knows the interaction range. Keep any usable ground segment
        // that makes progress, without trying to infer that range from its target.
        if (groundStart is { } start && status == "Partial" && mode.Equals(groundMode) &&
            points.Length > 0 && points[^1] == last &&
            Vector3.DistanceSquared(last, target) < Vector3.DistanceSquared(start, target))
        {
            var segment = pathCtor.Invoke([success, groundMode, last, last, 0f, source]);
            return new(segment, points, $"{detail}, using reachable endpoint", IsPartial: true);
        }
        return new(path, [], $"{detail}, rejected");
    }

    // Detour only an uninterrupted airborne approach. Never drop a takeoff,
    // dive transition or other action to splice a flight into a hybrid plan.
    public Route? LandingTail(Route route)
    {
        if (route.Ends.Length < 2) return null;
        var action = stepType.Property("Action");
        var source = ((IEnumerable)steps.GetValue(route.Path)!).Cast<object>().ToArray();
        if (!land.Equals(action.GetValue(source[^1])) ||
            source.SkipLast(1).Any(step => !fly.Equals(action.GetValue(step)))) return null;
        var tail = Array.CreateInstance(stepType, 1);
        tail.SetValue(source[^1], 0);
        var target = route.Ends[^1];
        return new(pathCtor.Invoke([success, flightMode, target, target, 0f, tail]), [target]);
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
        for (int i = 0; i < source.Length; i++) adjusted.SetValue(source[i], i);
        object Read(string key) => path.GetType().Property(key).GetValue(path)!;
        var copy = pathCtor.Invoke([Read("Status"), Read("RequestedMode"), Read("RequestedDestination"),
            Read("FinalDestination"), Read("DestinationTolerance"), adjusted]);
        SetTolerance(copy, tolerance, true);
        return copy;
    }

    public int Count(object path) => steps.GetValue(path) is ICollection list ? list.Count : -1;

    // Only called on our private execution copy. The caller's destination radius
    // belongs to the final step and is independent of the path-following tolerance.
    public void SetTolerance(object path, float tolerance, bool native)
    {
        var adjusted = (Array)steps.GetValue(path)!;
        var preserveLast = native && (float)path.GetType().Property("DestinationTolerance").GetValue(path)! > 0;
        var action = stepType.Property("Action");
        var radius = stepType.Property("Tolerance");
        for (int i = 0; i < adjusted.Length - (preserveLast ? 1 : 0); i++)
        {
            var step = adjusted.GetValue(i)!;
            if (action.GetValue(step)?.ToString() is "Walk" or "Fly" or "DiveMove")
                radius.SetValue(step, tolerance);
            adjusted.SetValue(step, i);
        }
    }

    public bool IsGround(object path)
    {
        var mode = path.GetType().Property("RequestedMode").GetValue(path);
        if (groundMode.Equals(mode)) return true;
        // Navex 1.0 keeps RequestedMode=Hybrid even after falling back to walking.
        if (mode?.ToString() != "Hybrid") return false;
        var first = ((IEnumerable)steps.GetValue(path)!).Cast<object>().FirstOrDefault();
        return first != null && stepType.Property("Action").GetValue(first)?.ToString() is "Walk" or "Jump" or "Drop";
    }

    public Route NoLanding(Vector3 to, float range)
    {
        var failed = pathCtor.DeclaringType!.GetMethod("Failed")!.Invoke(null, [groundMode, to, range])!;
        return new(failed, [], "No reachable landing surface below the player");
    }

    public object PrependLanding(object path, Vector3 start, Vector3 touchdown)
    {
        var source = ((IEnumerable)steps.GetValue(path)!).Cast<object>().ToArray();
        var array = Array.CreateInstance(stepType, source.Length + 1);
        array.SetValue(stepCtor.Invoke([land, start, touchdown, 0f, 0]), 0);
        for (int i = 0; i < source.Length; i++) array.SetValue(source[i], i + 1);
        object Read(string key) => path.GetType().Property(key).GetValue(path)!;
        return pathCtor.Invoke([Read("Status"), groundMode, Read("RequestedDestination"),
            Read("FinalDestination"), Read("DestinationTolerance"), array]);
    }

    public object Import(Vector3 start, List<Vector3> points, bool flying, bool diving, float tolerance,
        bool landAtEnd = false)
    {
        // Edited hybrid routes may already contain an approach directly above
        // the endpoint. Restore that last descent instead of flying into the floor.
        var descent = landAtEnd && points.Count > 1 && points[^2].Y > points[^1].Y &&
            points[^2].X == points[^1].X && points[^2].Z == points[^1].Z;
        var count = descent ? points.Count - 1 : points.Count;
        var array = Array.CreateInstance(stepType, count + (landAtEnd ? 1 : 0));
        var action = flying ? (diving ? dive : fly) : walk;
        for (var i = 0; i < count; ++i)
        {
            array.SetValue(stepCtor.Invoke([action, start, points[i], tolerance, 0]), i);
            start = points[i];
        }
        // A positive final Land tolerance lets Navex report arrival while still flying.
        if (landAtEnd) array.SetValue(stepCtor.Invoke([land, start, points[^1], 0f, 0]), count);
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
