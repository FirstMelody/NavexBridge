using System.Numerics;
using System.Reflection;

namespace NavexBridge;

internal sealed class NavexControls(object configStore, object window, object world)
{
    private readonly object config = configStore.GetType().Property("Current").GetValue(configStore)!;
    private readonly Action save = configStore.GetType().Method("Save").CreateDelegate<Action>(configStore);
    private readonly PropertyInfo open = window.GetType().Property("IsOpen");
    private readonly MethodInfo marker = world.GetType().GetMethod("TryGetFlagMarker")!;

    public bool AutoLoad { get => Read("AutoLoadNavmesh"); set => Write("AutoLoadNavmesh", value); }
    public bool Dtr { get => Read("EnableDTR"); set => Write("EnableDTR", value); }
    public bool Window { get => (bool)open.GetValue(window)!; set => open.SetValue(window, value); }

    private bool Read(string name) => (bool)config.GetType().Property(name).GetValue(config)!;
    private void Write(string name, bool value)
    {
        var property = config.GetType().Property(name);
        if ((bool)property.GetValue(config)! == value) return;
        property.SetValue(config, value);
        save();
    }

    public Vector2? Flag()
    {
        object?[] args = [null];
        if (!(bool)marker.Invoke(world, args)!) return null;
        var flag = args[0]!;
        if (!Equals(flag.GetType().Property("TerritoryID").GetValue(flag),
            world.GetType().Property("CurrentTerritoryID").GetValue(world))) return null;
        return (Vector2)flag.GetType().Property("Position").GetValue(flag)!;
    }
}
