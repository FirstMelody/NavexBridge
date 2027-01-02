using System.Numerics;
using System.Reflection;

namespace NavexBridge;

// The new world is a grid of stacked cells instead of Detour polygons. Bind open delegates
// once per Navex instance. Never hold a tile, world or node reference across scene changes.
internal static class SurfaceQuery
{
    public static IGroundQuery Bind(Type world)
    {
        var tile = world.Property("Tiles").PropertyType.GetElementType()!;
        var node = world.Assembly.Require("Navex.Core.Data.Ground.GroundNodeRef");
        return (IGroundQuery)Activator.CreateInstance(typeof(SurfaceQuery<,,>).MakeGenericType(world, tile, node),
            BindingFlags.DoNotWrapExceptions, null, [], null)!;
    }
}

internal sealed class SurfaceQuery<TWorld, TTile, TNode> : IGroundQuery where TNode : struct
{
    private delegate bool Snap(TWorld world, Vector3 point, Vector3 extents, bool landableOnly,
        out TNode node, out Vector3 position);
    private delegate int Index(ref TNode node);
    private delegate void Bounds(TTile tile, int node, out int x, out int z, out int span);

    private readonly Snap snap;
    private readonly Action<TWorld, Vector2, float, List<TNode>> query;
    private readonly Func<TWorld, TTile[]> tiles;
    private readonly Index tileIndex, nodeIndex;
    private readonly Func<TTile, float> originX, originZ;
    private readonly Func<TTile, int> count;
    private readonly Func<TTile, int, ushort> component;
    private readonly Func<TTile, int, Vector3> position;
    private readonly Func<TTile, int, bool> clean, landable;
    private readonly Bounds bounds;
    private readonly float unit, tileSize;
    private readonly Func<TWorld, TNode, TNode, bool>? connected;

    public SurfaceQuery()
    {
        var world = typeof(TWorld);
        var tile = typeof(TTile);
        var node = typeof(TNode);
        static T Bind<T>(Type type, string name) where T : Delegate =>
            (type.GetMethod(name) ?? throw new MissingMethodException(type.FullName, name)).CreateDelegate<T>();
        snap = Bind<Snap>(world, "TryFindNearestNode");
        query = Bind<Action<TWorld, Vector2, float, List<TNode>>>(world, "QueryNodesInRadius");
        tiles = world.Property("Tiles").GetMethod!.CreateDelegate<Func<TWorld, TTile[]>>();
        tileIndex = node.Property("TileIndex").GetMethod!.CreateDelegate<Index>();
        nodeIndex = node.Property("NodeIndex").GetMethod!.CreateDelegate<Index>();
        originX = tile.Property("OriginX").GetMethod!.CreateDelegate<Func<TTile, float>>();
        originZ = tile.Property("OriginZ").GetMethod!.CreateDelegate<Func<TTile, float>>();
        count = tile.Property("TotalNodeCount").GetMethod!.CreateDelegate<Func<TTile, int>>();
        component = Bind<Func<TTile, int, ushort>>(tile, "GetNodeComponentLocalID");
        position = Bind<Func<TTile, int, Vector3>>(tile, "GetNodeWorldPosition");
        clean = Bind<Func<TTile, int, bool>>(tile, "GetNodeIsCoarseClean");
        landable = Bind<Func<TTile, int, bool>>(tile, "GetNodeIsLandable");
        bounds = Bind<Bounds>(tile, "GetNodeCellBounds");
        var spec = world.Property("Spec").PropertyType;
        unit = spec.GetField("FINE_CELL_SIZE")?.GetRawConstantValue() is float size && size > 0 ? size :
            throw new MissingFieldException(spec.FullName, "FINE_CELL_SIZE");
        tileSize = spec.GetField("TILE_WORLD_SIZE")?.GetRawConstantValue() is float width && width > 0 ? width :
            throw new MissingFieldException(spec.FullName, "TILE_WORLD_SIZE");
        connected = world.GetMethod("AreConnected")?.CreateDelegate<Func<TWorld, TNode, TNode, bool>>();
    }

    private static bool Valid(Vector3 p, float range, float height) =>
        range >= 0 && height >= 0 && float.IsFinite(range) && float.IsFinite(height) &&
        float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);

    private (Vector3 Low, Vector3 High) Cell(TTile tile, int i, float y)
    {
        bounds(tile, i, out int x, out int z, out int span);
        var low = new Vector3(originX(tile) + x * unit, y, originZ(tile) + z * unit);
        return (low, low + new Vector3(span * unit, 0, span * unit));
    }

    private Vector3 Project(TTile tile, int i, Vector3 goal)
    {
        var point = position(tile, i);
        if (!clean(tile, i)) return point; // Obstructed and fine cells have a specific safe position.
        var (low, high) = Cell(tile, i, point.Y);
        return Vector3.Clamp(goal, low, high);
    }

    public Vector3? NearestPoint(object mesh, Vector3 p, float xz, float height, bool allow)
    {
        var world = (TWorld)mesh;
        if (!Valid(p, xz, height) || !snap(world, p, new(xz, height, xz), false, out var node, out var point))
            return null;
        // The refactored graph has no Unreachable bit. Component zero is excluded from its graph.
        // Unlandable ground and water can still be walkable.
        if (allow || component(tiles(world)[tileIndex(ref node)], nodeIndex(ref node)) != 0) return point;
        return Search(world, p, xz, height, false, false)?.Point;
    }

    public bool Contains(object mesh, Vector3 p, float height, bool allow) =>
        NearestPoint(mesh, p, 0, height, allow) != null;

    public bool CanLandAt(object mesh, Vector3 point)
    {
        // Edited paths bypass HybridPlanner. Don't synthesize a Land on water or an
        // unlandable platform just because Navex says it is on the walking surface.
        var world = (TWorld)mesh;
        if (!snap(world, point, new(0.35f, 2f, 0.35f), false, out var node, out _)) return false;
        var tile = tiles(world)[tileIndex(ref node)];
        int i = nodeIndex(ref node);
        return component(tile, i) != 0 && landable(tile, i);
    }

    public Vector3? Find(object mesh, Vector3 p, bool allowUnreachable, float range) =>
        Search((TWorld)mesh, p, range, 2048f, allowUnreachable, true)?.Point;

    public Vector3? LandingBelow(object mesh, Vector3 start)
    {
        // Select the highest surface first. Filtering by landability before selecting would
        // send the player through an unlandable platform to a different floor below it.
        var hit = Search((TWorld)mesh, start, 0, 2048f, true, true);
        return hit is { } h && component(h.Tile, h.Index) != 0 && landable(h.Tile, h.Index) ? h.Point : null;
    }

    private (TTile Tile, int Index, Vector3 Point)? Search(TWorld world, Vector3 p, float range,
        float height, bool allow, bool below)
    {
        if (!Valid(p, range, height)) return null;
        var grid = tiles(world);
        (TTile, int, Vector3)? best = null;
        float bestScore = float.PositiveInfinity, bestHorizontal = float.PositiveInfinity;
        void Consider(TTile tile, int i)
        {
            var point = position(tile, i);
            float dy = p.Y - point.Y;
            if ((below && (dy < 0 || dy > bestScore)) || MathF.Abs(dy) > height) return;
            var (low, high) = Cell(tile, i, point.Y);
            var closest = Vector3.Clamp(p, low, high);
            float dx = closest.X - p.X, dz = closest.Z - p.Z;
            if (MathF.Abs(dx) > range || MathF.Abs(dz) > range) return;
            float horizontal = dx * dx + dz * dz;
            float score = below ? dy : horizontal + 4 * dy * dy;
            if (score > bestScore || score == bestScore && horizontal >= bestHorizontal) return;
            if (!allow && component(tile, i) == 0) return;
            bestScore = score;
            bestHorizontal = horizontal;
            best = (tile, i, clean(tile, i) ? closest : point);
        }
        if (range < tileSize)
        {
            // Navex queries circles. Include the corners of the requested square and trim above.
            var nodes = new List<TNode>();
            query(world, new(p.X, p.Z), MathF.BitIncrement(range * MathF.Sqrt(2)), nodes);
            foreach (var value in nodes)
            {
                var node = value;
                Consider(grid[tileIndex(ref node)], nodeIndex(ref node));
            }
        }
        else
        {
            // A zone-wide probe must not materialize millions of node references.
            foreach (var tile in grid)
            {
                if (tile == null || originX(tile) > p.X + range || originX(tile) + tileSize < p.X - range ||
                    originZ(tile) > p.Z + range || originZ(tile) + tileSize < p.Z - range) continue;
                int length = count(tile);
                for (int i = 0; i < length; i++) Consider(tile, i);
            }
        }
        return best;
    }

    public Vector3? Approach(object mesh, Vector3 from, Vector3 goal)
    {
        var world = (TWorld)mesh;
        if (!snap(world, from, new(2, 5, 2), false, out var start, out _)) return null;
        var grid = tiles(world);
        var best = Project(grid[tileIndex(ref start)], nodeIndex(ref start), goal);
        // A partial path often ends at the cell center. Project to its edge or to a connected
        // floor beneath the goal, then let NavexRuntime verify the entire route with a replan.
        if (connected == null) return best;
        var column = new List<TNode>();
        query(world, new(goal.X, goal.Z), 0, column);
        foreach (var value in column)
        {
            var node = value;
            var candidate = Project(grid[tileIndex(ref node)], nodeIndex(ref node), goal);
            if (Vector3.DistanceSquared(candidate, goal) < Vector3.DistanceSquared(best, goal) && connected(world, start, node))
                best = candidate;
        }
        return best;
    }

    public (Vector3, Vector3) Bitmap(object mesh, List<Vector3> starts, string file, float size, Vector3? min, Vector3? max)
    {
        if (!float.IsFinite(size) || size <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        var world = (TWorld)mesh;
        var grid = tiles(world);
        var seeds = new HashSet<(int Tile, int Component)>();
        foreach (var p in starts)
        {
            if (!Valid(p, 5, 5) || !snap(world, p, new(5), false, out var node, out _)) continue;
            int index = tileIndex(ref node);
            seeds.Add((index, component(grid[index], nodeIndex(ref node))));
        }
        var reachable = SurfaceBitmap.Reachable(typeof(TWorld).Property("MacroGraph").GetValue(world)!, seeds);
        IEnumerable<(Vector3, Vector3)> Cells()
        {
            foreach (var (index, components) in reachable)
            {
                var tile = grid[index];
                int length = count(tile);
                for (int i = 0; i < length; i++)
                {
                    if (!components.Contains(component(tile, i))) continue;
                    var (low, high) = Cell(tile, i, position(tile, i).Y);
                    if (min is { } a && (low.X < a.X || low.Y < a.Y || low.Z < a.Z) ||
                        max is { } b && (high.X > b.X || high.Y > b.Y || high.Z > b.Z)) continue;
                    yield return (low, high);
                }
            }
        }
        return BitmapExport.SaveCells(Cells(), file, size);
    }
}
