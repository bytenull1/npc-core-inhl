# Reference assemblies

Copy the DLLs below from the Isolated Inhale Mono installation you are targeting into this
`lib/` directory. Git ignores these DLLs. The project uses them only for compilation.

To use the installed game assemblies directly, set the `GameManagedDir` environment variable
to the game's `Managed/` directory before running `dotnet build`. Keep the BepInEx references
in `lib/`.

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
