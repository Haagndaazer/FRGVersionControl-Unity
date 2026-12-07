using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using FRGVersionControl.Services;
using FRGVersionControl.UI;
using FRGVersionControl.Core.Svn;
using FRGVersionControl.Core.Abstractions;
using FRGVersionControl.Core.IpcClient;
using FRGVersionControl.Hooks;
using FRGVersionControl.Core.Dialogs;
using FRGVersionControl.UI.Dialogs;

namespace FRGVersionControl.Core
{
    /// <summary>
    /// Central manager for file locking operations (Singleton).
    ///
    /// Phase 2 Step D backend: uses native SVN locks (`svn lock` / `svn unlock` /
    /// `svn status -u --xml`) via <see cref="SvnCommandRunner"/>. The previous
    /// Git LFS path is retired.
    ///
    /// Identity is the username of this project's saved SVN login, read through svn-core
    /// (auth.logins); the Setup Wizard signs in. If there is none, Initialize() refuses to
    /// operate (fail-loud) because a guessed name would mismatch the SVN-stamped lock owner
    /// and break ownership checks invisibly.
    ///
    /// Public API is preserved for back-compat with UI/Hooks/Services callers.
    /// </summary>
    public class FileLockManager
    {
        private static FileLockManager s_Instance;
        public static FileLockManager Instance
        {
            get
            {
                if (s_Instance == null)
                {
                    s_Instance = new FileLockManager();
                    s_Instance.Initialize();
                }
                return s_Instance;
            }
        }

        private const string ADMIN_CONFIG_PATH = "Assets/FRGVersionControl/admin-config.json";
        private const string LOCKABLE_TYPES_CONFIG_PATH = "Assets/FRGVersionControl/lockable-file-types.json";

        private volatile FileLocks m_CachedLocks;
        private readonly CacheSequencer m_LockSeq = new CacheSequencer();
        private readonly SingleFlight m_BackgroundFlight = new SingleFlight();
        private volatile FRGVersionControl.Core.OverrideMode.FileLockOverrideManager m_OverridesForBackground;

        /// <summary>Main thread, after any change to the lock cache: a refresh landed or a lock was
        /// taken or released here.</summary>
        public event Action LockCacheChanged;

        /// <summary>Main thread, after a background refresh landed, with the upstream status it read.
        /// Not raised when the refresh was busy, failed, or was superseded by a newer result.</summary>
        public event Action<UpstreamSnapshot> LockCacheRefreshed;
        private string m_UserEmail;
        private string m_UserName;
        private string m_MachineName;
        private bool m_Initialized = false;
        private HashSet<string> m_AdminEmails = new HashSet<string>();
        private HashSet<string> m_LockableExtensions = new HashSet<string>();

        public bool IsInitialized => m_Initialized && !BuildPipeline.isBuildingPlayer;

        private bool m_NoLogin;
        private bool m_CanSignIn;
        private bool m_NameFromAdminConfig;

        /// <summary>True when the Setup Wizard's sign-in is needed: svn-core confirmed this project
        /// has no SVN login, or svn rejected the login since the last sign-in. False while that is
        /// unknown, and where file locking is turned off or svn is missing.</summary>
        public bool NeedsSignIn => m_NoLogin || (m_CanSignIn && m_IpcClient != null && m_IpcClient.LoginRejected);
        public string UserEmail => m_UserEmail;
        public string UserName => m_UserName;
        public string MachineName => m_MachineName;

        // Phase 2 Step D: SVN reports lock owner as the authenticated username
        // (svn auth `--username admin` → owner stamp "admin"). m_UserName is the project's
        // saved SVN login (auth.logins). Comparison against this identifier
        // is case-insensitive (FileLocks.IsLockedByUser) since SVN preserves the case
        // the user authenticated with.
        private string LockOwnerIdentifier => m_UserName;

        private const string AUTO_LOCK_PREF_KEY = "FRGVersionControl.AutoLockEnabled";

        public static bool AutoLockEnabled
        {
            get => ProjectPrefs.GetBool(AUTO_LOCK_PREF_KEY, true);
            set => ProjectPrefs.SetBool(AUTO_LOCK_PREF_KEY, value);
        }

        // ====================================================================
        // svn-core IPC singleton (lazy)
        //
        // Provides shared IpcSvnClient access for call sites being migrated off
        // the legacy SvnCommandRunner statics. Constructed on first access; the
        // underlying SvnCoreProcess locates the bundled svn-core.exe under the
        // UPM package's Editor/SvnCore~/ directory.
        // ====================================================================
        private IpcSvnClient m_IpcClient;
        public IpcSvnClient IpcClient
        {
            get
            {
                if (m_IpcClient == null)
                {
                    var logger = new UnityLogger("FRGVersionControl.Ipc");
                    var paths = new UnityProjectPaths();
                    var process = new SvnCoreProcess(logger, paths);
                    m_IpcClient = new IpcSvnClient(process, logger, paths);
                }
                return m_IpcClient;
            }
        }

        private void Initialize()
        {
            m_NoLogin = false;
            m_CanSignIn = false;
            // First-run scaffold: copy package defaults into Assets/FRGVersionControl/ if missing.
            // Must run before any config-read; the IsFRGVersionControlEnabled() guard below
            // reads admin-config.json and would fail on a fresh package install otherwise.
            FileLockPackagePaths.EnsureProjectConfig("admin-config.json");
            FileLockPackagePaths.EnsureProjectConfig("lockable-file-types.json");

            // Check if file locking is globally disabled via configuration
            if (!IsFRGVersionControlEnabled())
            {
                Debug.Log("[FRGVersionControl] File locking is globally disabled via admin-config.json");
                m_Initialized = false;
                return;
            }

            if (!SvnCommandRunner.IsSvnAvailable())
            {
                Debug.LogError("[FRGVersionControl] svn is not available. File locking disabled. " +
                               "Install TortoiseSVN with command-line client tools at the default location.");
                return;
            }
            m_CanSignIn = true;

            // Load admin config — display name + email come from there (used for
            // history records). SVN username is NOT stored in any committed file
            // (Phase 3 decision); svn-core reads it from this project's saved login.
            LoadAdminConfig();

            var login = FRGVersionControl.Core.Svn.SvnLogin.FetchStatus();
            if (login.status == null)
            {
                if (!m_IdentityErrorLogged)
                {
                    m_IdentityErrorLogged = true;
                    Debug.LogWarning($"[FRGVersionControl] Could not read this project's SVN login yet: {login.error} " +
                                     "File locking starts automatically once it can be read.");
                }
                ScheduleIdentityRetry();
                m_Initialized = false;
                return;
            }

            var loginName = LoginNameFrom(login.status);
            m_NameFromAdminConfig = false;
            if (!string.IsNullOrEmpty(loginName))
            {
                m_UserName = loginName;
            }
            else if (!string.IsNullOrEmpty(m_UserName))
            {
                m_NameFromAdminConfig = true;
                Debug.LogWarning(
                    "[FRGVersionControl] Using deprecated currentSvnUsername from admin-config.json " +
                    $"('{m_UserName}'). Sign in with the Setup Wizard (FRG Version Control → Setup Wizard), " +
                    "then remove that field.");
            }

            m_NoLogin = string.IsNullOrEmpty(m_UserName);
            if (m_NoLogin)
            {
                Debug.LogError(
                    "[FRGVersionControl] Not signed in to SVN for this project. " +
                    "Open FRG Version Control → Setup Wizard and sign in.");

                const string SessionShownKey = "FRGVersionControl.SetupDialogShownThisSession";
                if (!SessionState.GetBool(SessionShownKey, false))
                {
                    SessionState.SetBool(SessionShownKey, true);
                    EditorApplication.delayCall += () =>
                    {
                        if (!NeedsSignIn || EditorWindow.HasOpenInstances<FRGVersionControl.Tools.FileLockSetupWizard>()) return;
                        if (EditorWindow.HasOpenInstances<FrgVersionControlWindow>())
                        {
                            FRGVersionControl.Tools.FileLockSetupWizard.ShowWizard();
                            return;
                        }
                        bool openWizard = FrgDialogs.Confirm(
                            "manager.signIn",
                            "FRG Version Control: Sign in to SVN",
                            "FRG Version Control needs you to sign in to SVN for this project before it can manage locks.\n\n" +
                            "Click \"Open Setup Wizard\" to sign in. If TortoiseSVN already knows your login, it is one click.\n\n" +
                            "Until then, lock/unlock/commit/update from Unity will not work.",
                            "Open Setup Wizard",
                            "Later");
                        if (openWizard)
                        {
                            FRGVersionControl.Tools.FileLockSetupWizard.ShowWizard();
                        }
                    };
                }

                m_Initialized = false;
                return;
            }

            m_MachineName = System.Environment.MachineName;
            m_CachedLocks = new FileLocks();

            // Load lockable extensions
            LoadLockableFileTypesConfig();

            Debug.Log($"[FRGVersionControl] Initialized for user: {m_UserName} ({m_UserEmail}) [SVN backend]");
            m_Initialized = true;

            // Initial cache populate (best-effort; failures are non-fatal here —
            // background sync will retry every 5 min)
            try { RefreshLockCache(); } catch { /* ignore at init */ }
        }

        private bool m_IdentityErrorLogged;
        private int m_IdentityRetries;
        private double m_NextIdentityRetryAt;
        private const int MaxIdentityRetries = 6;
        private const double IdentityRetrySeconds = 10.0;

        private void ScheduleIdentityRetry()
        {
            if (m_IdentityRetries >= MaxIdentityRetries) return;
            m_IdentityRetries++;
            SvnCommandRunner.s_UnityMainSync.Post(_ =>
            {
                m_NextIdentityRetryAt = EditorApplication.timeSinceStartup + IdentityRetrySeconds;
                EditorApplication.update -= RetryIdentity;
                EditorApplication.update += RetryIdentity;
            }, null);
        }

        private void RetryIdentity()
        {
            if (EditorApplication.timeSinceStartup < m_NextIdentityRetryAt) return;
            EditorApplication.update -= RetryIdentity;
            if (!m_Initialized) Initialize();
        }

        /// <summary>Re-reads this project's SVN login after the Setup Wizard signs in: starts file
        /// locking if it was waiting for a login, otherwise picks up a changed username and refreshes
        /// the lock cache so "locked by me" follows the new account.</summary>
        public bool ReloadIdentity()
        {
            if (!m_Initialized)
            {
                m_IdentityErrorLogged = false;
                m_IdentityRetries = 0;
                Initialize();
                if (m_Initialized) IpcClient.ClearLoginRejected();
                return m_Initialized;
            }
            var login = SvnLogin.FetchStatus();
            if (login.status == null) return false;
            var name = LoginNameFrom(login.status);
            if (string.IsNullOrEmpty(name)) return false;
            m_NoLogin = false;
            m_NameFromAdminConfig = false;
            IpcClient.ClearLoginRejected();
            if (!string.Equals(name, m_UserName, StringComparison.Ordinal))
            {
                m_UserName = name;
                Debug.Log($"[FRGVersionControl] Signed in to SVN as {m_UserName}.");
            }
            try { RefreshLockCache(); } catch { }
            return true;
        }

        /// <summary>The username this project works as: its saved SVN login, or for a URL with no
        /// SVN passwords (file:, svn+ssh:) the local name svn records. Null when it needs signing in.</summary>
        internal static string LoginNameFrom(SvnLogin.Status status)
        {
            if (status == null) return null;
            return status.ProjectUsername ?? (status.usesPasswordCache ? null : status.localUsername);
        }

        /// <summary>Applies a fresh auth.logins answer on the main thread: a project without a login
        /// needs signing in; a login that appeared since (or after an unreadable start) is picked up.
        /// Does nothing where file locking is turned off or svn is missing.</summary>
        public void ApplyLoginStatus(SvnLogin.Status status)
        {
            if (!m_CanSignIn || status == null) return;
            if (string.IsNullOrEmpty(LoginNameFrom(status)))
            {
                if (!m_NameFromAdminConfig) m_NoLogin = true;
                return;
            }
            if (m_NoLogin || !m_Initialized) ReloadIdentity();
        }

        /// <summary>
        /// Load admin configuration from admin-config.json. Phase 2 Step D: also loads
        /// per-user identity fields (currentSvnUsername, currentDisplayName, currentEmail)
        /// since SVN has no `git config user.*` equivalent.
        /// </summary>
        private void LoadAdminConfig()
        {
            m_AdminEmails.Clear();
            m_UserName = null;
            m_UserEmail = null;

            string configPath = Path.Combine(SvnCommandRunner.ProjectRoot, ADMIN_CONFIG_PATH);
            if (!File.Exists(configPath))
            {
                Debug.LogWarning("[FRGVersionControl] No admin config found at " + configPath);
                return;
            }

            try
            {
                string json = File.ReadAllText(configPath);
                var config = JsonUtility.FromJson<AdminConfig>(json);

                if (config != null && config.adminEmails != null)
                {
                    foreach (var email in config.adminEmails)
                    {
                        if (!string.IsNullOrEmpty(email))
                        {
                            m_AdminEmails.Add(email.ToLowerInvariant());
                        }
                    }
                }

                if (config != null)
                {
                    m_UserName = config.currentSvnUsername;
                    m_UserEmail = config.currentEmail;
                    // currentDisplayName is unused at the manager level today; UI may consume later.
                }

                Debug.Log($"[FRGVersionControl] Loaded admin config: {m_AdminEmails.Count} admin email(s); " +
                          $"identity: username='{m_UserName}', email='{m_UserEmail}'");
            }
            catch (Exception e)
            {
                Debug.LogError($"[FRGVersionControl] Failed to load admin config: {e.Message}");
            }
        }

        /// <summary>
        /// Load lockable file types configuration from lockable-file-types.json
        /// </summary>
        private void LoadLockableFileTypesConfig()
        {
            m_LockableExtensions.Clear();

            string configPath = Path.Combine(SvnCommandRunner.ProjectRoot, LOCKABLE_TYPES_CONFIG_PATH);
            if (!File.Exists(configPath))
            {
                Debug.LogWarning("[FRGVersionControl] No lockable file types config found. All files will be lockable.");
                return;
            }

            try
            {
                string json = File.ReadAllText(configPath);
                var config = JsonUtility.FromJson<LockableFileTypesConfig>(json);

                if (config != null && config.lockableExtensions != null)
                {
                    foreach (var ext in config.lockableExtensions)
                    {
                        if (!string.IsNullOrEmpty(ext))
                        {
                            m_LockableExtensions.Add(ext.ToLowerInvariant());
                        }
                    }
                    Debug.Log($"[FRGVersionControl] Loaded {m_LockableExtensions.Count} lockable file type(s)");
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[FRGVersionControl] Failed to load lockable file types config: {e.Message}");
            }
        }

        /// <summary>
        /// Check if file locking is globally enabled via configuration
        /// </summary>
        private bool IsFRGVersionControlEnabled()
        {
            string configPath = Path.Combine(SvnCommandRunner.ProjectRoot, ADMIN_CONFIG_PATH);
            if (!File.Exists(configPath))
            {
                // If config doesn't exist, default to enabled
                return true;
            }

            try
            {
                string json = File.ReadAllText(configPath);
                var config = JsonUtility.FromJson<AdminConfig>(json);

                // If config exists but field is not set, default to enabled
                return config?.fileLockingEnabled ?? true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[FRGVersionControl] Failed to read enabled state from config: {e.Message}. Defaulting to enabled.");
                return true;
            }
        }

        /// <summary>
        /// Check if the current user is an admin (can force unlock fresh locks)
        /// </summary>
        public bool IsUserAdmin()
        {
            return m_AdminEmails.Contains(m_UserEmail?.ToLowerInvariant());
        }

        /// <summary>
        /// Translate a path to the form that should be checked against the lockable-extensions
        /// set: `.meta` paths return their underlying asset path (so a meta is lockable iff
        /// its asset is lockable); all other paths pass through unchanged. Pure path logic —
        /// does not touch the file system. Used by the OnWillSaveAssets meta-aware gate.
        /// </summary>
        public static string GetLockabilityCheckPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            return path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                ? path.Substring(0, path.Length - ".meta".Length)
                : path;
        }

        /// <summary>
        /// Check if a file type is lockable based on configuration
        /// </summary>
        public bool IsLockableFileType(string assetPath)
        {
            // If no config loaded or empty, allow all files
            if (m_LockableExtensions.Count == 0)
                return true;

            string ext = Path.GetExtension(assetPath)?.ToLowerInvariant();
            return !string.IsNullOrEmpty(ext) && m_LockableExtensions.Contains(ext);
        }

        /// <summary>Return the lockable-extension set for callers that need O(1) batch lookup
        /// (e.g., `SvnCommandRunner.AddForCommit` which propsets `svn:needs-lock` on matching
        /// paths). Returns the live HashSet — caller should treat it as read-only.</summary>
        public HashSet<string> GetLockableExtensionsSet()
        {
            return m_LockableExtensions;
        }

        /// <summary>
        /// Refresh lock cache. 0.2.44 — routes through svn-core IPC
        /// (status.allEntries with includeUpstream:true) when available; falls back to
        /// the legacy SvnCommandRunner.StatusUpstreamAll on IPC failure.
        ///
        /// Stays sync (returns bool) for source-compat with the many call sites that
        /// invoke it from sync contexts (focus changes, wc.db mtime polls, the
        /// 5-minute timer). The blocking semantics match the legacy path's
        /// Process.Start + WaitForExit pattern.
        /// </summary>
        public bool RefreshLockCache() => RefreshLockCache(out _);

        /// <summary><paramref name="skippedBusy"/> is set when the refresh was skipped because a
        /// long-exclusive op (commit/update/cleanup) is in progress — a benign transient state,
        /// not a failure. Callers use it to avoid surfacing a scary "sync failed" warning.</summary>
        public bool RefreshLockCache(out bool skippedBusy)
        {
            skippedBusy = false;
            if (!m_Initialized) return false;

            long seq = m_LockSeq.Begin();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var snapshot = TryRefreshViaIpc(out skippedBusy);
                if (snapshot == null) return false;
                IpcClient.ClearLoginRejected();
                var fresh = FileLocks.FromSvnLockInfoMap(snapshot.Locks, LockOwnerIdentifier);
                if (m_LockSeq.TryPublish(seq, () => m_CachedLocks = fresh))
                {
                    Debug.Log($"[FRGVersionControl] Refreshed locks: {fresh.locks.Count} active locks ({sw.ElapsedMilliseconds} ms)");
                    FileLockProjectWindowOverlay.RepaintProjectWindow();
                    RaiseLockCacheChanged();
                }
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError($"[FRGVersionControl] Failed to refresh lock cache: {e.Message}");
                return false;
            }
        }

        private UpstreamSnapshot TryRefreshViaIpc(out bool busy)
        {
            busy = false;
            try
            {
                var client = IpcClient;
                if (!client.IsAvailable) return null;
                var r = client.TryGetUpstreamSnapshotAsync().GetAwaiter().GetResult();
                if (r.Ok) return r.Value;
                busy = r.Busy;
                LogRefreshMiss(r.Busy, r.Error);
                return null;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[FRGVersionControl] Lock refresh failed (prior cache kept): {ex.Message}");
                return null;
            }
        }

        private static void LogRefreshMiss(bool busy, string error)
        {
            if (busy)
                Debug.Log($"[FRGVersionControl] Lock refresh skipped — an SVN operation is in progress (prior cache kept): {error}");
            else
                Debug.LogWarning($"[FRGVersionControl] Lock refresh failed (prior cache kept): {error}");
        }

        /// <summary>Refreshes the lock cache off the main thread. At most one runs at a time; a request
        /// while one runs owes exactly one more run afterwards. The new cache lands on the main thread
        /// only if nothing newer (a later refresh, a lock taken here) landed first.</summary>
        public void RequestBackgroundRefresh()
        {
            if (!m_Initialized) return;
            if (SvnCommandRunner.IsMainThread)
            {
                var overrides = FRGVersionControl.Core.OverrideMode.FileLockOverrideManager.Instance;
                m_OverridesForBackground = overrides.IsInitialized ? overrides : null;
            }
            if (!m_BackgroundFlight.TryStart()) return;
            Task.Run(RunBackgroundRefreshes);
        }

        private async Task RunBackgroundRefreshes()
        {
            do
            {
                try
                {
                    await BackgroundRefreshOnce().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[FRGVersionControl] Background lock refresh failed (prior cache kept): {ex.Message} Use Refresh in the Version Control window to retry.");
                }
            } while (m_BackgroundFlight.Finish());
        }

        private async Task BackgroundRefreshOnce()
        {
            if (!m_Initialized) return;
            long seq = m_LockSeq.Begin();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = await IpcClient.TryGetUpstreamSnapshotAsync().ConfigureAwait(false);
            long fetchMs = sw.ElapsedMilliseconds;
            if (!r.Ok)
            {
                LogRefreshMiss(r.Busy, r.Error);
                return;
            }
            var snapshot = r.Value;
            var fresh = FileLocks.FromSvnLockInfoMap(snapshot.Locks, LockOwnerIdentifier);
            m_OverridesForBackground?.RefreshFromCore();
            SvnCommandRunner.s_UnityMainSync.Post(_ => PublishBackgroundRefresh(seq, fresh, snapshot, fetchMs), null);
        }

        private void PublishBackgroundRefresh(long seq, FileLocks fresh, UpstreamSnapshot snapshot, long fetchMs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (!m_LockSeq.TryPublish(seq, () => m_CachedLocks = fresh))
            {
                Debug.Log("[FRGVersionControl] Background lock refresh superseded by a newer result; kept the newer one.");
                return;
            }
            IpcClient.ClearLoginRejected();
            FileLockProjectWindowOverlay.RepaintProjectWindow();
            try { LockCacheChanged?.Invoke(); }
            catch (Exception ex) { Debug.LogWarning($"[FRGVersionControl] LockCacheChanged subscriber threw: {ex.Message}"); }
            try { LockCacheRefreshed?.Invoke(snapshot); }
            catch (Exception ex) { Debug.LogWarning($"[FRGVersionControl] LockCacheRefreshed subscriber threw: {ex.Message}"); }
            Debug.Log($"[FRGVersionControl] Refreshed locks: {fresh.locks.Count} active locks (fetch {fetchMs} ms, main thread {sw.ElapsedMilliseconds} ms)");
        }

        private void RaiseLockCacheChanged()
        {
            SvnCommandRunner.s_UnityMainSync.Post(_ =>
            {
                try { LockCacheChanged?.Invoke(); }
                catch (Exception ex) { Debug.LogWarning($"[FRGVersionControl] LockCacheChanged subscriber threw: {ex.Message}"); }
            }, null);
        }

        /// <summary>Records locks just taken here without asking the server again. Outranks any refresh
        /// that started before the lock; svn's wc.db write then triggers the reconciling refresh.</summary>
        private void NoteLocked(IReadOnlyCollection<string> paths)
        {
            if (paths.Count == 0) return;
            m_LockSeq.PublishLocalEdit(() =>
            {
                var copy = CopyOfCache();
                foreach (var p in paths)
                {
                    copy.AddLock(new FileLock(p, LockOwnerIdentifier, LockOwnerIdentifier, Environment.MachineName) { lockId = null, lockState = "K" });
                }
                m_CachedLocks = copy;
            });
            FileLockProjectWindowOverlay.RepaintProjectWindow();
            RaiseLockCacheChanged();
        }

        private void NoteUnlocked(IReadOnlyCollection<string> paths)
        {
            if (paths.Count == 0) return;
            m_LockSeq.PublishLocalEdit(() =>
            {
                var copy = CopyOfCache();
                foreach (var p in paths) copy.RemoveLock(p);
                m_CachedLocks = copy;
            });
            FileLockProjectWindowOverlay.RepaintProjectWindow();
            RaiseLockCacheChanged();
        }

        private FileLocks CopyOfCache()
        {
            var current = m_CachedLocks;
            var copy = new FileLocks();
            if (current != null) copy.locks.AddRange(current.locks);
            return copy;
        }

        private enum LockAttempt
        {
            Locked,
            AlreadyMine,
            HeldByOther,
            Unknown,
            Failed,
        }

        private LockAttempt Interpret(LockOutcome outcome, string path, out string message, out FileLock holder)
        {
            message = null;
            holder = null;
            if (outcome.WasAcquired(path)) return LockAttempt.Locked;
            if (outcome.IsUnknown(path))
            {
                message = $"Lock outcome unknown: {outcome.unknownReason}";
                return LockAttempt.Unknown;
            }
            var failure = outcome.FailureFor(path);
            switch (LockFailureClassifier.Classify(failure, LockOwnerIdentifier))
            {
                case LockFailureKind.HeldByMe:
                    return LockAttempt.AlreadyMine;
                case LockFailureKind.HeldByOther:
                    holder = new FileLock(path, failure.heldBy, failure.heldBy, "") { lockId = null, lockState = "O" };
                    message = $"File is locked by {failure.heldBy}. Ask them to release the lock, then save again.";
                    return LockAttempt.HeldByOther;
            }
            var detail = failure?.line ?? outcome.error ?? "svn returned no result for this file.";
            message = $"Failed to acquire SVN lock: {detail.Trim()} Refresh status and retry the lock.";
            return LockAttempt.Failed;
        }

        /// <summary>
        /// Lock a file via `svn lock`. When <paramref name="skipLockableCheck"/> is true the
        /// caller has already verified lockability against the underlying asset (used for
        /// .meta paths — `.meta` is never in the lockable-extensions set, but locking the
        /// meta of a lockable asset is the whole point of the meta auto-lock path).
        /// </summary>
        public bool LockFile(string assetPath, out string errorMessage, bool skipLockableCheck = false)
        {
            errorMessage = null;

            if (!m_Initialized)
            {
                errorMessage = "File locking not initialized";
                return false;
            }

            // Check if file type is lockable (silently skip if not). Callers locking a
            // .meta path pass skipLockableCheck=true after verifying the underlying asset.
            if (!skipLockableCheck && !IsLockableFileType(assetPath))
            {
                return false;
            }

            var cached = m_CachedLocks?.FindLock(assetPath);
            if (cached != null && string.Equals(cached.owner, LockOwnerIdentifier, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var outcome = SvnCommandRunner.LockWithOutcome(new[] { assetPath }, "[FRGVersionControl] lock acquired");
            switch (Interpret(outcome, assetPath, out errorMessage, out _))
            {
                case LockAttempt.Locked:
                    NoteLocked(new[] { assetPath });
                    FileLockHistoryService.RecordLock(assetPath, m_UserEmail, m_UserName, m_MachineName);
                    Debug.Log($"[FRGVersionControl] Locked: {assetPath}");
                    return true;
                case LockAttempt.AlreadyMine:
                    NoteLocked(new[] { assetPath });
                    RequestBackgroundRefresh();
                    Debug.Log($"[FRGVersionControl] Already locked by you: {assetPath}");
                    return true;
            }
            RequestBackgroundRefresh();
            Debug.LogWarning($"[FRGVersionControl] {errorMessage}");
            return false;
        }

        /// <summary>
        /// Unlock a file via `git lfs unlock` (or `git lfs unlock --force`).
        /// </summary>
        /// <param name="assetPath">Path to the asset</param>
        /// <param name="force">Force unlock even if owned by another user (admin operation)</param>
        /// <param name="skipRevertDialog">Skip the revert dialog (used when called from RevertAndUnlockFile)</param>
        public bool UnlockFile(string assetPath, bool force = false, bool skipRevertDialog = false)
        {
            if (!m_Initialized) return false;

            // Refresh cache
            RefreshLockCache();

            var existingLock = m_CachedLocks.FindLock(assetPath);
            if (existingLock == null)
            {
                // Not locked
                return true;
            }

            // Permission: own the lock OR force-unlock as admin
            bool isLockedByMe = string.Equals(existingLock.owner, LockOwnerIdentifier, StringComparison.OrdinalIgnoreCase);
            bool canUnlock = force || isLockedByMe;

            if (!canUnlock)
            {
                Debug.LogWarning($"[FRGVersionControl] Cannot unlock file owned by {existingLock.ownerName}. Use force-unlock if you have admin privileges.");
                return false;
            }

            // Check if file has uncommitted changes (only for files locked by us, unless forced)
            if (!skipRevertDialog && (isLockedByMe || force))
            {
                bool hasChanges = SvnCommandRunner.HasUncommittedChanges(assetPath);

                if (hasChanges)
                {
                    int choice = FrgDialogs.Decide(new DialogSpec
                    {
                        Site = "manager.unlockWithChanges",
                        Title = "Unlock File with Changes",
                        Message = $"The file '{Path.GetFileName(assetPath)}' has uncommitted changes.\n\n" +
                                  "What would you like to do?",
                        Buttons = new[] { "Revert Changes", "Cancel", "Keep Changes" },
                        EnterButton = 1,
                        SafeButton = 1,
                        SafeOutcome = "Nothing was reverted or unlocked.",
                    });

                    if (choice == 1)
                    {
                        Debug.Log($"[FRGVersionControl] Unlock cancelled by user for: {assetPath}");
                        return false;
                    }
                    else if (choice == 0)
                    {
                        bool reverted = SvnCommandRunner.Revert(new[] { assetPath }, alsoRevertMeta: true).success;
                        if (!reverted)
                        {
                            Debug.LogError($"[FRGVersionControl] Failed to revert file: {assetPath}");
                            return false;
                        }

                        Debug.Log($"[FRGVersionControl] Reverted changes for: {assetPath}");
                        AssetDatabase.Refresh();
                    }
                    // choice == 2: Keep Changes — continue with unlock without reverting
                }
            }

            // Release SVN lock
            var result = SvnCommandRunner.Unlock(new[] { assetPath }, force: force);
            if (!result.success)
            {
                Debug.LogError($"[FRGVersionControl] Failed to release SVN lock: {(string.IsNullOrEmpty(result.error) ? result.output : result.error)}");
                return false;
            }

            NoteUnlocked(new[] { assetPath });
            FileLockHistoryService.RecordUnlock(assetPath, m_UserEmail, m_UserName, m_MachineName, force);
            Debug.Log($"[FRGVersionControl] Unlocked: {assetPath}");
            return true;
        }

        /// <summary>
        /// Check if file is locked
        /// </summary>
        public FileLock GetFileLock(string assetPath)
        {
            return m_CachedLocks?.FindLock(assetPath);
        }

        /// <summary>
        /// Check if file is locked by current user.
        /// (Phase 2 LFS rewrite: same-user-different-machine is invisible — LFS doesn't track machine.)
        /// </summary>
        public bool IsLockedByMe(string assetPath)
        {
            // Phase 2 LFS rewrite: pass username (LFS owner identifier), not email.
            return m_CachedLocks?.IsLockedByUser(assetPath, LockOwnerIdentifier, m_MachineName) ?? false;
        }

        /// <summary>
        /// Check if file is locked by someone else.
        /// </summary>
        public bool IsLockedByOther(string assetPath)
        {
            return m_CachedLocks?.IsLockedByOther(assetPath, LockOwnerIdentifier, m_MachineName) ?? false;
        }

        /// <summary>
        /// Get all current locks (for UI display)
        /// </summary>
        public List<FileLock> GetAllLocks()
        {
            return m_CachedLocks?.locks ?? new List<FileLock>();
        }

        /// <summary>
        /// Revert a file to its last committed state and unlock it
        /// </summary>
        public bool RevertAndUnlockFile(string assetPath)
        {
            if (!m_Initialized) return false;
            if (!IsLockedByMe(assetPath))
            {
                Debug.LogWarning($"[FRGVersionControl] Cannot revert and unlock - file is not locked by you: {assetPath}");
                return false;
            }
            var result = RevertAndUnlockFilesAsync(new[] { assetPath }).GetAwaiter().GetResult();
            ApplyRevertUnlockCompletion(result);
            foreach (var f in result.GetFailed())
            {
                Debug.LogError($"[FRGVersionControl] Revert and unlock failed for {f.path}: {f.errorMessage}");
            }
            return result.allSucceeded;
        }

        /// <summary>
        /// Batched revert-and-unlock (0.2.89): one <c>mutate.revert</c> for every path (plus
        /// .meta siblings), one <c>lock.release</c> for the paths the lock cache says are mine
        /// AND whose revert succeeded or was unchanged, one history record, one lock-cache
        /// refresh. IPC only — safe off the main thread; the caller runs
        /// <see cref="ApplyRevertUnlockCompletion"/> on the main thread afterwards.
        /// </summary>
        public async Task<RevertUnlockBatchResult> RevertAndUnlockFilesAsync(IList<string> assetPaths, IProgress<string> progress = null)
        {
            var result = new RevertUnlockBatchResult();
            if (assetPaths == null || assetPaths.Count == 0) return result;
            if (!m_Initialized)
            {
                foreach (var p in assetPaths) result.Add(p, false, "File locking not initialized. Run the Setup Wizard, then retry.");
                return result;
            }

            var lockedByMe = new HashSet<string>(assetPaths.Where(IsLockedByMe), StringComparer.OrdinalIgnoreCase);
            progress?.Report($"Reverting {assetPaths.Count} file(s)…");
            var revert = await SvnCommandRunner.RevertDetailedAsync(assetPaths.ToArray(), alsoRevertMeta: true).ConfigureAwait(false);

            var toUnlock = assetPaths.Where(p => lockedByMe.Contains(p) && !revert.IsUnknown(p) && revert.FailureFor(p) == null
                                                 && (revert.success || revert.WasReverted(p) || revert.IsUnchanged(p))).ToList();
            UnlockOutcome unlock = null;
            Debug.Log($"[FRGVersionControl] revert+unlock batch: {assetPaths.Count} path(s), {lockedByMe.Count} locked by me, revert reverted={revert.reverted.Count} failed={revert.failed.Count} unchanged={revert.unchanged.Count} unknown={revert.unknown.Count}, unlocking {toUnlock.Count}");
            if (toUnlock.Count > 0)
            {
                progress?.Report($"Releasing {toUnlock.Count} lock(s)…");
                unlock = await SvnCommandRunner.UnlockDetailedAsync(toUnlock.ToArray(), force: false).ConfigureAwait(false);
            }

            foreach (var p in assetPaths)
            {
                if (revert.IsUnknown(p))
                {
                    result.unknownPaths.Add(p);
                    result.unknownReason = revert.unknownReason;
                    result.Add(p, false, "Outcome unknown: " + revert.unknownReason);
                    continue;
                }
                var rf = revert.FailureFor(p);
                if (rf != null)
                {
                    result.Add(p, false, "Revert failed: " + rf.error);
                    continue;
                }
                if (!revert.success && !revert.WasReverted(p) && !revert.IsUnchanged(p))
                {
                    result.Add(p, false, "Revert failed: " + (revert.error ?? "no response for this path. Refresh status before retrying."));
                    continue;
                }
                if (revert.WasReverted(p)) result.revertedPaths.Add(p);

                if (!lockedByMe.Contains(p))
                {
                    result.Add(p, true, "Reverted; was not locked by you");
                    continue;
                }
                if (unlock != null && unlock.WasReleased(p))
                {
                    result.releasedPaths.Add(p);
                    result.Add(p, true);
                    continue;
                }
                if (unlock != null && unlock.IsUnknown(p))
                {
                    result.unknownPaths.Add(p);
                    result.unknownReason = unlock.unknownReason;
                    result.Add(p, false, "Reverted; lock outcome unknown: " + unlock.unknownReason);
                    continue;
                }
                var uf = unlock?.FailureFor(p);
                var detail = uf != null ? uf.line : (unlock?.error ?? "no response for this path.");
                var suffix = detail.TrimEnd().EndsWith(".") && detail.Contains("Refresh status") ? "" : " Refresh status and retry the unlock.";
                result.Add(p, false, $"Reverted, but the lock was not released: {detail}{suffix}");
            }

            if (result.releasedPaths.Count > 0)
            {
                await FileLockHistoryService.RecordUnlocksIpcAsync(result.releasedPaths, m_UserEmail, m_UserName, m_MachineName, false).ConfigureAwait(false);
            }
            RefreshLockCache();
            return result;
        }

        /// <summary>Main-thread completion for <see cref="RevertAndUnlockFilesAsync"/>: local
        /// history write, asset reimport, Project-window repaint.</summary>
        public void ApplyRevertUnlockCompletion(RevertUnlockBatchResult result)
        {
            if (result == null) return;
            if (result.releasedPaths.Count > 0)
            {
                FileLockHistoryService.RecordUnlocksLocal(result.releasedPaths, m_UserEmail, m_UserName, m_MachineName, false);
            }
            if (result.revertedPaths.Count > 0)
            {
                AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
            }
            FileLockProjectWindowOverlay.RepaintProjectWindow();
        }

        /// <summary>
        /// Lock multiple files. Phase 2 LFS rewrite: best-effort per-file (LFS has no batch
        /// lock API; each `git lfs lock` is independent server-side). The previous implementation
        /// was transactional via single commit/push — that semantics no longer applies.
        /// Already-acquired locks are NOT rolled back if a subsequent file fails.
        /// When <paramref name="skipLockableCheck"/> is true, all input paths are treated as
        /// lockable — used by the meta auto-lock path where callers have verified lockability
        /// via the underlying asset (`.meta` itself is never in the lockable-extensions set).
        /// </summary>
        public BatchLockResult BatchLockFiles(List<string> assetPaths, bool skipLockableCheck = false)
        {
            var result = new BatchLockResult();

            if (!m_Initialized)
            {
                foreach (var path in assetPaths ?? new List<string>())
                {
                    result.AddResult(path, false, "File locking not initialized");
                }
                return result;
            }

            if (assetPaths == null || assetPaths.Count == 0)
            {
                return result;
            }

            // Filter non-lockable (skipped entirely when caller has pre-verified lockability)
            var lockablePaths = skipLockableCheck ? assetPaths : assetPaths.Where(p => IsLockableFileType(p)).ToList();
            var nonLockablePaths = skipLockableCheck ? new List<string>() : assetPaths.Where(p => !IsLockableFileType(p)).ToList();

            foreach (var path in nonLockablePaths)
            {
                result.AddResult(path, true, "File type not lockable (skipped)");
            }

            if (lockablePaths.Count == 0)
            {
                return result;
            }

            var cache = m_CachedLocks;
            var nowMine = new List<string>();
            int successCount = 0;
            bool cacheWasStale = false;
            foreach (var assetPath in lockablePaths)
            {
                var cached = cache?.FindLock(assetPath);
                if (cached != null && string.Equals(cached.owner, LockOwnerIdentifier, StringComparison.OrdinalIgnoreCase))
                {
                    result.AddResult(assetPath, true, "Already locked by you");
                    continue;
                }

                var outcome = SvnCommandRunner.LockWithOutcome(new[] { assetPath }, "[FRGVersionControl] batch lock");
                switch (Interpret(outcome, assetPath, out var message, out var holder))
                {
                    case LockAttempt.Locked:
                        result.AddResult(assetPath, true);
                        FileLockHistoryService.RecordLock(assetPath, m_UserEmail, m_UserName, m_MachineName);
                        nowMine.Add(assetPath);
                        successCount++;
                        break;
                    case LockAttempt.AlreadyMine:
                        result.AddResult(assetPath, true, "Already locked by you");
                        nowMine.Add(assetPath);
                        cacheWasStale = true;
                        break;
                    default:
                        result.AddResult(assetPath, false, message, holder);
                        cacheWasStale = true;
                        break;
                }
            }

            NoteLocked(nowMine);
            if (cacheWasStale) RequestBackgroundRefresh();
            if (successCount > 0)
            {
                Debug.Log($"[FRGVersionControl] Batch locked {successCount} file(s) (best-effort; partial failures preserved)");
            }

            return result;
        }

        /// <summary>
        /// Unlock multiple files. Phase 2 LFS rewrite: best-effort per-file. Revert dialog
        /// is shown once up front for any files with uncommitted changes; the user's choice
        /// applies to all of them in this batch.
        /// </summary>
        public BatchUnlockResult BatchUnlockFiles(List<string> assetPaths, bool force = false, bool skipRevertDialog = false)
        {
            var result = new BatchUnlockResult();

            if (!m_Initialized)
            {
                foreach (var path in assetPaths ?? new List<string>())
                {
                    result.AddResult(path, false, "File locking not initialized");
                }
                return result;
            }

            if (assetPaths == null || assetPaths.Count == 0)
            {
                return result;
            }

            RefreshLockCache();

            // Categorize
            var filesToUnlock = new List<(string path, FileLock existingLock)>();
            var filesWithChanges = new List<string>();
            var unauthorizedFiles = new List<(string path, FileLock existingLock)>();

            foreach (var assetPath in assetPaths)
            {
                var existingLock = m_CachedLocks.FindLock(assetPath);
                if (existingLock == null)
                {
                    result.AddResult(assetPath, true, "File was not locked");
                    continue;
                }

                bool isLockedByMe = string.Equals(existingLock.owner, LockOwnerIdentifier, StringComparison.OrdinalIgnoreCase);
                bool canUnlock = force || isLockedByMe;

                if (!canUnlock)
                {
                    unauthorizedFiles.Add((assetPath, existingLock));
                    continue;
                }

                filesToUnlock.Add((assetPath, existingLock));
            }

            if (!skipRevertDialog && filesToUnlock.Count > 0)
            {
                var changed = SvnCommandRunner.FilterChanged(filesToUnlock.Select(f => f.path).ToArray());
                if (changed == null)
                {
                    FrgDialogs.Notice(NoticeSeverity.Warning, "manager.unlockStatusUnavailable", "Unlock Files",
                        "Could not read SVN status for the selection. Wait for the in-progress operation to finish, then retry.");
                    foreach (var (path, _) in filesToUnlock) result.AddResult(path, false, "Unlock skipped: SVN status unavailable. Retry after the in-progress operation finishes.");
                    return result;
                }
                filesWithChanges.AddRange(changed);
            }

            // Unauthorized files
            foreach (var (path, existingLock) in unauthorizedFiles)
            {
                result.AddResult(path, false,
                    $"Cannot unlock file owned by {existingLock.ownerName} (force-unlock requires admin)",
                    existingLock);
            }

            // Single dialog for files with changes
            bool revertChanges = false;
            if (!skipRevertDialog && filesWithChanges.Count > 0)
            {
                string fileList = string.Join("\n", filesWithChanges.Take(10).Select(f => $"  • {Path.GetFileName(f)}"));
                if (filesWithChanges.Count > 10)
                {
                    fileList += $"\n  ... and {filesWithChanges.Count - 10} more";
                }

                int choice = FrgDialogs.Decide(new DialogSpec
                {
                    Site = "manager.unlockFilesWithChanges",
                    Title = "Unlock Files with Changes",
                    Message = $"{filesWithChanges.Count} file(s) have uncommitted changes:\n\n{fileList}\n\n" +
                              "What would you like to do?",
                    Buttons = new[] { "Revert Changes", "Cancel", "Keep Changes" },
                    EnterButton = 1,
                    SafeButton = 1,
                    SafeOutcome = "Nothing was reverted or unlocked.",
                });

                if (choice == 1)
                {
                    foreach (var path in assetPaths)
                    {
                        result.AddResult(path, false, "Unlock cancelled by user");
                    }
                    return result;
                }

                revertChanges = (choice == 0);
            }

            // Revert if requested
            if (revertChanges && filesWithChanges.Count > 0)
            {
                var revert = SvnCommandRunner.RevertDetailedAsync(filesWithChanges.ToArray(), alsoRevertMeta: true).GetAwaiter().GetResult();
                foreach (var path in filesWithChanges)
                {
                    if (revert.WasReverted(path))
                    {
                        result.revertedPaths.Add(path);
                        result.revertedCount++;
                    }
                    else
                    {
                        var rf = revert.FailureFor(path);
                        Debug.LogError($"[FRGVersionControl] Failed to revert file: {path}: {rf?.error ?? revert.unknownReason ?? revert.error}");
                    }
                }

                if (result.revertedCount > 0)
                {
                    AssetDatabase.Refresh();
                }
            }

            var unlock = SvnCommandRunner.UnlockDetailedAsync(filesToUnlock.Select(f => f.path).ToArray(), force: force).GetAwaiter().GetResult();
            var released = new List<string>();
            foreach (var (assetPath, existingLock) in filesToUnlock)
            {
                if (unlock.WasReleased(assetPath))
                {
                    result.AddResult(assetPath, true);
                    released.Add(assetPath);
                }
                else if (unlock.IsUnknown(assetPath))
                {
                    result.AddResult(assetPath, false, "Outcome unknown: " + unlock.unknownReason);
                }
                else
                {
                    var uf = unlock.FailureFor(assetPath);
                    result.AddResult(assetPath, false,
                        $"Failed to release SVN lock: {uf?.line ?? unlock.error ?? "no response for this path"} Refresh status and retry.");
                }
            }

            if (released.Count > 0)
            {
                FileLockHistoryService.RecordUnlocksLocal(released, m_UserEmail, m_UserName, m_MachineName, force);
                FileLockHistoryService.RecordUnlocksIpcAsync(released, m_UserEmail, m_UserName, m_MachineName, force).GetAwaiter().GetResult();
                NoteUnlocked(released);
                Debug.Log($"[FRGVersionControl] Batch unlocked {released.Count} file(s) (best-effort)");
            }

            return result;
        }
    }

    /// <summary>
    /// Admin configuration data structure (admin-config.json schema).
    /// </summary>
    [Serializable]
    public class AdminConfig
    {
        public string[] adminEmails;
        public bool fileLockingEnabled = true;

        /// <summary>
        /// SVN username this user authenticates as (e.g. "admin" or "artist"). MUST match
        /// the username SVN stamps on locks; otherwise IsLockedByMe returns false silently.
        /// Phase 2 Step D: required field — Initialize() refuses to operate if unset.
        /// </summary>
        public string currentSvnUsername;

        /// <summary>Human-readable display name for UI / history. Optional.</summary>
        public string currentDisplayName;

        /// <summary>Contact email for history / audit. Optional.</summary>
        public string currentEmail;
    }

    /// <summary>
    /// Lockable file types configuration data structure
    /// </summary>
    [Serializable]
    public class LockableFileTypesConfig
    {
        public string[] lockableExtensions;
    }
}
