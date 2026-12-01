using System;
using System.Collections.Generic;
using MuMech;
using UnityEngine;

namespace LightLagMechJeb
{
    /// <summary>
    /// Route MechJeb's node executor commands through LightLag's command queue (see <see cref="LightLagLink"/>).
    ///
    /// Patched from <see cref="BridgeAddon"/>:
    ///   - ExecuteOneNodePrefix  → prefix on MechJebModuleNodeExecutor.ExecuteOneNode
    ///   - ExecuteAllNodesPrefix → prefix on MechJebModuleNodeExecutor.ExecuteAllNodes
    ///   - AbortPrefix           → prefix on MechJebModuleNodeExecutor.Abort
    ///
    /// An execute command stays in LightLag's Executing list while the executor runs
    /// (<see cref="IsActive"/>); its Stop button aborts it after the delay (<see cref="Stop"/>).
    /// The player's own Abort (MechJeb's buttons) is delayed too, when the executor is running.
    /// MechJeb's on-board aborts (node done or deleted) run in the physics step and aren't.
    /// </summary>
    public static class NodeExecutorBridge
    {
        private const string Executor = "MechJeb (Node Executor)";

        private const string Slot = "NodeExecutor";

        // Aborts in LightLag's queue per executor.
        private static readonly InFlightSet<ComputerModule> _aborts = new InFlightSet<ComputerModule>(null);

        private enum ExecMode { ONE_NODE, ALL_NODES }

        private sealed class Pending
        {
            internal MechJebModuleNodeExecutor Instance;
            internal ExecMode Mode;
        }

        private static readonly Dictionary<string, Pending> _pending =
            new Dictionary<string, Pending>();

        // ---- Harmony hooks -------------------------------------------------

        internal static bool ExecuteOneNodePrefix(MechJebModuleNodeExecutor __instance, object controller)
            => OnExecute(__instance, ExecMode.ONE_NODE);

        internal static bool ExecuteAllNodesPrefix(MechJebModuleNodeExecutor __instance, object controller)
            => OnExecute(__instance, ExecMode.ALL_NODES);

        internal static bool AbortPrefix(MechJebModuleNodeExecutor __instance)
            => BridgeCore.InterceptStop(__instance, "NodeExecutor Abort", "Node Executor: Abort", Executor,
                                        typeof(NodeExecutorBridge), nameof(RunAbort), _aborts);

        // ---- command interception ------------------------------------------

        private static bool OnExecute(MechJebModuleNodeExecutor instance, ExecMode mode)
        {
            try
            {
                if (!BridgeCore.IsPlayerCommand($"NodeExecutor {mode}")) return true;

                Vessel vessel = FlightGlobals.ActiveVessel;
                if (vessel == null || !BridgeCore.NeedsDelay(vessel)) return true;

                double delay = BridgeCore.SafeDelay(vessel.id);
                if (!BridgeCore.IsConnected(delay))
                {
                    BridgeCore.Message($"Node Executor: {ModeLabel(mode)} — no connection, command not sent");
                    Debug.Log($"[LightLagMechJeb] No connection (delay={delay}); NodeExecutor '{mode}' not sent.");
                    return false;
                }

                string token = Guid.NewGuid().ToString("N");
                _pending[token] = new Pending { Instance = instance, Mode = mode };

                if (BridgeCore.Queue(vessel.id, token, BuildCommandNode(token, mode, vessel.id)))
                {
                    if (delay >= 0.1)
                        BridgeCore.Message($"Node Executor: {ModeLabel(mode)} queued · signal delay {delay:F1}s");
                    Debug.Log($"[LightLagMechJeb] SCHED NodeExecutor {mode} delay={delay:F2}s token={BridgeCore.Short(token)}");
                    return false;
                }

                _pending.Remove(token);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError("[LightLagMechJeb] NodeExecutor OnExecute error, running locally: " + e);
                return true;
            }
        }

        // ---- arrival callback (LightLag calls it by reflection) ------------

        public static void Run(ConfigNode data)
        {
            try
            {
                string token   = data?.GetValue("Token");
                string modeStr = data?.GetValue("NEMode");

                MechJebModuleNodeExecutor executor;
                ExecMode mode;

                if (token != null && _pending.TryGetValue(token, out Pending p))
                {
                    _pending.Remove(token);
                    mode     = p.Mode;
                    executor = BridgeCore.ResolveModule(p.Instance, out string reason);
                    if (reason != null && executor != null)
                        Debug.Log($"[LightLagMechJeb] NodeExecutor EXEC using fresh instance ({reason}) mode={mode} token={BridgeCore.Short(token)}");
                }
                else
                {
                    if (modeStr == null)
                    {
                        Debug.LogWarning($"[LightLagMechJeb] NodeExecutor EXEC ?? token={BridgeCore.Short(token)} — no fallback data; skipping");
                        return;
                    }
                    mode     = (ExecMode)Enum.Parse(typeof(ExecMode), modeStr);
                    executor = BridgeCore.ResolveModule<MechJebModuleNodeExecutor>(null, out _);
                }

                if (executor == null)
                {
                    Debug.LogWarning($"[LightLagMechJeb] NodeExecutor EXEC ?? {mode} token={BridgeCore.Short(token)} — no NodeExecutor on active vessel; skipping");
                    return;
                }

                // Guard: Init() will throw if there are no maneuver nodes.
                if (!executor.Vessel.patchedConicsUnlocked() ||
                    executor.Vessel.patchedConicSolver.maneuverNodes.Count == 0)
                {
                    Debug.LogWarning($"[LightLagMechJeb] NodeExecutor EXEC {mode} token={BridgeCore.Short(token)} — no maneuver nodes present; skipping");
                    BridgeCore.Message("Node Executor: no maneuver nodes when command arrived");
                    return;
                }

                BridgeCore.Bypass = true;
                try
                {
                    switch (mode)
                    {
                        case ExecMode.ONE_NODE:
                            executor.ExecuteOneNode(typeof(NodeExecutorBridge));
                            break;
                        case ExecMode.ALL_NODES:
                            executor.ExecuteAllNodes(typeof(NodeExecutorBridge));
                            break;
                    }
                }
                finally { BridgeCore.Bypass = false; }
                BridgeCore.MarkLatest(executor.Vessel.id, Slot, token);

                Debug.Log($"[LightLagMechJeb] NodeExecutor EXEC {mode} token={BridgeCore.Short(token)} | {BridgeCore.StateAtExec()}");
            }
            catch (Exception e)
            {
                Debug.LogError("[LightLagMechJeb] NodeExecutorBridge.Run error: " + e);
            }
        }

        /// <summary>LightLag's Executing list: the executor this command started is still running.</summary>
        public static bool IsActive(ConfigNode data) => BridgeCore.Active(data, Slot, core => core.Node.Enabled);

        /// <summary>The Executing row's Stop, arrived: abort the executor.</summary>
        public static void Stop(ConfigNode data) => BridgeCore.Stop(data, "NodeExecutor", core => core.Node.Abort());

        /// <summary>The player's Abort, arrived.</summary>
        public static void RunAbort(ConfigNode data) =>
            BridgeCore.RunStop(data, "NodeExecutor Abort", _aborts, core => core.Node.Abort());

        // ---- helpers -------------------------------------------------------

        private static ConfigNode BuildCommandNode(string token, ExecMode mode, Guid vesselId)
        {
            ConfigNode node = BridgeCore.BuildBaseNode(
                token, Executor,
                runType:    typeof(NodeExecutorBridge),
                runMethod:  nameof(Run),
                queueLabel: $"Node Executor: {ModeLabel(mode)}");
            node.AddValue("NEMode", mode.ToString());
            BridgeCore.AddLasting(node, typeof(NodeExecutorBridge), vesselId, nameof(IsActive), nameof(Stop));
            return node;
        }

        private static string ModeLabel(ExecMode mode)
        {
            switch (mode)
            {
                case ExecMode.ONE_NODE:  return "Execute One Node";
                case ExecMode.ALL_NODES: return "Execute All Nodes";
                default:                 return mode.ToString();
            }
        }
    }
}
