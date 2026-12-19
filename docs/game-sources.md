# Reading the game

The game's code, scene and assets are not in the repository - they are the developer's
copyright. Generate them locally; all of it is gitignored.

| Question | Tool |
| --- | --- |
| What does the game code do? | [ILSpy decompile](../decompiled/README.md) |
| Where is a scene object, which scripts does it carry, and what does it reference? | `tools/unityscene.py` |
| What value does a serialized field hold? | UABEANext for individual records. Use the matching decompile to identify fields when type information is missing. |
| How do I extract textures, the English text table or a static model? | [UnityPy exports](../assetripper/README.md#unitypy-exports) |

## The scene: unityscene.py

The tool has no dependencies and searches upward from both the current directory and its
own folder. On Windows and Linux, look for `<basename>_Data` beside the game executable.
The Windows release pairs `Isolated Inhale.exe` with `Isolated Inhale_Data/`.
On macOS, look for `<game>.app/Contents/Resources/Data`. The data directory contains
`level1` and `globalgamemanagers.assets`. For a relocated checkout or multiple installations,
pass `--data "<game-data>"` before the subcommand.

```bash
python tools/unityscene.py find Airlock                   # objects whose name contains it
python tools/unityscene.py script SpaceObject             # objects carrying that MonoBehaviour
python tools/unityscene.py tree --root StaticObjects --depth 1 --scripts
python tools/unityscene.py refs World/Objects/DestroyedSpaceShip
```

Inactive objects print as `name[off]`. The tool accepts paths as printed.

It shows, for example, that every station interior lives under the root
`StaticObjects/<Station>Parts`, not under the station object
([game-model.md](game-model.md#a-stations-interior-is-not-under-the-station)).

What it relies on, if you need to extend it:

- `level1` is the game scene. The reader expects SerializedFile format 22 or later
  (for example, Unity **6000.6.10f1** uses **format 23**) and uses fixed object layouts.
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

For named script fields, inspect a type tree if available or match serialized values
against the decompile from the same game build.
