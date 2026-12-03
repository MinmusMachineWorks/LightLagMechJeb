# LightLagMechJeb — Command Delay Implementation Plan

Status of this doc: **design + inventory**. It captures everything learned while building
the SmartASS proof of concept, so the same treatment can be rolled out to every MechJeb
command. Line references are against the MechJeb2 `dev` source cloned alongside this repo
and may drift between MechJeb versions — re-verify method names before patching.

---

## 1. The principle

**MechJeb is a computer *on board* the vessel.** Every action taken in the MechJeb UI is a
*command*. Under LightLag, a command issued to a vessel that lacks local control must
travel the light-speed link before it takes effect. But the *program* a command starts
(attitude hold, landing descent, node burn…) runs **locally and instantly** on the vessel —
its per-frame control loop is never delayed.

Three consequences drive every decision below:

1. **Delay the command boundary, not the loop.** The thing that crosses the link is
   "activate / deactivate / change a setpoint." The `Drive(FlightCtrlState)` loop that
   follows is local.
2. **Navigating the UI is local.** Switching tabs/panels, opening windows, selecting which
   readout to show — none of that commands the vessel, so none of it is delayed. (Example:
   the SmartASS **mode** row — ORBIT/SURFACE/TARGET/ADVANCED — only picks which target
   buttons are shown; it never calls `Engage()`, so it must stay instant.)
3. **The UI must not lie.** Because a command is delayed, the UI should reflect the vessel's
   *actual* state until the command lands, not the just-clicked intent. See §4.

---

## 2. Architecture (the reference pattern)

Established by the SmartASS implementation (`src/SmartAssBridge.cs`). Every seam follows it.

```
Player clicks a MechJeb command button
        │
        ▼
Harmony PREFIX on the command method  ── if LightLag doesn't apply (delay off, local control) ──▶ run normally
        │  (LightLagAPI.Applies)
        ▼
Snapshot intent  →  LightLagAPI.QueueCommand(vesselId, ConfigNode)   [LightLag applies delay]
        │                                                              (command shows in its queue)
        ▼  return false  (suppress the immediate action)
   ...light-speed delay elapses...
        │
        ▼
LightLag reflects back into our public static  Run(ConfigNode)   (in the physics step)
        │
        ▼
Re-invoke the real MechJeb method behind a bypass guard  →  program starts, runs locally
```

LightLag's API (`LightLag.LightLagAPI`, `ApiVersion` 1; `docs/DESIGN.md` §4 in LightLag), reached
by reflection with cached delegates in `src/LightLagLink.cs`, so LightLag isn't a build reference:
- `Applies(Guid)`: commands to the vessel are delayed (or refused with no link) → `NeedsDelay`.
- `IsConnected(Guid)`, `GetDelay(Guid)` → `Delay` (+Infinity without a connection).
- `QueueCommand(Guid, ConfigNode)` → command id, or `Guid.Empty` if refused. `LightLagLink` keeps
  token → id.
- `IsQueued(Guid, Guid)`: the command hasn't run, been aborted or dropped → `IsQueued(token)`.
- `IsRunningCommand`: LightLag is running a queued command now → not a player click.

Command node contract (`BridgeCore.BuildBaseNode`, node name `LIGHTLAG_MECHJEB`): `Executor`,
`ReflectionType` (assembly-qualified), `ReflectionPopMethod` (`Run`), `QueueLabel`, plus our own
`Token` and the seam's payload. LightLag copies the node when queued and hands `Run` a copy.

Dependencies: a hard reference to MechJeb2 (the mod patches it); **Harmony** for interception
(MechJeb exposes no events). Target `net48`.

---

## 3. Classification of MechJeb actions

### A. Continuous control programs — delay activation + every setpoint change; loop is local
The activation method and any parameter mutation are commands. The `Drive` loop is local.

### B. One-shot discrete actions — delay the whole action as a single command
Instantaneous events (stage, deploy, abort). Delay the event itself (mirrors LightLag's own
action-group and part-action commands).

### C. Pure local — never delayed
Planning, information, and UI navigation that never write `FlightCtrlState` / never command
the vessel. Delaying these would just make the UI feel broken.

---

## 4. UI-truthfulness treatment ("hold highlight + queued cue")

For continuous programs whose UI shows a selected state, the delayed command must not flip
the UI immediately. Reference implementation (SmartASS):

- Track the **actual** state every physics step via a postfix on `MechJebCore.FixedUpdate`,
  recording it only while no command is in flight (`_committed`). Not on the module's own
  `OnFixedUpdate`: that one only runs while the module is Enabled (§10).
- On interception: revert the UI field to the actual state, and post a screen message
  `"<action> queued · signal delay X.Xs"` (`ScreenMessages.PostScreenMessage`).
- On `Run`: set the UI field to the requested state, update `_committed`, run the command
  — so the highlight snaps over exactly when the vessel acts.
- Track commands in flight per module with `InFlightSet<T>` (`_inFlight`), keyed by token. It
  covers rapid re-clicks, and it forgets a command LightLag drops without running it (§10).

This is safe only because the control loop is **latched** at activation (e.g. SmartASS
`Engage()` pushes into `Core.Attitude`; the UI `target` field is display-only). **Verify per
seam** that the UI field is display-only before reverting it.

---

## 5. Master command inventory

The full inventory lives in [`MECHJEB_COVERAGE.md`](MECHJEB_COVERAGE.md). For every MechJeb
feature it lists the hand action it replaces, whether LightLag delays that action, the seam,
and its status. Update that file, not this one, when coverage changes.

> Activation-shape note: many programs don't expose a distinct "Start" method — they enable
> via the `ComputerModule.Enabled` property setter (which fires `OnModuleEnabled` →
> `Users.Add`). For those, the interception seam is the **`Enabled` setter** (or the specific
> menu method that sets it), not a bespoke method. Prefer patching the highest-level public
> entry a UI button actually calls.

---

## 6. Generalized pattern to add a seam

1. **Find the command boundary** — the public method a UI button/`KSPAction` invokes that
   changes vessel state (`Users.Add/Clear`, `Enabled=`, or a setpoint write). Confirm it
   *latches* (so the loop is local) and identify the display-only UI field, if any.
2. **Harmony-prefix it.** Guard: `!BridgeCore.IsPlayerCommand(...)` → run; `!NeedsDelay` → run;
   no connection → refuse with a message. Otherwise snapshot params, queue with
   `BridgeCore.Queue`, revert UI field, post cue, return `false`.
3. **Serialize the intent** into the command node (§8 persistence) or stash it by token.
4. **`Run`**: rebuild params, set `_bypass`, re-invoke the real method, update UI/committed
   state, clear in-flight.
5. **Cancellation** (`StopLanding`, `Abort`, disable) is *also* a command — delay it too
   (§8). A command that starts a lasting program adds `BridgeCore.AddLasting`'s keys, so it
   shows in LightLag's Executing list with a delayed Stop.
6. Add the seam to `BridgeAddon` / annotate the patch class.

---

## 7. Command vs. setpoint granularity

A running program's parameter changes are **new delayed commands**, not free local tweaks:
- SmartASS PROGRADE → RETROGRADE is a new command; the hold in between is local.
- Landing target coordinates, ascent target apoapsis/inclination/heading, rover
  waypoint/speed, thrust limit value — each mutation must go through the delay layer.
- This means the interception must sit on **every setpoint mutation**, not just the initial
  enable. Some of these are field writes from UI code, not tidy methods → those seams are the
  harder ones (marked ⚠️) and may need patching the specific menu handler.

---

## 8. Cross-cutting concerns / open design decisions

- **Persistence across save/load (✅ basic, mode only).** Each seam stashes its intent in memory
  by token *and* writes a payload into the command `ConfigNode` (`SATarget`/`SAResetPID`,
  `NEMode`, `LAMode`). LightLag saves queued commands with the vessel, so if the in-memory map is
  gone when `Run` fires, the seam rebuilds the command from the payload against a freshly
  resolved module (`BridgeCore.ResolveModule`). Gap: only the mode is serialized. Rich setpoints
  (landing target coordinates, the node list) are read live at arrival time. Seams with
  setpoints (§7) need to serialize them too.
- **Signal-loss policy (⚠️ not wired).** If the link drops while a program runs, should the
  onboard program keep flying (it's local) or cut out? The "computer on board" model says it
  keeps running. LightLag leaves an autopilot's `OnFlyByWire` output alone, and with "Require
  Signal for Control" on its on-board control (`OnBoardControl`) makes stock pass that output
  to the parts and engines, which stock skips at control level NONE, so attitude *and* throttle
  keep going without a link (found broken in game 2026-11-30 before that; fix not yet checked). MechJeb exposes
  `MechJebCore.DeactivateControl` (`MechJebCore.cs:73`) for an emergency local cutoff; decide
  and wire a policy. This is the one place an *instant* (undelayed) action is correct.
- **Cancellation delay (✅ decided: delayed).** Deactivations take the same light-speed time to
  arrive. `NodeExecutor.Abort()` and `LandingAutopilot.StopLanding()` are prefixed
  (`BridgeCore.InterceptStop`): MechJeb's own calls (node consumed or deleted, touchdown) run in
  the physics step, and fan-out commands (PANIC and its dev helper `StopOtherAutopilots`, an
  ascent autopilot aborting its circularization node in `OnModuleDisabled`) are Bypass-wrapped,
  so `IsPlayerCommand` lets them through. A stop of an autopilot that isn't running does nothing
  and isn't delayed (dev's Land somewhere calls `StopLanding` first). Disengage through the
  `UserPool` seam was already delayed.
- **Executing commands (✅).** LightLag's API keeps a command whose node names
  `ReflectionActiveMethod` in the flight computer's Executing list while that method returns
  true, with a Stop button (`ReflectionStopMethod`) whose stop travels with the delay. Each seam
  names `IsActive` and `Stop` (`BridgeCore.AddLasting`; the node carries `VesselId`): the node
  executor and landing AP while `Enabled`, an engaged `UserPool` autopilot while `Enabled`, and a
  SmartASS mode other than OFF while SmartASS holds it. Only the latest command per vessel and
  autopilot counts as active (`BridgeCore.MarkLatest`), so a new mode or a re-engage replaces the
  row. Stop calls the same method as MechJeb's own stop, inside Bypass.
- **Parameter marshalling.** Rich params (Vector3d target coords, quaternions) → prefer
  stashing the live object by token for the in-memory path; serialize to strings only for the
  persistence path.
- **Telemetry is not delayed (out of scope).** The MechJeb UI shows live vessel state; a
  strict model would delay displayed readouts by one-way light time. Large change; deferred.
- **Active vessel only.** LightLag's `QueueCommand` needs a loaded vessel, and the seams only
  act on the active one: fine for player-driven UI.
- **Version coupling.** Harmony patches MechJeb internals; a signature change surfaces as a
  load/JIT failure and needs a recompile. Keep a guard/log per patch.

---

## 9. Suggested rollout order

1. ~~**Landing autopilot**~~ ✅ activation and stop (§8).
2. ~~**NodeExecutor**~~ ✅ activation and abort (§8).
3. ~~**Ascent autopilot**~~ ✅ engage + disengage, window and toggle action (generic `UserPool`
   seam). Timed launch is still a gap.
4. **Persistence (§8)**: basic mode-only payloads done ✅. Extend to setpoints as seams grow.
5. **Signal-loss policy (§8)** — wire `DeactivateControl`.
6. ~~Rendezvous, Docking~~ ✅ engage + disengage (generic `UserPool` seam). ~~Hoverslam~~ ✅ engage +
   disengage (`ComputerModule.set_Enabled`, 2.16+). Still to do: Translatron, auto-staging. (Spinup needs nothing: only the PSG autopilot starts it.)
7. One-shot **B** actions (stage, PANIC, deploys).
8. Setpoint-granularity seams (⚠️ thrust limits, rover waypoints, ascent/landing params).

---

## 10. Reference implementation gotchas

- **Some new-UI windows set `Enabled` directly.** MechJeb 2.16's Hoverslam window engages and
  disengages its autopilot with `Autopilot.Enabled = true/false`, not `Users.Add/Remove`, so the
  `UserPool` seam never sees it. `HoverslamBridge` prefixes the shared `ComputerModule.set_Enabled`
  and returns at once unless the instance is the Hoverslam autopilot (by type name, since CI's
  MechJeb has no such type). Check how a window's button switches its autopilot before choosing a
  seam.
- **Command methods have internal callers.** `ExecuteOneNode/AllNodes`, `LandUntargeted` and
  `SmartASS.Engage` are also called by running autopilots (Rendezvous, Ascent, Hoverslam,
  Translatron PANIC, SmartASS `OnLoad`) and by kOS. A bare prefix delays those too. Start every
  seam prefix with `if (!BridgeCore.IsPlayerCommand(...)) return true;`. It treats physics-step
  calls (`Time.inFixedTimeStep`) and Bypass regions as internal. A new non-physics-step internal
  caller needs a Bypass wrapper in `BridgeAddon`. See `MECHJEB_COVERAGE.md` §5.1.
- **LightLag runs its queued commands in the physics step** (`CommandQueue.Process`, from
  `LightLagVessel.FixedUpdate`), with `LightLagAPI.IsRunningCommand` true. So `Run` and an action
  group bound to a MechJeb action are both on-board calls to `IsPlayerCommand`, which also checks
  `LightLagLink.RunningCommand`: they aren't delayed twice. LightLag doesn't hook MechJeb's IMGUI
  windows, so a MechJeb click is delayed only by this mod; a MechJeb part-menu button (the Ascent
  AP toggle) is delayed by LightLag's part-menu hook and runs on board, so the mod lets it through.
- **LightLag's extra delay** is `LightLagVessel.ExtraDelay` (the extra-delay field in its queue
  panel). A command runs at the later of its arrival and sent + extra delay. The test harness
  uses it to get a few seconds of delay in LKO.
- **LightLag can drop a queued command without calling us.** The queue panel's Abort sends a
  cancel that removes the command when it reaches the vessel, and a command can be removed from
  the queue without running. So in-flight state must not be cleared only in `Run`.
  `InFlightSet.Has` checks each entry against the live queue (`BridgeCore.IsQueued`, i.e.
  `LightLagAPI.IsQueued` with the id `QueueCommand` returned for the token). See
  `MECHJEB_COVERAGE.md` §5.4.

- The UI sets the state field (`target`) **before** calling the command (`Engage`), so the
  prefix already sees the new value — track the *previous* value out-of-band (per-physics-step
  `MechJebCore.FixedUpdate` postfix) to keep the highlight truthful (§4).
- **MechJeb only runs `OnFixedUpdate` / `OnUpdate` / `Drive` on Enabled modules**
  (`MechJebCore.cs:576/668/1068` on 2.15.4). A window module (`DisplayModule`, SmartASS
  included) is Enabled only while its window is open. A per-frame hook on a module's own
  callbacks therefore stops when its window closes. Hook `MechJebCore.FixedUpdate` instead. See
  `MECHJEB_COVERAGE.md` §5.5.
- `Run` must be `public static void Run(ConfigNode)` on a public type: LightLag finds it by
  `Type.GetType(AssemblyQualifiedName)` and invokes it by reflection.
- Read the node's values directly (`data.GetValue("…")`): LightLag hands back the node itself,
  not wrapped.
- The target framework must be ≤ KSP's runtime (`net48`).
