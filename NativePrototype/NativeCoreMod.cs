namespace NPC.Core.NativePrototype;

public sealed class NativeCoreMod : GameMod
{
    public override void OnLoad() => Context.Log("Ground follower prototype ready.");
}
