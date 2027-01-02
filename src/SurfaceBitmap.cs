namespace NavexBridge;

internal static class SurfaceBitmap
{
    // Navex groups cells into local components and exposes directed edges between them.
    // Flood the much smaller component graph first, without restricting the walk to the clip box.
    public static Dictionary<int, HashSet<int>> Reachable(object graph, HashSet<(int Tile, int Component)> seeds)
    {
        var type = graph.GetType();
        var nodes = (Array)type.Property("Nodes").GetValue(graph)!;
        var edges = (Array)type.Property("Edges").GetValue(graph)!;
        var nodeType = nodes.GetType().GetElementType()!;
        static System.Reflection.FieldInfo Field(Type type, string name) =>
            type.GetField(name) ?? throw new MissingFieldException(type.FullName, name);
        var tile = Field(nodeType, "TileIndex");
        var component = Field(nodeType, "ComponentLocalID");
        var first = Field(nodeType, "EdgeStart");
        var count = Field(nodeType, "EdgeCount");
        var target = Field(edges.GetType().GetElementType()!, "TargetMacroNode");
        var lookup = type.Method("TryGetMacroNode", typeof(int), typeof(int), typeof(int).MakeByRefType());
        var queue = new Queue<int>();
        var seen = new HashSet<int>();
        var result = new Dictionary<int, HashSet<int>>();
        void Visit(int index)
        {
            if (seen.Add(index)) queue.Enqueue(index);
        }
        foreach (var seed in seeds)
        {
            object?[] args = [seed.Tile, seed.Component, null];
            if ((bool)lookup.Invoke(graph, args)!) Visit((int)args[2]!);
        }
        while (queue.TryDequeue(out var index))
        {
            var node = nodes.GetValue(index)!;
            int key = (int)tile.GetValue(node)!;
            if (!result.TryGetValue(key, out var ids)) result[key] = ids = [];
            ids.Add((int)component.GetValue(node)!);
            int offset = (int)first.GetValue(node)!;
            int length = (int)count.GetValue(node)!;
            for (int i = 0; i < length; i++)
                Visit((int)target.GetValue(edges.GetValue(offset + i))!);
        }
        return result;
    }
}
