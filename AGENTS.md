# AGENTS.md

Instructions for AI coding agents (and humans) working in this repo.

## What this project is

**LightLagMechJeb** is a standalone KSP 1.12 compatibility mod. It makes **MechJeb2** obey
signal delay from **LightLag** (the user's own delay mod). Normally, clicking a MechJeb button on a
probe that's light-minutes away takes effect instantly, which defeats the point of signal delay.
The mod intercepts each MechJeb *command* (engage SmartASS, execute node, land, …) and routes it
through LightLag's command queue, so it only takes effect after the signal delay. The program that command
starts (the attitude hold, the burn, the descent) then runs locally on the vessel in real time,
as if MechJeb were an on-board computer.

Neither MechJeb2 nor LightLag is modified. Interception is done with Harmony prefixes, and the
delay through `LightLagLink` (`src/LightLagLink.cs`), which reaches LightLag's public
`LightLagAPI` by reflection, so LightLag isn't a build reference.

Read these before changing anything:
- `README.md` — user-facing overview, build, install, limitations.
- `docs/COMMAND_DELAY_PLAN.md` — design principles, the reference pattern for adding a seam,
  open design questions, and gotchas.
- `docs/MECHJEB_COVERAGE.md` — **the coverage matrix**. Every MechJeb feature, the hand action it
  replaces, whether LightLag delays that action, the seam, and its status (✅/⬜/⚠️/🐞).

## Rule #1: keep the docs in sync with the code

**Every change that alters behaviour, scope, build, or design must update the docs in the same
change.** Don't leave it for later. A change isn't finished until the docs describe the code as it
now stands. Before you report a task as done, check this list:

| If you… | Update… |
|---|---|
| Add, remove, or change a patched seam (any `Patch(...)` in `BridgeAddon.cs`) | The matching rows **and** the §4 summary in `docs/MECHJEB_COVERAGE.md` (status, entry points); the "Supported commands" list in `README.md`; the `Patched from BridgeAddon` header comment of that seam's class |
| Deliberately leave a method unpatched (e.g. `Abort`, `StopLanding`) | Say why in a comment in `BridgeAddon.cs` **and** in the plan doc. Never list it as patched in a header comment |
| Change what's persisted in a command `ConfigNode` | The persistence notes in the README "Known limitations" and plan doc §8 |
| Fix or introduce a limitation | README "Known limitations" |
| Resolve an open design question (signal-loss policy, cancellation delay, …) | Plan doc §8 (mark it decided, say what was chosen) and §9 rollout order |
| Learn a non-obvious gotcha (MechJeb/LightLag internals, reflection quirks, load order) | Plan doc §10 |
| Change build, dependencies, target framework, CI, or install layout | README "Building"/"Install" and the "Build & test" section below |
| Update the MechJeb checkout or LightLag, or find a new MechJeb feature or caller | `docs/MECHJEB_COVERAGE.md` (source commits at the top, new rows, line refs, §5 bugs, §6 version notes) |
| Add or change a seam, a patch target, or a bridge `Debug.Log` format the tests match | `tests/LightLagMechJeb.Tests/Tests.cs` (`PatchTargets`, a click test and an on-board test per seam, log strings) and the table in `tests/README.md` |
| Bump supported KSP / MechJeb / LightLag API versions | `LightLagMechJeb.csproj` `KSPVersionFile` metadata and README |

Also:
- **Line references** in the docs (`:190` etc.) drift. When you touch a seam, re-verify its
  references against `../MechJeb2` and fix them.
- If you find docs that are already wrong, even unrelated to your task, fix them or flag them to
  the user. Don't leave them.
- Comments must describe the code as it is, not the history ("was", "used to", "now").

## Repo layout

```
src/BridgeAddon.cs          bootstrap: applies every Harmony patch, each isolated in try/catch
src/BridgeCore.cs           shared plumbing: Bypass guard, delay helpers (through LightLagLink),
                            module resolution, command-node builder, queue check, InFlightSet<T>,
                            executing commands (AddLasting, Active, Stop) and delayed stops (InterceptStop, RunStop)
src/LightLagLink.cs         LightLag's API by reflection: availability, delay, queue, token → command id
src/SmartAssBridge.cs       seam: SmartASS Engage + UI highlight hold
src/NodeExecutorBridge.cs   seam: ExecuteOneNode / ExecuteAllNodes / Abort
src/LandingBridge.cs        seam: LandAtPositionTarget / LandUntargeted / StopLanding
src/UserPoolBridge.cs       generic seam: UserPool.Add/Remove/Clear for allowlisted autopilots (Rendezvous, Docking, Ascent)
src/HoverslamBridge.cs      seam: ComputerModule.set_Enabled for the Hoverslam autopilot (2.16+)
docs/COMMAND_DELAY_PLAN.md  design + patterns + roadmap
docs/MECHJEB_COVERAGE.md    coverage matrix: every MechJeb feature vs. LightLag delay, with status
GameData/LightLagMechJeb/   packaging root (Plugins/ and .version are build outputs, gitignored)
tests/LightLagMechJeb.Tests/  dev-only in-game test harness (separate plugin, never shipped);
                            tests/README.md explains it
```

Sibling checkouts (reference only, not modified by this repo):
- `../MechJeb2` — MechJeb source (`dev`). Use it to find and verify the methods being patched.
- `../LightLag` — LightLag, the user's own delay mod. Its public API is `LightLagAPI`
  (`docs/DESIGN.md` §4 there); `src/LightLagLink.cs` depends on it and checks its `ApiVersion`.

## Adding a seam

Follow plan doc §6 and copy the shape of an existing seam:
1. Harmony prefix → `if (!BridgeCore.IsPlayerCommand("…")) return true;` → `NeedsDelay` →
   `IsConnected`. Then grep `../MechJeb2` for **every caller** of the method. Any internal caller
   outside the physics step needs a Bypass wrapper in `BridgeAddon` (see plan doc §10).
2. Stash the intent by token **and** serialize enough into the command node to rebuild it after
   a reload.
3. `public static void Run(ConfigNode)` (it must be public: LightLag calls it by reflection).
   Queue with `BridgeCore.Queue`, never LightLag's API directly.
   Re-invoke the real method inside `Bypass = true` / `finally Bypass = false`, then return `false`.
   If the command starts something lasting, add `BridgeCore.AddLasting`'s keys with public static
   `IsActive(ConfigNode)` and `Stop(ConfigNode)`, and call `BridgeCore.MarkLatest` in `Run`.
4. Register it in `BridgeAddon.Start()`.
5. Add a click test and an on-board test to the harness (`tests/README.md`, "Adding a test").
6. **Update the docs (Rule #1).**

## Build & test

- Build: `dotnet build LightLagMechJeb.csproj -c Release` (Mono/dotnet on Linux).
- Machine paths live in the gitignored `Directory.Build.props.user` (`KSPBT_GameRoot`,
  `KSPBT_ManagedPath`). The post-build target in `Directory.Build.targets` copies the DLL into
  `$(KSPBT_GameRoot)/GameData/LightLagMechJeb/Plugins/`.
- Tests run in game. `tests/LightLagMechJeb.Tests/` is a separate dev-only plugin (see
  `tests/README.md`). Build it with
  `dotnet build tests/LightLagMechJeb.Tests/LightLagMechJeb.Tests.csproj -c Release`. It
  deploys to `GameData/LightLagMechJeb.Tests/` and must never end up in `GameData/LightLagMechJeb/`
  (its csproj overrides `KSPBT_ModRoot`, and the main csproj excludes `tests/**`). In flight,
  run it from its toolbar button, then `grep "LightLagMechJeb" KSP.log`. You get `[LightLagMechJeb Test] PASS|FAIL|SKIP`
  per test and a `SUMMARY` line, next to the mod's own `patched …` / `SCHED …` / `EXEC …` lines.
  CI doesn't build or run the harness.
- What the harness can't cover (save/load mid-command, real clicks and real flight, action
  groups, kOS) is still checked by hand. `tests/README.md` lists it.
- Versioning comes from git tags via MinVer (`v0.1.0` → 0.1.0, with `MinVerTagPrefix=v`).
  Between tags the version is e.g. `0.1.1-alpha.0.N`. Releases are cut by pushing a `v*.*.*`
  tag (`.github/workflows/release.yml`).
- CI: `release.yml` runs on every branch push, PR and `v*.*.*` tag. Its `build` job compiles
  against the **CKAN-released** MechJeb2/Harmony2, not your local install. Code that
  needs a MechJeb `dev`-only API builds locally but fails CI. The `release` job calls the shared
  `MinmusMachineWorks/KSP-Mods-CKAN/.github/workflows/release-mod.yml`, which packages the zip,
  stamps the `.version` file from the tag, validates the `.ckan`, and on a tag creates the GitHub
  release and publishes `LightLagMechJeb/LightLagMechJeb-X.Y.Z.ckan` (org secret `CKAN_META_TOKEN`).
  Fix packaging or publishing bugs there, not here.
- CKAN metadata lives in `ckan/metadata.json`. The workflow adds `version`, `download`,
  `download_size`, `download_hash` and `release_date`. Change dependencies there **and** in the
  `install-dependencies` step of `release.yml`.
- The release zip has `GameData/LightLagMechJeb/…`, `LICENSE` and `README.md` at its root. The
  install stanza is `"find": "GameData/LightLagMechJeb"`; the shared workflow fails the build if a
  `find` target isn't in the zip.
- The build job runs on `ubuntu-24.04`, not `ubuntu-latest`. `setup-ckan` installs CKAN's
  `.deb`, which depends on `mono-runtime`, and that isn't installable on ubuntu-26.04.
- Don't set `<Version>` on the `KSPVersionFile` item from `$(MinVer*)` properties. They're
  empty at evaluation time and produce `"VERSION": ".."`. Leave it unset and KSPBuildTools
  fills it from `$(FileVersion)` after MinVer runs.
