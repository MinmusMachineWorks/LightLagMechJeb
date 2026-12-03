using System;
using System.Collections.Generic;
using MuMech;
using UnityEngine;

namespace LightLagMechJeb
{
    /// <summary>
    /// Seam: delays engaging and disengaging MechJeb's Hoverslam autopilot (MechJeb 2.16+).
    ///
    /// The Hoverslam window's Engage and Disengage buttons set
    /// <c>MechJebModuleHoverslamAutopilot.Enabled</c> directly, not through its <c>Users</c> pool, so
    /// <see cref="UserPoolBridge"/> doesn't see them. This patches the <see cref="ComputerModule"/>
    /// <c>Enabled</c> setter and acts only for the Hoverslam autopilot (matched by type name: CI builds
    /// against MechJeb 2.15.x, which has no Hoverslam, and there the seam never matches).
    ///
    /// Delayed: a player's change of the autopilot's Enabled state (<see cref="BridgeCore.IsPlayerCommand"/>).
    /// Not delayed: the autopilot turning itself off at touchdown (physics step), Translatron PANIC
    /// (<c>Users.Clear()</c>, wrapped in Bypass), and the window's display switches: "Show prediction"
    /// (the on-board simulation) and "Map landing prediction" (the map marker) are information, and
    /// warp is the player's time control. The autopilot's settings (touchdown speed, ignition lead,
    /// hold upright, autostage) are field edits and aren't delayed, like the other autopilots' settings
    /// (docs/MECHJEB_COVERAGE.md, ⚠️ setpoint).
    ///
    /// Until the command arrives the autopilot stays as it was, so the window keeps showing the button
    /// that was clicked; a second click while one is in LightLag's queue is swallowed. An engage stays
    /// in LightLag's Executing list while the autopilot is engaged (<see cref="IsActive"/>); its Stop
    /// button disengages it after the delay (<see cref="Stop"/>).
    ///
    /// Patched from <see cref="BridgeAddon"/>:
    ///   - EnabledPrefix → prefix on ComputerModule.set_Enabled(bool)
    /// </summary>
    public static class HoverslamBridge
    {
        internal const string AutopilotTypeName = "MechJebModuleHoverslamAutopilot";
        private const string Label = "Hoverslam AP";
        private const string Slot = "Hoverslam";

        private sealed class Pending
        {
            internal ComputerModule Module;
            internal bool Value;
        }

        private static readonly Dictionary<string, Pending> _pending = new Dictionary<string, Pending>();

        // (module, requested state) with a command in LightLag's queue.
        private static readonly InFlightSet<(ComputerModule, bool)> _inFlight =
            new InFlightSet<(ComputerModule, bool)>(token => _pending.Remove(token));

        private static readonly Dictionary<(ComputerModule, bool), float> _lastRefusal =
            new Dictionary<(ComputerModule, bool), float>();

        // ---- Harmony hook --------------------------------------------------

        // Runs for every module's Enabled setter: returns at once unless it's the Hoverslam autopilot
        // changing state.
        internal static bool EnabledPrefix(ComputerModule __instance, bool value)
        {
            if (BridgeCore.Bypass || __instance == null || value == __instance.Enabled) return true;
            if (__instance.GetType().Name != AutopilotTypeName) return true;
            return Intercept(__instance, value);
        }

        // ---- command interception ------------------------------------------

        private static bool Intercept(ComputerModule module, bool value)
        {
            try
            {
                string verb = value ? "engage" : "disengage";
                if (!BridgeCore.IsPlayerCommand($"{Label} {verb}")) return true;

                Vessel vessel = FlightGlobals.ActiveVessel;
                if (vessel == null || module.Vessel != vessel || !BridgeCore.NeedsDelay(vessel)) return true;

                var key = (module, value);
                if (_inFlight.Has(key)) return false; // already on its way

                double delay = BridgeCore.SafeDelay(vessel.id);
                if (!BridgeCore.IsConnected(delay))
                {
                    if (!_lastRefusal.TryGetValue(key, out float t) || Time.unscaledTime - t > 4f)
                    {
                        _lastRefusal[key] = Time.unscaledTime;
                        BridgeCore.Message($"{Label}: {verb} — no connection, command not sent");
                        Debug.Log($"[LightLagMechJeb] No connection (delay={delay}); {Label} {verb} not sent.");
                    }
                    return false;
                }

                string token = Guid.NewGuid().ToString("N");
                _pending[token] = new Pending { Module = module, Value = value };

                if (BridgeCore.Queue(vessel.id, token, BuildCommandNode(token, value, verb, vessel.id)))
                {
                    _inFlight.Add(key, vessel.id, token);
                    if (delay >= 0.1)
                        BridgeCore.Message($"{Label}: {verb} queued · signal delay {delay:F1}s");
                    Debug.Log($"[LightLagMechJeb] SCHED {Label} {verb} delay={delay:F2}s token={BridgeCore.Short(token)}");
                    return false;
                }

                _pending.Remove(token);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError("[LightLagMechJeb] Hoverslam intercept error, running locally: " + e);
                return true;
            }
        }

        // ---- arrival callback (LightLag calls it by reflection) ------------

        public static void Run(ConfigNode data)
        {
            try
            {
                string token = data?.GetValue("Token");
                _inFlight.Remove(token);

                ComputerModule module = null;
                bool value;
                if (token != null && _pending.TryGetValue(token, out Pending p))
                {
                    _pending.Remove(token);
                    value = p.Value;
                    if (p.Module != null && p.Module.Vessel == FlightGlobals.ActiveVessel) module = p.Module;
                }
                else if (!bool.TryParse(data?.GetValue("HSEnabled"), out value))
                {
                    Debug.LogWarning($"[LightLagMechJeb] Hoverslam EXEC ?? token={BridgeCore.Short(token)} — no fallback data; skipping");
                    return;
                }

                // Live reference gone (reload / vessel rebuilt): resolve by type name.
                if (module == null)
                    module = FlightGlobals.ActiveVessel?.GetMasterMechJeb()?.GetComputerModule(AutopilotTypeName);
                if (module == null)
                {
                    Debug.LogWarning($"[LightLagMechJeb] Hoverslam EXEC ?? token={BridgeCore.Short(token)} — autopilot not found on active vessel; skipping");
                    return;
                }

                BridgeCore.Bypass = true;
                try { module.Enabled = value; }
                finally { BridgeCore.Bypass = false; }
                BridgeCore.MarkLatest(module.Vessel.id, Slot, token);

                Debug.Log($"[LightLagMechJeb] EXEC {AutopilotTypeName} {(value ? "engage" : "disengage")} token={BridgeCore.Short(token)}" +
                          $" enabled={module.Enabled} | {BridgeCore.StateAtExec()}");
            }
            catch (Exception e)
            {
                Debug.LogError("[LightLagMechJeb] HoverslamBridge.Run error: " + e);
            }
        }

        /// <summary>LightLag's Executing list: the autopilot this engage command started is still engaged.</summary>
        public static bool IsActive(ConfigNode data) =>
            BridgeCore.Active(data, Slot, core => core.GetComputerModule(AutopilotTypeName)?.Enabled ?? false);

        /// <summary>The Executing row's Stop, arrived: disengage the autopilot.</summary>
        public static void Stop(ConfigNode data) =>
            BridgeCore.Stop(data, $"{AutopilotTypeName} disengage", core =>
            {
                ComputerModule ap = core.GetComputerModule(AutopilotTypeName);
                if (ap != null) ap.Enabled = false;
            });

        // ---- helpers -------------------------------------------------------

        private static ConfigNode BuildCommandNode(string token, bool value, string verb, Guid vesselId)
        {
            ConfigNode node = BridgeCore.BuildBaseNode(
                token, $"MechJeb ({Label})",
                runType:    typeof(HoverslamBridge),
                runMethod:  nameof(Run),
                queueLabel: $"{Label}: {verb}");
            // Persisted payload: the requested state; the module is found by type name after a reload.
            node.AddValue("HSEnabled", value.ToString());
            if (value)
                BridgeCore.AddLasting(node, typeof(HoverslamBridge), vesselId, nameof(IsActive), nameof(Stop));
            return node;
        }
    }
}
