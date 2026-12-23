# AGENTS.md - rules for AI agents in this repository

**NPC.Core** is a BepInEx 5 library plugin for *Isolated Inhale* (Unity v6000.6.5, Mono).
It provides a separate navigation graph, probes, and shared state for NPC mods. Its reference mod
is [YourBuddy](https://github.com/bytenull1/yourbuddy-inhl).
Build and release instructions live in [CONTRIBUTING.md](CONTRIBUTING.md).

---

## 1. Where knowledge lives

**Docs for where and why, code for what.**

- To find code, start from the [documentation index](docs/README.md) or the
  [architecture map](docs/architecture.md). Use targeted searches to find the relevant methods.
- Use the [API reference](docs/api.md) for the public surface other mods compile against.
- Before changing behavior, read the topic doc and the [invariants](docs/invariants.md) it links.
- Use code to establish current behavior and topic docs to establish intended behavior. Correct
  stale documentation alongside the change. Treat violations of documented rules as bugs.
- Keep `LAST_SESSION.md` as an uncommitted local handoff with the latest work, relevant commits,
  pending verification, and what the next session needs to read or check.
- **Evidence in the game folder.** Use `BepInEx/LogOutput.log`.
- Keep game exports, decompiled code, reference DLLs, saves, logs, and test evidence local.
  [Game sources](docs/game-sources.md) explains how to generate the exports and read the scene
  with `tools/unityscene.py`.
- For changes spanning NPC.Core and YourBuddy, push NPC.Core first because YourBuddy depends on it.

**One fact, one home.** State each invariant in [invariants.md](docs/invariants.md).
Other docs and code link to it.

---

## 2. Debugging

1. **Evidence first.** Read the relevant code, saved data, scene, and logs before proposing a
   mechanism. Cite coordinates, node IDs, log lines, or `file:line`.
2. **Cross-check** a load-bearing measurement two independent ways. Verify navigation
   measurements against the installed build and available scene evidence. Recheck earlier claims
   that affect the diagnosis.
3. **Trace the failure.** Distinguish the symptom, mechanism, root cause, and contributing defects.
   Check whether the proposed cause accounts for all the evidence and note any uncertainty.
4. **Prefer one invariant to many exceptions.** State the broken rule in one sentence. If you add a
   special case, say why the general rule can't cover it.
5. **Narrow changes.** Identify the affected file or method and explain why it is the narrowest
   safe place. Check how fixes interact, especially when two changes can trigger each other in a loop.
6. **Verification is separate from implementation.** Confirm a fix with a test or capture
   that exercises the changed behavior; passing unrelated checks or a successful build is not
   confirmation. If no existing check covers the change, report it as unverified; add a test
   only when durable regression coverage is warranted.
   When logs are the verification signal, name the expected line and the line that would disprove
   the fix. Report which checks were offline and which ran in the game.
7. **Observability.** Any state machine that can stall must log why. Throttle repeated messages
   per the [logging rules](docs/logging.md#4-rules-for-adding-logs).
8. **Trace conclusions to evidence.** Cite the code path, measurement, cause-and-effect chain, and
   a test that could disprove the conclusion. If the trace is incomplete, call it a hypothesis.
9. **Do not guess against failed probes.** After a probe fails because an input shape,
   path, or flag was assumed rather than verified, inspect the actual input or the owning
   documentation before retrying. Repeated speculative variants are not progress.

For non-trivial investigations, lead with the best-supported conclusion and label it as
verified, a hypothesis, or an unresolved contradiction. Provide evidence, root causes when
confirmed, proposed fixes, expected and falsifying validation signals, and docs to update.
Do not present a partial explanation as the verdict.

For small edits or short questions, give the answer and the evidence it rests on.

---

## 3. Code conventions

- Prefer direct calls against the build-only publicized game assembly and typed HarmonyX injection.
  Keep the publicized DLL local to the build. Check compiled references with GameCompat.
- Keep in-memory models and copies typed. Keep JSON at format boundaries and preserve existing
  save formats and public API binary compatibility.
- Keep new members internal unless another mod needs them. For public API changes, follow the
  [versioning rules](CONTRIBUTING.md#versioning-and-releases) and update [docs/api.md](docs/api.md).
- Use `INpc` and `NpcRegistry` to work with NPCs independently of any particular mod or the player.
  Keep shared NPC state in NPC.Core ([invariant](docs/invariants.md#several-npc-mods)).
- Catch and log failures at game boundaries so the game can keep running
  ([invariant](docs/invariants.md#mod-code-never-throws-into-the-game)).
- For null-forgiving operators, document the guard the compiler cannot see. On `UnityEngine.Object`
  subclasses, always use `== null` / `!= null` so destroyed objects are handled correctly; never use
  `?.`, `??`, `is null`, `is not null`, or `{ }` property patterns (which `UNT0029` misses).
  Resolve nullable warnings by establishing the actual guard or fallback.
- Reuse preallocated buffers and use NonAlloc overloads for repeated physics queries.
- Keep nullable analysis and warnings as errors.
- Write idiomatic C# using features supported by the target project. Prefer
  established C# patterns over direct translations from C++, Java, or Python;
  use pattern matching, target-typed `new`, and collection expressions where clear.
- Extract repeated logic into helper, extension, or generic methods. Avoid
  abstractions that couple unrelated code or obscure a simple operation.
- Use generics, delegates (`Func<>`, `Action<>`), and lambdas where they improve
  readability. Avoid deeply nested lambdas and capturing lambdas or delegate
  allocations in repeated or per-frame code.
- Keep comments short. Link to the owning topic when the reason needs context. Use plain
  capitalization in comments and documentation.
- Use Allman braces, required for nested control flow and all branches when any branch uses braces.
  A single simple guard such as `if (x) return;` can fit on one line within 120 columns.
- Keep one-off tools local. Commit tools contributors will run again.
- Preserve UTF-8 without BOM and LF when editing tracked text, and never use `Set-Content` because
  it can change the encoding.
- Put long Python code in a script file to avoid shell quoting and heredoc parsing problems.

**Match verification to the change.** Run `python tools/doccheck.py` for documentation changes.
Build Debug and Release for code or build changes. For a small, isolated change, run the affected
tests or harnesses. Run the full suite when the change spans several areas, a targeted run cannot
cover the regression risk, or the release procedure or user calls for it. In your reply, report
what you ran and any relevant checks still pending.

**Run Stryker only when mutation results are needed** to change or evaluate the checks, or when
the user requests it. Limit the run to the relevant harnesses unless broader results are needed.

**NPC.Core checks.**

- Use the [setup instructions](CONTRIBUTING.md#setting-up) to build the solution. Full local builds
  use installed game references. CI runs the documented [offline checks](CONTRIBUTING.md#making-a-change).
- Run `dotnet test tools/ReachChecks/ReachChecks.csproj -c Release` for reach planning changes.
- Run `dotnet test tools/EntrypointChecks/EntrypointChecks.csproj -c Release` for preloader patcher changes.
- Run `python tools/doccheck.py` for doc changes. Doccheck also verifies reference constants.
- Never run `dotnet format` or other formatting/lint tools on `decompiled/`, `assetripper/`, or `dist/`.
  Pass `--exclude decompiled assetripper dist` when running `dotnet format whitespace . --folder`.
- Rebuild YourBuddy against changes to the public API.
- After a game update, run [GameCompat](tools/GameCompat/README.md) first.

Agents may launch or operate the game only on explicit user request.
Follow the [development setup](CONTRIBUTING.md#setting-up) for an authorized run.

---

## 4. Documentation rules

Docs describe current behavior for players and contributors. Explain why a rule exists and what
breaks if it is violated. Use short sentences, keep the text concise, and remove stale text when
editing a topic.

Keep verification status, dated work notes, session markers such as “fixed on …” or “round 3,”
playtest and capture references, and pending test plans in the task reply or local handoff. Keep
committed docs and code comments focused on current behavior. Document known limitations in the
topic that owns them.
Keep historical context only when it helps prevent a repeat mistake. Use a short rationale in
[invariants.md](docs/invariants.md) or a row under [dead ends](docs/known-issues.md#dead-ends).

When you change behavior:

1. Update the topic doc that owns the subject. Edit a changed invariant in place in
   [invariants.md](docs/invariants.md).
2. Keep setup and release commands in [CONTRIBUTING.md](CONTRIBUTING.md).
3. Remove any resolved entry from [known issues](docs/known-issues.md).
4. Keep anchors stable. If a heading moves or changes, update its incoming links.
5. Update `LAST_SESSION.md` with what changed, relevant commits, pending verification, and what to
   read or check next. Put the newest section first and condense older entries when their pending
   work is resolved.
6. Run `python tools/doccheck.py`.
