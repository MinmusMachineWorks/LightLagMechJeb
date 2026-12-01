using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace LightLagMechJeb
{
    /// <summary>
    /// LightLag's API (<c>LightLag.LightLagAPI</c>), reached by reflection so the mod builds without
    /// LightLag and logs why it does nothing if LightLag is missing or its API doesn't match.
    ///
    /// LightLag returns an id for each queued command; this keeps token → id so the seams can ask
    /// by token. LightLag doesn't wipe the controls without a link (an autopilot's output runs on
    /// board), so an attitude hold keeps flying through a lost link with nothing added here. Its
    /// queued commands run in the physics step with <c>IsRunningCommand</c> true, so an action group
    /// bound to a MechJeb action isn't delayed twice (<see cref="BridgeCore.IsPlayerCommand"/>).
    /// </summary>
    internal static class LightLagLink
    {
        private const int MinApiVersion = 1;

        private static Func<Guid, bool> _applies;
        private static Func<Guid, bool> _connected;
        private static Func<Guid, double> _delay;
        private static Func<Guid, ConfigNode, Guid> _queue;
        private static Func<Guid, Guid, bool> _isQueued;
        private static Func<bool> _running;
        private static readonly Dictionary<string, Guid> _ids = new Dictionary<string, Guid>();

        private static bool _resolved;
        private static bool _available;

        /// <summary>LightLag is installed and its API matches. Without it, nothing is delayed.</summary>
        internal static bool Available
        {
            get
            {
                if (_resolved) return _available;
                _resolved = true;
                _available = Resolve();
                Debug.Log(_available
                    ? "[LightLagMechJeb] LightLag found: MechJeb commands to delayed vessels go through its queue"
                    : "[LightLagMechJeb] LightLag not usable: MechJeb commands aren't delayed");
                return _available;
            }
        }

        private static bool Resolve()
        {
            Type api = AccessTools.TypeByName("LightLag.LightLagAPI");
            if (api == null) return false;
            try
            {
                int version = (int)AccessTools.Field(api, "ApiVersion").GetRawConstantValue();
                if (version < MinApiVersion)
                {
                    Debug.LogError($"[LightLagMechJeb] LightLag's API is version {version}; this mod needs {MinApiVersion} or later");
                    return false;
                }
                _applies = Make<Func<Guid, bool>>(api, "Applies", typeof(Guid));
                _connected = Make<Func<Guid, bool>>(api, "IsConnected", typeof(Guid));
                _delay = Make<Func<Guid, double>>(api, "GetDelay", typeof(Guid));
                _queue = Make<Func<Guid, ConfigNode, Guid>>(api, "QueueCommand", typeof(Guid), typeof(ConfigNode));
                _isQueued = Make<Func<Guid, Guid, bool>>(api, "IsQueued", typeof(Guid), typeof(Guid));
                _running = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>),
                    AccessTools.PropertyGetter(api, "IsRunningCommand") ?? throw new MissingMemberException(api.FullName, "IsRunningCommand"));
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError("[LightLagMechJeb] LightLag is installed but its API doesn't match: " + e.Message);
                return false;
            }
        }

        private static T Make<T>(Type type, string name, params Type[] parameters) where T : Delegate
        {
            var method = AccessTools.Method(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);
            return (T)Delegate.CreateDelegate(typeof(T), method);
        }

        /// <summary>Commands to the vessel are delayed (or refused with no signal): <c>LightLagAPI.Applies</c>.</summary>
        internal static bool Applies(Vessel vessel) => Available && _applies(vessel.id);

        /// <summary>Seconds a command takes to arrive; +Infinity with no connection.</summary>
        internal static double Delay(Guid vesselId)
        {
            if (!Available) return 0.0;
            try { return _connected(vesselId) ? _delay(vesselId) : double.PositiveInfinity; }
            catch { return double.PositiveInfinity; }
        }

        /// <summary>Queues the command; false if LightLag refused it.</summary>
        internal static bool Queue(Guid vesselId, string token, ConfigNode node)
        {
            if (!Available) return false;
            Guid id = _queue(vesselId, node);
            if (id == Guid.Empty) return false;
            _ids[token] = id;
            return true;
        }

        /// <summary>
        /// The command with this token is still on its way or held on board. False once it ran,
        /// was aborted, or was never queued.
        /// </summary>
        internal static bool IsQueued(Guid vesselId, string token)
        {
            if (!Available || token == null || !_ids.TryGetValue(token, out Guid id)) return false;
            if (_isQueued(vesselId, id)) return true;
            _ids.Remove(token);
            return false;
        }

        /// <summary>LightLag is running one of its queued commands on board now: calls made then aren't the player's.</summary>
        internal static bool RunningCommand => Available && _running();
    }
}
