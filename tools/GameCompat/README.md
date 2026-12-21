# Game compatibility check

Checks built mod assemblies against a game install by reading both as metadata. Nothing runs, so it
works on a new game build before the mod is installed. It needs the game, so CI cannot run it.

```
dotnet run --project tools/GameCompat/GameCompat.csproj -c Release -- [--game <folder>] [mod.dll ...]
```

The tool searches upward from both the current directory and its own build directory.
On Windows a PE executable and a matching `<basename>_Data` directory identify the game.
Linux versioned data directories and macOS app bundles are also supported. GameCompat
requires `Managed/Assembly-CSharp.dll` in the data directory. Pass `--game` with the
game folder for a relocated checkout, or with the exact data folder or `.app` to
resolve multiple matches. With no DLL arguments it checks `BepInEx/plugins`.
For a macOS app it uses the loader inside the bundle, or next to the bundle if the
bundle has no plugin directory. Both plugins and core DLLs come from that loader root.
DLLs named on the command line win over installed copies.

| Check | A miss means |
|---|---|
| Every type, method and field the mod references in a game or plugin assembly | `MissingMethodException` or `TypeLoadException` the first time that code runs |
| Every restricted reference has `IgnoresAccessChecksToAttribute` for its target assembly | A build succeeds, then type or member access fails the first time that code runs |
| Every legacy `GameInternals` `Field<T>` and `Method` lookup | The feature it names degrades; the game log warns at load |
| Every `[HarmonyPatch(typeof(X), ...)]` target, including methods with multiple complete target attributes | That patch group fails to apply |

Run it against the stock installed game DLL, not the build-only publicized reference under `obj`.
NPC.Core uses direct private-member references, so GameCompat checks them through the first two rows
and reports zero lookups. For a mod that still uses `GameInternals`, the lookup count must equal the
game log's `[internals] All N game members resolved.` A lower count means a lookup is written in a
form the IL scan does not recognise.
