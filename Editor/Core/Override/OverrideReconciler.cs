using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using FRGVersionControl.Core.Svn;
using FRGVersionControl.Core.Dialogs;
using FRGVersionControl.UI.Dialogs;

namespace FRGVersionControl.Core.OverrideMode
{
    internal enum ModeAChoice
    {
        KeepForNow,
        KeepAndMuteForSession,
        Discard,
    }

    /// <summary>
    /// Checks every Ignore-on-Commit entry against the upstream status a background lock refresh
    /// just read (one server call per sync, however many overrides exist):
    ///   Mode A — the file changed on the server since the override started (`outOfDate`). The user
    ///            keeps their edits unless they explicitly choose, and confirm, to discard them.
    ///   Mode B — the lock the override was taken against has been released. Non-modal notice.
    /// Runs on the main thread from <see cref="FileLockManager.LockCacheRefreshed"/>; waits while in
    /// play mode, compiling, or importing. Modes F/G/H were dropped in the SVN port (Phase 2 §5.4).
    /// </summary>
    public static class OverrideReconciler
    {
        private const string MuteModeASessionKey = "FRGVersionControl.IgnoreOnCommit.ModeAMutedThisSession";

        private static UpstreamSnapshot s_Deferred;

        public static void Reconcile(UpstreamSnapshot snapshot)
        {
            if (snapshot == null) return;
            if (ShouldDefer())
            {
                if (s_Deferred == null) EditorApplication.update += RetryDeferred;
                s_Deferred = snapshot;
                return;
            }
            ReconcileNow(snapshot);
        }

        private static bool ShouldDefer() =>
            EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating;

        private static void RetryDeferred()
        {
            if (ShouldDefer()) return;
            EditorApplication.update -= RetryDeferred;
            var snapshot = s_Deferred;
            s_Deferred = null;
            if (snapshot != null) ReconcileNow(snapshot);
        }

        private static void ReconcileNow(UpstreamSnapshot snapshot)
        {
            var manager = FileLockOverrideManager.Instance;
            if (!manager.IsInitialized) return;
            var entries = manager.GetAllOverrides();
            if (entries.Count == 0) return;

            CheckModeB_LockReleasedUpstream(entries, snapshot);
            foreach (var entry in entries)
            {
                if (snapshot.IsOutOfDate(entry.path)) CheckModeA_UpstreamChanged(entry);
            }
        }

        /// <summary>Maps the Mode A dialog's button (0 = "Keep my edits", also Enter, Escape, closing the
        /// window and a Unity CLI close; 1 = "Keep my edits, mute these warnings"; 2 = "Discard my edits…")
        /// to a choice. Only button 2 followed by a confirmed discard discards. Button 1 keeps the edits and
        /// also mutes Mode A warnings for every file until Unity restarts.</summary>
        internal static ModeAChoice MapModeAChoice(int dialogButton, bool discardConfirmed)
        {
            if (dialogButton == 2 && discardConfirmed) return ModeAChoice.Discard;
            return dialogButton == 1 ? ModeAChoice.KeepAndMuteForSession : ModeAChoice.KeepForNow;
        }

        /// <summary>The discard confirmation's button: only the explicit third button confirms; Enter
        /// (button 0), Escape and closing (button 1) keep the edits.</summary>
        internal static bool IsDiscardConfirmed(int confirmButton) => confirmButton == 2;

        // -------------------- Mode A: file changed on the server ----------------------

        private static void CheckModeA_UpstreamChanged(OverrideEntry entry)
        {
            string sessionKey = $"FRGVersionControl.IgnoreOnCommit.NotifiedModeA.{entry.path}";
            if (SessionState.GetBool(sessionKey, false)) return;
            SessionState.SetBool(sessionKey, true);

            if (SessionState.GetBool(MuteModeASessionKey, false))
            {
                Debug.Log($"[FRGVersionControl.IgnoreOnCommit] '{entry.path}' changed on the server while it is in " +
                          "Ignore on Commit. Warnings are muted for this session; your local edits are kept.");
                return;
            }

            string file = Path.GetFileName(entry.path);
            int button = FrgDialogs.Decide(new DialogSpec
            {
                Site = "override.changedOnServer",
                Title = "File changed on the server",
                Message = $"{file} changed on the server after you set Ignore on Commit on it " +
                          $"(you started from revision r{entry.pre_ignore_on_commit_revision}).\n\n" +
                          $"Path: {entry.path}\n\n" +
                          "Your local edits are kept unless you choose to discard them. Discarding throws away " +
                          "your local edits to this file and replaces it with the server's version.\n\n" +
                          "Keeping your edits silences this warning for this file until Unity restarts.",
                Buttons = new[] { "Keep my edits", "Keep my edits, mute these warnings", "Discard my edits…" },
                EnterButton = 0,
                SafeButton = 0,
                SafeOutcome = "Your local edits are kept; this file isn't asked about again until Unity restarts.",
            });

            bool confirmed = button == 2 && IsDiscardConfirmed(FrgDialogs.Decide(new DialogSpec
            {
                Site = "override.confirmDiscard",
                Title = "Discard your local edits?",
                Message = $"This throws away your local edits to {file} and replaces the file with the server's " +
                          "version. This cannot be undone.\n\n" + entry.path,
                Buttons = new[] { "Keep my edits", "Cancel", "Discard my edits and update" },
                EnterButton = 0,
                SafeButton = 1,
                SafeOutcome = "Your local edits are kept.",
            }));

            switch (MapModeAChoice(button, confirmed))
            {
                case ModeAChoice.KeepAndMuteForSession:
                    SessionState.SetBool(MuteModeASessionKey, true);
                    break;
                case ModeAChoice.Discard:
                    DiscardAndUpdate(entry);
                    break;
            }
        }

        private static void DiscardAndUpdate(OverrideEntry entry)
        {
            if (!FileLockOverrideManager.Instance.ClearIgnoreOnCommit(entry.path, out string err))
            {
                Debug.LogError($"[FRGVersionControl.IgnoreOnCommit] Could not discard your edits to '{entry.path}': {err} " +
                               "Your edits and Ignore on Commit are kept; end it from the Changes tab when ready.");
                return;
            }
            var update = SvnCommandRunner.Update(entry.path);
            if (!update.success)
            {
                Debug.LogWarning($"[FRGVersionControl.IgnoreOnCommit] Your edits to '{entry.path}' were discarded, but the update " +
                                 $"failed: {update.error} Run Update from the Version Control window to take the server's version.");
            }
        }

        // -------------------- Mode B: lock released upstream ---------------------

        private static void CheckModeB_LockReleasedUpstream(List<OverrideEntry> entries, UpstreamSnapshot snapshot)
        {
            var locks = new Dictionary<string, SvnLockInfo>(PathKey.Comparer);
            foreach (var kv in snapshot.Locks) locks[PathKey.Normalize(kv.Key)] = kv.Value;

            foreach (var entry in entries)
            {
                if (string.IsNullOrEmpty(entry.lock_holder_at_start)) continue;

                if (locks.TryGetValue(PathKey.Normalize(entry.path), out var current) &&
                    current != null &&
                    current.state != LockState.None &&
                    string.Equals(current.lockOwner, entry.lock_holder_at_start, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string sessionKey = $"FRGVersionControl.IgnoreOnCommit.NotifiedModeB.{entry.path}.{entry.lock_holder_at_start}";
                if (SessionState.GetBool(sessionKey, false)) continue;
                SessionState.SetBool(sessionKey, true);

                Debug.Log($"[FRGVersionControl.IgnoreOnCommit] Mode B: lock released upstream for " +
                          $"'{entry.path}' (was held by '{entry.lock_holder_at_start}'). " +
                          "Consider converting your ignore-on-commit entry to a real lock + commit.");

                if (EditorWindow.focusedWindow != null)
                {
                    EditorWindow.focusedWindow.ShowNotification(
                        new GUIContent($"Lock released on {Path.GetFileName(entry.path)} — " +
                                       "convert via Tools → File Locking?"));
                }
            }
        }
    }
}
