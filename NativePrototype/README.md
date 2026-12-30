# NPC.Core native loader prototype

This project provides the collision-checked follower used by the [YourBuddy native prototype](https://github.com/bytenull1/yourbuddy-inhl/tree/exp/custom-loader/NativePrototype).
It works on one level floor at a time. It approaches ordinary unlocked, powered gates, opens them when
needed, and uses the doorway plane to verify crossing. If the player retreats while Buddy is still on
the approach side, Buddy abandons the doorway and follows the player again. Graph search, station
streaming, and airlock control require the legacy implementation.

Build against an Isolated Inhale v0.9.1.1 installation from the repository root.

```powershell
dotnet build NativePrototype/NPC.Core.NativePrototype.csproj -c Release "-p:GameRoot=C:\Games\Isolated Inhale"
```

Put `NativePrototype/mod.json` and `NativePrototype/bin/Release/net472/NPC.Core.NativePrototype.dll`
in `Mods/NpcCoreNativePrototype/` beside the game. Enable **NPC.Core Native Prototype** in the
game's Mods menu. The existing [NPC.Core API](../docs/api.md) is available through the BepInEx build.
