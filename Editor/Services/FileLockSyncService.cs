using UnityEditor;
using UnityEngine;
using FRGVersionControl.Core;
using FRGVersionControl.Core.OverrideMode;

namespace FRGVersionControl.Services
{
    /// <summary>
    /// Keeps the lock cache, the status cache and the Ignore-on-Commit checks current without
    /// blocking the editor: every trigger (5-minute timer, working-copy change, focus return, the
    /// Refresh button) starts a background refresh; the reconciler runs on the main thread when
    /// a refresh lands. Focus returns are throttled to one refresh per window plus one trailing run.
    /// </summary>
    [InitializeOnLoad]
    public static class FileLockSyncService
    {
        private const float SYNC_INTERVAL_SECONDS = 5 * 60;
        private static double s_LastSyncTime = 0;
        private static bool s_IsEnabled = true;
        private static readonly FocusSyncThrottle s_FocusThrottle = new FocusSyncThrottle();
        private static bool s_ReconcilerSubscribed;

        static FileLockSyncService()
        {
            EditorApplication.update += OnEditorUpdate;
            s_LastSyncTime = EditorApplication.timeSinceStartup;

            Debug.Log("[FRGVersionControl] Background sync service started (5-minute interval)");
        }

        private static bool CanSync => s_IsEnabled && FileLockManager.AutoLockEnabled && FileLockManager.Instance.IsInitialized;

        private static void OnEditorUpdate()
        {
            if (!CanSync)
            {
                s_LastSyncTime = double.NegativeInfinity;
                return;
            }
            EnsureReconcilerSubscribed();

            double now = EditorApplication.timeSinceStartup;
            if (s_FocusThrottle.Tick(now))
            {
                StartSync("focus (trailing)");
                return;
            }
            if (now - s_LastSyncTime >= SYNC_INTERVAL_SECONDS)
            {
                StartSync("timer");
            }
        }

        private static void StartSync(string trigger)
        {
            s_LastSyncTime = EditorApplication.timeSinceStartup;
            EnsureReconcilerSubscribed();
            Debug.Log($"[FRGVersionControl] Background sync ({trigger}): refreshing lock cache + status cache");
            FileLockManager.Instance.RequestBackgroundRefresh();
            _ = SvnStatusCache.RefreshAsync();
        }

        private static void EnsureReconcilerSubscribed()
        {
            if (s_ReconcilerSubscribed) return;
            FileLockManager.Instance.LockCacheRefreshed += OverrideReconciler.Reconcile;
            s_ReconcilerSubscribed = true;
        }

        /// <summary>Focus returned to Unity: refresh now, or once at the end of the throttle window.</summary>
        public static void RequestFocusSync()
        {
            if (!CanSync) return;
            if (s_FocusThrottle.OnFocusGained(EditorApplication.timeSinceStartup)) StartSync("focus");
        }

        /// <summary>Refresh now in the background (Refresh button, working-copy change). Not throttled.</summary>
        public static void SyncNow()
        {
            if (!FileLockManager.Instance.IsInitialized) return;
            StartSync("requested");
        }

        public static void ResetTimer()
        {
            s_LastSyncTime = EditorApplication.timeSinceStartup;
        }

        public static void Enable()
        {
            s_IsEnabled = true;
            s_LastSyncTime = EditorApplication.timeSinceStartup;
        }

        public static void Disable()
        {
            s_IsEnabled = false;
        }
    }
}
