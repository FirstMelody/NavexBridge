using System.Numerics;
using System.Reflection;

namespace NavexBridge;

// Only cache binding metadata. A mesh can be released on zone change.
internal sealed class FloorQuery
{
    private readonly ConstructorInfo queryCtor, vectorCtor;
    private readonly FieldInfo x, y, z;
    private readonly MethodInfo query, closest, failed, nearest;
    private readonly object all, reachable;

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
    }

    public (long Ref, Vector3? Point, bool Over) Nearest(object mesh, Vector3 p, float xz, float height, bool allow)
    {
        if (!(xz >= 0 && height >= 0) || !float.IsFinite(xz) || !float.IsFinite(height) ||
            !float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) return default;
        var q = queryCtor.Invoke([mesh]);
        object?[] args = [vectorCtor.Invoke([p.X, p.Y, p.Z]), vectorCtor.Invoke([xz, height, xz]),
                          allow ? all : reachable, 0L, null, false];
        if ((bool)failed.Invoke(nearest.Invoke(q, args), null)! || (long)args[3]! == 0) return default;
        var point = args[4]!;
        return ((long)args[3]!, new Vector3((float)x.GetValue(point)!, (float)y.GetValue(point)!,
            (float)z.GetValue(point)!), (bool)args[5]!);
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
