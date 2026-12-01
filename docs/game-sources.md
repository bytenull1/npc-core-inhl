# Reading the game

The game's code, scene and assets are not in the repository - they are the developer's
copyright. Generate them locally; all of it is gitignored.

| Source | Where | Generate with |
| --- | --- | --- |
| Code | `decompiled/` | [decompiled/README.md](../decompiled/README.md) (ilspycmd) |
| Scene hierarchy | the live game files | nothing - [`tools/unityscene.py`](../tools/unityscene.py) reads them |
| Serialized field values, prefabs, settings | `assetripper/unity/` | [assetripper/README.md](../assetripper/README.md) |
| Meshes (`.glb`) and textures (`.png`) | `assetripper/primary/` | [assetripper/README.md](../assetripper/README.md) |

For Build 6 Mono, use the [versioned export workflow](../assetripper/README.md#build-6-mono).
For legacy AssetRipper exports, `python tools/cleanexports.py` previews folder moves
and duplicate cleanup. Add `--apply` to apply them.

## Which to use

| Question | Tool |
| --- | --- |
| What does the code do | `decompiled/` |
| Where does an object sit, what is it parented under, which objects carry a script | `unityscene.py` (`tree`, `find`, `script`) |
| Which field references what, what value a field is set to | `assetripper/unity/` YAML (grep the field name) |
| Prefabs, ScriptableObject assets, the main menu, project settings | `assetripper/unity/` |
| What a model looks like, its UVs and textures | `assetripper/primary/` in Blockbench ([viewing the models](../assetripper/README.md#viewing-the-models)) |
| Anything a probe or script needs to load | `unityscene.py` (no export step, reads the live game files) |

## The scene: unityscene.py

The tool searches upward from both the current directory and its own folder.
On Windows, the executable and `<basename>_Data` directory must match.
Pass `--data <folder>` before the subcommand for a relocated checkout or if the
search finds several copies.

```bash
python tools/unityscene.py find Airlock                   # objects whose name contains it
python tools/unityscene.py script SpaceObject             # objects carrying that MonoBehaviour
python tools/unityscene.py tree --root StaticObjects --depth 1 --scripts
python tools/unityscene.py refs World/Objects/DestroyedSpaceShip
```

It has no dependencies and finds the game folder by walking up from the repository (or pass
`--data "<game>/Isolated Inhale_Data"`). Inactive objects print as `name[off]`; paths are
accepted as printed. The Linux folder carries the version (`Isolated Inhale v0.8.9_Data`); on macOS
it is `<game>.app/Contents/Resources/Data`.

It shows, for example, that every station interior lives under the root
`StaticObjects/<Station>Parts`, not under the station object
([game-model.md](game-model.md#a-stations-interior-is-not-under-the-station)).

What it relies on, if you need to extend it:

- `Isolated Inhale_Data/level1` is the game scene: SerializedFile **format 22+**
  (Unity **6000.6.5f1** uses **format 23**), **no type trees**, little-endian object data.
  Without type trees a script's fields can't be decoded by name, so the layouts used are
  hard-coded: GameObject = classID 1, Transform = 4 (RectTransform 224),
  MonoBehaviour = 114, BoxCollider = 65 (52 bytes; size + center are the last 24).
- A MonoBehaviour's script is a PPtr into an external file. Script class names
  (MonoScript, classID 115) live in `globalgamemanagers.assets`, external fileID 1.
- A PPtr is `int32 fileID + int64 pathID`. Field names aren't stored, so `refs` finds
  serialized references by scanning the MonoBehaviour body at 4-byte offsets for
  `(0, pathID)` pairs that hit a known GameObject or Transform. It prints body offsets;
  match them against the field order of the class in the decompile. A false hit is
  possible but rare.

The Build 6 scene works with these same hierarchy and reference commands. UnityPy
handles mesh and image payloads. For named script fields, use an available type tree
or inspect the serialized values against the decompile.

## What is deliberately not kept

| Duplicate | Why it goes |
| --- | --- |
| AssetRipper's decompiled `.cs` (both exports) | Same assembly as `decompiled/`, from the decompiler version AssetRipper bundles. The Unity export keeps its `.cs.meta` for script GUIDs. |
| `AuxiliaryFiles/GameAssemblies/`, `primary/Assemblies/` | Copies of the game's `Managed/` DLLs. |
| `primary/Scripts/` | Decompiles of every assembly, `mscorlib` included. |
| `primary/Assets/Shader/` | Shader metadata dumps; the Unity export has the shaders. |
