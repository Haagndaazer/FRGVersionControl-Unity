using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FRGVersionControl.Core;
using FRGVersionControl.Core.Dialogs;
using FRGVersionControl.Core.OverrideMode;
using FRGVersionControl.Core.SaveImpact;
using FRGVersionControl.UI.Dialogs;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FRGVersionControl.Hooks
{
    internal enum QuitChoice { LockAndSave, ThrowAway, CancelQuit }

    /// <summary>
    /// When Unity is about to close, finds the edited files that would need a lock to save, leaves out the
    /// ones whose save would change nothing (or only TextMeshPro's runtime data), and asks once about the
    /// rest: lock and save them, throw the changes away, or cancel the quit. The answer then decides every
    /// save until Unity has closed; a file nobody was asked about is saved into Ignore on Commit and listed
    /// at the next start. If another tool cancels the quit, the answer is forgotten after 2 seconds and 10
    /// editor updates.
    /// </summary>
    [InitializeOnLoad]
    internal static class QuitSaveFlow
    {
        internal const int MaxListed = 15;
        internal const double AnswerSeconds = 2.0;
        internal const int AnswerUpdates = 10;
        private const string ProgressTitle = "Unity is closing";

        internal sealed class Answer
        {
            public readonly HashSet<string> LeaveOut = new HashSet<string>(PathKey.Comparer);
            public readonly HashSet<string> Save = new HashSet<string>(PathKey.Comparer);
            public readonly List<string> Parked = new List<string>();
            public readonly List<NextStartNotice.Entry> Pending = new List<NextStartNotice.Entry>();
            public bool Quitting;
            public double AnsweredAt;
            public int Updates;
        }

        internal struct LockOutcome
        {
            public string Path;
            public bool Locked;
            public FileLock Holder;
            public string Error;
        }

        private static Answer s_Answer;
        private static Answer s_Building;

        internal static Func<string, (SaveRoute route, FileLock existingLock)> RouteForTests;
        internal static Func<List<string>, List<LockOutcome>> LockForTests;
        internal static Func<string, string, (bool ok, string error)> ParkForTests;

        /// <summary>The answer in force from the quit prompt until Unity has closed, or null.</summary>
        internal static Answer Current => s_Answer;

        /// <summary>True while the quit prompt, or the work its answer starts, is running.</summary>
        internal static bool Asking => s_Building != null;

        static QuitSaveFlow()
        {
            EditorApplication.wantsToQuit += OnWantsToQuit;
            EditorApplication.quitting += OnQuitting;
        }

        // ----- Unity callbacks -----

        private static bool OnWantsToQuit()
        {
            EditorApplication.update -= Watch;
            s_Answer = null;
            bool go = true;
            if (Enabled())
            {
                try
                {
                    go = Ask(DirtyAssetPaths());
                }
                catch (Exception e)
                {
                    Debug.LogError($"[FRGVersionControl] The quit check failed ({e.Message}). Unity will close; any changed file it saves goes into Ignore on Commit and is listed at the next start.");
                    s_Answer = s_Building ?? new Answer();
                    go = true;
                }
                s_Building = null;
            }
            if (!go) return false;
            TextMeshProEmptyingWatcher.RecordClearOnBuildFonts();
            if (s_Answer != null)
            {
                s_Answer.AnsweredAt = EditorApplication.timeSinceStartup;
                EditorApplication.update += Watch;
            }
            return true;
        }

        private static void OnQuitting()
        {
            SaveImpactCheck.TextMeshProEmptiedClearOnBuildFonts = true;
            EditorApplication.update -= Watch;
            if (s_Answer == null && Enabled()) s_Answer = new Answer();
            var answer = s_Answer;
            if (answer == null) return;
            answer.Quitting = true;
            if (answer.Pending.Count > 0)
            {
                NextStartNotice.Append(answer.Pending);
                answer.Pending.Clear();
            }
        }

        private static void Watch()
        {
            var answer = s_Answer;
            if (answer == null || answer.Quitting)
            {
                EditorApplication.update -= Watch;
                return;
            }
            answer.Updates++;
            if (!Expired(answer, EditorApplication.timeSinceStartup)) return;
            EditorApplication.update -= Watch;
            Forget(answer);
        }

        internal static bool Expired(Answer answer, double now) =>
            !answer.Quitting && answer.Updates >= AnswerUpdates && now - answer.AnsweredAt >= AnswerSeconds;

        internal static void Forget(Answer answer)
        {
            if (ReferenceEquals(s_Answer, answer)) s_Answer = null;
            if (answer.Parked.Count > 0)
                Debug.LogWarning("[FRGVersionControl] Unity didn't close: another tool cancelled the quit. These files are in Ignore on Commit, so they can't be committed until you lock them: " +
                                 string.Join(", ", answer.Parked) + ". Lock them from the Version Control window before you commit.");
        }

        private static bool Enabled() =>
            !FrgDialogs.IsBatch
            && FileLockManager.Instance.IsInitialized
            && FileLockManager.AutoLockEnabled
            && !FRGVersionControl.Services.FileLockSilenceService.IsSilenced
            && !FRGVersionControl.Services.FileLockSilenceService.IsTemporarilyDisabled;

        // ----- The prompt -----

        /// <summary>Decides what Unity's closing saves do with the given edited files. Returns false to
        /// cancel the quit. Sets <see cref="Current"/> when the quit goes ahead.</summary>
        internal static bool Ask(IReadOnlyList<string> dirty)
        {
            var answer = new Answer();
            s_Building = answer;
            var routes = new Dictionary<string, (SaveRoute route, FileLock existingLock)>(PathKey.Comparer);
            var candidates = new List<string>();
            foreach (var path in dirty)
            {
                var r = RouteOf(path);
                if (r.route != SaveRoute.WouldAutoLock && r.route != SaveRoute.LockedByOther) continue;
                routes[path] = r;
                candidates.Add(path);
            }

            var check = SaveImpactGate.Check(candidates, ProgressTitle);
            foreach (var p in check.Unchanged) answer.LeaveOut.Add(p);
            foreach (var p in check.RuntimeDataOnly) answer.LeaveOut.Add(p);
            if (check.RuntimeDataOnly.Count > 0)
                Debug.Log($"[FRGVersionControl] Unity is closing: didn't save TextMeshPro runtime data in {check.RuntimeDataOnly.Count} file(s): " +
                          string.Join(", ", check.RuntimeDataOnly.Select(p => Path.GetFileNameWithoutExtension(p))) + ". Nothing else in them had changed.");

            var changed = check.GoOn;
            if (changed.Count == 0)
            {
                s_Answer = answer;
                return true;
            }

            var needLock = changed.Where(p => routes[p].route == SaveRoute.WouldAutoLock).ToList();
            var byOther = changed.Where(p => routes[p].route == SaveRoute.LockedByOther).Select(p => (path: p, holder: routes[p].existingLock)).ToList();
            Debug.Log("[FRGVersionControl] Unity is closing with unsaved changes that need a lock:\n" + FullList(needLock, byOther));

            var spec = PromptSpec(needLock, byOther.Select(b => (b.path, HolderName(b.holder))).ToList());
            switch (ChoiceFor(FrgDialogs.Decide(spec)))
            {
                case QuitChoice.CancelQuit:
                    Debug.Log("[FRGVersionControl] Quit cancelled. These files still have unsaved changes: " + string.Join(", ", changed) +
                              ". Save them with Ctrl+S, or quit again to choose what happens to them.");
                    Ping(changed[0]);
                    return false;
                case QuitChoice.ThrowAway:
                    foreach (var p in changed) answer.LeaveOut.Add(p);
                    Debug.Log("[FRGVersionControl] Unity is closing without saving the changes to: " + string.Join(", ", changed) + ".");
                    s_Answer = answer;
                    return true;
                default:
                    return LockAndSave(answer, needLock, byOther);
            }
        }

        private static bool LockAndSave(Answer answer, List<string> needLock, List<(string path, FileLock holder)> byOther)
        {
            var toPark = new List<(string path, FileLock holder)>(byOther);
            foreach (var r in LockAll(needLock))
            {
                if (r.Locked)
                {
                    answer.Save.Add(r.Path);
                    continue;
                }
                Debug.LogWarning($"[FRGVersionControl] Couldn't lock {r.Path} while Unity closed ({r.Error}). Saving it into Ignore on Commit instead. Lock it from the Version Control window before you commit.");
                toPark.Add((r.Path, r.Holder));
            }

            var failed = new List<(string path, string reason)>();
            foreach (var (path, holder) in toPark)
            {
                var (ok, error) = Park(path, holder);
                if (ok)
                {
                    answer.Save.Add(path);
                    answer.Parked.Add(path);
                    answer.Pending.Add(new NextStartNotice.Entry { kind = NextStartNotice.KindIgnoreOnCommit, path = path, lockHolder = holder?.owner });
                }
                else
                {
                    Debug.LogWarning($"[FRGVersionControl] Couldn't put {path} into Ignore on Commit while Unity closed: {error}. Choose Cancel quit in the next window to keep Unity open with the change.");
                    failed.Add((path, error));
                }
            }

            if (failed.Count > 0)
            {
                if (FrgDialogs.Decide(CouldNotSaveSpec(failed)) != 0)
                {
                    string parked = answer.Parked.Count == 0 ? "" :
                        " These files are now in Ignore on Commit, so Ctrl+S saves them without a lock: " + string.Join(", ", answer.Parked) + ".";
                    Debug.Log("[FRGVersionControl] Quit cancelled. Nothing more was saved; locks already taken are kept." + parked);
                    return false;
                }
                foreach (var f in failed) answer.LeaveOut.Add(f.path);
                Debug.Log("[FRGVersionControl] Unity is closing without saving the changes to: " + string.Join(", ", failed.Select(f => f.path)) + ".");
            }

            s_Answer = answer;
            return true;
        }

        internal static QuitChoice ChoiceFor(int button)
        {
            switch (button)
            {
                case 0: return QuitChoice.LockAndSave;
                case 1: return QuitChoice.ThrowAway;
                default: return QuitChoice.CancelQuit;
            }
        }

        internal static DialogSpec PromptSpec(IReadOnlyList<string> needLock, IReadOnlyList<(string path, string holder)> lockedByOther)
        {
            return new DialogSpec
            {
                Site = "quit.unsavedChanges",
                Title = "Save changes before quitting?",
                Message = PromptMessage(needLock, lockedByOther),
                Buttons = new[] { "Lock and save, then quit", "Throw away these changes, then quit", "Cancel quit" },
                EnterButton = 0,
                SafeButton = 2,
                SafeOutcome = "Cancel quit: Unity stays open. Nothing was saved or locked, and the files are still edited in memory.",
            };
        }

        internal static string PromptMessage(IReadOnlyList<string> needLock, IReadOnlyList<(string path, string holder)> lockedByOther)
        {
            var sb = new StringBuilder();
            sb.AppendLine("These files have changes Unity hasn't saved. Saving them needs a lock.");
            int shown = 0;
            int total = needLock.Count + lockedByOther.Count;
            if (needLock.Count > 0) sb.AppendLine();
            foreach (var p in needLock)
            {
                if (shown == MaxListed) break;
                sb.AppendLine("  " + p);
                shown++;
            }
            if (lockedByOther.Count > 0 && shown < MaxListed)
            {
                sb.AppendLine();
                sb.AppendLine("Locked by someone else (saved into Ignore on Commit, so they can't be committed until you lock them):");
                foreach (var (path, holder) in lockedByOther)
                {
                    if (shown == MaxListed) break;
                    sb.AppendLine($"  {path}   (locked by {holder})");
                    shown++;
                }
            }
            if (total > shown) sb.AppendLine($"  and {total - shown} more (the full list is in the console)");
            sb.AppendLine();
            sb.AppendLine("Lock and save, then quit: locks the files and saves them. A file that can't be locked is saved into Ignore on Commit.");
            sb.AppendLine("Throw away these changes, then quit: closes Unity without saving them.");
            sb.Append("Cancel quit: Unity stays open.");
            return sb.ToString();
        }

        internal static DialogSpec CouldNotSaveSpec(IReadOnlyList<(string path, string reason)> failed)
        {
            var sb = new StringBuilder();
            sb.AppendLine("These files couldn't be locked or put into Ignore on Commit, so they can't be saved:");
            sb.AppendLine();
            foreach (var (path, reason) in failed.Take(MaxListed)) sb.AppendLine($"  {path}: {reason}");
            if (failed.Count > MaxListed) sb.AppendLine($"  and {failed.Count - MaxListed} more (the full list is in the console)");
            sb.AppendLine();
            sb.Append("Cancel quit keeps Unity open, with the changes still in memory; locks already taken are kept. " +
                      "Throw away these changes, then quit closes Unity without saving these files.");
            return new DialogSpec
            {
                Site = "quit.couldNotSave",
                Title = "Some changes can't be saved",
                Message = sb.ToString(),
                Buttons = new[] { "Throw away these changes, then quit", "Cancel quit" },
                EnterButton = 1,
                SafeButton = 1,
                SafeOutcome = "Cancel quit: Unity stays open. Files already put into Ignore on Commit stay there; nothing else was saved.",
            };
        }

        // ----- Saves while Unity closes -----

        /// <summary>
        /// The save hook's path while the quit prompt is open: files that would need a lock stay edited in
        /// memory for the prompt's answer to decide; everything else is saved. No window opens.
        /// </summary>
        internal static string[] WhileAsking(string[] paths)
        {
            var keep = new List<string>();
            var held = new List<string>();
            foreach (var path in paths)
            {
                var r = RouteOf(path);
                if (r.route == SaveRoute.WouldAutoLock || r.route == SaveRoute.LockedByOther) held.Add(path);
                else keep.Add(path);
            }
            if (held.Count > 0)
                Debug.Log("[FRGVersionControl] Not saving these while the quit question is open: " + string.Join(", ", held) +
                          ". They are still edited in memory; your answer decides what happens to them.");
            return keep.ToArray();
        }

        /// <summary>
        /// The save hook's path while an answer is in force. Files the answer left out stay out; files it
        /// agreed to save are saved. Any other file that would need a lock is checked: unchanged or runtime
        /// data only stays out silently; anything else is saved into Ignore on Commit and listed at the next
        /// start. No window opens.
        /// </summary>
        internal static string[] ApplyToSave(string[] paths, Answer answer)
        {
            var keep = new List<string>();
            var late = new List<string>();
            var holders = new Dictionary<string, FileLock>(PathKey.Comparer);
            foreach (var path in paths)
            {
                if (answer.LeaveOut.Contains(path)) continue;
                if (answer.Save.Contains(path))
                {
                    keep.Add(path);
                    continue;
                }
                var r = RouteOf(path);
                if (r.route == SaveRoute.WouldAutoLock || r.route == SaveRoute.LockedByOther)
                {
                    late.Add(path);
                    holders[path] = r.existingLock;
                }
                else
                {
                    keep.Add(path);
                }
            }
            if (late.Count == 0) return keep.ToArray();

            var check = SaveImpactGate.Check(late, ProgressTitle);
            foreach (var p in check.Unchanged) answer.LeaveOut.Add(p);
            foreach (var p in check.RuntimeDataOnly) answer.LeaveOut.Add(p);
            foreach (var path in check.GoOn)
            {
                holders.TryGetValue(path, out var holder);
                var (ok, error) = Park(path, holder);
                if (ok)
                {
                    answer.Save.Add(path);
                    answer.Parked.Add(path);
                    keep.Add(path);
                    Debug.LogWarning($"[FRGVersionControl] Saved {path} into Ignore on Commit while Unity closed, so it can't be committed until you lock it. Lock it from the Version Control window before you commit.");
                    Record(answer, new NextStartNotice.Entry { kind = NextStartNotice.KindIgnoreOnCommit, path = path, lockHolder = holder?.owner });
                }
                else
                {
                    answer.LeaveOut.Add(path);
                    string reason = (error ?? "no reason was given").Trim().TrimEnd('.');
                    string lost = $"Unity couldn't save {path} when it closed, so its change was lost: {reason}. Open it and make the change again.";
                    if (answer.Quitting) Debug.LogError("[FRGVersionControl] " + lost);
                    else Debug.LogWarning($"[FRGVersionControl] Couldn't save {path} while Unity was closing: {reason}. It is still edited in memory; save it again once it is locked.");
                    Record(answer, new NextStartNotice.Entry { kind = NextStartNotice.KindMessage, severity = (int)NoticeSeverity.Error, title = "Change lost", message = lost });
                }
            }
            return keep.ToArray();
        }

        private static void Record(Answer answer, NextStartNotice.Entry entry)
        {
            if (answer.Quitting) NextStartNotice.Append(new[] { entry });
            else answer.Pending.Add(entry);
        }

        // ----- Helpers -----

        /// <summary>Paths under Assets/ with edited objects in memory, scenes left out (Unity asks about them
        /// itself) and import settings left out (they belong to the .meta file, which the save handles on its own).</summary>
        internal static List<string> DirtyAssetPaths()
        {
            var seen = new HashSet<string>(PathKey.Comparer);
            var list = new List<string>();
            foreach (var o in Resources.FindObjectsOfTypeAll<Object>())
            {
                if (o == null || o is AssetImporter || !EditorUtility.IsDirty(o) || !EditorUtility.IsPersistent(o)) continue;
                string path = AssetDatabase.GetAssetPath(o);
                if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", StringComparison.Ordinal)) continue;
                if (path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) continue;
                if (seen.Add(path)) list.Add(path);
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        private static (SaveRoute route, FileLock existingLock) RouteOf(string path)
        {
            if (RouteForTests != null) return RouteForTests(path);
            var route = SaveRouting.Route(path, out var existingLock, out _);
            return (route, existingLock);
        }

        private static List<LockOutcome> LockAll(List<string> paths)
        {
            if (paths.Count == 0) return new List<LockOutcome>();
            if (LockForTests != null) return LockForTests(paths);
            return FileLockManager.Instance.BatchLockFiles(paths, skipLockableCheck: true).results
                .Select(r => new LockOutcome { Path = r.path, Locked = r.success, Holder = r.existingLock, Error = r.errorMessage })
                .ToList();
        }

        private static (bool ok, string error) Park(string path, FileLock holder)
        {
            if (ParkForTests != null) return ParkForTests(path, holder?.owner);
            bool ok = FileLockOverrideManager.Instance.SetIgnoreOnCommitAtQuit(path, holder?.owner, holder?.lockId, out var error);
            return (ok, error);
        }

        private static string HolderName(FileLock holder) =>
            holder == null ? "someone else" : !string.IsNullOrEmpty(holder.ownerName) ? holder.ownerName : holder.owner ?? "someone else";

        private static string FullList(List<string> needLock, List<(string path, FileLock holder)> byOther)
        {
            var sb = new StringBuilder();
            foreach (var p in needLock) sb.AppendLine("  " + p);
            foreach (var (path, holder) in byOther) sb.AppendLine($"  {path}   (locked by {HolderName(holder)})");
            return sb.ToString().TrimEnd();
        }

        private static void Ping(string path)
        {
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (asset != null) EditorGUIUtility.PingObject(asset);
        }

        internal static void ResetForTests()
        {
            EditorApplication.update -= Watch;
            s_Answer = null;
            s_Building = null;
            RouteForTests = null;
            LockForTests = null;
            ParkForTests = null;
        }

        internal static void SetCurrentForTests(Answer answer) => s_Answer = answer;
    }
}
