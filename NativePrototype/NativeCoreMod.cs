namespace NPC.Core.NativePrototype;

public sealed class NativeCoreMod : GameMod
{
    public override void OnLoad() => Context.Log("Shared native NPC movement ready.");

    public override void OnGameLoaded(GameManager game)
    {
        OnGameUnloaded();
        NativeNpcRuntime.Current = new NativeNpcRuntime(game, Context.LogError);
    }

    public override void OnUpdate()
    {
        try { NativeNpcRuntime.Current?.Tick(); }
        catch (System.Exception error) { Context.LogError(error); }
    }

    public override void OnGameUnloaded()
    {
        NativeNpcRuntime.Current?.Clear();
        NativeNpcRuntime.Current = null;
    }

    public override void OnUnload() => OnGameUnloaded();
}
