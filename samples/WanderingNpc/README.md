# WanderingNpc - a sample NPC mod

The smallest mod built on NPC.Core: one of the game's plush toys, blown up, that wanders the nav graph. Start here when you
write your own; [docs/api.md](../../docs/api.md) is the reference.

| File | Shows |
|---|---|
| `WanderingNpc.csproj` | referencing NPC.Core without shipping it |
| `WanderingNpcPlugin.cs` | the `BepInDependency`, console commands, a body built from a game model, `NpcAgent.Attach`, registering |
| `WandererBrain.cs` | an `INpcBrain` (wander, or wait) that is also its `INpcConversation` |

It is also the check that two NPC mods coexist: run it next to YourBuddy.

---

## Building and installing

Use the [NPC.Core build setup](../../CONTRIBUTING.md#setting-up) for game references. Close the
game and build the sample; a successful build places `WanderingNpc.dll` next to
`NPC.Core.dll` in `BepInEx/plugins/`.

```powershell
dotnet build samples/WanderingNpc/WanderingNpc.csproj -c Release
```

The configuration file is `BepInEx/config/com.bytenull1.wanderingnpc.cfg`: `ShowOnLifecare` (off)
draws wanderers on the lifecare terminal.

## Built-in loader

Build against the stock Windows v0.9.1.1 Managed directory:

```powershell
dotnet build samples/WanderingNpc/Native/WanderingNpc.Native.csproj -c Release "-p:GameManagedDir=<path to Managed>"
```

Copy `WanderingNpc.Native.dll` and `mod.json` from
`samples/WanderingNpc/Native/bin/Release/net472` into `Mods/WanderingNpc`.
Enable the [native NPC.Core package](../../NativePrototype/README.md) and WanderingNpc.
Both WanderingNpc and YourBuddy use the same NPC.Core instance.

Use `wanderer_spawn [count]`, `wanderer_wait`, `wanderer_walk`, or `wanderer_clear` in the console.
The native sample wanders on loaded level floors and clears its bodies at the menu. It uses
the shared core's dock and station streaming support. Wanderers in a stock airlock chamber park
on a zero-gravity exit and resume after entry. Conversation, ragdoll interactions, lifecare
display, and the generated ship and station routes require the legacy build.

## The body

- The controller copies the player's (1 m x 0.22 m), so it fits every doorway and stair the graph was built for.
- The model is a plush from the game's `Resources` (Rain, Lord, Hyena, Dieter, Wypher, picked at
  random at spawn), scaled to 1.1 m high and at most 0.8 m wide. A missing one falls back to an orange capsule.
- The ragdoll is a second copy on the `Grabbable` layer, as the player's is. On `Default` it would
  fall through the floor.

## Console commands

| Command | Does |
|---|---|
| `wanderer_spawn [count]` | up to 8 wanderers in front of you |
| `wanderer_kill` | every wanderer dies; its plush falls and can be carried |
| `wanderer_clear` | removes them all |

Look at one and press Interact to talk: `wait` and `walk`. Wanderers are not saved.

## What to see with YourBuddy installed

- At load, NPC.Core refuses the sample's `debug_level` (`[mod] Console command 'debug_level' already
  belongs to NPC.Core - WanderingNpc's is not registered`), and the command still works.
- Buddies and wanderers walk through each other, and through you.
- A wanderer's lines log under `WanderingNpc:Wanderer 1`, a buddy's under `YourBuddy:Buddy`.
- Interact opens the window on whichever NPC you look at, buddy or wanderer.
- `ai_disable npc` freezes both.
