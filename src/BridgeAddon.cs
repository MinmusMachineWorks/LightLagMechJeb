using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LightLagMechJeb
{
    /// <summary>
    /// One-time bootstrap. Patches each MechJeb seam independently so that one failing
    /// patch (e.g. a MechJeb version whose method signature changed) can't abort the others.
    /// </summary>
    [KSPAddon(KSPAddon.Startup.Instantly, once: true)]
    public class BridgeAddon : MonoBehaviour
    {
        private const string HarmonyId = "com.lightlagmechjeb";

        public void Start()
        {
            var harmony = new Harmony(HarmonyId);

            // SmartASS: delay Engage; track the committed mode each frame for the button highlight.
            Patch(harmony, "MuMech.MechJebModuleSmartASS:Engage",
                  prefix:  H(typeof(SmartAssBridge),  nameof(SmartAssBridge.EngagePrefix)));
            Patch(harmony, "MuMech.MechJebCore:FixedUpdate",
                  postfix: H(typeof(SmartAssBridge),  nameof(SmartAssBridge.TrackPostfix)));

            // Node executor: delay execute, and the player's Abort of a running executor. MechJeb's
            // own aborts (node done or deleted) run in the physics step and pass straight through.
            Patch(harmony, "MuMech.MechJebModuleNodeExecutor:ExecuteOneNode",
                  prefix: H(typeof(NodeExecutorBridge), nameof(NodeExecutorBridge.ExecuteOneNodePrefix)));
            Patch(harmony, "MuMech.MechJebModuleNodeExecutor:ExecuteAllNodes",
                  prefix: H(typeof(NodeExecutorBridge), nameof(NodeExecutorBridge.ExecuteAllNodesPrefix)));
            Patch(harmony, "MuMech.MechJebModuleNodeExecutor:Abort",
                  prefix: H(typeof(NodeExecutorBridge), nameof(NodeExecutorBridge.AbortPrefix)));

            // Landing autopilot: delay landing, and the player's stop of a running landing.
            // MechJeb's own stop at touchdown runs in the physics step and passes straight through.
            Patch(harmony, "MuMech.MechJebModuleLandingAutopilot:LandAtPositionTarget",
                  prefix: H(typeof(LandingBridge), nameof(LandingBridge.LandAtPositionTargetPrefix)));
            Patch(harmony, "MuMech.MechJebModuleLandingAutopilot:LandUntargeted",
                  prefix: H(typeof(LandingBridge), nameof(LandingBridge.LandUntargetedPrefix)));
            Patch(harmony, "MuMech.MechJebModuleLandingAutopilot:StopLanding",
                  prefix: H(typeof(LandingBridge), nameof(LandingBridge.StopLandingPrefix)));

            // Commands that run other patched commands internally: the whole thing is one
            // command (or no command at all), so its sub-calls must not be delayed separately.
            //   - Translatron PANIC stops other autopilots (SmartASS.Engage(OFF), StopLanding, …).
            //     PANIC itself isn't delayed yet (see docs/MECHJEB_COVERAGE.md).
            //   - SmartASS.OnLoad re-engages the saved target when the vessel loads.
            // Physics-step callers (running autopilots, kOS) are excluded by
            // BridgeCore.IsPlayerCommand instead.
            var bypassPrefix    = H(typeof(BridgeCore), nameof(BridgeCore.BypassPrefix));
            var bypassFinalizer = H(typeof(BridgeCore), nameof(BridgeCore.BypassFinalizer));
            Patch(harmony, "MuMech.MechJebModuleTranslatron:PanicSwitch",
                  prefix: bypassPrefix, finalizer: bypassFinalizer);
            Patch(harmony, "MuMech.MechJebModuleSmartASS:OnLoad",
                  prefix: bypassPrefix, finalizer: bypassFinalizer);

            // MechJeb KSPActions (SmartASS modes, land somewhere, PANIC, …) bound to an action
            // group fire when LightLag runs the delayed action group. LightLag says so while it
            // runs a queued command (LightLagLink.RunningCommand), so BridgeCore.IsPlayerCommand
            // doesn't queue them a second time; no patch is needed here.

            // Generic seam: autopilots engaged/disengaged via their Users pool (UserPoolBridge
            // allowlist: Rendezvous, Docking, Ascent). Declared-method lookup with exact parameters,
            // because UserPool's Add/Remove/Clear hide List<object>'s.
            Patch(harmony, AccessTools.DeclaredMethod(typeof(MuMech.UserPool), "Add", new[] { typeof(object) }),
                  "MuMech.UserPool:Add", prefix: H(typeof(UserPoolBridge), nameof(UserPoolBridge.AddPrefix)));
            Patch(harmony, AccessTools.DeclaredMethod(typeof(MuMech.UserPool), "Remove", new[] { typeof(object) }),
                  "MuMech.UserPool:Remove", prefix: H(typeof(UserPoolBridge), nameof(UserPoolBridge.RemovePrefix)));
            Patch(harmony, AccessTools.DeclaredMethod(typeof(MuMech.UserPool), "Clear", Type.EmptyTypes),
                  "MuMech.UserPool:Clear", prefix: H(typeof(UserPoolBridge), nameof(UserPoolBridge.ClearPrefix)));

            // Hoverslam autopilot (2.16+): its window sets Enabled directly. The prefix on the shared
            // ComputerModule.Enabled setter returns at once for every other module. Its internal
            // stops are the touchdown (physics step) and Translatron PANIC (Users.Clear, in Bypass).
            Patch(harmony, AccessTools.PropertySetter(typeof(MuMech.ComputerModule), "Enabled"),
                  "MuMech.ComputerModule:set_Enabled", prefix: H(typeof(HoverslamBridge), nameof(HoverslamBridge.EnabledPrefix)));

            // Internal stop paths that can run outside the physics step: their Users.Clear/Remove,
            // Abort and StopLanding calls are on-board, never a player command.
            // Names differ between MechJeb versions; missing ones are logged and skipped.
            foreach (string stop in new[]
                     {
                         "MuMech.MechJebModuleDockingAutopilot:EndDocking",       // docked / target lost
                         "MuMech.MechJebModuleDockingAutopilot:OnPartCouple",     // docking event
                         "MuMech.MechJebModuleRendezvousAutopilot:Finish",        // dev
                         "MuMech.AutopilotModule:StopAfterStepFailures",          // dev
                         "MuMech.MechJebCore:ReloadAllComputerModules",           // settings reload
                         "MuMech.MechJebModuleDockingGuidance:OnModuleDisabled",  // 2.15.x: window closed
                         // dev: Abort (timed launch) disengages the ascent AP with the countdown.
                         // Instant, like the other aborts (plan doc §8, cancellation delay).
                         "MuMech.MechJebModuleAscentMenu:AbortTimedLaunch",
                         // Switching ascent type turns off the other type's autopilot. Dev does it
                         // with Users.Clear(); 2.15.x sets Enabled directly, so there the wrapper
                         // changes nothing.
                         "MuMech.MechJebModuleAscentSettings:DisableAscentModules",
                         // An ascent autopilot turning off aborts the circularization node it placed.
                         "MuMech.MechJebModuleAscentBaseAutopilot:OnModuleDisabled",   // 2.15.x
                         "MuMech.MechJebModuleAscentClassicAutopilot:OnModuleDisabled", // dev
                         // dev: PANIC's helper that stops the landing AP and node executor.
                         "MuMech.MechJebModuleTranslatron:StopOtherAutopilots",
                     })
                Patch(harmony, stop, prefix: bypassPrefix, finalizer: bypassFinalizer);

            Debug.Log($"[LightLagMechJeb] Initialised; LightLag {(LightLagLink.Available ? "found" : "not found")}.");
        }

        private static HarmonyMethod H(Type t, string methodName) =>
            new HarmonyMethod(t, methodName);

        private static void Patch(Harmony harmony, string target,
            HarmonyMethod prefix = null, HarmonyMethod postfix = null, HarmonyMethod finalizer = null)
        {
            MethodBase method;
            try { method = AccessTools.Method(target); }
            catch (Exception e)
            {
                Debug.LogError($"[LightLagMechJeb] failed to resolve {target} (skipped): {e.Message}");
                return;
            }
            // Inherited only: this MechJeb's type doesn't declare it (a 2.15.x-only override, say),
            // so there's nothing of that type's own to patch.
            if (method != null && method.DeclaringType != method.ReflectedType) method = null;
            Patch(harmony, method, target, prefix, postfix, finalizer);
        }

        private static void Patch(Harmony harmony, MethodBase method, string target,
            HarmonyMethod prefix = null, HarmonyMethod postfix = null, HarmonyMethod finalizer = null)
        {
            try
            {
                if (method == null)
                {
                    Debug.LogWarning($"[LightLagMechJeb] patch target not in this MechJeb (skipped): {target}");
                    return;
                }
                harmony.Patch(method, prefix: prefix, postfix: postfix, finalizer: finalizer);
                Debug.Log($"[LightLagMechJeb] patched {target}");
            }
            catch (Exception e)
            {
                Debug.LogError($"[LightLagMechJeb] failed to patch {target} (skipped): {e.Message}");
            }
        }
    }
}
