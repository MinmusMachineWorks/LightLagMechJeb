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
    /// StopLanding is deliberately not patched (see below).
    /// </summary>
    public static class LandingBridge
    {
        private const string Executor = "MechJeb (Landing Autopilot)";

        // StopLanding() is not patched: MechJeb calls it internally at touchdown, so
        // intercepting it would queue a Stop after the vessel has already landed.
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

                if (BridgeCore.Queue(vessel.id, token, BuildCommandNode(token, mode)))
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

                Debug.Log($"[LightLagMechJeb] Landing EXEC {mode} token={BridgeCore.Short(token)} | {BridgeCore.StateAtExec()}");
            }
            catch (Exception e)
            {
                Debug.LogError("[LightLagMechJeb] LandingBridge.Run error: " + e);
            }
        }

        // ---- helpers -------------------------------------------------------

        private static ConfigNode BuildCommandNode(string token, LandMode mode)
        {
            ConfigNode node = BridgeCore.BuildBaseNode(
                token, Executor,
                runType:    typeof(LandingBridge),
                runMethod:  nameof(Run),
                queueLabel: $"Landing → {ModeLabel(mode)}");
            node.AddValue("LAMode", mode.ToString());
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
