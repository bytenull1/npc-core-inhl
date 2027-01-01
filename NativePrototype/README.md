# NPC.Core native loader prototype

This project provides one scene-scoped movement service for the
[YourBuddy native prototype](https://github.com/bytenull1/yourbuddy-inhl/tree/exp/custom-loader/NativePrototype)
and [WanderingNpc](../samples/WanderingNpc/README.md#built-in-loader). Both register a stock-player-sized
controller with `NativeNpcRuntime`. The service clears its registrations when the campaign unloads.

The follower routes between rooms through interior gates. It requests opening only when the
gate is enabled, powered, unlocked, and needs no suit. Closed gates veto walking segments.
Suit-required interior doors veto walking segments even when the door is open.
The level-floor graph samples loaded surfaces for wandering and short detours, including
around furniture as the follower clears an open doorway. Directed walking between decks
can also sample stock `BlockStairs` flights. The planner keeps stacked floors distinct,
checks support and capsule clearance along each step, and applies the same door vetoes.
Automatic wandering still chooses level-floor routes. The dock passage requires the
ship airlock's inner and outer doors and the station dock gate to be fully open. Walkers on
station floors attach to station content and suspend and resume with it.

Walkers inside a chamber respond to stock airlock entry and exit events. On exit, they park if
their mod disallows outside travel or the chamber reports zero exit gravity. Entry restores
parked walkers. The BepInEx build provides the generated ship and station graph, broader
stair coverage, zero-gravity locomotion, and conversation.

Build against an Isolated Inhale v0.9.1.1 installation from the repository root.

```powershell
dotnet build NativePrototype/NPC.Core.NativePrototype.csproj -c Release "-p:GameRoot=C:\Games\Isolated Inhale"
```

Put `NativePrototype/mod.json` and `NativePrototype/bin/Release/net472/NPC.Core.NativePrototype.dll`
in `Mods/NpcCoreNativePrototype/` beside the game. Enable **NPC.Core Native Prototype** in the
game's Mods menu. The existing [NPC.Core API](../docs/api.md) is available through the BepInEx build.
