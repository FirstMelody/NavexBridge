using System.Collections;
using System.Numerics;
using System.Reflection;
using NavexBridge;

// Both backends use the same three scenes and run the same IPC and path tests.
internal sealed class GroundFixtures(Assembly core, Assembly? detour)
{
    private Type Detour(string type) => detour!.Require("DotRecast.Detour." + type);
    private static object New(Type type, params object?[] args) => Activator.CreateInstance(type, args)!;

    public object Stacked() => detour == null ? Surface(true, false) : Mesh(true, false);
    public object Connected() => detour == null ? Surface(false, false) : Mesh(false, false);
    public object Islands() => detour == null ? Surface(false, true) : Mesh(false, true);

    // Also send raw triangles through Navex's own builder so the tests cover real packed
    // fine cells, crossing tile boundaries, unlandable ground and an isolated platform.
    public object BuildTerrain()
    {
        Type Build(string name) => core.Require("Navex.Core.Build." + name);
        object Flag(string name) => Enum.Parse(Build("Enums.PrimitiveFlags"), name);
        var scene = New(Build("BuildScene"));
        var meshes = (IDictionary)scene.GetType().Property("Meshes").GetValue(scene)!;
        void Plane(string name, Vector3 a, Vector3 b, string flags)
        {
            var mesh = New(Build("Models.Mesh"));
            var part = New(Build("Models.MeshPart"));
            var bounds = New(core.Require("Navex.Core.Geometry.AABB"), a, b);
            var identity = core.Require("Navex.Core.Geometry.Matrix4X3").GetProperty("Identity")!.GetValue(null);
            static IList List(object o, string field) => (IList)o.GetType().GetField(field)!.GetValue(o)!;
            mesh.GetType().GetField("MeshType")!.SetValue(mesh, Enum.Parse(Build("Enums.MeshType"), "Terrain"));
            mesh.GetType().GetField("LocalBounds")!.SetValue(mesh, bounds);
            part.GetType().GetField("LocalBounds")!.SetValue(part, bounds);
            foreach (var p in new[] { a, a with { Z = b.Z }, b, a with { X = b.X } })
                List(part, "Vertices").Add(p);
            foreach (int i in new[] { 1, 2 })
                List(part, "Primitives").Add(New(Build("Models.Primitive"), 0, i, i + 1, Flag(flags), 0UL));
            List(mesh, "Parts").Add(part);
            List(mesh, "Instances").Add(New(Build("Models.MeshInstance"), (ulong)meshes.Count + 1, identity,
                bounds, 0UL, Flag("None"), Flag("None"), 0UL));
            meshes.Add(name, mesh);
        }
        Plane("base", new(-12.35f, 1, 5.1f), new(12.28f, 1, 19.18f), "None");
        Plane("upper", new(-6, 6, 9), new(6, 6, 16), "Unlandable");
        Plane("island", new(20, 1, 5), new(28, 1, 19), "None");
        var builder = New(Build("Ground.GroundNavBuilder"));
        return builder.GetType().GetMethod("Build")!.Invoke(builder,
            ["terrain", scene, New(Build("Abstractions.GroundBuildOptions")), null, CancellationToken.None])!;
    }

    private object Mesh(bool stacked, bool island)
    {
        var pars = New(Detour("DtNavMeshCreateParams"));
        void Set(string field, object value) => pars.GetType().GetField(field)!.SetValue(pars, value);
        Set("nvp", 4);
        Set("cs",1f);
        Set("ch",1f);
        Set("walkableClimb",0.3f);
        Set("walkableHeight",2f);
        Set("walkableRadius",0.4f);
        Set("bmax",New(pars.GetType().GetField("bmax")!.FieldType,10f,15f,10f));
        Set("buildBvTree",true);
        if (stacked)
        {
            var vertices = new List<int>();
            var polygons = new List<int>();
            foreach (var h in new[]{1, 6, 11})
            {
                var i = vertices.Count / 3;
                vertices.AddRange([0,h,0, 0,h,10, 10,h,10, 10,h,0]);
                polygons.AddRange([i,i+1,i+2,i+3, 65535,65535,65535,65535]);
            }
            Set("verts", vertices.ToArray());
            Set("vertCount", 12);
            Set("polys", polygons.ToArray());
            Set("polyFlags", new[]{1,1,129});
            Set("polyAreas", new int[3]);
            Set("polyCount", 3);
        }
        else if (island)
        {
            Set("verts", new[]{0,1,0, 0,1,5, 5,1,5, 5,1,0, 10,1,5, 10,1,0, 12,1,0, 12,1,5, 14,1,5, 14,1,0});
            Set("vertCount",10);
            Set("polys",new[]{0,1,2,3, 65535,65535,1,65535, 3,2,4,5, 0,65535,65535,65535, 6,7,8,9, 65535,65535,65535,65535});
            Set("polyCount",3);
            Set("polyFlags",new[]{1,1,1});
            Set("polyAreas",new int[3]);
            Set("bmax",New(pars.GetType().GetField("bmax")!.FieldType,14f,15f,10f));
        }
        else
        {
            Set("verts", new[]{0,1,0, 0,1,5, 5,1,5, 5,1,0, 10,1,5, 10,1,0});
            Set("vertCount",6);
            Set("polys",new[]{0,1,2,3, 65535,65535,1,65535, 3,2,4,5, 0,65535,65535,65535});
            Set("polyCount",2);
            Set("polyFlags",new[]{1,1});
            Set("polyAreas",new int[2]);
        }
        var meshData = Detour("DtNavMeshBuilder").GetMethod("CreateNavMeshData")!.Invoke(null,[pars])!;
        var mesh = New(Detour("DtNavMesh"));
        var status = mesh.GetType().Method("Init",meshData.GetType(),typeof(int),typeof(int)).Invoke(mesh,[meshData,4,0])!;
        if (!(bool)status.GetType().Method("Succeeded").Invoke(status,null)!) throw new InvalidOperationException("Mesh init");
        return mesh;
    }

    // Use real Navex tiles, component IDs, spatial buckets and the native graph assembler.
    // 1m cells keep the X=5 clipping boundary and X=10 edge identical to the Detour scenes.
    private object Surface(bool stacked, bool island)
    {
        Type Ground(string name) => core.Require("Navex.Core.Data.Ground.Ground" + name);
        var specType = Ground("TileGridSpec");
        var spec = specType.Method("Create").Invoke(null, null)!;
        int Constant(string name) => (int)specType.GetField(name)!.GetRawConstantValue()!;
        var cell = (float)specType.GetField("FINE_CELL_SIZE")!.GetRawConstantValue()!;
        var span = (int)(1 / cell);
        var level = Constant("MAX_LEVEL") - BitOperations.Log2((uint)span);
        var axis = (int)specType.Method("WorldToTileCoord", typeof(float)).Invoke(spec, [0f])!;
        var index = (int)specType.Method("GetTileIndex", typeof(int), typeof(int)).Invoke(spec, [axis, axis])!;
        var count = Constant("BUCKET_COUNT");
        int shift = Constant("BUCKET_SHIFT"), perTile = Constant("BUCKETS_PER_TILE");
        int Bucket(int x, int z) => ((z * span) >> shift) * perTile + ((x * span) >> shift);
        var cells = (from z in Enumerable.Range(0, stacked ? 10 : 5)
                     from x in Enumerable.Range(0, island ? 14 : 10)
                     where x < 10 || x >= 12
                     from h in stacked ? new[] { 1, 6, 11 } : [1]
                     orderby Bucket(x, z)
                     select (x, z, h)).ToArray();
        var offsets = new int[count + 1];
        var edges = new List<ushort>();
        var type = Ground("SurfaceNode");
        var nodes = Array.CreateInstance(type, cells.Length);
        var flags = Ground("SurfaceAreaFlags");
        var pack = flags.GetMethod("PackLevelAndArea")!;
        var normal = flags.GetField("AREA_GROUND")!.GetRawConstantValue();
        var blocked = flags.GetField("AREA_UNLANDABLE")!.GetRawConstantValue();
        for (int i = 0; i < cells.Length; i++)
        {
            var (x, z, h) = cells[i];
            offsets[Bucket(x, z) + 1]++;
            var first = edges.Count;
            for (int j = 0; j < cells.Length; j++)
                if (i != j && cells[j].h == h && Math.Abs(cells[j].x - x) <= 1 && Math.Abs(cells[j].z - z) <= 1)
                    edges.Add((ushort)j);
            var node = New(type);
            void Set(string field, object value) => type.GetField(field)!.SetValue(node, value);
            Set("LocalCellX", (byte)(x * span));
            Set("LocalCellZ", (byte)(z * span));
            Set("QuantizedY", (ushort)h);
            Set("LevelAndArea", pack.Invoke(null, [level, h == 11 ? blocked : normal, true, false])!);
            Set("ComponentLocalID", (ushort)(h == 11 ? 0 : h == 6 || x >= 12 ? 2 : 1));
            Set("ExtraEdgeStart", first);
            Set("ExtraEdgeCount", (ushort)(edges.Count - first));
            nodes.SetValue(node, i);
        }
        for (int i = 1; i <= count; i++) offsets[i] += offsets[i - 1];
        var tileType = Ground("SurfaceTile");
        var tile = Fixture.Build(tileType, p => p.Name switch
        {
            "tileX" or "tileZ" => axis,
            "tileIndex" => index,
            "originX" or "originZ" or "baseY" => 0f,
            "yStep" => 1f,
            "nodes" => nodes,
            "bucketBrickIndex" => Enumerable.Repeat((short)-1, count).ToArray(),
            "extraWalkEdges" => edges.ToArray(),
            "bucketNodeOffsets" => offsets,
            _ => p.ParameterType.IsArray ? Array.CreateInstance(p.ParameterType.GetElementType()!, 0) : null
        });
        var tiles = Array.CreateInstance(tileType, 1);
        tiles.SetValue(tile, 0);
        return Ground("SurfaceWorld").GetMethod("Assemble")!.Invoke(null, [spec, tiles])!;
    }
}
