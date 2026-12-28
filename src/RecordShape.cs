using System.Reflection;

namespace NavexBridge;

// Navex adds, removes and renames record members between releases. Bind them by name, so a
// change the bridge does not depend on needs no update, and a change it does depend on
// fails while binding, naming the member, instead of during a later route.
internal sealed class RecordShape
{
    private readonly ConstructorInfo constructor;
    private readonly ParameterInfo[] parameters;

    // Required members change the outcome when they are lost. Optional ones exist only in some releases.
    public RecordShape(Type type, string[] required, params string[] optional)
    {
        constructor = type.GetConstructors().MaxBy(c => c.GetParameters().Length)
            ?? throw new MissingMethodException(type.FullName, ".ctor");
        parameters = constructor.GetParameters();
        var missing = required.Where(name => !Has(name)).ToArray();
        if (missing.Length > 0)
            throw new MissingMemberException($"{type.FullName} no longer has {string.Join(", ", missing)}");
        var unknown = parameters.Where(p => !p.HasDefaultValue && !required.Contains(p.Name) && !optional.Contains(p.Name))
            .Select(p => p.Name).ToArray();
        if (unknown.Length > 0)
            throw new MissingMemberException($"{type.FullName} now requires {string.Join(", ", unknown)}");
    }

    public bool Has(string name) => parameters.Any(p => p.Name == name);

    public Type TypeOf(string name) => parameters.Single(p => p.Name == name).ParameterType;

    public object Create(params (string Name, object? Value)[] values) => Build(values, p => p.DefaultValue);

    // Members the bridge does not know keep the source's value.
    public object Copy(object source, params (string Name, object? Value)[] changes) =>
        Build(changes, p => source.GetType().GetProperty(p.Name!) is { } property ? property.GetValue(source) : p.DefaultValue);

    private object Build((string Name, object? Value)[] values, Func<ParameterInfo, object?> fallback)
    {
        var arguments = new object?[parameters.Length];
        for (var i = 0; i < arguments.Length; i++)
        {
            var index = Array.FindIndex(values, v => v.Name == parameters[i].Name);
            arguments[i] = index >= 0 ? values[index].Value : fallback(parameters[i]);
        }
        return constructor.Invoke(arguments);
    }
}
