using System;
using System.Collections.Generic;
using MuMech;
using UnityEngine;

namespace LightLagMechJeb
{
    /// <summary>
    /// Shared plumbing for all command-delay seams. Each seam (SmartAssBridge, LandingBridge,
    /// etc.) is its own public static class (required by Harmony, and by LightLag, which calls its
    /// <c>Run</c> by reflection), but calls into here for everything that isn't seam-specific.
    /// </summary>
    internal static class BridgeCore
    {
        // ---- bypass guard ---------------------------------------------------
        // Set to true only while a seam is re-invoking the real MechJeb method after the
        // signal delay, so the Harmony prefix lets that call through without re-queuing it.
        // [ThreadStatic] because Unity can call flight-control callbacks off the main thread
        // in some versions; the flag must not bleed across threads.
        // Also set while a player command that fans out into other commands runs (e.g. Translatron
        // PANIC calling SmartASS.Engage / StopLanding), so its sub-steps aren't delayed separately.
        [ThreadStatic] internal static bool Bypass;

        // ---- player-command detection ---------------------------------------
        // The patched methods are also called by MechJeb itself: running autopilots call
        // ExecuteAllNodes (Rendezvous), ExecuteOneNode (Ascent circularisation), SmartASS.Engage
        // (Hoverslam), LandUntargeted (Translatron PANIC); kOS scripts call them too. Those are
        // on-board actions and must not be delayed.
        //
        // They all run inside the physics step (ComputerModule.Drive / OnFixedUpdate, kOS's CPU
        // tick), while a player's click arrives from the UI: IMGUI OnGUI in MechJeb 2.15.x, uGUI
        // events in Update on MechJeb dev. So "inside FixedUpdate" = internal. This is more robust
        // than checking the `controller` argument, which is a DisplayModule for Translatron in
        // 2.15.4 and doesn't exist on SmartASS.Engage.
        //
        // A command LightLag runs on board (an action group bound to a MechJeb action) also isn't
        // the player's: LightLag runs them in the physics step and says so
        // (LightLagLink.RunningCommand).
        internal static bool IsPlayerCommand(string what)
        {
            if (Bypass) return false;
            if (LightLagLink.RunningCommand)
            {
                Debug.Log($"[LightLagMechJeb] {what}: run by LightLag's queue, not delayed");
                return false;
            }
            if (Time.inFixedTimeStep)
            {
                Debug.Log($"[LightLagMechJeb] {what}: internal call (physics step), not delayed");
                return false;
            }
            return true;
        }

        // Harmony prefix/finalizer pair that sets Bypass for the duration of a wrapped method
        // (restoring the previous value, so it nests safely inside a seam's Run, which sets Bypass too).
        internal static void BypassPrefix(out bool __state)
        {
            __state = Bypass;
            Bypass  = true;
        }

        internal static Exception BypassFinalizer(Exception __exception, bool __state)
        {
            Bypass = __state;
            return __exception;
        }

        // ---- delay helpers (through LightLagLink) -----------------------------

        // True when delay is a real, finite, sane value (LightLag has a route and will accept the
        // command). Infinity/NaN/absurd values mean no connection.
        internal static bool IsConnected(double delay) =>
            !double.IsNaN(delay) && !double.IsInfinity(delay) && delay >= 0.0 && delay < 1.0e6;

        internal static double SafeDelay(Guid id)
        {
            try { return LightLagLink.Delay(id); }
            catch { return double.PositiveInfinity; }
        }

        // True when this command should be delayed: LightLag is installed and delays commands to
        // this vessel (LightLagAPI.Applies: delay on, no local control). Callers still need to
        // check IsConnected(SafeDelay(...)) before queuing, because no connection is a different
        // condition (command refused, not just delayed).
        internal static bool NeedsDelay(Vessel vessel) => LightLagLink.Applies(vessel);

        /// <summary>Queues a seam's command with LightLag; false if it refused.</summary>
        internal static bool Queue(Guid vesselId, string token, ConfigNode node) =>
            LightLagLink.Queue(vesselId, token, node);

        /// <summary>
        /// True if LightLag still holds the command with this token. LightLag can drop one without
        /// telling the seam (its Abort; see InFlightSet).
        /// </summary>
        internal static bool IsQueued(Guid vesselId, string token) =>
            LightLagLink.IsQueued(vesselId, token);

        // ---- module resolution ---------------------------------------------
        // Each seam caches the MechJeb module instance in its Pending object. After a
        // quickload, KSP rebuilds the vessel, leaving the old instance alive but belonging
        // to the replaced vessel — Unity's null check doesn't catch that. This method
        // validates ownership and falls back to a fresh lookup if needed.
        //
        // Returns null if the module can't be found on the active vessel.
        // Sets fallbackReason to a short description when the fallback was needed, else null.
        internal static T ResolveModule<T>(T cached, out string fallbackReason)
            where T : ComputerModule
        {
            fallbackReason = null;
            if (cached != null && cached.Vessel == FlightGlobals.ActiveVessel)
                return cached;

            fallbackReason = cached == null ? "destroyed" : "wrong vessel";
            return FlightGlobals.ActiveVessel
                       ?.GetMasterMechJeb()
                       ?.GetComputerModule<T>();
        }

        // ---- ConfigNode builder --------------------------------------------
        // The command node LightLagAPI.QueueCommand takes: LightLag calls
        // ReflectionType.ReflectionPopMethod(ConfigNode) with a copy of it when it runs, and shows
        // QueueLabel in its flight computer (Executor if there's none). A command that starts an
        // autopilot adds AddLasting's keys. Each seam calls this and
        // then appends its own payload values (the params needed to reconstruct after a reload).
        // LightLag saves the node with the vessel, so it survives a reload.
        internal static ConfigNode BuildBaseNode(string token, string executor, Type runType, string runMethod, string queueLabel)
        {
            var node = new ConfigNode("LIGHTLAG_MECHJEB");
            node.AddValue("Executor",            executor);
            node.AddValue("ReflectionType",      runType.AssemblyQualifiedName);
            node.AddValue("ReflectionPopMethod", runMethod);
            node.AddValue("QueueLabel",          queueLabel);
            node.AddValue("Token",               token);
            return node;
        }

        // ---- executing commands (LightLag's Executing list) ---------------------
        // A command that starts an autopilot names IsActive and Stop methods in its node
        // (ReflectionActiveMethod, ReflectionStopMethod). After it runs, LightLag keeps it in the
        // flight computer's Executing list while IsActive returns true, and its Stop button sends a
        // stop that calls Stop when it arrives. Both get only the node, so it carries the vessel id.
        //
        // A newer command for the same autopilot (a slot: SmartASS, node executor, landing, one per
        // UserPool module) replaces the older one's row: only the latest token per vessel and slot
        // is active. After a reload nothing is recorded, and the autopilot's state alone decides.

        private static readonly Dictionary<(Guid, string), string> _latest = new Dictionary<(Guid, string), string>();

        /// <summary>The command with <paramref name="token"/> ran: it's the one that owns <paramref name="slot"/> now.</summary>
        internal static void MarkLatest(Guid vesselId, string slot, string token)
        {
            if (token != null) _latest[(vesselId, slot)] = token;
        }

        /// <summary>Adds the vessel id and the active and stop methods (on <paramref name="type"/>) to a command node.</summary>
        internal static void AddLasting(ConfigNode node, Type type, Guid vesselId, string activeMethod, string stopMethod)
        {
            node.SetValue("VesselId", vesselId.ToString(), true);
            node.AddValue("ReflectionActiveMethod", activeMethod);
            node.AddValue("ReflectionStopMethod",   stopMethod);
        }

        /// <summary>The master MechJeb of the node's vessel (VesselId), or of the active vessel if it has none.</summary>
        internal static MechJebCore CoreFor(ConfigNode data)
        {
            Vessel vessel = Guid.TryParse(data?.GetValue("VesselId"), out Guid id) ? FlightGlobals.FindVessel(id) : FlightGlobals.ActiveVessel;
            return vessel != null && vessel.loaded ? vessel.GetMasterMechJeb() : null;
        }

        /// <summary>For an IsActive callback: this command still owns <paramref name="slot"/> and <paramref name="running"/> holds.</summary>
        internal static bool Active(ConfigNode data, string slot, Func<MechJebCore, bool> running)
        {
            try
            {
                MechJebCore core = CoreFor(data);
                if (core == null) return false;
                string token = data.GetValue("Token");
                if (_latest.TryGetValue((core.vessel.id, slot), out string latest) && latest != token) return false;
                return running(core);
            }
            catch (Exception e)
            {
                Debug.LogError($"[LightLagMechJeb] {slot} IsActive error: " + e);
                return false;
            }
        }

        /// <summary>For a Stop callback: runs <paramref name="stop"/> on the node's MechJeb, undelayed (it has crossed the delay).</summary>
        internal static void Stop(ConfigNode data, string what, Action<MechJebCore> stop)
        {
            MechJebCore core = CoreFor(data);
            string token = data?.GetValue("Token");
            if (core == null)
            {
                Debug.LogWarning($"[LightLagMechJeb] STOP ?? {what} token={Short(token)}: no MechJeb on the vessel; skipping");
                return;
            }
            bool was = Bypass;
            Bypass = true;
            try { stop(core); }
            finally { Bypass = was; }
            Debug.Log($"[LightLagMechJeb] STOP {what} token={Short(token)} | {StateAtExec()}");
        }

        // ---- delayed stops (MechJeb's own Abort and Stop buttons) ---------------
        // NodeExecutor.Abort and LandingAutopilot.StopLanding are also called by MechJeb on board
        // (a node done or deleted, touchdown), always in the physics step, and by commands that
        // fan out (Translatron PANIC), inside Bypass: IsPlayerCommand lets those through. A stop
        // of an autopilot that isn't running does nothing, so it isn't delayed either.

        /// <summary>
        /// Prefix body for a player's stop of a running autopilot: queues it and returns false, or
        /// returns true to let it run now.
        /// </summary>
        internal static bool InterceptStop(ComputerModule module, string what, string label, string executor,
                                           Type runType, string runMethod, InFlightSet<ComputerModule> inFlight)
        {
            try
            {
                if (module == null || !module.Enabled) return true;
                if (!IsPlayerCommand(what)) return true;

                Vessel vessel = module.Vessel;
                if (vessel == null || vessel != FlightGlobals.ActiveVessel || !NeedsDelay(vessel)) return true;
                if (inFlight.Has(module)) return false; // already on its way

                double delay = SafeDelay(vessel.id);
                if (!IsConnected(delay))
                {
                    Message($"{label}: no connection, command not sent");
                    Debug.Log($"[LightLagMechJeb] No connection (delay={delay}); {what} not sent.");
                    return false;
                }

                string token = Guid.NewGuid().ToString("N");
                ConfigNode node = BuildBaseNode(token, executor, runType, runMethod, label);
                node.AddValue("VesselId", vessel.id.ToString());
                if (!Queue(vessel.id, token, node)) return true;

                inFlight.Add(module, vessel.id, token);
                if (delay >= 0.1) Message($"{label} queued · signal delay {delay:F1}s");
                Debug.Log($"[LightLagMechJeb] SCHED {what} delay={delay:F2}s token={Short(token)}");
                return false;
            }
            catch (Exception e)
            {
                Debug.LogError($"[LightLagMechJeb] {what} intercept error, running locally: " + e);
                return true;
            }
        }

        /// <summary>Run body for a delayed stop: calls <paramref name="stop"/> on the node's MechJeb, undelayed.</summary>
        internal static void RunStop(ConfigNode data, string what, InFlightSet<ComputerModule> inFlight, Action<MechJebCore> stop)
        {
            try
            {
                inFlight.Remove(data?.GetValue("Token"));
                MechJebCore core = CoreFor(data);
                if (core == null)
                {
                    Debug.LogWarning($"[LightLagMechJeb] EXEC ?? {what} token={Short(data?.GetValue("Token"))}: no MechJeb on the vessel; skipping");
                    return;
                }
                bool was = Bypass;
                Bypass = true;
                try { stop(core); }
                finally { Bypass = was; }
                Debug.Log($"[LightLagMechJeb] EXEC {what} token={Short(data?.GetValue("Token"))} | {StateAtExec()}");
            }
            catch (Exception e)
            {
                Debug.LogError($"[LightLagMechJeb] {what} run error: " + e);
            }
        }

        // ---- UI helpers ----------------------------------------------------

        internal static void Message(string msg)
        {
            try { ScreenMessages.PostScreenMessage(msg, 4f, ScreenMessageStyle.UPPER_CENTER); }
            catch (Exception e) { Debug.LogError("[LightLagMechJeb] Message failed: " + e); }
        }

        // ---- debug helpers -------------------------------------------------

        internal static string Short(string token) =>
            string.IsNullOrEmpty(token) ? "(null)" : token.Substring(0, Math.Min(6, token.Length));

        internal static string StateAtExec()
        {
            try
            {
                Vessel v = FlightGlobals.ActiveVessel;
                double delayNow = v != null ? SafeDelay(v.id) : double.NaN;
                bool onRails = TimeWarp.WarpMode == TimeWarp.Modes.HIGH && TimeWarp.CurrentRate > 1f;
                return $"warp={TimeWarp.CurrentRate:F0}x({TimeWarp.WarpMode}) onRails={onRails} " +
                       $"connectedNow={IsConnected(delayNow)} delayed={v != null && NeedsDelay(v)} " +
                       $"delayNow={delayNow:F1}";
            }
            catch (Exception e) { return "state?(" + e.Message + ")"; }
        }
    }

    /// <summary>
    /// Commands a seam has put in LightLag's queue and not yet seen arrive, grouped by key (a module
    /// instance, or a module + action). Used to freeze the SmartASS highlight while a command is
    /// travelling and to de-duplicate the UserPool seam's per-frame re-clicks.
    ///
    /// An entry ends when the seam's Run calls <see cref="Remove"/>, or when LightLag no longer
    /// holds the command: it drops one without calling the seam when the player aborts it in the
    /// flight computer. So <see cref="Has"/> checks each entry against the live queue
    /// (<see cref="BridgeCore.IsQueued"/>) and forgets the ones LightLag no longer has, calling
    /// <c>onDropped</c> with their tokens.
    /// </summary>
    internal sealed class InFlightSet<TKey>
    {
        private struct Entry
        {
            internal Guid VesselId;
            internal string Token;
        }

        private readonly Dictionary<TKey, List<Entry>> _dict = new Dictionary<TKey, List<Entry>>();
        private readonly Action<string> _onDropped;

        internal InFlightSet(Action<string> onDropped) { _onDropped = onDropped; }

        internal void Add(TKey key, Guid vesselId, string token)
        {
            if (!_dict.TryGetValue(key, out List<Entry> list)) _dict[key] = list = new List<Entry>();
            list.Add(new Entry { VesselId = vesselId, Token = token });
        }

        /// <summary>The command arrived (the seam's Run). Matches by token, under whatever key it was added.</summary>
        internal void Remove(string token)
        {
            if (token == null) return;
            TKey emptied = default;
            bool found = false;
            foreach (var kv in _dict)
            {
                if (kv.Value.RemoveAll(e => e.Token == token) == 0) continue;
                found = kv.Value.Count == 0;
                emptied = kv.Key;
                break;
            }
            if (found) _dict.Remove(emptied);
        }

        /// <summary>True if a command for <paramref name="key"/> is still in LightLag's queue.</summary>
        internal bool Has(TKey key)
        {
            if (!_dict.TryGetValue(key, out List<Entry> list)) return false;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                Entry e = list[i];
                if (BridgeCore.IsQueued(e.VesselId, e.Token)) continue;
                list.RemoveAt(i);
                Debug.Log($"[LightLagMechJeb] command token={BridgeCore.Short(e.Token)} is no longer in LightLag's queue " +
                          "(aborted or dropped); forgetting it");
                _onDropped?.Invoke(e.Token);
            }
            if (list.Count > 0) return true;
            _dict.Remove(key);
            return false;
        }
    }
}
