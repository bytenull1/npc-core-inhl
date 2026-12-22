# NPC.Core

NPC.Core - a shared library for NPC mods of *Isolated Inhale* 0.9.1 (Mono, BepInEx 5). NPC.Core provides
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

You can install NPC.Core via a mod manager (such as Thunderstore Mod Manager or r2modman), which installs `BepInExPack` and `INHL_EntrypointPatcher` automatically, or manually:

1. Extract the matching [BepInEx 5](https://github.com/BepInEx/BepInEx/releases/) archive into the game folder:
   - **Windows x64:** `BepInEx_win_x64_5.4.23.6.zip` beside `Isolated Inhale.exe`;
   - **Linux/macOS:** `BepInEx_linux_x64_5.4.23.6.zip` or `BepInEx_macos_universal_5.4.23.6.zip`, launch the game through `run_bepinex.sh`, setting `executable_name` to the `.x86_64` file or the `.app` folder.
2. Extract the [NPC.Core](https://github.com/bytenull1/npc-core-inhl/releases)
   directly into the same game folder. One copy serves all NPC mods.
3. Launch the game.

### Package layout

```text
<game folder>/
├── BepInEx/
│   ├── patchers/
│   │   └── INHL.EntrypointPatcher.dll  # GitHub archive only
│   └── plugins/
│       └── NPC.Core.dll
├── icon.png
├── manifest.json
└── README.md
```

If you install `NPC.Core.dll` manually without the patcher (for example from a source build), set
these entries in `BepInEx/config/BepInEx.cfg` before launching:

```ini
[Preloader.Entrypoint]
Assembly = Assembly-CSharp.dll
Type = SceneLoader
Method = Awake
```

---

## Configuration

| Setting | Section | Default | Description |
|---|---|---|---|
| `DebugLevel` | Debug | `1` | Log verbosity of every NPC mod: `0` warnings only, `1` normal, `2` path planning and gate audits, `3` per-frame obstacle reports. Also `debug_level`. |
| `BundledGraph` | Navigation | `true` | Use the ready-made nav graph for each station you have not edited yourself. |
| `EditorToggleKey` … `EditorSaveKey`, `EditorPreviewKey` | NodeEditor | F8, Insert, Delete, L, K, U, T, F6, P | The node editor's keys. |

## Console commands

| Command | Arguments | Description |
|---|---|---|
| `npc_node` | `add`, `count`, `clear`, `save`, `list`, `remove <index>`, `link <a> <b>`, `unlink <index>`, `type <index> <ground\|stair>`, `bundled`, `unfork <owner>` | Manage the nav graph. `link` toggles a link; `bundled` shows which stations use the shipped graph; `unfork` hands one back to it. |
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
| `K` | Link two nodes - press once at one node, again at another (again on a linked pair removes it) |
| `U` | Remove every link of the nearest node |
| `T` | Ground <-> **Stair** node |
| `F6` | Save nodes |
| `P` | Toggle the [generated ship+station navigation overlay](docs/navigation.md#generated-ship-and-station-navigation) (auto-enabled when generated routing is active) |
| `I` | Toggle inspection of unreachable nodes and rejected crossings in the generated overlay |
| `O` | Toggle legacy manual/bundled nodes and blue ship-template waypoints (`NodeEditor.ShowLegacyOverlay`, off by default) |

When generated navigation is active, `F8` shows the unified generated ship+station graph cleanly without
legacy manual nodes or blue ship-template crosses underneath. Press `O` (or set `ShowLegacyOverlay = true`)
to show legacy manual/bundled nodes and ship-template waypoints.
See [the node editor reference](docs/reference.md#3-node-editor) for details.

---

## For mod authors

Read [docs/api.md](docs/api.md): how to depend on NPC.Core, register your NPCs, and plan routes. The
rules that keep NPC mods compatible are in [docs/invariants.md](docs/invariants.md#several-npc-mods).
[samples/WanderingNpc](samples/WanderingNpc/README.md) is a complete small mod to start from.

## Building from source

Development builds can deploy `NPC.Core.dll` to `BepInEx/plugins/` automatically.
See [development setup](CONTRIBUTING.md#setting-up) for the build commands. Mod authors can take
`NPC.Core.xml` from the build output for IDE API documentation.

Contributing: [CONTRIBUTING.md](CONTRIBUTING.md). Technical documentation: [docs/](docs/README.md).
