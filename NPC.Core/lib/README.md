# Reference assemblies

This folder is gitignored and is not part of the distributed library. Game DLLs are never copied to the output. Provide them in one of two ways:

- **Drop-in:** copy the assemblies from your own game install into this folder.
- **Env var:** set `GameManagedDir` to the absolute path of `IsolatedInhale_Data/Managed` before running `dotnet build`.

BepInEx references always come from `lib/`.

From `BepInEx/core/`:

- `BepInEx.dll`
- `0Harmony.dll`

From `IsolatedInhale_Data/Managed/`:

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
