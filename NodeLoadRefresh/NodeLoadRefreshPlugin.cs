using System;
using System.Reflection;
using CitiesHarmony.API;
using ColossalFramework;
using HarmonyLib;
using ICities;
using UnityEngine;

namespace NodeLoadRefresh
{
    /// <summary>
    /// Restores the Node Controller Renewal load updates that More Nodes/Segments
    /// intends to preserve. MNC v5.1.19 installs its StartInitialUpdate postfix
    /// after the game has already called that method, so its captured list is empty.
    /// This companion installs a capture postfix before a save is loaded and also
    /// re-marks the captured nodes right after MNC clears the update bitmaps.
    /// </summary>
    internal static class NodeLoadRefreshPlugin
    {
        internal const string HarmonyId = "com.dsh.cities.nodeloadrefresh";
        internal const string Version = "1.0.1";

        private const string Prefix = "[NodeLoadRefresh] ";
        private static readonly object Sync = new object();

        private static Harmony _harmony;
        private static bool _requested;
        private static bool _harmonyReady;
        private static int _generation;
        private static bool _startPatched;
        private static bool _resetPatched;
        private static bool _clearPatched;
        private static ushort[] _captured;
        private static MethodInfo _nativeCapture;
        private static Type _ncrManagerType;
        private static MethodInfo _ncrStartInitialUpdate;
        private static PropertyInfo _ncrInstanceProperty;
        private static bool _warnedWaitingForNcr;
        private static bool _warnedMissingReset;
        private static bool _warnedMissingCapture;
        private static bool _warnedNativeCaptureFailure;
        private static bool _warnedMissingClear;

        internal static void Enable()
        {
            int generation;
            lock (Sync)
            {
                if (_requested)
                {
                    return;
                }

                _requested = true;
                _generation++;
                generation = _generation;
                _harmonyReady = false;
                _startPatched = false;
                _resetPatched = false;
                _clearPatched = false;
                _captured = null;
                _nativeCapture = null;
                _ncrManagerType = null;
                _ncrStartInitialUpdate = null;
                _ncrInstanceProperty = null;
                _warnedWaitingForNcr = false;
                _warnedMissingReset = false;
                _warnedMissingCapture = false;
                _warnedNativeCaptureFailure = false;
                _warnedMissingClear = false;
            }

            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            Info("version " + Version + " enabled; waiting for Harmony.");

            try
            {
                HarmonyHelper.DoOnHarmonyReady(new Action(delegate
                {
                    OnHarmonyReady(generation);
                }));
            }
            catch (Exception ex)
            {
                Warn("Could not request CitiesHarmony: " + ex);
            }
        }

        internal static void Disable()
        {
            Harmony harmonyToRemove = null;
            try
            {
                AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
                lock (Sync)
                {
                    if (!_requested)
                    {
                        return;
                    }

                    _requested = false;
                    _harmonyReady = false;
                    _generation++;
                    _captured = null;
                    _nativeCapture = null;
                    _ncrManagerType = null;
                    _ncrStartInitialUpdate = null;
                    _ncrInstanceProperty = null;
                    harmonyToRemove = _harmony;
                    _harmony = null;
                }

                if (harmonyToRemove != null)
                {
                    harmonyToRemove.UnpatchAll(HarmonyId);
                }

                Info("disabled and Harmony patches removed.");
            }
            catch (Exception ex)
            {
                Warn("Disable encountered an error: " + ex);
            }
        }

        internal static void Retry(string reason)
        {
            TryInstall(reason);
        }

        internal static void ClearCaptured(string reason)
        {
            lock (Sync)
            {
                _captured = null;
            }
        }

        internal static void OnLevelLoaded(LoadMode mode)
        {
            ushort[] remaining;
            lock (Sync)
            {
                remaining = _captured;
            }

            if (remaining == null)
            {
                return;
            }

            // Normal operation consumes the snapshot in AfterCapacityReset.
            // This path is a safety net if a future MNC version moves its reset.
            Info("MNC reset postfix did not consume the snapshot; using level-loaded fallback.");
            RefreshThroughNcr(remaining, "level-loaded fallback");
            Requeue(Singleton<NetManager>.instance, remaining, "level-loaded fallback");
            lock (Sync)
            {
                if (object.ReferenceEquals(_captured, remaining))
                {
                    _captured = null;
                }
            }
        }

        private static void OnHarmonyReady(int generation)
        {
            bool accepted;
            lock (Sync)
            {
                accepted = _requested && generation == _generation;
                if (accepted)
                {
                    _harmonyReady = true;
                }
            }

            if (accepted)
            {
                TryInstall("Harmony ready");
            }
        }

        private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
        {
            try
            {
                string name = args.LoadedAssembly.GetName().Name;
                if (name == "NodeControllerRenewal" || name == "MoreNetworkCapacity")
                {
                    TryInstall("assembly loaded: " + name);
                }
            }
            catch (Exception ex)
            {
                Warn("AssemblyLoad handler failed: " + ex);
            }
        }

        private static Assembly FindLoadedAssembly(string simpleName)
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                try
                {
                    if (assemblies[i].GetName().Name == simpleName)
                    {
                        return assemblies[i];
                    }
                }
                catch
                {
                    // Ignore dynamic assemblies that cannot provide a name.
                }
            }

            return null;
        }

        private static void TryInstall(string reason)
        {
            lock (Sync)
            {
                if (!_requested || !_harmonyReady)
                {
                    return;
                }

                try
                {
                    if (_harmony == null)
                    {
                        _harmony = new Harmony(HarmonyId);
                    }

                    Assembly ncr = FindLoadedAssembly("NodeControllerRenewal");
                    if (ncr != null)
                    {
                        InstallNcrPatches(ncr);
                    }
                    else if (!_warnedWaitingForNcr)
                    {
                        _warnedWaitingForNcr = true;
                        Info("NodeControllerRenewal is not loaded yet; waiting for its assembly.");
                    }

                    Assembly mnc = FindLoadedAssembly("MoreNetworkCapacity");
                    if (mnc != null)
                    {
                        InstallCapacityPatches(mnc);
                    }
                }
                catch (Exception ex)
                {
                    Warn("Install attempt (" + reason + ") failed: " + ex);
                }
            }
        }

        private static void InstallNcrPatches(Assembly ncr)
        {
            Type manager = ncr.GetType("NodeController.Manager", false);
            if (manager == null)
            {
                Warn("NodeController.Manager was not found; no NCR patches installed.");
                return;
            }

            if (!_startPatched)
            {
                MethodInfo start = manager.GetMethod(
                    "StartInitialUpdate",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new Type[] { typeof(ushort[]), typeof(bool) },
                    null);

                if (start == null)
                {
                    Warn("NodeController.Manager.StartInitialUpdate(ushort[], bool) was not found.");
                }
                else
                {
                    MethodInfo postfix = typeof(NodeLoadRefreshPlugin).GetMethod(
                        "AfterStartInitialUpdate",
                        BindingFlags.Static | BindingFlags.NonPublic);
                    _harmony.Patch(start, null, new HarmonyMethod(postfix), null, null);
                    _startPatched = true;
                    _ncrManagerType = manager;
                    _ncrStartInitialUpdate = start;
                    Info("installed early StartInitialUpdate capture postfix.");
                }
            }

            if (_ncrInstanceProperty == null && _ncrManagerType != null)
            {
                Type openSingleton = ncr.GetType("ModsCommon.SingletonManager`1", false);
                if (openSingleton != null)
                {
                    try
                    {
                        Type closedSingleton = openSingleton.MakeGenericType(new Type[] { _ncrManagerType });
                        _ncrInstanceProperty = closedSingleton.GetProperty(
                            "Instance",
                            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    }
                    catch (Exception ex)
                    {
                        Warn("Could not bind NCR manager singleton: " + ex.Message);
                    }
                }
            }

            if (!_clearPatched)
            {
                MethodInfo clear = manager.GetMethod(
                    "Clear",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    Type.EmptyTypes,
                    null);

                if (clear == null)
                {
                    if (!_warnedMissingClear)
                    {
                        _warnedMissingClear = true;
                        Warn("NodeController.Manager.Clear was not found; snapshot reset on Clear is unavailable.");
                    }
                }
                else
                {
                    MethodInfo postfix = typeof(NodeLoadRefreshPlugin).GetMethod(
                        "AfterManagerClear",
                        BindingFlags.Static | BindingFlags.NonPublic);
                    _harmony.Patch(clear, null, new HarmonyMethod(postfix), null, null);
                    _clearPatched = true;
                    Info("installed manager-clear snapshot cleanup postfix.");
                }
            }
        }

        private static void InstallCapacityPatches(Assembly mnc)
        {
            Type updates = mnc.GetType("MoreNetworkCapacity.Compatibility.NodeControllerLoadUpdates", false);
            if (updates != null && _nativeCapture == null)
            {
                MethodInfo capture = updates.GetMethod(
                    "Capture",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new Type[] { typeof(ushort[]), typeof(bool) },
                    null);
                if (capture != null)
                {
                    _nativeCapture = capture;
                    Info("connected to MNC native NodeControllerLoadUpdates.Capture.");
                }
                else if (!_warnedMissingCapture)
                {
                    _warnedMissingCapture = true;
                    Warn("MNC native Capture method was not found; own requeue after reset remains active.");
                }
            }

            if (!_resetPatched)
            {
                Type customizer = mnc.GetType("MoreNetworkCapacity.NetManagerCustomizer", false);
                MethodInfo reset = customizer == null
                    ? null
                    : customizer.GetMethod(
                        "ResetPendingUpdatesAfterLoad",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        null,
                        new Type[] { typeof(NetManager) },
                        null);

                if (reset == null)
                {
                    if (!_warnedMissingReset)
                    {
                        _warnedMissingReset = true;
                        Warn("MNC ResetPendingUpdatesAfterLoad(NetManager) was not found; level-loaded fallback will be used.");
                    }
                }
                else
                {
                    MethodInfo postfix = typeof(NodeLoadRefreshPlugin).GetMethod(
                        "AfterCapacityReset",
                        BindingFlags.Static | BindingFlags.NonPublic);
                    _harmony.Patch(reset, null, new HarmonyMethod(postfix), null, null);
                    _resetPatched = true;
                    Info("installed post-reset node requeue postfix.");
                }
            }
        }

        // Runs before NCR reads the save and invokes Manager.StartInitialUpdate.
        private static void AfterStartInitialUpdate(ushort[] __0, bool __1)
        {
            try
            {
                if (!__1 || __0 == null)
                {
                    return;
                }

                ushort[] snapshot = new ushort[__0.Length];
                Array.Copy(__0, snapshot, __0.Length);

                MethodInfo nativeCapture;
                lock (Sync)
                {
                    if (!_requested)
                    {
                        return;
                    }

                    _captured = snapshot;
                    nativeCapture = _nativeCapture;
                }

                bool nativeOk = false;
                if (nativeCapture != null)
                {
                    try
                    {
                        nativeCapture.Invoke(null, new object[] { __0, true });
                        nativeOk = true;
                    }
                    catch (Exception ex)
                    {
                        lock (Sync)
                        {
                            if (!_warnedNativeCaptureFailure)
                            {
                                _warnedNativeCaptureFailure = true;
                                Warn("MNC native Capture invocation failed; own requeue remains active: " + ex);
                            }
                        }
                    }
                }

                Info("captured " + snapshot.Length + " NCR initial node IDs before MNC reset (native MNC capture=" + (nativeOk ? "OK" : "not used") + ").");
            }
            catch (Exception ex)
            {
                Warn("StartInitialUpdate capture failed: " + ex);
            }
        }

        private static void AfterManagerClear()
        {
            lock (Sync)
            {
                _captured = null;
            }
        }

        // Runs after MNC clears m_nodesUpdated and replays its own captured list.
        // Reasserting the same bits is idempotent and also covers native replay gaps.
        private static void AfterCapacityReset(NetManager __0)
        {
            ushort[] snapshot;
            lock (Sync)
            {
                if (!_requested)
                {
                    return;
                }

                snapshot = _captured;
                _captured = null;
            }

            if (snapshot == null)
            {
                return;
            }

            RefreshThroughNcr(snapshot, "after MNC reset");
            Requeue(__0, snapshot, "after MNC reset");
        }

        // Rerun the same public entry point NCR uses during its own load pass.
        // initial=false leaves the normal delayed-update tracking active.
        private static void RefreshThroughNcr(ushort[] snapshot, string trigger)
        {
            try
            {
                MethodInfo start;
                PropertyInfo instanceProperty;
                lock (Sync)
                {
                    start = _ncrStartInitialUpdate;
                    instanceProperty = _ncrInstanceProperty;
                }

                if (start == null || instanceProperty == null)
                {
                    Info("direct NCR refresh unavailable via " + trigger + "; node update bits were still requeued.");
                    return;
                }

                object manager = instanceProperty.GetValue(null, null);
                if (manager == null)
                {
                    Warn("NCR Manager instance is not available during " + trigger + "; node update bits were still requeued.");
                    return;
                }

                start.Invoke(manager, new object[] { snapshot, false });
                Info("directly refreshed " + snapshot.Length + " captured NCR nodes via Manager.StartInitialUpdate(ids, initial=false) (" + trigger + ").");
            }
            catch (Exception ex)
            {
                Warn("Direct NCR refresh via " + trigger + " failed; MNC update-bit replay remains active: " + ex);
            }
        }

        private static void Requeue(NetManager manager, ushort[] snapshot, string trigger)
        {
            try
            {
                if (manager == null || manager.m_nodes == null || manager.m_nodes.m_buffer == null)
                {
                    Warn("Cannot requeue via " + trigger + ": NetManager node buffer is unavailable.");
                    return;
                }

                NetNode[] nodes = manager.m_nodes.m_buffer;
                ulong[] pending = manager.m_updatedNodes;
                int active = 0;
                int alreadyPending = 0;
                int newlyMarked = 0;
                int skipped = 0;

                for (int i = 0; i < snapshot.Length; i++)
                {
                    ushort nodeId = snapshot[i];
                    if (nodeId == 0 || nodeId >= nodes.Length || (((int)nodes[nodeId].m_flags) & 1) == 0)
                    {
                        skipped++;
                        continue;
                    }

                    active++;
                    bool isPending = false;
                    int word = nodeId >> 6;
                    ulong mask = 1UL << (nodeId & 63);
                    if (pending != null && word < pending.Length)
                    {
                        isPending = (pending[word] & mask) != 0;
                    }

                    if (isPending)
                    {
                        alreadyPending++;
                    }
                    else
                    {
                        newlyMarked++;
                    }

                    manager.UpdateNode(nodeId);
                }

                Info("requeued " + snapshot.Length + " captured NCR nodes via " + trigger
                    + ": active=" + active + ", newlyMarked=" + newlyMarked
                    + ", alreadyPending=" + alreadyPending + ", skipped=" + skipped + ".");
            }
            catch (Exception ex)
            {
                Warn("Node requeue via " + trigger + " failed: " + ex);
            }
        }

        private static void Info(string message)
        {
            Debug.Log(Prefix + message);
        }

        private static void Warn(string message)
        {
            Debug.LogWarning(Prefix + message);
        }
    }
}
