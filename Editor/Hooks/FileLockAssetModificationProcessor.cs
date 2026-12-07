using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using FRGVersionControl.Core;
using FRGVersionControl.Core.Dialogs;
using FRGVersionControl.Core.OverrideMode;
using FRGVersionControl.Core.SaveImpact;
using FRGVersionControl.UI;
using FRGVersionControl.UI.Dialogs;

namespace FRGVersionControl.Hooks
{
    /// <summary>
    /// Intercepts asset save operations to enforce file locking
    /// </summary>
    public class FileLockAssetModificationProcessor : AssetModificationProcessor
    {
        /// <summary>
        /// Represents the result of a file operation during save
        /// </summary>
        private class FileOperationResult
        {
            public enum Status
            {
                Success,           // Successfully locked
                FailedToLock,      // Couldn't lock (with error)
                LockedByOther,     // Locked by different user/machine
                AlreadyLockedByMe, // Already locked by current user - OK to save
                Skipped            // Skipped (.meta, non-lockable, untracked)
            }

            public string path;
            public Status status;
            public string errorMessage;
            public FileLock existingLock;
            public bool canForceUnlock;
            public bool newLock;
        }

        /// <summary>
        /// Called before saving assets. Files in Ignore on Commit are saved without a lock. Files the save
        /// would lock are checked first: a file whose save would change nothing, or only TextMeshPro's runtime
        /// data, is left out of the save (no lock, still edited in memory). While Unity is closing, the quit
        /// prompt's answer decides instead.
        /// </summary>
        static string[] OnWillSaveAssets(string[] paths)
        {
            if (!FileLockManager.Instance.IsInitialized)
            {
                return paths;
            }

            if (!FileLockManager.AutoLockEnabled)
            {
                return paths;
            }

            if (FRGVersionControl.Services.FileLockSilenceService.IsTemporarilyDisabled)
            {
                return paths;
            }

            if (QuitSaveFlow.Asking) return QuitSaveFlow.WhileAsking(paths);
            var quitAnswer = QuitSaveFlow.Current;
            if (quitAnswer != null) return QuitSaveFlow.ApplyToSave(paths, quitAnswer);

            bool silenced = FRGVersionControl.Services.FileLockSilenceService.IsSilenced;
            var results = new List<FileOperationResult>();
            var toCheck = new List<string>();
            var routes = new Dictionary<string, (SaveRoute route, FileLock existingLock)>(PathKey.Comparer);

            foreach (string path in paths)
            {
                var route = SaveRouting.Route(path, out var existingLock, out var reason);
                switch (route)
                {
                    case SaveRoute.IgnoreOnCommit:
                        Debug.Log($"[FRGVersionControl] Saving ignore-on-commit file: {path}");
                        results.Add(new FileOperationResult { path = path, status = FileOperationResult.Status.AlreadyLockedByMe });
                        break;
                    case SaveRoute.NothingToLock:
                        if (reason == SaveRouting.ReasonNewFile || reason == SaveRouting.ReasonUncommitted)
                            Debug.Log($"[FRGVersionControl] Not locking on save ({reason}): {path}");
                        results.Add(new FileOperationResult { path = path, status = FileOperationResult.Status.Skipped });
                        break;
                    case SaveRoute.LockedByMe:
                        Debug.Log($"[FRGVersionControl] Saving locked file: {path}");
                        results.Add(new FileOperationResult { path = path, status = FileOperationResult.Status.AlreadyLockedByMe });
                        break;
                    default:
                        routes[path] = (route, existingLock);
                        toCheck.Add(path);
                        break;
                }
            }

            var check = silenced || toCheck.Count == 0 ? null : SaveImpactGate.Check(toCheck, "Saving");
            var filesToLock = new List<string>();
            var lockedByOther = new List<(string path, FileLock existingLock)>();
            foreach (var path in toCheck)
            {
                if (check != null && check.LeavesOut(path))
                {
                    if (check.RuntimeDataOnly.Contains(path)) SaveImpactGate.AnnounceRuntimeDataOnly(path);
                    continue;
                }
                var (route, existingLock) = routes[path];
                if (route == SaveRoute.LockedByOther) lockedByOther.Add((path, existingLock));
                else filesToLock.Add(path);
            }

            foreach (var (path, existingLock) in lockedByOther)
            {
                bool isSameEmail = existingLock.owner == FileLockManager.Instance.UserName /* Phase 2 LFS: owner == username, not email */;
                bool isAdmin = FileLockManager.Instance.IsUserAdmin();
                results.Add(new FileOperationResult
                {
                    path = path,
                    status = FileOperationResult.Status.LockedByOther,
                    existingLock = existingLock,
                    canForceUnlock = isSameEmail && isAdmin
                });
            }

            if (lockedByOther.Count > 0) FileLockManager.Instance.RequestBackgroundRefresh();

            if (filesToLock.Count > 0)
            {
                // skipLockableCheck: routing already checked lockability (against the asset path for
                // .meta entries); without it the manager would re-check the raw .meta extension and drop them.
                if (filesToLock.Count >= 2)
                {
                    Debug.Log($"[FRGVersionControl] Batch auto-locking {filesToLock.Count} files...");
                    var batchResult = FileLockManager.Instance.BatchLockFiles(filesToLock, skipLockableCheck: true);
                    foreach (var fileResult in batchResult.results)
                    {
                        if (fileResult.success)
                        {
                            Debug.Log($"[FRGVersionControl] Auto-locked: {fileResult.path}");
                            results.Add(new FileOperationResult
                            {
                                path = fileResult.path,
                                status = FileOperationResult.Status.Success,
                                newLock = string.IsNullOrEmpty(fileResult.errorMessage)
                            });
                        }
                        else
                        {
                            Debug.LogWarning($"[FRGVersionControl] Failed to lock: {fileResult.path} - {fileResult.errorMessage}");
                            results.Add(new FileOperationResult
                            {
                                path = fileResult.path,
                                status = FileOperationResult.Status.FailedToLock,
                                errorMessage = fileResult.errorMessage,
                                existingLock = fileResult.existingLock
                            });
                        }
                    }
                }
                else
                {
                    string path = filesToLock[0];
                    bool success = FileLockManager.Instance.LockFile(path, out string errorMessage, skipLockableCheck: true);
                    if (success)
                    {
                        Debug.Log($"[FRGVersionControl] Auto-locked: {path}");
                        results.Add(new FileOperationResult { path = path, status = FileOperationResult.Status.Success, newLock = true });
                    }
                    else
                    {
                        Debug.LogWarning($"[FRGVersionControl] Failed to lock: {path} - {errorMessage}");
                        results.Add(new FileOperationResult
                        {
                            path = path,
                            status = FileOperationResult.Status.FailedToLock,
                            errorMessage = errorMessage
                        });
                    }
                }
            }

            return HandleBatchedResults(results, silenced);
        }

        /// <summary>
        /// Asks about files that couldn't be locked and returns the paths to save.
        /// </summary>
        private static string[] HandleBatchedResults(List<FileOperationResult> results, bool silenced)
        {
            var successResults = results.Where(r => r.status == FileOperationResult.Status.Success).ToList();
            var failedResults = results.Where(r => r.status == FileOperationResult.Status.FailedToLock).ToList();
            var lockedByOtherResults = results.Where(r => r.status == FileOperationResult.Status.LockedByOther).ToList();

            var saveablePaths = new List<string>();
            saveablePaths.AddRange(successResults.Select(r => r.path));
            saveablePaths.AddRange(results.Where(r => r.status == FileOperationResult.Status.AlreadyLockedByMe).Select(r => r.path));
            saveablePaths.AddRange(results.Where(r => r.status == FileOperationResult.Status.Skipped).Select(r => r.path));

            // Silenced: a batch tool asked for no prompts. The save goes ahead and is logged; the commit-time
            // needs-lock check still protects the repository. Nothing destructive is done on the user's behalf.
            if (lockedByOtherResults.Count > 0)
            {
                if (silenced)
                {
                    foreach (var r in lockedByOtherResults)
                        Debug.LogWarning($"[FRGVersionControl] Save of file locked by {r.existingLock?.ownerName ?? "another user"} not blocked (prompts silenced): {DisplayPath(r.path)}");
                    saveablePaths.AddRange(lockedByOtherResults.Select(r => r.path));
                }
                else
                {
                    var overriddenPaths = HandleLockedByOtherDialog(lockedByOtherResults, saveablePaths.Count);
                    saveablePaths = BuildSaveableListAfterOverride(saveablePaths, overriddenPaths);
                }
            }

            if (failedResults.Count > 0)
            {
                bool saveAnyway = silenced || !HandleFailedLocksDialog(failedResults, saveablePaths.Count);
                if (silenced)
                {
                    foreach (var r in failedResults)
                        Debug.LogWarning($"[FRGVersionControl] Auto-lock failed, saving unlocked (prompts silenced): {DisplayPath(r.path)} - {r.errorMessage}");
                }
                if (saveAnyway)
                {
                    saveablePaths.AddRange(failedResults.Select(r => r.path));
                }
                else
                {
                    Debug.LogWarning($"[FRGVersionControl] Didn't save {failedResults.Count} file(s) that couldn't be locked: " +
                                     string.Join(", ", failedResults.Select(r => DisplayPath(r.path))) + ". They are still edited in memory; lock them, then save again.");
                }
            }

            var newLocks = successResults.Where(r => r.newLock).ToList();
            if (!silenced && !FrgDialogs.IsQuitting && newLocks.Count > 0 && saveablePaths.Count > 0)
            {
                ShowSuccessSummary(newLocks);
            }

            FileLockProjectWindowOverlay.ScheduleRefreshGlobalSvnStatusCache();

            return saveablePaths.ToArray();
        }

        /// <summary>
        /// Surfaces the OverrideOnSaveWindow for files locked by other users. The user picks which paths to
        /// put into Ignore on Commit; each path SetIgnoreOnCommit accepts is returned to be saved.
        /// Force Unlock stays in the Version Control window's Locks tab and the Project context menu.
        /// </summary>
        private static List<string> HandleLockedByOtherDialog(List<FileOperationResult> lockedResults, int saveableFileCount)
        {
            var window = OverrideOnSaveWindow.Create(
                lockedResults.Select(r => (r.path, r.existingLock)),
                otherSaveableCount: saveableFileCount);
            window.titleContent = new GUIContent(OverrideOnSaveWindow.Title);
            window.minSize = new Vector2(600, 320);
            int answer = FrgDialogs.ShowModalWindow(window, new DialogSpec
            {
                Site = "saveHook.ignoreOnCommitPicker",
                Title = OverrideOnSaveWindow.Title,
                Message = "These files are locked by other users: " + string.Join(", ", lockedResults.Select(r => DisplayPath(r.path))) +
                          ". Pick the ones to save into Ignore on Commit, or cancel to leave them unsaved.",
                Buttons = OverrideOnSaveWindow.Buttons,
                EnterButton = -1,
                SafeButton = 1,
                SafeOutcome = "The files locked by other users weren't saved. They are still edited in memory.",
            });

            if (answer != OverrideOnSaveWindow.SaveButton || window == null || window.SelectedPaths.Count == 0)
            {
                return new List<string>();
            }

            var overridden = new List<string>();
            var failures = new List<(string path, string err)>();
            foreach (var path in window.SelectedPaths)
            {
                if (FileLockOverrideManager.Instance.SetIgnoreOnCommit(path, out string err))
                {
                    overridden.Add(path);
                    Debug.Log($"[FRGVersionControl] Save-with-ignore-on-commit: set on {path}");
                }
                else
                {
                    failures.Add((path, err));
                }
            }

            if (failures.Count > 0)
            {
                var msg = string.Join("\n", failures.Select(f => $"• {DisplayPath(f.path)} — {f.err}"));
                Later(() => FrgDialogs.Notice(NoticeSeverity.Error, "saveHook.ignoreOnCommitFailed", "Set Ignore on Commit Failed",
                    $"Could not set Ignore on Commit on {failures.Count} file(s), so they weren't saved:\n\n{msg}\n\n" +
                    "Open FRG Version Control → Version Control Panel → Changes to inspect them."));
            }

            return overridden;
        }

        /// <summary>
        /// Asks what to do with files that couldn't be locked. Returns true to skip them (Enter, Escape, the
        /// close box and the Unity CLI all skip), false to save them without a lock (click only).
        /// </summary>
        private static bool HandleFailedLocksDialog(List<FileOperationResult> failedResults, int saveableFileCount)
        {
            string message;
            string saveableInfo = saveableFileCount > 0
                ? "\n(Other valid files will be saved regardless of your choice)"
                : "";

            if (failedResults.Count == 1)
            {
                var result = failedResults[0];
                message = $"Could not lock the file:\n\n{DisplayPath(result.path)}\n\n{result.errorMessage}\n\n" +
                         $"Skip this file or save anyway? (Save anyway is not recommended){saveableInfo}";
            }
            else
            {
                var fileList = new System.Text.StringBuilder();
                fileList.AppendLine($"Failed to lock {failedResults.Count} file(s):\n");

                foreach (var result in failedResults)
                {
                    fileList.AppendLine($"• {DisplayPath(result.path)}");
                    if (!string.IsNullOrEmpty(result.errorMessage))
                    {
                        fileList.AppendLine($"  Error: {result.errorMessage}");
                    }
                }

                fileList.AppendLine($"\nSkip these files or save anyway? (Save anyway is not recommended){saveableInfo}");
                message = fileList.ToString();
            }

            int answer = FrgDialogs.Decide(new DialogSpec
            {
                Site = "saveHook.lockFailed",
                Title = "Lock Failed",
                Message = message,
                Buttons = new[] { "Skip These Files", "Save Anyway" },
                EnterButton = 0,
                SafeButton = 0,
                SafeOutcome = "The files that couldn't be locked weren't saved. The edits are still unsaved in memory; save again after locking.",
            });

            return answer == 0;
        }

        /// <summary>
        /// An info notice listing the files this save locked, when it locked two or more.
        /// </summary>
        private static void ShowSuccessSummary(List<FileOperationResult> successResults)
        {
            if (successResults.Count <= 1)
            {
                return;
            }

            string message;

            if (successResults.Count <= 5)
            {
                var fileList = new System.Text.StringBuilder();
                fileList.AppendLine($"Locked {successResults.Count} files so this save could go ahead:");
                foreach (var result in successResults)
                {
                    fileList.AppendLine($"• {System.IO.Path.GetFileName(DisplayPath(result.path))}");
                }

                message = fileList.ToString().TrimEnd();
            }
            else
            {
                message = $"Locked {successResults.Count} files so this save could go ahead. You can keep editing them.";
            }

            Later(() => FrgDialogs.Notice(NoticeSeverity.Info, "saveHook.filesLocked", "Files Locked", message));
        }

        /// <summary>Runs a notice from a save, move or delete hook on the next editor tick, so the hook
        /// never opens a window mid-save. While Unity closes, or in batch mode, it runs at once.</summary>
        private static void Later(Action show)
        {
            if (FrgDialogs.IsQuitting || FrgDialogs.IsBatch)
            {
                show();
                return;
            }
            EditorApplication.delayCall += () => show();
        }

        /// <summary>
        /// Called before an asset is moved/renamed
        /// Blocks moves if file is locked by another user or different machine
        /// </summary>
        static AssetMoveResult OnWillMoveAsset(string sourcePath, string destinationPath)
        {
            if (!FileLockManager.Instance.IsInitialized)
            {
                return AssetMoveResult.DidNotMove; // Locking disabled, allow move
            }

            // Phase 4 Step 5: temporary-disable bypass (batch tools that move files en masse)
            if (FRGVersionControl.Services.FileLockSilenceService.IsTemporarilyDisabled)
            {
                return AssetMoveResult.DidNotMove;
            }

            bool isMeta = sourcePath.EndsWith(".meta");

            if (!isMeta)
            {
                // Conflict / lock / folder-add validations apply to assets, not their .meta
                // siblings — Unity fires OnWillMoveAsset for both. Skip these for .meta.

                // Phase 4 Step 5 (Wise SVN cherry-pick #8): refuse move on conflicted files.
                var sourceStatus = FRGVersionControl.Core.SvnStatusCache.Get(sourcePath);
                if (sourceStatus == FRGVersionControl.Core.Svn.SvnFileStatus.Conflict)
                {
                    Later(() => FrgDialogs.Notice(NoticeSeverity.Warning, "moveHook.conflicted", "Cannot Move — File In Conflict",
                        $"Cannot rename/move this file:\n\n  {sourcePath}\n\n" +
                        "This file is currently in a conflicted state (post-update merge conflict). " +
                        "Resolve the conflict first via FRG Version Control → Version Control Panel → Changes tab " +
                        "(Take Mine / Take Theirs on the conflicted row), then retry the move."));
                    return AssetMoveResult.FailedMove;
                }

                // Phase 4 Step 5 (Wise SVN cherry-pick #7): prompt to `svn add` a destination folder
                // that exists locally but isn't versioned.
                if (!FRGVersionControl.Services.FileLockSilenceService.IsSilenced)
                {
                    CheckAndOfferUnversionedFolderAdd(destinationPath);
                }

                // Lock check: refuse moves on files locked by someone else.
                var fileLock = FileLockManager.Instance.GetFileLock(sourcePath);
                if (fileLock != null && !FileLockManager.Instance.IsLockedByMe(sourcePath))
                {
                    var elapsed = System.DateTime.UtcNow - fileLock.GetLockedAtTime();
                    string timeAgo = FormatTimeAgo(elapsed);
                    bool isSameEmail = fileLock.owner == FileLockManager.Instance.UserName;
                    string message = isSameEmail
                        ? $"Cannot rename/move this file:\n\nFile: {sourcePath}\n\n" +
                          $"This file is locked by you on machine '{fileLock.machineName}'.\n" +
                          $"Locked: {timeAgo} ago\n\n" +
                          "You can only rename files locked on this machine."
                        : $"Cannot rename/move this file:\n\nFile: {sourcePath}\n\n" +
                          $"This file is locked by {fileLock.ownerName} ({fileLock.owner})\n" +
                          $"Machine: {fileLock.machineName}\nLocked: {timeAgo} ago\n\n" +
                          "Contact the owner to release the lock before renaming.";
                    Later(() => FrgDialogs.Notice(NoticeSeverity.Warning, "moveHook.lockedByOther", "Cannot Rename - File Locked", message));
                    return AssetMoveResult.FailedMove;
                }
            }

            // SVN propagation: run `svn move SRC DST` BEFORE Unity does its OS move so the
            // source path still exists on disk. svn move handles bytes + wc.db registration
            // atomically. Returning DidMove tells Unity to skip its own OS-level rename
            // (the file is already at destination). For unversioned files, fall through to
            // DidNotMove and let Unity rename via OS.
            var sourceState = FRGVersionControl.Core.Svn.SvnCommandRunner.GetVersionedState(sourcePath, out var unknownReason);
            if (sourceState == FRGVersionControl.Core.Svn.SvnCommandRunner.VersionedState.Unknown)
            {
                ShowRefusal("move", sourcePath, unknownReason);
                return AssetMoveResult.FailedMove;
            }
            if (sourceState == FRGVersionControl.Core.Svn.SvnCommandRunner.VersionedState.Unversioned)
            {
                return AssetMoveResult.DidNotMove;
            }

            var moveResult = FRGVersionControl.Core.Svn.SvnCommandRunner.Move(sourcePath, destinationPath);
            if (!moveResult.success)
            {
                Debug.LogError($"[FRGVersionControl] svn move failed: {sourcePath} → {destinationPath}.\n" +
                               $"Output:\n{moveResult.output}\nError:\n{moveResult.error}");
                return AssetMoveResult.FailedMove;
            }

            // Proactively move the `.meta` sibling in the SAME pre-Unity-move window. If we
            // don't, Unity's internal asset-pair handling moves the .meta on disk before its
            // own OnWillMoveAsset callback fires for the .meta — by which point our IsVersioned
            // check on the (now-missing-on-disk) source fails and we silently return DidNotMove,
            // leaving the .meta in a `D-at-old + ?-at-new` half-state. Doing it here, while
            // both source files are still on disk, atomically pairs both moves.
            if (!sourcePath.EndsWith(".meta"))
            {
                string srcMeta = sourcePath + ".meta";
                string dstMeta = destinationPath + ".meta";
                var metaState = FRGVersionControl.Core.Svn.SvnCommandRunner.GetVersionedState(srcMeta, out var metaReason);
                if (metaState == FRGVersionControl.Core.Svn.SvnCommandRunner.VersionedState.Unknown)
                {
                    Debug.LogWarning($"[FRGVersionControl] Moved {sourcePath}, but its .meta could not be checked ({metaReason}) " +
                                     $"{srcMeta} may show as missing plus unversioned. Use FRG Version Control > Changes to reconcile it.");
                }
                if (metaState == FRGVersionControl.Core.Svn.SvnCommandRunner.VersionedState.Versioned)
                {
                    var metaResult = FRGVersionControl.Core.Svn.SvnCommandRunner.Move(srcMeta, dstMeta);
                    if (!metaResult.success)
                    {
                        // Log but don't fail the asset's move — the asset is already moved.
                        // The .meta will surface as a Deleted+Untracked pair which the
                        // FrgVersionControlWindow external-divergence reconciler handles.
                        Debug.LogError($"[FRGVersionControl] svn move failed for .meta sibling: {srcMeta} → {dstMeta}.\n" +
                                       $"Output:\n{metaResult.output}\nError:\n{metaResult.error}");
                    }
                }
            }

            // Refresh status cache + overlay so the rename surfaces in the panel immediately.
            FRGVersionControl.Core.Svn.SvnCommandRunner.s_UnityMainSync?.Post(_ =>
            {
                _ = FRGVersionControl.Core.SvnStatusCache.RefreshAsync();
                FRGVersionControl.UI.FileLockProjectWindowOverlay.RefreshGlobalSvnStatusCache();
            }, null);
            return AssetMoveResult.DidMove;
        }

        /// <summary>
        /// Called before an asset is deleted. Propagates the delete to SVN automatically
        /// for versioned files (runs `svn rm` — both removes the bytes and registers the
        /// delete in wc.db atomically) so the next commit isn't broken by an orphan `!`
        /// (missing) row. Also refuses deletes on files locked by another user so the
        /// artist gets an immediate clear error instead of a confusing commit-time reject.
        /// </summary>
        static AssetDeleteResult OnWillDeleteAsset(string assetPath, RemoveAssetOptions options)
        {
            if (!FileLockManager.Instance.IsInitialized)
            {
                return AssetDeleteResult.DidNotDelete; // Locking disabled, allow deletion
            }

            bool isMeta = assetPath.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);

            // 1. Block-on-locked-by-other PRE-CHECK. Mirrors OnWillMoveAsset's lock-validation.
            //    Without this, a delete of a locked-by-other file would land locally but be
            //    rejected by the server at commit time (E195022) — confusing UX. .meta files
            //    aren't lockable; skip the check for them.
            if (!isMeta)
            {
                var fl = FileLockManager.Instance.GetFileLock(assetPath);
                bool lockedByOther = fl != null && !FileLockManager.Instance.IsLockedByMe(assetPath);
                if (lockedByOther)
                {
                    string owner = fl.ownerName;
                    Later(() => FrgDialogs.Notice(NoticeSeverity.Warning, "deleteHook.lockedByOther", "Cannot Delete — File Locked",
                        $"Cannot delete '{System.IO.Path.GetFileName(assetPath)}':\n\n" +
                        $"This file is locked by {owner}. Coordinate with them, " +
                        "or wait for the lock to release."));
                    return AssetDeleteResult.FailedDelete;
                }
            }

            // 2. Ask the core what this delete means in SVN terms. Schedule-add nodes (added,
            //    never committed — e.g. freshly baked lightmaps) are reverted by the core right
            //    here, because neither `svn lock` (E155010) nor `svn delete` (E195006) can act
            //    on a node with no committed base. The .meta rides along as an independent
            //    path so one call covers the pair. Committed nodes come back untouched.
            var prepPaths = isMeta ? new[] { assetPath } : new[] { assetPath, assetPath + ".meta" };
            var prep = FRGVersionControl.Core.Svn.SvnCommandRunner.PrepareDelete(prepPaths);
            if (prep != null && prep.busy)
            {
                ShowRefusal("delete", assetPath,
                    $"An SVN operation is running, so '{System.IO.Path.GetFileName(assetPath)}' was not deleted. Wait for it to finish, then delete the asset again.");
                return AssetDeleteResult.FailedDelete;
            }
            bool lockedByMe = FileLockManager.Instance.IsLockedByMe(assetPath);
            var disposition = PlanDelete(prep, assetPath, isMeta,
                FileLockManager.Instance.IsLockableFileType(assetPath), lockedByMe);

            if (disposition == DeleteDisposition.OsDelete)
            {
                LogPrepareDeleteOutcome(prep, assetPath, prepPaths);

                // 3. A lock I hold on a never-committed file would linger server-side after the
                //    OS delete; release it. Only when the core positively says "unversioned":
                //    a committed file whose classification failed keeps its lock (the reconcile
                //    banner's later delete needs it), and a reverted add cannot hold one.
                if (lockedByMe && prep.success && prep.IsUnversioned(assetPath))
                {
                    Debug.Log($"[FRGVersionControl] Auto-unlocking uncommitted file on delete: {assetPath}");
                    bool unlockSuccess = FileLockManager.Instance.UnlockFile(assetPath, force: false, skipRevertDialog: true);
                    if (!unlockSuccess)
                    {
                        Debug.LogWarning($"[FRGVersionControl] Failed to auto-unlock file on delete: {assetPath}");
                    }
                }

                if (prep.success && prep.WasReverted(assetPath))
                {
                    FRGVersionControl.Core.Svn.SvnCommandRunner.s_UnityMainSync?.Post(_ =>
                    {
                        _ = FRGVersionControl.Core.SvnStatusCache.RefreshAsync();
                        FRGVersionControl.UI.FileLockProjectWindowOverlay.RefreshGlobalSvnStatusCache();
                    }, null);
                }
                return AssetDeleteResult.DidNotDelete;
            }

            // 4. Lockable files: server-side `svn:needs-lock` rejects ANY commit (including
            //    a delete) on a lockable file without a held lock. If this file is lockable
            //    and we don't currently hold the lock, acquire it now — both so the eventual
            //    commit goes through cleanly AND so no other user can start editing the file
            //    between this delete being staged and committed. .meta files are not lockable
            //    on their own; the asset's lock covers them.
            if (disposition == DeleteDisposition.LockThenSvnDelete)
            {
                string lockErr;
                bool locked = FileLockManager.Instance.LockFile(assetPath, out lockErr);
                if (!locked)
                {
                    string detail = lockErr ?? "(no detail)";
                    Later(() => FrgDialogs.Notice(NoticeSeverity.Error, "deleteHook.lockFailed", "Cannot Delete — Lock Acquisition Failed",
                        $"Could not acquire a lock on '{System.IO.Path.GetFileName(assetPath)}' " +
                        $"before deleting:\n\n{detail}\n\n" +
                        "Lockable files require a held lock for the delete to commit. " +
                        "Lock the file from the Project window's context menu, then delete it again."));
                    return AssetDeleteResult.FailedDelete;
                }
                Debug.Log($"[FRGVersionControl] Auto-acquired lock before deleting lockable file: {assetPath}");
            }

            // 5. Tracked path → run `svn rm` (deletes file + registers in wc.db).
            //    Returning DidDelete tells Unity to skip its own OS delete attempt.
            var result = FRGVersionControl.Core.Svn.SvnCommandRunner.Delete(new[] { assetPath });
            if (!result.success)
            {
                Debug.LogError($"[FRGVersionControl] svn rm failed for {assetPath}.\n" +
                               $"Output:\n{result.output}\nError:\n{result.error}");
                return AssetDeleteResult.FailedDelete;
            }

            // Refresh status cache + overlay so the new Deleted row appears immediately.
            FRGVersionControl.Core.Svn.SvnCommandRunner.s_UnityMainSync?.Post(_ =>
            {
                _ = FRGVersionControl.Core.SvnStatusCache.RefreshAsync();
                FRGVersionControl.UI.FileLockProjectWindowOverlay.RefreshGlobalSvnStatusCache();
            }, null);
            return AssetDeleteResult.DidDelete;
        }

        private const string BusyRefusalShownKey = "FRGVersionControl.BusyRefusalShownAt";

        /// <summary>Refuses a move/delete whose SVN state could not be checked, with an action
        /// sentence; the dialog is shown at most once every few seconds so a multi-asset operation
        /// does not stack dialogs (every refusal is logged).</summary>
        private static void ShowRefusal(string verb, string assetPath, string reason)
        {
            var sentence = $"'{System.IO.Path.GetFileName(assetPath)}' was not {(verb == "move" ? "moved" : "deleted")}. {reason}";
            double now = EditorApplication.timeSinceStartup;
            double last = SessionState.GetFloat(BusyRefusalShownKey, -100f);
            if (now - last < 5.0)
            {
                Debug.LogWarning("[FRGVersionControl] " + sentence);
                return;
            }
            SessionState.SetFloat(BusyRefusalShownKey, (float)now);
            Later(() => FrgDialogs.Notice(NoticeSeverity.Warning, "hook.moveOrDeleteRefused", "FRG Version Control", sentence));
        }

        /// <summary>What the delete hook does after the core has classified the path.</summary>
        public enum DeleteDisposition
        {
            /// <summary>Nothing left for SVN to do (unversioned, reverted schedule-add, or the
            /// core could not classify it) — return DidNotDelete and let Unity OS-delete.</summary>
            OsDelete,
            /// <summary>Committed lockable node not held by me — acquire the lock, then svn rm.</summary>
            LockThenSvnDelete,
            /// <summary>Committed node (held by me, non-lockable, or a .meta) — svn rm.</summary>
            SvnDelete,
        }

        /// <summary>
        /// Pure planner for <see cref="OnWillDeleteAsset"/>: maps the core's
        /// <c>mutate.prepareDelete</c> answer plus the engine-side lock facts to one
        /// disposition. Only a path the core reports as <c>versioned</c> reaches the
        /// lock-then-delete flow; everything else (reverted add, unversioned, per-path failure,
        /// or a failed IPC call) is an OS delete. Public + static for the NUnit suite.
        /// </summary>
        public static DeleteDisposition PlanDelete(
            FRGVersionControl.Core.Svn.PrepareDeleteResult prep,
            string assetPath, bool isMeta, bool isLockable, bool lockedByMe)
        {
            if (prep == null || !prep.success) return DeleteDisposition.OsDelete;
            if (!prep.IsVersioned(assetPath)) return DeleteDisposition.OsDelete;
            if (!isMeta && isLockable && !lockedByMe) return DeleteDisposition.LockThenSvnDelete;
            return DeleteDisposition.SvnDelete;
        }

        private static void LogPrepareDeleteOutcome(
            FRGVersionControl.Core.Svn.PrepareDeleteResult prep, string assetPath, string[] prepPaths)
        {
            if (prep == null || !prep.success)
            {
                Debug.LogWarning($"[FRGVersionControl] Could not classify '{assetPath}' before deleting " +
                                 $"({prep?.error ?? "no result"}). The delete was not registered with SVN. " +
                                 "Use FRG Version Control > Changes to reconcile any missing entry.");
                return;
            }
            foreach (var p in prepPaths)
            {
                if (prep.WasReverted(p))
                {
                    Debug.Log($"[FRGVersionControl] Reverted uncommitted add before delete: {p}");
                    continue;
                }
                var fail = prep.FailureFor(p);
                if (fail != null)
                {
                    Debug.LogWarning($"[FRGVersionControl] Could not prepare '{p}' for delete: {fail.error}. " +
                                     "Use FRG Version Control > Changes to reconcile the missing entry.");
                    continue;
                }
                if (p != assetPath && prep.IsVersioned(p))
                {
                    Debug.LogWarning($"[FRGVersionControl] '{p}' is committed but its asset is not; the OS delete " +
                                     "will leave it missing. Use FRG Version Control > Changes to reconcile it.");
                }
            }
        }

        /// <summary>
        /// Determine if file should be locked based on centralized configuration
        /// </summary>
        private static bool IsLockableFile(string path)
        {
            return FileLockManager.Instance.IsLockableFileType(path);
        }

        /// <summary>
        /// Pure helper: merge override-on-save results into the running saveable list.
        /// De-duplicates case-insensitively (Windows path semantics) so a path that already
        /// landed in the saveable list via another branch isn't double-emitted.
        /// Public + static so the NUnit suite can exercise it without spinning up the Editor
        /// AssetModificationProcessor pipeline.
        /// </summary>
        public static List<string> BuildSaveableListAfterOverride(
            IEnumerable<string> alreadySaveable,
            IEnumerable<string> overriddenPaths)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (var p in alreadySaveable ?? Array.Empty<string>())
            {
                if (p != null && seen.Add(p)) result.Add(p);
            }
            foreach (var p in overriddenPaths ?? Array.Empty<string>())
            {
                if (p != null && seen.Add(p)) result.Add(p);
            }
            return result;
        }

        /// <summary>
        /// Render a path for user-facing dialogs: `.meta` paths display as `<asset> (meta)`
        /// so artists aren't confronted with a raw `.meta` extension they don't usually see
        /// in the Project window. Used by HandleLockedByOtherDialog / HandleFailedLocksDialog.
        /// </summary>
        private static string DisplayPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            return path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                ? $"{path.Substring(0, path.Length - ".meta".Length)} (meta)"
                : path;
        }

        private static string FormatTimeAgo(System.TimeSpan elapsed)
        {
            if (elapsed.TotalMinutes < 1)
                return "less than a minute";
            if (elapsed.TotalMinutes < 60)
                return $"{(int)elapsed.TotalMinutes} minute{((int)elapsed.TotalMinutes != 1 ? "s" : "")}";
            if (elapsed.TotalHours < 24)
                return $"{(int)elapsed.TotalHours} hour{((int)elapsed.TotalHours != 1 ? "s" : "")}";
            return $"{(int)elapsed.TotalDays} day{((int)elapsed.TotalDays != 1 ? "s" : "")}";
        }

        /// <summary>
        /// Phase 4 Step 5 (Wise SVN cherry-pick #7): when an asset is moved into a folder that
        /// exists locally but is NOT under SVN version control, the move would land outside source
        /// control. Walk up the destination's ancestors; if any unversioned-but-not-ignored folder
        /// is found, prompt the user to add it and (if accepted) `svn add` it before the move.
        /// </summary>
        private static void CheckAndOfferUnversionedFolderAdd(string destinationPath)
        {
            if (string.IsNullOrEmpty(destinationPath)) return;
            string destDir = System.IO.Path.GetDirectoryName(destinationPath);
            if (string.IsNullOrEmpty(destDir)) return;

            // Normalize to project-relative + forward-slash for cache lookup
            destDir = destDir.Replace('\\', '/');
            var status = FRGVersionControl.Core.SvnStatusCache.Get(destDir);
            if (status != FRGVersionControl.Core.Svn.SvnFileStatus.Untracked) return;

            bool addNow = FrgDialogs.Confirm("moveHook.addUnversionedFolder",
                "Add Unversioned Folder?",
                $"The destination folder is not under SVN version control:\n\n  {destDir}\n\n" +
                "If you proceed without adding it, the moved asset will fall OUTSIDE source control. " +
                "Add the folder to SVN now (recommended)?",
                "Add to SVN", "Skip",
                "The folder wasn't added, so the moved asset is outside source control. Add it from the Changes tab.");
            if (!addNow) return;

            var r = FRGVersionControl.Core.Svn.SvnCommandRunner.Add(new[] { destDir });
            if (!r.success)
            {
                Debug.LogWarning($"[FRGVersionControl] svn add failed for unversioned folder " +
                                 $"'{destDir}': {r.error?.Split('\n')[0]}");
            }
            else
            {
                Debug.Log($"[FRGVersionControl] Added unversioned folder to SVN: {destDir}");
                _ = FRGVersionControl.Core.SvnStatusCache.RefreshAsync();
            }
        }
    }

    /// <summary>
    /// Detects newly created assets and updates lock/icon state
    /// </summary>
    public class FileLockAssetPostprocessor : AssetPostprocessor
    {
        // ---- Queue-then-defer auto-add state ----
        // Static so it survives across multiple OnPostprocessAllAssets invocations within a
        // single import batch (Unity calls it once per import). Paths queue up; debounced
        // processor flushes them via a single batched svn status + svn add.
        private static readonly HashSet<string> s_AutoAddQueue =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static bool s_AutoAddPending = false;
        private const double AUTO_ADD_DEBOUNCE_SECONDS = 0.8;
        private const double AUTO_ADD_RETRY_SECONDS = 5.0;
        private const int AUTO_ADD_MAX_ATTEMPTS = 4;
        private static int s_AutoAddFailedAttempts;

        /// <summary>More new files than this in one batch are not added silently (a startup
        /// import of an unversioned folder, for example); a notice points to the Changes tab.</summary>
        public const int AutoAddSilentLimit = 200;

        /// <summary>Set when a batch exceeded <see cref="AutoAddSilentLimit"/>; the Changes window
        /// shows it until dismissed.</summary>
        public static string AutoAddNotice;

        /// <summary>
        /// Called after assets are imported/created
        /// </summary>
        static void OnPostprocessAllAssets(
            string[] importedAssets,
            string[] deletedAssets,
            string[] movedAssets,
            string[] movedFromAssetPaths)
        {
            if (!FileLockManager.Instance.IsInitialized)
                return;

            // Handle moved/renamed assets
            // Lock both old path (deleted) and new path (added) to protect the full rename operation
            if (movedAssets.Length > 0)
            {
                for (int i = 0; i < movedAssets.Length; i++)
                {
                    string newPath = movedAssets[i];
                    string oldPath = movedFromAssetPaths[i];

                    // Skip .meta files
                    if (newPath.EndsWith(".meta"))
                        continue;

                    // Skip if not a lockable file type
                    if (!FileLockManager.Instance.IsLockableFileType(newPath))
                        continue;

                    // Check if this is a committed file (not untracked)
                    // The old path is tracked (being deleted), the new path appears untracked
                    bool oldPathWasTracked = !FRGVersionControl.Core.Svn.SvnCommandRunner.IsFileUncommitted(oldPath);

                    if (oldPathWasTracked)
                    {
                        // This is a rename of a committed file - lock both paths
                        Debug.Log($"[FRGVersionControl] Detected rename of committed file: {oldPath} -> {newPath}");

                        // Lock the old path (will show as deleted in Git)
                        FileLockManager.Instance.LockFile(oldPath, out string oldPathError);

                        // Lock the new path (will show as untracked/added in Git)
                        FileLockManager.Instance.LockFile(newPath, out string newPathError);

                        if (string.IsNullOrEmpty(oldPathError) && string.IsNullOrEmpty(newPathError))
                        {
                            Debug.Log($"[FRGVersionControl] Successfully locked both paths for rename:\n  Old: {oldPath}\n  New: {newPath}");
                        }
                        else
                        {
                            if (!string.IsNullOrEmpty(oldPathError))
                                Debug.LogWarning($"[FRGVersionControl] Failed to lock old path: {oldPathError}");
                            if (!string.IsNullOrEmpty(newPathError))
                                Debug.LogWarning($"[FRGVersionControl] Failed to lock new path: {newPathError}");
                        }
                    }
                }
            }

            // Check if any imported assets are lockable files
            bool hasLockableFiles = false;
            foreach (string assetPath in importedAssets)
            {
                // Skip .meta files
                if (assetPath.EndsWith(".meta"))
                    continue;

                // Check if file type is lockable
                if (FileLockManager.Instance.IsLockableFileType(assetPath))
                {
                    hasLockableFiles = true;
                    break;
                }
            }

            if (hasLockableFiles || movedAssets.Length > 0)
            {
                FileLockManager.Instance.RequestBackgroundRefresh();
                FileLockProjectWindowOverlay.RepaintProjectWindow();
            }

            // ---- Auto-add new files to SVN at import time ----
            // Queue truly-new paths; debounced processor (~0.8s) batches them through a single
            // `svn status` + `svn add --parents` to avoid the per-file process-spawn freeze
            // that synchronous IsVersioned checks would cause.
            //
            if (FRGVersionControl.Services.FileLockSilenceService.IsTemporarilyDisabled) return;

            // Build the import set for .meta sibling logic.
            var importedSet = new HashSet<string>(importedAssets, StringComparer.OrdinalIgnoreCase);
            foreach (var p in importedAssets)
            {
                if (p.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                {
                    // Skip .meta when its asset sibling is also in this batch — AddForCommit's
                    // expansion will pair them automatically. Orphan .meta (sibling not in batch)
                    // gets queued directly so it can be added on its own.
                    string sibling = p.Substring(0, p.Length - 5);
                    if (importedSet.Contains(sibling)) continue;
                }
                s_AutoAddQueue.Add(p);
            }
            if (s_AutoAddQueue.Count == 0) return;

            // Schedule the deferred processor (debounced — multiple postprocess calls coalesce).
            if (!s_AutoAddPending)
            {
                s_AutoAddPending = true;
                EditorApplication.delayCall += ScheduleAutoAddProcessor;
            }
        }

        private static void ScheduleAutoAddProcessor()
        {
            double targetTime = EditorApplication.timeSinceStartup + AUTO_ADD_DEBOUNCE_SECONDS;
            EditorApplication.update += WaitThenProcess;

            void WaitThenProcess()
            {
                if (EditorApplication.timeSinceStartup < targetTime) return;
                if (EditorApplication.isUpdating || EditorApplication.isCompiling) return;
                EditorApplication.update -= WaitThenProcess;
                ProcessAutoAddQueue();
            }
        }

        private static void ProcessAutoAddQueue()
        {
            s_AutoAddPending = false;
            if (s_AutoAddQueue.Count == 0) return;

            var paths = s_AutoAddQueue.ToArray();

            // Refresh snapshot synchronously (single svn status call covers everything) so we
            // have accurate per-path status without N process spawns.
            if (!FRGVersionControl.Core.SvnStatusCache.RefreshSync())
            {
                s_AutoAddFailedAttempts++;
                if (s_AutoAddFailedAttempts >= AUTO_ADD_MAX_ATTEMPTS)
                {
                    AutoAddNotice = $"SVN status could not be read, so {s_AutoAddQueue.Count} new file(s) were not added to SVN automatically. " +
                                    "Add them from the Changes tab once SVN is responding.";
                    Debug.LogWarning("[FRGVersionControl] " + AutoAddNotice);
                    s_AutoAddQueue.Clear();
                    s_AutoAddFailedAttempts = 0;
                    return;
                }
                if (!s_AutoAddPending)
                {
                    s_AutoAddPending = true;
                    double retryAt = EditorApplication.timeSinceStartup + AUTO_ADD_RETRY_SECONDS * (1 << (s_AutoAddFailedAttempts - 1));
                    void RetryLater()
                    {
                        if (EditorApplication.timeSinceStartup < retryAt) return;
                        EditorApplication.update -= RetryLater;
                        ScheduleAutoAddProcessor();
                    }
                    EditorApplication.update += RetryLater;
                }
                return;
            }
            s_AutoAddFailedAttempts = 0;
            s_AutoAddQueue.Clear();

            // Build basename → Missing-path lookup for the rename-pair guard (B-2 protection).
            var missingByBasename = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in FRGVersionControl.Core.SvnStatusCache.SnapshotAll())
            {
                if (kv.Value.status == FRGVersionControl.Core.Svn.SvnFileStatus.Missing)
                {
                    missingByBasename[System.IO.Path.GetFileName(kv.Key)] = kv.Key;
                }
            }

            var toAdd = new List<string>();
            foreach (var p in paths)
            {
                var status = FRGVersionControl.Core.SvnStatusCache.Get(p);
                // Cache stores only non-Normal entries — Get returning None means tracked-clean.
                // We only want Untracked here.
                if (status != FRGVersionControl.Core.Svn.SvnFileStatus.Untracked) continue;

                // Rename-pair guard: skip if a Missing row has the same basename. The user can
                // resolve via the divergence reconciler banner (which preserves rename history).
                if (missingByBasename.ContainsKey(System.IO.Path.GetFileName(p))) continue;

                toAdd.Add(p);
            }
            if (toAdd.Count == 0) return;
            if (toAdd.Count > AutoAddSilentLimit)
            {
                AutoAddNotice = $"{toAdd.Count} new files were found at once, so they were not added to SVN automatically. " +
                                "Review them in the Changes tab and add the ones you want.";
                Debug.LogWarning("[FRGVersionControl] " + AutoAddNotice);
                return;
            }

            var lockableExts = FileLockManager.Instance.GetLockableExtensionsSet();
            var addResult = FRGVersionControl.Core.Svn.SvnCommandRunner.AddForCommit(toAdd.ToArray(), lockableExts);
            if (!addResult.success)
            {
                Debug.LogWarning($"[FRGVersionControl] Auto-add at import failed for some paths — they'll show " +
                                 "as Untracked; use the per-row [Add to SVN] button to retry.\n" +
                                 $"Output:\n{addResult.output}\nError:\n{addResult.error}");
            }
            else
            {
                Debug.Log($"[FRGVersionControl] Auto-added {toAdd.Count} new file(s) to SVN.");
            }
            _ = FRGVersionControl.Core.SvnStatusCache.RefreshAsync();
            FileLockProjectWindowOverlay.RefreshGlobalSvnStatusCache();
        }
    }
}
