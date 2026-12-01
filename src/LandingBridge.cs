using System;
using System.Collections.Generic;
using MuMech;
using UnityEngine;

namespace LightLagMechJeb
{
    /// <summary>
    /// Route MechJeb's landing autopilot commands through LightLag's command queue (see <see cref="LightLagLink"/>).
    ///
    /// Patched from <see cref="BridgeAddon"/>:
    ///   - LandAtPositionTargetPrefix → prefix on MechJebModuleLandingAutopilot.LandAtPositionTarget
    ///   - LandUntargetedPrefix       → prefix on MechJebModuleLandingAutopilot.LandUntargeted
    ///   - StopLandingPrefix          → prefix on MechJebModuleLandingAutopilot.StopLanding
    ///
    /// A landing command stays in LightLag's Executing list while the autopilot runs
    /// (<see cref="IsActive"/>); its Stop button stops it after the delay (<see cref="Stop"/>).
    /// The player's own Stop (MechJeb's Abort autoland) is delayed too, when the autopilot is
    /// running. MechJeb's on-board stops (touchdown) run in the physics step and aren't.
    /// </summary>
    public static class LandingBridge
    {
        private const string Executor = "MechJeb (Landing Autopilot)";

        private const string Slot = "Landing";

        // Stops in LightLag's queue per landing autopilot.
        private static readonly InFlightSet<ComputerModule> _stops = new InFlightSet<ComputerModule>(null);

        private enum LandMode { AT_TARGET, UNTARGETED }

        private sealed class Pending
        {
            internal MechJebModuleLandingAutopilot Instance;
            internal LandMode Mode;
        }

        private static readonly Dictionary<string, Pending> _pending =
            new Dictionary<string, Pending>();

        // ---- Harmony hooks -------------------------------------------------

        internal static bool LandAtPositionTargetPrefix(MechJebModuleLandingAutopilot __instance, object controller)
            => OnLand(__instance, LandMode.AT_TARGET);

        internal static bool LandUntargetedPrefix(MechJebModuleLandingAutopilot __instance, object controller)
            => OnLand(__instance, LandMode.UNTARGETED);

        internal static bool StopLandingPrefix(MechJebModuleLandingAutopilot __instance)
            => BridgeCore.InterceptStop(__instance, "Landing Stop", "Landing: Stop", Executor,
                                        typeof(LandingBridge), nameof(RunStop), _stops);

        // ---- command interception ------------------------------------------

        private static bool OnLand(MechJebModuleLandingAutopilot instance, LandMode mode)
        {
            try
            {
                if (!BridgeCore.IsPlayerCommand($"Landing {mode}")) return true;

                Vessel vessel = FlightGlobals.ActiveVessel;
                if (vessel == null || !BridgeCore.NeedsDelay(vessel)) return true;

                double delay = BridgeCore.SafeDelay(vessel.id);
                if (!BridgeCore.IsConnected(delay))
                {
                    BridgeCore.Message($"Landing AP: {ModeLabel(mode)} — no connection, command not sent");
                    Debug.Log($"[LightLagMechJeb] No connection (delay={delay}); Landing '{mode}' not sent.");
                    return false;
                }

                string token = Guid.NewGuid().ToString("N");
                _pending[token] = new Pending { Instance = instance, Mode = mode };

                if (BridgeCore.Queue(vessel.id, token, BuildCommandNode(token, mode, vessel.id)))
                {
                    if (delay >= 0.1)
                        BridgeCore.Message($"Landing AP: {ModeLabel(mode)} queued · signal delay {delay:F1}s");
                    Debug.Log($"[LightLagMechJeb] SCHED Landing {mode} delay={delay:F2}s token={BridgeCore.Short(token)}");
                    return false;
                }

                _pending.Remove(token);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError("[LightLagMechJeb] Landing OnLand error, running locally: " + e);
                return true;
            }
        }

        // ---- arrival callback (LightLag calls it by reflection) ------------

        public static void Run(ConfigNode data)
        {
            try
            {
                string token   = data?.GetValue("Token");
                string modeStr = data?.GetValue("LAMode");

                MechJebModuleLandingAutopilot landing;
                LandMode mode;

                if (token != null && _pending.TryGetValue(token, out Pending p))
                {
                    _pending.Remove(token);
                    mode    = p.Mode;
                    landing = BridgeCore.ResolveModule(p.Instance, out string reason);
                    if (reason != null && landing != null)
                        Debug.Log($"[LightLagMechJeb] Landing EXEC using fresh instance ({reason}) mode={mode} token={BridgeCore.Short(token)}");
                }
                else
                {
                    if (modeStr == null)
                    {
                        Debug.LogWarning($"[LightLagMechJeb] Landing EXEC ?? token={BridgeCore.Short(token)} — no fallback data; skipping");
                        return;
                    }
                    mode    = (LandMode)Enum.Parse(typeof(LandMode), modeStr);
                    landing = BridgeCore.ResolveModule<MechJebModuleLandingAutopilot>(null, out _);
                }

                if (landing == null)
                {
                    Debug.LogWarning($"[LightLagMechJeb] Landing EXEC ?? {mode} token={BridgeCore.Short(token)} — no LandingAutopilot on active vessel; skipping");
                    return;
                }

                BridgeCore.Bypass = true;
                try
                {
                    switch (mode)
                    {
                        case LandMode.AT_TARGET:
                            landing.LandAtPositionTarget(typeof(LandingBridge));
                            break;
                        case LandMode.UNTARGETED:
                            landing.LandUntargeted(typeof(LandingBridge));
                            break;
                    }
                }
                finally { BridgeCore.Bypass = false; }
                BridgeCore.MarkLatest(landing.Vessel.id, Slot, token);

                Debug.Log($"[LightLagMechJeb] Landing EXEC {mode} token={BridgeCore.Short(token)} | {BridgeCore.StateAtExec()}");
            }
            catch (Exception e)
            {
                Debug.LogError("[LightLagMechJeb] LandingBridge.Run error: " + e);
            }
        }

        /// <summary>LightLag's Executing list: the landing this command started is still flying.</summary>
        public static bool IsActive(ConfigNode data) =>
            BridgeCore.Active(data, Slot, core => core.GetComputerModule<MechJebModuleLandingAutopilot>()?.Enabled ?? false);

        /// <summary>The Executing row's Stop, arrived: stop the landing autopilot.</summary>
        public static void Stop(ConfigNode data) =>
            BridgeCore.Stop(data, "Landing", core => core.GetComputerModule<MechJebModuleLandingAutopilot>()?.StopLanding());

        /// <summary>The player's Stop, arrived.</summary>
        public static void RunStop(ConfigNode data) =>
            BridgeCore.RunStop(data, "Landing Stop", _stops, core => core.GetComputerModule<MechJebModuleLandingAutopilot>()?.StopLanding());

        // ---- helpers -------------------------------------------------------

        private static ConfigNode BuildCommandNode(string token, LandMode mode, Guid vesselId)
        {
            ConfigNode node = BridgeCore.BuildBaseNode(
                token, Executor,
                runType:    typeof(LandingBridge),
                runMethod:  nameof(Run),
                queueLabel: $"Landing: {ModeLabel(mode)}");
            node.AddValue("LAMode", mode.ToString());
            BridgeCore.AddLasting(node, typeof(LandingBridge), vesselId, nameof(IsActive), nameof(Stop));
            return node;
        }

        private static string ModeLabel(LandMode mode)
        {
            switch (mode)
            {
                case LandMode.AT_TARGET:  return "Land at target";
                case LandMode.UNTARGETED: return "Land somewhere";
                default:                  return mode.ToString();
            }
        }
    }
}
