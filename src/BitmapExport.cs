using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NavexBridge;

// Read Detour in the Navex load context. No tile or polygon references survive an export.
internal sealed class BitmapExport
{
    private readonly MethodInfo lookup, failed;
    private readonly FieldInfo data, coords, links, next, neighbor, first, count, indices;
    private readonly Func<object, int, ushort> indexAt;

    private BitmapExport(Type mesh)
    {
        lookup = mesh.GetMethod("GetTileAndPolyByRef")!;
        failed = lookup.ReturnType.Method("Failed");
        var tile = lookup.GetParameters()[1].ParameterType.GetElementType()!;
        var poly = lookup.GetParameters()[2].ParameterType.GetElementType()!;
        data = tile.GetField("data")!;
        coords = data.FieldType.GetField("verts")!;
        links = tile.GetField("links")!;
        var link = links.FieldType.GetElementType()!;
        next = link.GetField("next")!;
        neighbor = link.GetField("refs")!;
        first = poly.GetField("firstLink")!;
        count = poly.GetField("vertCount")!;
        indices = poly.GetField("verts")!;
        var inline = indices.FieldType;
        if (inline.GetCustomAttribute<InlineArrayAttribute>() == null ||
            inline.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Single().FieldType != typeof(ushort))
            throw new NotSupportedException("Unsupported Detour vertex index format");
        indexAt = typeof(BitmapExport).GetMethod(nameof(IndexAt), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(inline).CreateDelegate<Func<object, int, ushort>>();
    }

    private static ushort IndexAt<T>(object indices, int i) where T : unmanaged
    {
        ref var value = ref Unsafe.Unbox<T>(indices);
        return MemoryMarshal.Cast<T, ushort>(MemoryMarshal.CreateReadOnlySpan(ref value, 1))[i];
    }

    public static (Vector3, Vector3) Build(object mesh, FloorQuery query, List<Vector3> starts, string file,
        float size, Vector3? min, Vector3? max)
    {
        if (!float.IsFinite(size) || size <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        var seeds = starts.Select(p => query.Nearest(mesh, p, 5, 5, true).Ref).Where(id => id != 0);
        var polygons = new BitmapExport(mesh.GetType()).Collect(mesh, seeds, min, max);
        return Save(polygons, file, size);
    }

    private List<Vector3[]> Collect(object mesh, IEnumerable<long> seeds, Vector3? min, Vector3? max)
    {
        var visited = new HashSet<long>();
        var queue = new Queue<long>();
        foreach (var id in seeds) if (visited.Add(id)) queue.Enqueue(id);
        var result = new List<Vector3[]>();
        var low = min ?? new Vector3(float.NegativeInfinity);
        var high = max ?? new Vector3(float.PositiveInfinity);
        while (queue.TryDequeue(out var id))
        {
            object?[] args = [id, null, null];
            if ((bool)failed.Invoke(lookup.Invoke(mesh, args), null)!) continue;
            var tile = args[1]!;
            var poly = args[2]!;
            var edges = (Array)links.GetValue(tile)!;
            int edge = (int)first.GetValue(poly)!;
            // Bounds restrict the output, not the reachability walk.
            for (int n = 0; (uint)edge < edges.Length && n < edges.Length; ++n)
            {
                var item = edges.GetValue(edge)!;
                var adjacent = (long)neighbor.GetValue(item)!;
                if (adjacent != 0 && visited.Add(adjacent)) queue.Enqueue(adjacent);
                edge = (int)next.GetValue(item)!;
            }

            int length = (int)count.GetValue(poly)!;
            if (length < 3) continue; // Off-mesh connections link surfaces but have no area.
            var positions = (float[])coords.GetValue(data.GetValue(tile))!;
            var refs = indices.GetValue(poly)!;
            var points = new Vector3[length];
            int j = 0;
            for (; j < length; j++)
            {
                int k = 3 * indexAt(refs, j);
                var p = points[j] = new(positions[k], positions[k+1], positions[k+2]);
                if (p.X < low.X || p.Y < low.Y || p.Z < low.Z || p.X > high.X || p.Y > high.Y || p.Z > high.Z)
                    break;
            }
            if (j == length) result.Add(points);
        }
        return result;
    }

    internal static (Vector3, Vector3) Save(List<Vector3[]> polygons, string file, float size)
    {
        if (polygons.Count == 0) throw new InvalidOperationException("No reachable polygons inside the bitmap bounds");
        var low = new Vector3(float.PositiveInfinity);
        var high = new Vector3(float.NegativeInfinity);
        foreach (var poly in polygons)
            foreach (var p in poly)
            {
                low = Vector3.Min(low, p);
                high = Vector3.Max(high, p);
            }
        return Write(low, high, file, size, (origin, width, height, stride, pixels) =>
        {
            foreach (var poly in polygons)
                Rasterize(poly, origin, size, width, height, stride, pixels);
        });
    }

    // Stream cells twice instead of allocating an array of vertices for every cell in a zone.
    internal static (Vector3, Vector3) SaveCells(IEnumerable<(Vector3 Low, Vector3 High)> cells, string file, float size)
    {
        if (!float.IsFinite(size) || size <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        var low = new Vector3(float.PositiveInfinity);
        var high = new Vector3(float.NegativeInfinity);
        foreach (var cell in cells)
        {
            low = Vector3.Min(low, cell.Low);
            high = Vector3.Max(high, cell.High);
        }
        if (low.X > high.X) throw new InvalidOperationException("No reachable cells inside the bitmap bounds");
        return Write(low, high, file, size, (origin, width, height, stride, pixels) =>
        {
            Span<Vector3> quad = stackalloc Vector3[4];
            foreach (var (a, b) in cells)
            {
                quad[0] = a;
                quad[1] = a with { Z = b.Z };
                quad[2] = b;
                quad[3] = b with { Z = a.Z };
                Rasterize(quad, origin, size, width, height, stride, pixels);
            }
        });
    }

    private static (Vector3, Vector3) Write(Vector3 low, Vector3 high, string file, float size,
        Action<Vector3, int, int, int, byte[]> draw)
    {
        low = new Vector3(MathF.Floor(low.X / size), MathF.Floor(low.Y / size), MathF.Floor(low.Z / size)) * size;
        high = new Vector3(MathF.Ceiling(high.X / size), MathF.Ceiling(high.Y / size), MathF.Ceiling(high.Z / size)) * size;
        int width = checked((int)MathF.Round((high.X - low.X) / size));
        int height = checked((int)MathF.Round((high.Z - low.Z) / size));
        int stride = checked((width + 31) / 32 * 4);
        if (width <= 0 || height <= 0 || (long)height * stride > 256L * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(size), "Empty or oversized bitmap");
        var pixels = new byte[stride * height];
        Array.Fill(pixels, (byte)255);
        draw(low, width, height, stride, pixels);

        int resolution = checked((int)(1024 / size));
        using var writer = new BinaryWriter(File.Create(file));
        // BITMAPFILEHEADER + BITMAPINFOHEADER + two palette entries. Negative height means top-down.
        writer.Write((ushort)0x4d42);
        writer.Write(62 + pixels.Length);
        writer.Write(0);
        writer.Write(62);
        writer.Write(40);
        writer.Write(width);
        writer.Write(-height);
        writer.Write((ushort)1);
        writer.Write((ushort)1);
        writer.Write(0);
        writer.Write(0);
        writer.Write(resolution);
        writer.Write(resolution);
        writer.Write(0);
        writer.Write(0);
        writer.Write(0u);
        writer.Write(0xffff7f00u);
        writer.Write(pixels);
        return (low, high);
    }

    // A convex Detour polygon intersects a horizontal scan line in one contiguous interval.
    private static void Rasterize(ReadOnlySpan<Vector3> poly, Vector3 origin, float size, int width, int height, int stride, byte[] pixels)
    {
        float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
        foreach (var p in poly)
        {
            minZ = MathF.Min(minZ, p.Z);
            maxZ = MathF.Max(maxZ, p.Z);
        }
        int top = Math.Max(0, (int)MathF.Ceiling((minZ - origin.Z) / size - 0.5f));
        int bottom = Math.Min(height-1, (int)MathF.Floor((maxZ - origin.Z) / size - 0.5f));
        for (int row = top; row <= bottom; row++)
        {
            float z = origin.Z + (row + 0.5f) * size;
            float left = float.PositiveInfinity, right = float.NegativeInfinity;
            var a = poly[^1];
            foreach (var b in poly)
            {
                if (a.Z != b.Z && z >= MathF.Min(a.Z, b.Z) && z <= MathF.Max(a.Z, b.Z))
                {
                    float x = a.X + (b.X - a.X) * ((z - a.Z) / (b.Z - a.Z));
                    left = MathF.Min(left, x);
                    right = MathF.Max(right, x);
                }
                a = b;
            }
            if (left > right) continue;
            int start = Math.Max(0, (int)MathF.Ceiling((left - origin.X) / size - 0.5f));
            int end = Math.Min(width-1, (int)MathF.Floor((right - origin.X) / size - 0.5f));
            for (int col = start; col <= end; col++)
                pixels[row * stride + col / 8] &= (byte)~(128 >> (col & 7));
        }
    }
}
