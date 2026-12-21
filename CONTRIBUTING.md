# Contributing to NPC.Core

Bug reports, nav-graph fixes and code changes are all welcome.

---

## Reporting a bug

Open an issue on the [issue tracker](https://github.com/bytenull1/npc-core-inhl/issues). Say which NPC
mod you saw it with - a bug in how an NPC decides what to do belongs to that mod; a bug in how it finds
its way, or in two mods getting in each other's way, belongs here.

1. **What happened, and where.** Station or ship, room, what the NPC was doing.
2. **A log.** In the game console `debug_level 2`, reproduce the problem, then take
   `BepInEx/LogOutput.log`. Add a plain-text note where things went wrong.
3. **Positions, for navigation.** Where you stood, where the NPC stood, and which nav nodes are nearby
   (`node_editor` shows them).

More on logs: [docs/logging.md](docs/logging.md).

---

## Setting up

1. Install the [.NET SDK](https://dotnet.microsoft.com/download) and own a copy of the game with
   [BepInEx 5](https://github.com/BepInEx/BepInEx/releases).
2. Set `GameRoot` to the installation if the checkout is outside the game's `Mods/` folder.
   You can also supply [local reference DLLs](NPC.Core/lib/README.md) for a build.
   After a game update, set `GameRoot` explicitly if you still have reference DLLs from a previous build in `lib/`.
3. Build both the library and the preloader patcher with `dotnet build NPC.Core/NPC.Core.slnx -c Release`.
   Run the same command with `-c Debug` for the Debug build. The patcher also builds independently
   with `dotnet build EntrypointPatcher/EntrypointPatcher.csproj -c Release`.
4. Close the game before building. A successful build deploys `NPC.Core.dll` to
   `BepInEx/plugins/` and the preloader project deploys `INHL.EntrypointPatcher.dll` to
   `BepInEx/patchers/`. The [WanderingNpc sample](samples/WanderingNpc/README.md#building-and-installing)
   deploys only when you opt in. Clone [YourBuddy](https://github.com/bytenull1/yourbuddy-inhl)
   beside this repository to build it against your checkout.

```powershell
dotnet build NPC.Core/NPC.Core.slnx -c Release "-p:GameRoot=C:\Games\Isolated Inhale"
```

Set the `GameRoot` environment variable before launching Visual Studio to use it for IDE builds.
Automatic deployment requires an Isolated Inhale installation with BepInEx. Pass
`-p:DeployToBepInEx=true` to require deployment or `-p:DeployToBepInEx=false` for a build only.

Builds restore the pinned `BepInEx.AssemblyPublicizer.MSBuild` package and generate a compile-only
publicized `Assembly-CSharp.dll` under `NPC.Core/obj`. The generated DLL and package are build-only:
do not install or package them. The game, plugin output, and samples use the unchanged stock
`Assembly-CSharp.dll` from the game installation or `GameManagedDir`.

Optional, for reading the game's own code and scene: [docs/game-sources.md](docs/game-sources.md).
The decompile and exports are the game developer's work and must never be committed.

---

## Making a change

- **Keep changes small** and focused on one problem.
- **Build clean.** Debug and Release must both build; every warning is an error.
- **Run the checks** that cover your change. See the [verification rules](AGENTS.md#3-code-conventions)
  for when to run the full suite or Stryker.

  CI runs `python tools/doccheck.py` and `python tools/bundle_nodegraph.py --check`. It also runs
  `dotnet test tools/ReachChecks/ReachChecks.csproj -c Release` for reach planning against stubs
  and `dotnet test tools/EntrypointChecks/EntrypointChecks.csproj -c Release` for the preloader
  patcher. When `NpcAgent.Reach.cs` gains a dependency, add it to `tools/ReachChecks/Subject/Boundary.cs`.
  CI builds GameCompat and checks Linux and macOS game-data discovery in `tools/unityscene.py`.

  For mutation testing, run `dotnet tool restore` once, then `dotnet stryker` in `tools/ReachChecks`. The
  [YourBuddy guide](https://github.com/bytenull1/yourbuddy-inhl/blob/main/CONTRIBUTING.md#check-harnesses) explains the report.
- **Mind the public API.** Mods compile against it ([docs/api.md](docs/api.md)); a changed signature
  breaks them. The build lists every public member in `NPC.Core/PublicAPI.*.txt`
  ([api.md §9](docs/api.md#9-changing-the-api)). Rebuild YourBuddy against your change before you open
  a pull request.
- **In-game verification.** For navigation, test stairs and doorways on both the ship and a station.
  Agents need an explicit user request to run in-game checks.
- **After a game update**, run [tools/GameCompat](tools/GameCompat/README.md) before playing. It lists every
  member NPC.Core and YourBuddy use that the new game no longer has.
- **Follow the code style** in [AGENTS.md §3](AGENTS.md#3-code-conventions), and update the docs that
  own the subject ([AGENTS.md §4](AGENTS.md#4-documentation-rules)).

### Branches and pull requests

Pull requests are squash-merged: each becomes one new commit on `main`, and the branch's own commits
never reach `main`.

- **Start every branch from an up-to-date `main`**, not from another feature branch:
  ```bash
  git switch main
  git pull
  git switch -c my-fix
  ```
- **One pull request, one problem.** Unrelated fixes go in separate branches.
- **Keep a branch current** with `git rebase origin/main`, not by merging `main` into it.

**A pull request that needs another one** (B needs A's code):

1. Branch B from A's branch and open B with A's branch as its base, so its diff shows only B's
   changes. Say "Depends on #A" in the description.
2. After A is squash-merged, A's commits are still in B's history but not in `main`. Drop them by
   replaying only B's own commits onto `main`:
   ```bash
   git fetch origin
   git rebase --onto origin/main branch-a branch-b
   git push --force-with-lease
   ```
3. Set B's base to `main` (GitHub does this when A's branch is deleted) and check the diff again.

If B does not need A's code, start it from `main` instead. Avoid chains longer than two.

### Versioning and releases

NPC.Core and YourBuddy each follow [Semantic Versioning](https://semver.org/spec/v2.0.0.html).
Choose the next version by comparing the change with the last release of that mod:

- **Patch** for backward-compatible bug fixes.
- **Minor** for backward-compatible additions to the public API.
- **Major** for incompatible changes to the public contract.

Release fixes and features as they are ready. List supported game versions and builds in the README
and release notes. A game update alone does not require a major bump. Dropping promised game support
is a breaking change. Call out any dropped support in the release notes.

For an NPC.Core release, set `NpcCorePlugin.Version` and the project `<Version>` to the same
value. Keep `AssemblyVersion` stable across binary-compatible releases so existing consumers
retain the same assembly identity. BepInEx checks the plugin version for dependencies.
Follow the [public API release steps](docs/api.md#9-changing-the-api).

### Changing the shipped nav graph

1. Edit the graph in game (F8 editor, see the [README](README.md#the-node-editor)). It saves to
   `BepInEx/config/NPC.Core/nodegraph.json`.
2. Regenerate the bundled copy - this also bumps `BundleVersion`, without which no one gets the update:
   `python tools/bundle_nodegraph.py`
3. Rebuild and commit `NPC.Core/Resources/nodegraph.bundled.json`.
