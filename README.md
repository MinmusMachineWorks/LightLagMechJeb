# LightLagMechJeb

A standalone KSP compatibility mod that routes **MechJeb autopilot commands** through
[LightLag](https://github.com/MinmusMachineWorks/LightLag)'s signal-delay queue, so a command to
a distant probe takes the light-speed time to arrive, while the program it starts still runs
locally and instantly on the vessel.

## Why

LightLag makes you respect the speed of light. A probe at Duna is minutes away, so every
command you send it arrives minutes later. MechJeb skips that. Clicking "Execute node" or
"Land" in MechJeb acts on the vessel instantly, however far away it is, so a MechJeb-equipped
probe ignores the signal delay entirely.

This mod closes that gap. MechJeb is treated as a computer *on board* the probe. Your clicks
are commands that have to cross the link, so they arrive after the real signal delay and show
up in LightLag's command queue like any other command. Once a command arrives, the program it
starts (the attitude hold, the burn, the landing) flies the vessel locally and in real time,
the way an on-board autopilot would.

## Supported commands

| MechJeb feature | Delayed commands | Not delayed |
|---|---|---|
| SmartASS | Every attitude button (`Engage`) | Mode tabs (ORBIT/SURFACE/…), since they only switch which buttons are shown |
| Node Executor | Execute one node, Execute all nodes, Abort (while it runs) | MechJeb's own abort when a node is done or deleted |
| Landing Autopilot | Land at target, Land somewhere, Abort autoland (while it runs) | MechJeb's own stop at touchdown |
| Rendezvous Autopilot | Engage, Disengage | The autopilot stopping itself (arrived, failed) |
| Docking Autopilot | Engage, Disengage | The autopilot stopping itself (docked, target lost); closing the 2.15.x Docking window |
| Ascent Autopilot | Engage, Disengage (window buttons and the "Ascent AP toggle" part action) | The autopilot stopping itself (circularised); Abort timed launch (dev); the timed-launch countdown itself |
| Hoverslam Autopilot (MechJeb 2.16+) | Engage, Disengage; Stop in LightLag's Executing list | The autopilot stopping itself at touchdown; PANIC; "Show prediction" and "Map landing prediction" (information); its settings (touchdown speed, ignition lead, …), like the other autopilots' settings |

A command that starts an autopilot (an attitude hold, a node burn, a landing, an engaged
Rendezvous, Docking or Ascent AP) stays in the flight computer's **Executing** list after it
arrives, for as long as the autopilot runs. Its **Stop** button sends a stop that takes the
signal delay to arrive, like any command, and is refused with no signal. A newer command for the
same autopilot replaces the row, and the row goes when the autopilot finishes or is turned off.

Everything else in MechJeb still acts instantly. The full per-feature status is in
[`docs/MECHJEB_COVERAGE.md`](docs/MECHJEB_COVERAGE.md). The design and roadmap are in
[`docs/COMMAND_DELAY_PLAN.md`](docs/COMMAND_DELAY_PLAN.md).

## Design

Neither MechJeb2 nor LightLag is modified. This is a separate assembly that depends on both
(a compatibility shim is pointless without them):

- **LightLag** is reached through its public `LightLag.LightLagAPI` (`Applies`, `IsConnected`,
  `GetDelay`, `QueueCommand`, `IsQueued`, `IsRunningCommand`), found at load time by reflection
  (`src/LightLagLink.cs`), so it isn't a build reference. If it's missing, or its `ApiVersion`
  is too old, the mod logs why and delays nothing.
- **MechJeb** is intercepted with **Harmony**, because it exposes no event to hook: the mod
  prefix-patches internal methods such as `MechJebModuleSmartASS.Engage`.

References use `SpecificVersion=False`, so a MechJeb *rebuild* is fine; only an actual change
to a signature the mod touches (e.g. `Engage`) forces a recompile.

## The model

MechJeb is treated as a computer *on board* the vessel. Every action taken in the MechJeb
UI is a **command** that must travel the light-speed link (delayed). The program it starts
(attitude hold, landing descent, node burn, …) then has **local, real-time** control of
the vessel — its per-frame `Drive(FlightCtrlState)` loop is never delayed.

So we delay only the *command boundary* — the public activation / parameter-change call —
not the control loop.

## How it works (example: SmartASS)

1. A Harmony **prefix** on `MechJebModuleSmartASS.Engage(bool)` intercepts the button press.
2. If LightLag delays commands to the vessel (no local control, delay on), the mod snapshots
   the intent, packages it as a command node via `LightLagAPI.QueueCommand`, and
   **suppresses** the immediate Engage.
3. LightLag holds the command for the light-speed delay (it appears in LightLag's queue with
   the label `SmartASS: PROGRADE`, etc.).
4. When the command arrives, LightLag calls `SmartAssBridge.Run` back by reflection, which
   re-invokes the real `Engage` locally (guarded so the prefix lets that call through).

The Node Executor and Landing seams follow the same pattern without the highlight handling.
Rendezvous, Docking and Ascent share one generic seam on MechJeb's `UserPool`
(`src/UserPoolBridge.cs`). Every seam is registered in `BridgeAddon.Start()`. Shared plumbing
lives in `src/BridgeCore.cs`.

Through a lost link, a running MechJeb program (SmartASS's attitude hold, a burn, a descent)
keeps flying, throttle included, as an on-board computer would. With stock's "Require Signal for
Control" on, that needs LightLag's on-board control (stock otherwise ignores a probe's own
controls without a signal); with it off, stock's partial control lets it fly. Only new commands
need the link.

## Building

Requires a local KSP install with **MechJeb2 and Harmony (`000_Harmony`) installed in
`GameData`**. LightLag isn't a build reference, for the mod or the test harness. These provide the reference assemblies, resolved through
[KSPBuildTools](https://github.com/KSPModdingLibs/KSPBuildTools) `ModReference` items. You also
need `dotnet` (or Mono's `msbuild`).

Point the build at your install with a gitignored `Directory.Build.props.user`:

```xml
<Project>
  <PropertyGroup>
    <KSPBT_GameRoot>/path/to/Kerbal Space Program</KSPBT_GameRoot>
    <!-- Only needed if Managed/ isn't where KSPBuildTools expects (e.g. Linux KSP_x64_Data) -->
    <KSPBT_ManagedPath>/path/to/Kerbal Space Program/KSP_x64_Data/Managed</KSPBT_ManagedPath>
  </PropertyGroup>
</Project>
```

```
dotnet build LightLagMechJeb.csproj -c Release
```

The build writes the DLL to the repo's `GameData/LightLagMechJeb/Plugins/` (for packaging) and,
when `KSPBT_GameRoot` is set, also copies it into that install's GameData. The version comes
from the latest git tag (MinVer).

Every push and pull request runs `.github/workflows/release.yml`. It builds against the
CKAN-released MechJeb2 and Harmony2, packages the zip and validates its `.ckan` against the CKAN schema, and
uploads both as an artifact (a dry run). Pushing a `v*.*.*` tag does the same, then attaches
`LightLagMechJeb-vX.Y.Z.zip` and `LightLagMechJeb.version` to a GitHub release and commits
`LightLagMechJeb/LightLagMechJeb-X.Y.Z.ckan` to the [KSP-Mods-CKAN](https://github.com/MinmusMachineWorks/KSP-Mods-CKAN) meta repo.
Packaging and publishing are done by that repo's shared `release-mod.yml` workflow. The CKAN
metadata (everything except the per-release fields) is in `ckan/metadata.json`. The annotated
tag's message becomes the top of the release notes. Publishing needs the `CKAN_META_TOKEN` org
secret: a token with Contents write access to KSP-Mods-CKAN.

## Testing

`tests/LightLagMechJeb.Tests/` is a dev-only in-game test harness (never shipped). Build it with
`dotnet build tests/LightLagMechJeb.Tests/LightLagMechJeb.Tests.csproj -c Release`, put an
uncrewed MechJeb probe in low Kerbin orbit, and run the tests from the green toolbar button in
flight. Results go to the window and to `KSP.log` (`[LightLagMechJeb Test]`). See
[`tests/README.md`](tests/README.md) for the test vessel, what's covered, and what's still
manual.

## Install

Via CKAN: add the meta repo with
`ckan repo add MinmusMachineWorks https://github.com/MinmusMachineWorks/KSP-Mods-CKAN/archive/main.tar.gz`,
then `ckan install LightLagMechJeb`.

Manually: the release zip holds `GameData/LightLagMechJeb/`, plus `LICENSE` and `README.md`. Unzip it
into your KSP folder so its `GameData/` merges with yours, so that the DLL ends up at
`GameData/LightLagMechJeb/Plugins/LightLagMechJeb.dll`. Requires MechJeb2, Harmony
(000_Harmony), and LightLag, which is in the same Minmus Machine Works CKAN repository. Without
LightLag, the mod loads and delays nothing.

## Known limitations

- **Only SmartASS, Node Executor, Landing, Rendezvous, Docking, and Ascent are delayed** (see
  *Supported commands*). Timed launch, Translatron, staging, and the rest still act instantly.
  On MechJeb dev, Ascent's Engage starts a timed launch's countdown at the click; only the
  autopilot engage waits for the signal.
- MechJeb part actions bound to an action group (SmartASS modes, land somewhere, PANIC, …) are
  delayed once, by LightLag's action-group delay. The mod doesn't add a second delay.
- Only player clicks are delayed. MechJeb's own internal calls (an autopilot starting its node
  burns, Hoverslam engaging SmartASS, PANIC, restoring SmartASS on load) and kOS scripts run
  locally.
- **Stops are delayed too.** MechJeb's Abort (Node Executor) and Abort autoland, and the
  Executing row's Stop, arrive after the signal delay; there's no instant remote cutoff. An
  Abort with nothing running acts at once (it does nothing); to stop a command still on its way,
  use LightLag's Abort on its queue row.
- **Persistence across save/load.** Each command node carries a small payload (`SATarget` +
  `SAResetPID`, `NEMode`, `LAMode`). If the in-memory pending map is lost on a reload, `Run`
  rebuilds the command against the fresh MechJeb module. Only the *mode* is persisted. The
  landing target comes from MechJeb's current target when the command arrives, not from when
  it was sent, and Node Executor works on whatever nodes exist on arrival (it skips with a
  message if there are none).
- **Harmony patches MechJeb internals**, whose signatures can change between MechJeb versions.
  With the hard reference this surfaces as a load/JIT failure (logged) rather than a silent
  no-op, and requires a recompile against the new MechJeb.
- **Signal-loss policy** (should a running local program keep flying, or cut out?) is not yet
  wired to `MechJebCore.DeactivateControl`. Currently only *new* commands are delayed.
- **Telemetry is not delayed** — the MechJeb UI still shows live vessel state. Out of scope.
- Commands are only accepted for the **active vessel**: LightLag needs a loaded vessel, and the
  seams only act on the active one.
- **Through a lost link**, a running MechJeb program keeps full control, throttle included, with
  "Require Signal for Control" on only through LightLag's on-board control (not yet checked in
  game). A probe core out of power has no control at all, as in stock.
- The test harness passes in game against LightLag 0.1.0 and DishNet 0.1.0 (2026-11-30,
  MechJeb 2.15.4: 22 of 22, the no-connection test included). Real flight isn't checked yet.
