using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;

namespace LightLagMechJeb.Tests
{
    /// <summary>
    /// LightLag as the harness drives it, by reflection, so the harness builds without it. It
    /// covers what the tests need: its queue (the mod's commands in it), its Executing list and
    /// Stop, an extra delay so commands take a few seconds in LKO, aborting a queued command, and
    /// cutting the link.
    ///
    /// LightLag can't cut a link on demand, so <see cref="SetBlackout"/> patches
    /// <c>LightLagAPI.IsConnected</c> to report no connection for the vessel. That's the call
    /// LightLagMechJeb asks before it queues, so the test sees the mod's no-connection path; the
    /// vessel's real link and LightLag's own control rules are unchanged.
    /// </summary>
    internal sealed class LightLagMod
    {
        private const string HarmonyId = "com.lightlagmechjeb.tests.blackout";

        private readonly Type _api;
        private readonly Type _vessel = AccessTools.TypeByName("LightLag.LightLagVessel");
        private static Guid _blackoutVessel = Guid.Empty;
        private static Harmony _harmony;

        private LightLagMod(Type api) { _api = api; }

        /// <summary>LightLag's API, or null if LightLag isn't installed.</summary>
        internal static LightLagMod Find()
        {
            Type api = AccessTools.TypeByName("LightLag.LightLagAPI");
            return api != null ? new LightLagMod(api) : null;
        }

        private object Call(string method, params object[] args) => AccessTools.Method(_api, method).Invoke(null, args);

        private object Module(Vessel v) => AccessTools.Method(_vessel, "For").Invoke(null, new object[] { v });

        private IEnumerable<object> Commands(Vessel v)
        {
            object queue = Traverse.Create(Module(v)).Property("Queue").GetValue();
            return (Traverse.Create(queue).Property("Commands").GetValue() as IEnumerable)?.Cast<object>() ?? Enumerable.Empty<object>();
        }

        /// <summary>Null if the vessel is ready for the tests, else why not.</summary>
        internal string NotReady(Vessel v)
        {
            if (!(bool)Call("IsEnabled")) return "LightLag's light-speed delay is off (Difficulty → Advanced), or CommNet is off";
            if ((bool)Call("HasLocalControl", v.id))
                return "active vessel has local control (crew): LightLagMechJeb never delays it. Use an uncrewed probe";
            if (!Connected(v)) return "active vessel has no CommNet connection";
            if (Module(v) == null) return "no LightLagVessel module on the active vessel";
            return null;
        }

        internal bool Connected(Vessel v) => (bool)Call("IsConnected", v.id);
        internal double Delay(Vessel v) => (double)Call("GetDelay", v.id);

        /// <summary>LightLagMechJeb's commands in the vessel's queue (opaque handles).</summary>
        internal List<object> Queued(Vessel v) =>
            Commands(v).Where(c => c.GetType().Name == "ExternalCommand"
                                   && IsOurCommand(Traverse.Create(c).Field("Data").GetValue<ConfigNode>())).ToList();

        private static bool IsOurCommand(ConfigNode node) =>
            (node?.GetValue("ReflectionType") ?? "").Contains("LightLagMechJeb");

        /// <summary>LightLagMechJeb's commands in the vessel's Executing list (opaque handles).</summary>
        internal List<object> Executing(Vessel v)
        {
            object queue = Traverse.Create(Module(v)).Property("Queue").GetValue();
            var all = (Traverse.Create(queue).Property("Executing").GetValue() as IEnumerable)?.Cast<object>() ?? Enumerable.Empty<object>();
            return all.Where(c => IsOurCommand(Traverse.Create(c).Field("Data").GetValue<ConfigNode>())).ToList();
        }

        /// <summary>
        /// The flight computer's Stop on an executing command, arriving <paramref name="seconds"/>
        /// from now (LightLag uses the signal delay; the tests use a longer one to see it wait).
        /// </summary>
        internal void Stop(object command, double seconds) =>
            Traverse.Create(command).Field("StopArrivalUT").SetValue(Planetarium.GetUniversalTime() + seconds);

        internal string Label(object command) => Traverse.Create(command).Property("Label").GetValue<string>();

        /// <summary>The vessel's extra delay setting, to restore later.</summary>
        internal double ExtraDelaySetting(Vessel v) => Traverse.Create(Module(v)).Field("ExtraDelay").GetValue<double>();
        internal void SetExtraDelaySetting(Vessel v, double value) => Traverse.Create(Module(v)).Field("ExtraDelay").SetValue(value);

        /// <summary>
        /// The extra delay that makes new commands take about <paramref name="seconds"/>: LightLag
        /// runs a command at the later of its arrival and sent + extra delay.
        /// </summary>
        internal double ExtraDelayFor(Vessel v, double seconds) => seconds;

        /// <summary>
        /// The flight computer's Abort: a cancel that reaches the vessel after the signal delay and
        /// removes the command without calling LightLagMechJeb. False if it can't overtake it.
        /// </summary>
        internal bool Cancel(Vessel v, object command)
        {
            Traverse t = Traverse.Create(command);
            double now = Planetarium.GetUniversalTime(), delay = Delay(v);
            if (double.IsInfinity(delay) || now + delay >= t.Field("ExecuteUT").GetValue<double>()) return false;
            t.Field("CancelArrivalUT").SetValue(now + delay);
            return true;
        }

        internal void Remove(Vessel v, object command)
        {
            object queue = Traverse.Create(Module(v)).Property("Queue").GetValue();
            AccessTools.Method(queue.GetType(), "Remove").Invoke(queue, new[] { command });
        }

        /// <summary>Makes <c>LightLagAPI.IsConnected</c> report no connection for the vessel, or undoes it.</summary>
        internal void SetBlackout(Vessel v, bool on)
        {
            if (_harmony == null)
            {
                _harmony = new Harmony(HarmonyId);
                _harmony.Patch(AccessTools.Method(_api, "IsConnected", new[] { typeof(Guid) }),
                               postfix: new HarmonyMethod(typeof(LightLagMod), nameof(IsConnectedPostfix)));
            }
            _blackoutVessel = on ? v.id : Guid.Empty;
        }

        private static void IsConnectedPostfix(Guid vesselId, ref bool __result)
        {
            if (vesselId == _blackoutVessel) __result = false;
        }
    }
}
