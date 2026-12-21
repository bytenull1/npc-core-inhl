# Reference assemblies

Copy the DLLs below from the Isolated Inhale Mono installation you are targeting into this
`lib/` directory. Git ignores these DLLs. The project uses them only for compilation.

The adjacent game installation takes precedence. To use a different installation, set `GameRoot` as described in
[development setup](../../CONTRIBUTING.md#setting-up). Use `GameManagedDir` or `BepInExCoreDir`
to override the individual reference directories.

Keep the game DLLs stock. Builds generate a publicized copy of `Assembly-CSharp.dll` under `obj`
for compilation only; do not replace this reference or any runtime copy with it.

From `BepInEx/core/`:

- `BepInEx.dll`
- `0Harmony.dll`

From the game data directory’s `Managed/` folder:

- `Assembly-CSharp.dll`
- `Newtonsoft.Json.dll`
- `FMODUnity.dll`
- `UnityEngine.dll`
- `UnityEngine.CoreModule.dll`
- `UnityEngine.MathematicsModule.dll`
- `UnityEngine.AnimationModule.dll`
- `UnityEngine.PhysicsModule.dll`
- `UnityEngine.IMGUIModule.dll`
- `Unity.InputSystem.dll`
- `UnityEngine.InputLegacyModule.dll`
- `UnityEngine.TextRenderingModule.dll`
- `UnityEngine.UI.dll`
- `Unity.TextMeshPro.dll`
