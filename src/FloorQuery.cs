using System.Numerics;
using System.Reflection;

namespace NavexBridge;

internal interface IGroundQuery
{
    Vector3? Find(object mesh, Vector3 p, bool allowUnreachable, float range);
    Vector3? NearestPoint(object mesh, Vector3 p, float xz, float height, bool allow);
    bool Contains(object mesh, Vector3 p, float height, bool allow);
    Vector3? LandingBelow(object mesh, Vector3 start);
    // Legacy Navex already excludes inaccessible polygons in IsPointOnGroundMesh.
    bool CanLandAt(object mesh, Vector3 point) => true;
    Vector3? Approach(object mesh, Vector3 from, Vector3 goal);
    (Vector3, Vector3) Bitmap(object mesh, List<Vector3> starts, string file, float size, Vector3? min, Vector3? max);
}

// Only cache binding metadata. A mesh can be released on zone change.
internal sealed class FloorQuery : IGroundQuery
{
    private readonly ConstructorInfo queryCtor, vectorCtor;
    private readonly FieldInfo x, y, z;
    private readonly MethodInfo query, closest, failed, nearest;
    private readonly object all, reachable;
    private readonly LastPolygon? lastPolygon;

    private delegate long LastPolygon(object query, long startRef, object start, object goal);
    private delegate TStatus MoveAlongSurface<TQuery, TVector, TFilter, TStatus>(TQuery query, long startRef,
        TVector start, TVector goal, TFilter filter, out TVector result, Span<long> visited, out int count, int capacity);

    public FloorQuery(Type meshType, Assembly core)
    {
        var detour = meshType.Assembly;
        var type = detour.Require("DotRecast.Detour.DtNavMeshQuery");
        queryCtor = type.GetConstructor([meshType]) ?? throw new MissingMethodException(type.Name);
        query = type.GetMethods().Single(m => m.Name == "QueryPolygons" && m.GetParameters().Length == 6);
        nearest = type.GetMethods().Single(m => m.Name == "FindNearestPoly" && m.GetParameters().Length == 6);
        var vector = query.GetParameters()[0].ParameterType;
        vectorCtor = vector.GetConstructor([typeof(float), typeof(float), typeof(float)])!;
        x = vector.GetField("X")!;
        y = vector.GetField("Y")!;
        z = vector.GetField("Z")!;
        closest = type.Method("ClosestPointOnPoly", typeof(long), vector, vector.MakeByRefType(), typeof(bool).MakeByRefType());
        failed = query.ReturnType.Method("Failed");

        var flags = core.Require("Navex.Core.Build.Ground.Enums.NavmeshPolyFlags");
        int Flag(string name) => Convert.ToInt32(Enum.Parse(flags, name));
        var filter = detour.Require("DotRecast.Detour.DtQueryDefaultFilter");
        object Filter(int exclude) => Activator.CreateInstance(filter, Flag("Ground") | Flag("Water"), exclude, Array.Empty<float>())!;
        all = Filter(0);
        reachable = Filter(Flag("Unreachable"));

        // Span<long> cannot be boxed for MethodInfo.Invoke. Bind a typed delegate in
        // Navex's load context. Missing support only disables endpoint refinement.
        var filterType = nearest.GetParameters()[2].ParameterType;
        var move = type.GetMethod("MoveAlongSurface", [typeof(long), vector, vector, filterType,
            vector.MakeByRefType(), typeof(Span<long>), typeof(int).MakeByRefType(), typeof(int)]);
        if (move != null)
            lastPolygon = (LastPolygon)GetType().GetMethod(nameof(BindSurfaceMove), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(type, vector, filterType, move.ReturnType).Invoke(this, [move])!;
    }

    private LastPolygon BindSurfaceMove<TQuery, TVector, TFilter, TStatus>(MethodInfo method)
    {
        var move = method.CreateDelegate<MoveAlongSurface<TQuery, TVector, TFilter, TStatus>>();
        return (q, id, start, goal) =>
        {
            Span<long> visited = stackalloc long[64];
            var status = move((TQuery)q, id, (TVector)start, (TVector)goal, (TFilter)reachable,
                out _, visited, out int count, visited.Length);
            return count > 0 && !(bool)failed.Invoke(status, null)! ? visited[count - 1] : 0;
        };
    }

    // The polygon nearest to the goal may be an island. Follow the surface from
    // Navex's partial endpoint, then project onto the last polygon actually visited.
    public Vector3? Approach(object mesh, Vector3 from, Vector3 goal)
    {
        if (lastPolygon == null) return null;
        var q = queryCtor.Invoke([mesh]);
        // Same initial polygon lookup as Navex GroundPlanner.TrySnapGround.
        var (id, start, _) = NearestPoly(q, from, 2, 5, false);
        if (id == 0 || start == null) return null;
        var target = vectorCtor.Invoke([goal.X, goal.Y, goal.Z]);
        var last = lastPolygon(q, id, start, target);
        if (last == 0) return null;
        object?[] args = [last, target, null, false];
        return (bool)failed.Invoke(closest.Invoke(q, args), null)! ? null : Read(args[2]!);
    }

    private Vector3 Read(object v) => new((float)x.GetValue(v)!, (float)y.GetValue(v)!, (float)z.GetValue(v)!);

    public Vector3? NearestPoint(object mesh, Vector3 p, float xz, float height, bool allow) =>
        Nearest(mesh, p, xz, height, allow).Point;

    public bool Contains(object mesh, Vector3 p, float height, bool allow) =>
        Nearest(mesh, p, 0, height, allow).Over;

    public Vector3? LandingBelow(object mesh, Vector3 start) =>
        Find(mesh, start, true, 0) is { } p && Vector3.DistanceSquared(p, start with { Y = p.Y }) < 0.01f ? p : null;

    public (Vector3, Vector3) Bitmap(object mesh, List<Vector3> starts, string file, float size, Vector3? min, Vector3? max) =>
        BitmapExport.Build(mesh, this, starts, file, size, min, max);

    public (long Ref, Vector3? Point, bool Over) Nearest(object mesh, Vector3 p, float xz, float height, bool allow)
    {
        if (!(xz >= 0 && height >= 0) || !float.IsFinite(xz) || !float.IsFinite(height) ||
            !float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) return default;
        var (id, point, over) = NearestPoly(queryCtor.Invoke([mesh]), p, xz, height, allow);
        return (id, point == null ? null : Read(point), over);
    }

    private (long Ref, object? Point, bool Over) NearestPoly(object q, Vector3 p, float xz, float height, bool allow)
    {
        object?[] args = [vectorCtor.Invoke([p.X, p.Y, p.Z]), vectorCtor.Invoke([xz, height, xz]),
                          allow ? all : reachable, 0L, null, false];
        if ((bool)failed.Invoke(nearest.Invoke(q, args), null)! || (long)args[3]! == 0) return default;
        return ((long)args[3]!, args[4], (bool)args[5]!);
    }

    public Vector3? Find(object mesh, Vector3 p, bool allowUnreachable, float range)
    {
        if (!float.IsFinite(range) || range < 0 || !float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) return null;
        var q = queryCtor.Invoke([mesh]);
        var probe = vectorCtor.Invoke([p.X, p.Y, p.Z]);
        var extent = vectorCtor.Invoke([range, 2048f, range]);
        var refs = new long[64];
        int count;
        while (true)
        {
            object?[] args = [probe, extent, allowUnreachable ? all : reachable, refs, 0, refs.Length];
            if ((bool)failed.Invoke(query.Invoke(q, args), null)!) return null;
            count = (int)args[4]!;
            if (count < refs.Length) break;
            if (refs.Length >= 65536) return null; // Do not return the best of a truncated set.
            refs = new long[refs.Length * 2];
        }

        Vector3? best = null;
        for (int i = 0; i < count; i++)
        {
            object?[] args = [refs[i], probe, null, false];
            if ((bool)failed.Invoke(closest.Invoke(q, args), null)!) continue;
            var point = args[2]!;
            var height = (float)y.GetValue(point)!;
            if (height <= p.Y && (best == null || height > best.Value.Y))
                best = new((float)x.GetValue(point)!, height, (float)z.GetValue(point)!);
        }
        return best;
    }
}
