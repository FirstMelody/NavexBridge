using System.Reflection;

namespace NavexBridge;

internal static class ReflectionAccess
{
    public static object Field(object target, string name) =>
        FindField(target, name).GetValue(target) ?? throw new InvalidOperationException($"{name} is null");

    public static FieldInfo FindField(object target, string name)
    {
        // LocalDevPlugin also inherits the private LocalPlugin.instance field.
        for (Type? t = target.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null)
                return f;
        }
        throw new MissingFieldException(target.GetType().FullName, name);
    }

    public static PropertyInfo Property(this Type type, string name) =>
        type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        ?? throw new MissingMemberException(type.FullName, name);

    public static MethodInfo Method(this Type type, string name, params Type[] args) =>
        type.GetMethod(name, args) ?? throw new MissingMethodException(type.FullName, name);

    public static Func<T> Getter<T>(this object target, string name) =>
        target.GetType().Property(name).GetMethod!.CreateDelegate<Func<T>>(target);

    // Navex also moves types between namespaces. A type name that is still unique identifies it.
    public static Type Require(this Assembly assembly, string name)
    {
        if (assembly.GetType(name) is { } exact) return exact;
        Type?[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types; }
        var simple = name[(name.LastIndexOf('.') + 1)..];
        return types.Where(t => t is { IsNested: false } && t.Name == simple).ToArray() is [{ } moved]
            ? moved : throw new TypeLoadException($"{name} not found in {assembly.GetName().Name}");
    }
}
