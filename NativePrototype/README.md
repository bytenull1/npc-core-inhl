# NPC.Core native loader prototype

This project tests a small piece of NPC movement on stock Isolated Inhale v0.9.1.1. The game
loads its `GameMod` entrypoint and exposes the prototype assembly to dependent mods. The
existing [NPC.Core API](../docs/api.md) and BepInEx build continue to use their own project.

Build against a stock install from the repository root.

```powershell
dotnet build NativePrototype/NPC.Core.NativePrototype.csproj -c Release "-p:GameRoot=C:\Games\Isolated Inhale"
```

Put `NativePrototype/mod.json` and `NativePrototype/bin/Release/net472/NPC.Core.NativePrototype.dll`
in `Mods/NpcCoreNativePrototype/` beside the game. Enable **NPC.Core Native Prototype** in
the game's Mods menu. Install the corresponding
[YourBuddy prototype](https://github.com/bytenull1/yourbuddy-inhl/tree/exp/custom-loader/NativePrototype)
to exercise it.

The walker spawns a temporary CharacterController, probes the floor on both sides of an
already-open gate, then moves through it using Unity collision checks. It shares the doorway
plane calculation used by NPC.Core. The test covers one level doorway. The full navigation
graph, registry, room streaming and door control are outside the prototype.
