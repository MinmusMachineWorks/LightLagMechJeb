using System;
using System.Collections.Generic;
using MuMech;
using UnityEngine;

namespace LightLagMechJeb
{
    /// <summary>
    /// Route MechJeb's SmartASS attitude command through LightLag's command queue (see <see cref="LightLagLink"/>).
    ///
    /// Model: MechJeb is a computer *on board* the vessel. Pressing a SmartASS button is a
    /// *command* that must travel at light speed; the attitude-hold loop it starts runs
    /// locally and instantly. Engage() latches the target attitude into Core.Attitude, so
    /// delaying Engage() correctly delays the actual manoeuvre. `target` is display-only.
    ///
    /// Patched from <see cref="BridgeAddon"/>:
    ///   - EngagePrefix  → prefix  on MechJebModuleSmartASS.Engage
    ///   - TrackPostfix  → postfix on MechJebCore.FixedUpdate
    ///
    /// An attitude hold that has already arrived keeps flying through a lost link: LightLag
    /// lets an on-board autopilot's output reach the vessel. A mode other than OFF stays in
    /// LightLag's Executing list while SmartASS holds it (<see cref="IsActive"/>); its Stop button
    /// switches SmartASS off after the delay (<see cref="Stop"/>).
    /// </summary>
    public static class SmartAssBridge
    {
        private const string Executor = "MechJeb (SmartASS)";
        private const string Slot = "SmartASS";

        // ---- seam-specific state -------------------------------------------

        private sealed class Pending
        {
            internal MechJebModuleSmartASS Instance;
            internal MechJebModuleSmartASS.Target Target;
            internal bool ResetPID;
        }

        private static readonly Dictionary<string, Pending> _pending =
            new Dictionary<string, Pending>();

        // The mode each SmartASS instance is actually holding (drives the button highlight).
        private static readonly Dictionary<MechJebModuleSmartASS, MechJebModuleSmartASS.Target> _committed =
            new Dictionary<MechJebModuleSmartASS, MechJebModuleSmartASS.Target>();

        // Commands in LightLag's queue per SmartASS. A command LightLag drops without running it (e.g.
        // cancelled in the queue window) is forgotten here and in _pending.
        private static readonly InFlightSet<MechJebModuleSmartASS> _inFlight =
            new InFlightSet<MechJebModuleSmartASS>(token => _pending.Remove(token));

        // ---- Harmony hooks (names referenced as strings from BridgeAddon) --

        internal static bool EngagePrefix(MechJebModuleSmartASS __instance, bool resetPID)
            => OnEngage(__instance, resetPID);

        // Tracks the actual committed mode every physics step, but only while no command is in
        // flight (so the highlight stays frozen on the old mode while a command is travelling).
        // Hooked on the core, not on the module's OnFixedUpdate: MechJeb runs a module's
        // OnFixedUpdate only while it's Enabled, and SmartASS is a window (Enabled = window open).
        internal static void TrackPostfix(MechJebCore __instance)
        {
            MechJebModuleSmartASS sass = __instance.GetComputerModule<MechJebModuleSmartASS>();
            if (sass != null && !_inFlight.Has(sass))
                _committed[sass] = sass.target;
        }

        // ---- command interception ------------------------------------------

        private static bool OnEngage(MechJebModuleSmartASS instance, bool resetPID)
        {
            try
            {
                if (!BridgeCore.IsPlayerCommand("SmartASS Engage")) return true;

                Vessel vessel = FlightGlobals.ActiveVessel;
                if (vessel == null || !BridgeCore.NeedsDelay(vessel)) return true;

                MechJebModuleSmartASS.Target requested = instance.target;
                MechJebModuleSmartASS.Target committed =
                    _committed.TryGetValue(instance, out var c) ? c : requested;

                double delay = BridgeCore.SafeDelay(vessel.id);
                if (!BridgeCore.IsConnected(delay))
                {
                    RevertHighlight(instance, committed);
                    BridgeCore.Message($"SmartASS: {requested} — no connection, command not sent");
                    Debug.Log($"[LightLagMechJeb] No connection (delay={delay}); SmartASS '{requested}' not sent.");
                    return false;
                }

                string token = Guid.NewGuid().ToString("N");
                _pending[token] = new Pending { Instance = instance, Target = requested, ResetPID = resetPID };

                if (BridgeCore.Queue(vessel.id, token, BuildCommandNode(token, requested, resetPID, vessel.id)))
                {
                    _inFlight.Add(instance, vessel.id, token);
                    RevertHighlight(instance, committed);
                    if (delay >= 0.1)
                        BridgeCore.Message($"SmartASS: {requested} queued · signal delay {delay:F1}s");
                    Debug.Log($"[LightLagMechJeb] SCHED {requested} delay={delay:F2}s token={BridgeCore.Short(token)}" +
                              $" | pending={_pending.Count}: {PendingStack()}");
                    return false;
                }

                // LightLag refused (e.g. not the active vessel) — run locally rather than drop.
                _pending.Remove(token);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError("[LightLagMechJeb] OnEngage error, running command locally: " + e);
                return true;
            }
        }

        // ---- arrival callback (LightLag calls it by reflection) ------------

        /// <summary>
        /// Called by LightLag (by reflection, from the command node's ReflectionType and
        /// ReflectionPopMethod) once the command has crossed the signal delay. Must be public static.
        /// </summary>
        public static void Run(ConfigNode data)
        {
            try
            {
                string token = data?.GetValue("Token");

                MechJebModuleSmartASS sass;
                MechJebModuleSmartASS.Target target;
                bool resetPID;
                bool reconstructed;

                if (token != null && _pending.TryGetValue(token, out Pending p))
                {
                    _pending.Remove(token);
                    target    = p.Target;
                    resetPID  = p.ResetPID;
                    sass      = BridgeCore.ResolveModule(p.Instance, out string reason);
                    reconstructed = reason != null;
                    if (reconstructed && sass != null)
                        Debug.Log($"[LightLagMechJeb] EXEC using fresh SmartASS ({reason}) for {target} token={BridgeCore.Short(token)}");
                }
                else
                {
                    // _pending lost (shouldn't normally happen) — reconstruct from persisted node.
                    string targetStr = data?.GetValue("SATarget");
                    string resetStr  = data?.GetValue("SAResetPID");
                    if (targetStr == null || resetStr == null)
                    {
                        Debug.LogWarning($"[LightLagMechJeb] EXEC ?? token={BridgeCore.Short(token)} — not in pending and no fallback data; skipping");
                        return;
                    }
                    sass          = BridgeCore.ResolveModule<MechJebModuleSmartASS>(null, out _);
                    target        = (MechJebModuleSmartASS.Target)int.Parse(targetStr);
                    resetPID      = bool.Parse(resetStr);
                    reconstructed = true;
                }

                if (sass == null)
                {
                    Debug.LogWarning($"[LightLagMechJeb] EXEC ?? {target} token={BridgeCore.Short(token)} — no SmartASS on active vessel; skipping");
                    return;
                }

                sass.target      = target;
                _committed[sass] = target;
                BridgeCore.Bypass = true;
                try { sass.Engage(resetPID); }
                finally { BridgeCore.Bypass = false; }
                _inFlight.Remove(token);
                BridgeCore.MarkLatest(sass.Vessel.id, Slot, token);

                string src = reconstructed ? " (reconstructed)" : "";
                bool attEnabled = sass.Core?.Attitude?.Enabled ?? false;
                int  attUsers   = sass.Core?.Attitude?.Users?.Count ?? -1;
                bool sassIsUser = sass.Core?.Attitude?.Users?.Contains(sass) ?? false;
                Debug.Log($"[LightLagMechJeb] EXEC{src} {target} token={BridgeCore.Short(token)}" +
                          $" | {BridgeCore.StateAtExec()} | pending={_pending.Count}: {PendingStack()}" +
                          $" | attCtrl enabled={attEnabled} users={attUsers} sassIsUser={sassIsUser}");
            }
            catch (Exception e)
            {
                Debug.LogError("[LightLagMechJeb] Run error: " + e);
            }
        }

        /// <summary>LightLag's Executing list: SmartASS still holds the mode this command set.</summary>
        public static bool IsActive(ConfigNode data)
        {
            string targetStr = data?.GetValue("SATarget");
            if (targetStr == null) return false;
            var target = (MechJebModuleSmartASS.Target)int.Parse(targetStr);
            return BridgeCore.Active(data, Slot, core => core.GetComputerModule<MechJebModuleSmartASS>()?.target == target);
        }

        /// <summary>The Executing row's Stop, arrived: switch SmartASS off.</summary>
        public static void Stop(ConfigNode data) =>
            BridgeCore.Stop(data, "SmartASS OFF", core =>
            {
                MechJebModuleSmartASS sass = core.GetComputerModule<MechJebModuleSmartASS>();
                if (sass == null) return;
                sass.target = MechJebModuleSmartASS.Target.OFF;
                _committed[sass] = sass.target;
                sass.Engage();
            });

        // ---- helpers -------------------------------------------------------

        private static void RevertHighlight(MechJebModuleSmartASS instance, MechJebModuleSmartASS.Target committed)
        {
            if (_committed.ContainsKey(instance)) instance.target = committed;
        }

        private static ConfigNode BuildCommandNode(string token,
                                                    MechJebModuleSmartASS.Target target, bool resetPID, Guid vesselId)
        {
            ConfigNode node = BridgeCore.BuildBaseNode(
                token, Executor,
                runType:    typeof(SmartAssBridge),
                runMethod:  nameof(Run),
                queueLabel: $"SmartASS: {target}");
            // Persisted payload — enough to reconstruct the action after a reload.
            node.AddValue("SATarget",   (int)target);
            node.AddValue("SAResetPID", resetPID.ToString());
            if (target != MechJebModuleSmartASS.Target.OFF)
                BridgeCore.AddLasting(node, typeof(SmartAssBridge), vesselId, nameof(IsActive), nameof(Stop));
            return node;
        }

        private static string PendingStack()
        {
            if (_pending.Count == 0) return "(empty)";
            var sb = new System.Text.StringBuilder();
            foreach (var kv in _pending)
            {
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(kv.Value.Target).Append('#').Append(BridgeCore.Short(kv.Key));
            }
            return sb.ToString();
        }
    }
}
