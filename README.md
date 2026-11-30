# NPC.Core

A shared library for NPC mods of *Isolated Inhale* 0.9.0 (Mono, BepInEx 5). NPC.Core provides
navigation for modded NPCs and coordinates the state their mods share.

- **Navigation:** a hand-placed station graph, shipped ready-made, with A* for stairs, decks and
  doors. Editor-built ships use local movement.
- **Probes:** floor heights, walkability and line of sight that understand doorways and airlocks.
- **A walking agent:** put it on a body your mod built and it follows routes, steers round obstacles,
  opens and closes doors, rides stations, stays out of space, breathes and can die; your mod decides
  where it goes.
- **One registry for every NPC mod:** NPCs of different mods pass through each other, leave alone what
  another is working on, keep each other's rooms loaded, and log under their own names.
- **The world, shared:** which doors NPCs may open, door codes the player gave them, rooms kept loaded,
  one catch by the Breathless at a time, carryable bodies, NPCs on the lifecare terminal, and a talk
  window opened with Interact.
- **Saves:** each mod's state in its own file beside the game's save, deleted with it. The game's save
  is never touched, so uninstalling leaves it intact.
- **Tools:** an in-game node editor, console commands, and one debug level for every NPC mod.

NPC.Core adds no NPC by itself. Install it for a mod that needs it, such as
[YourBuddy](https://github.com/bytenull1/yourbuddy-inhl).

---

## Installation

1. Install **[BepInEx 5](https://github.com/BepInEx/BepInEx/releases)** for Isolated Inhale (Windows x64, Linux x64 or macOS universal).
2. Put `NPC.Core.dll` into `BepInEx/plugins/`, next to the NPC mods that use it. One copy serves them all.
3. Launch the game (on Linux and macOS, through `run_bepinex.sh`). The configuration file is `BepInEx/config/com.bytenull1.npccore.cfg`.

On Windows with 0.9.0 dev build 6, set the following entries in `BepInEx/config/BepInEx.cfg`.
`SceneLoader.Awake` starts BepInEx after Unity's assembly reload.

```ini
[Preloader.Entrypoint]
Assembly = Assembly-CSharp.dll
Type = SceneLoader
Method = Awake
```

Coming from YourBuddy 1.0.x: your own nav graph and editor keys are carried over on first start.

---

## Configuration

| Setting | Section | Default | Description |
|---|---|---|---|
| `DebugLevel` | Debug | `1` | Log verbosity of every NPC mod: `0` warnings only, `1` normal, `2` path planning and gate audits, `3` per-frame obstacle reports. Also `debug_level`. |
| `BundledGraph` | Navigation | `true` | Use the ready-made nav graph for each station you have not edited yourself. |
| `EditorToggleKey` … `EditorSaveKey` | NodeEditor | F8, Insert, Delete, L, K, U, T, F6, F9 | The node editor's keys. |

## Console commands

| Command | Arguments | Description |
|---|---|---|
| `npc_node` | `add`, `count`, `clear`, `save`, `list`, `remove <index>`, `link <a> <b>`, `unlink <index>`, `type <index> <ground\|stair>`, `bundled`, `unfork <owner>` | Manage the nav graph. `link` toggles a link; `bundled` shows which ships and stations use the shipped graph; `unfork` hands one back to it. |
| `npc_gates` | – | Every gate in the scene and the doorway carve-out it was given. |
| `node_editor` | – | Toggle the node editor overlay. |
| `debug_level` | `<0-3>` | Log verbosity of every NPC mod. |
| `ai_disable` | `[npc\|monster\|all] [on\|off]` | Switch off the AI of every NPC, of the Breathless, or both. Not saved; a save load clears it. |
| `ai_notarget` | `[on\|off]` | The Breathless ignores you; NPCs can still be caught. Not saved. |

## The node editor

NPCs use a bundled graph at stations and generate ship waypoints from installed rooms.
Editing authored nodes saves an owner-specific copy to `BepInEx/config/NPC.Core/nodegraph.json`
about 20 seconds after a change. `npc_node bundled` lists the sources, and
`npc_node unfork <owner>` restores the bundled nodes for that owner after a restart.

| Key | Action |
|-----|--------|
| `F8` | Toggle the editor overlay |
| `Insert` / `Numpad0` | Place a node at your position on a docked station |
| `Delete` | Remove the nearest node on your deck |
| `L` | Toggle connections and inspect the closest ship link |
| `F9` | Toggle dormant gray ship markers |
| `K` | Link two nodes - press once at one node, again at another (again on a linked pair removes it) |
| `U` | Remove every link of the nearest node |
| `T` | Ground <-> **Stair** node |
| `F6` | Save nodes |

Generated waypoints appear as blue crosses. The panel shows their count and the nearest room.
Generated links use green for usable
and red for blocked. The panel identifies the closest link within 3 m and names its blocker.
See [the node editor reference](docs/reference.md#3-node-editor) for details.

---

## For mod authors

Read [docs/api.md](docs/api.md): how to depend on NPC.Core, register your NPCs, and plan routes. The
rules that keep NPC mods compatible are in [docs/invariants.md](docs/invariants.md#several-npc-mods).
[samples/WanderingNpc](samples/WanderingNpc/README.md) is a complete small mod to start from.

## Building from source

1. Install the [.NET SDK](https://dotnet.microsoft.com/download).
2. Copy the reference DLLs from your game into `NPC.Core/lib/` - the list is in
   [NPC.Core/lib/README.md](NPC.Core/lib/README.md). They are not redistributed.
3. `dotnet build NPC.Core/NPC.Core.csproj -c Release`
4. Copy `NPC.Core/bin/Release/netstandard2.1/NPC.Core.dll` (and `NPC.Core.xml`, for mod authors) to
   `BepInEx/plugins/`. Close the game first - it locks the file.

Contributing: [CONTRIBUTING.md](CONTRIBUTING.md). Technical documentation: [docs/](docs/README.md).
