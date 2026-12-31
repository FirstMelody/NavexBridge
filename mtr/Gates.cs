using Dalamud.Plugin.Ipc;

namespace NavexBridge.Mtr;

internal sealed partial class MtrIpc
{
    private string Channel(string suffix)
    {
        var name = "MappingTheRealm." + suffix;
        var existing = pi.GetIpcSubscriber<object>(name);
        if (existing.HasAction || existing.HasFunction)
            throw new InvalidOperationException($"{name} already has a provider. Disable the original MappingTheRealm first.");
        return name;
    }

    private static string Caller(ICallGateProvider gate) => gate.GetContext()?.SourcePlugin?.InternalName ?? "";

    // The delegate's declared return type must match the subscriber exactly. A
    // Task<T> registered in place of Task would trigger Dalamud JSON conversion.
    private void Bind<R>(string name, Func<string, R> handler)
    {
        var gate = pi.GetIpcProvider<R>(Channel(name));
        gate.RegisterFunc(() => handler(Caller(gate)));
        unregister.Add(gate.UnregisterFunc);
    }

    private void Bind<A, R>(string name, Func<string, A, R> handler)
    {
        var gate = pi.GetIpcProvider<A, R>(Channel(name));
        gate.RegisterFunc((a) => handler(Caller(gate), a));
        unregister.Add(gate.UnregisterFunc);
    }

    private void Bind<A, B, R>(string name, Func<string, A, B, R> handler)
    {
        var gate = pi.GetIpcProvider<A, B, R>(Channel(name));
        gate.RegisterFunc((a, b) => handler(Caller(gate), a, b));
        unregister.Add(gate.UnregisterFunc);
    }

    private void Bind<A, B, C, R>(string name, Func<string, A, B, C, R> handler)
    {
        var gate = pi.GetIpcProvider<A, B, C, R>(Channel(name));
        gate.RegisterFunc((a, b, c) => handler(Caller(gate), a, b, c));
        unregister.Add(gate.UnregisterFunc);
    }

    private void Bind<A, B, C, D, R>(string name, Func<string, A, B, C, D, R> handler)
    {
        var gate = pi.GetIpcProvider<A, B, C, D, R>(Channel(name));
        gate.RegisterFunc((a, b, c, d) => handler(Caller(gate), a, b, c, d));
        unregister.Add(gate.UnregisterFunc);
    }

    private void Bind<A, B, C, D, E, R>(string name, Func<string, A, B, C, D, E, R> handler)
    {
        var gate = pi.GetIpcProvider<A, B, C, D, E, R>(Channel(name));
        gate.RegisterFunc((a, b, c, d, e) => handler(Caller(gate), a, b, c, d, e));
        unregister.Add(gate.UnregisterFunc);
    }
}
