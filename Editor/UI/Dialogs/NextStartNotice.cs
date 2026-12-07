using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using FRGVersionControl.Core;
using FRGVersionControl.Core.Dialogs;
using UnityEditor;
using UnityEngine;

namespace FRGVersionControl.UI.Dialogs
{
    /// <summary>
    /// What Unity couldn't tell the artist before it closed, shown the next time the project opens:
    /// files saved into Ignore on Commit at quit, changes that couldn't be saved, and warnings that
    /// were still unread. Kept per user outside the project, in
    /// %LOCALAPPDATA%/FRGVersionControl/QuitNotice/&lt;project folder&gt;-&lt;hash&gt;/quit-notice.json.
    /// Only OK clears it; every other way of closing the notice keeps it for next time.
    /// </summary>
    internal static class NextStartNotice
    {
        internal const string KindIgnoreOnCommit = "ignoreOnCommit";
        internal const string KindMessage = "message";
        private const string FileName = "quit-notice.json";
        private const string ShownKey = "FRGVersionControl.NextStartNotice.Shown";

        [Serializable]
        internal sealed class Entry
        {
            public string kind;
            public string path;
            public string lockHolder;
            public int severity;
            public string title;
            public string message;
            public long recordedUtcTicks;
        }

        [Serializable]
        internal sealed class Data
        {
            public int version = 1;
            public string projectPath;
            public List<Entry> entries = new List<Entry>();
        }

        private static readonly object s_FileLock = new object();
        private static volatile string s_Folder;
        private static volatile string s_ProjectPath;

        /// <summary>Lets tests point the notice at a temporary folder.</summary>
        internal static string RootOverride;

        /// <summary>Drops Ignore on Commit entries whose file is no longer in Ignore on Commit before showing.</summary>
        internal static Func<List<Entry>, List<Entry>> BeforeShow;

        /// <summary>True once <see cref="BeforeShow"/> can run (the Ignore on Commit list has loaded from
        /// svn-core). The notice waits for it, up to <see cref="WaitForFilterSeconds"/>, then shows unfiltered.</summary>
        internal static Func<bool> ReadyToFilter;

        internal const double WaitForFilterSeconds = 60;
        private static double s_WaitUntil;
        private static Func<List<Entry>, List<Entry>> s_InstalledBeforeShow;
        private static Func<bool> s_InstalledReadyToFilter;

        /// <summary>Sets <see cref="BeforeShow"/> and <see cref="ReadyToFilter"/>; <see cref="ResetForTests"/> puts these back.</summary>
        internal static void InstallFilter(Func<List<Entry>, List<Entry>> beforeShow, Func<bool> readyToFilter)
        {
            BeforeShow = s_InstalledBeforeShow = beforeShow;
            ReadyToFilter = s_InstalledReadyToFilter = readyToFilter;
        }

        [InitializeOnLoadMethod]
        private static void Prime()
        {
            try
            {
                s_ProjectPath = ProjectFolder.Path;
                s_Folder = FolderFor(s_ProjectPath, Root());
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[FRGVersionControl] Couldn't find the folder for notices kept between sessions ({e.Message}). Messages from the last close won't be shown.");
            }
            if (Application.isBatchMode || SessionState.GetBool(ShownKey, false)) return;
            EditorApplication.delayCall += StartWaiting;
        }

        private static void StartWaiting()
        {
            s_WaitUntil = EditorApplication.timeSinceStartup + WaitForFilterSeconds;
            EditorApplication.update -= WaitThenShow;
            EditorApplication.update += WaitThenShow;
        }

        private static void WaitThenShow()
        {
            bool ready = ReadyToFilter == null || ReadyToFilter();
            if (!ready && EditorApplication.timeSinceStartup < s_WaitUntil) return;
            EditorApplication.update -= WaitThenShow;
            ShowIfAny(filter: ready);
        }

        private static string Root() =>
            RootOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FRGVersionControl", "QuitNotice");

        internal static string FolderFor(string projectPath, string root)
        {
            string normalized = (projectPath ?? "").Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
            string name = normalized.Length > 0 ? Path.GetFileName(normalized) : "project";
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized));
                var hex = new StringBuilder();
                for (int i = 0; i < 4; i++) hex.Append(hash[i].ToString("x2"));
                return Path.Combine(root, $"{SafeName(name)}-{hex}");
            }
        }

        private static string SafeName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder();
            foreach (char c in name ?? "") sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            return sb.Length > 0 ? sb.ToString() : "project";
        }

        internal static string CurrentFile => s_Folder == null ? null : Path.Combine(s_Folder, FileName);

        internal static void UseFolderForTests(string projectPath, string root)
        {
            RootOverride = root;
            s_ProjectPath = projectPath;
            s_Folder = FolderFor(projectPath, root);
        }

        /// <summary>Adds entries to this project's notice, merged with anything not yet shown. Never throws.</summary>
        internal static void Append(IEnumerable<Entry> entries)
        {
            var list = entries?.Where(e => e != null).ToList();
            if (list == null || list.Count == 0 || FrgDialogs.IsBatch) return;
            if (s_Folder == null)
            {
                foreach (var e in list) Debug.LogWarning($"[FRGVersionControl] Couldn't keep this for the next start: {e.title}: {e.message}");
                return;
            }
            try
            {
                lock (s_FileLock)
                {
                    var data = ReadOrSetAside(CurrentFile) ?? new Data();
                    data.projectPath = s_ProjectPath;
                    foreach (var e in list)
                    {
                        if (e.recordedUtcTicks == 0) e.recordedUtcTicks = DateTime.UtcNow.Ticks;
                        if (data.entries.Any(x => SameEntry(x, e))) continue;
                        data.entries.Add(e);
                    }
                    Write(CurrentFile, data);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[FRGVersionControl] Couldn't save notices for the next start ({ex.Message}). Read them in this session's console before closing Unity.");
            }
        }

        internal static void AppendMessage(NoticeSeverity severity, string title, string message) =>
            Append(new[] { new Entry { kind = KindMessage, severity = (int)severity, title = title, message = message } });

        private static bool SameEntry(Entry a, Entry b)
        {
            if (a.kind != b.kind) return false;
            if (a.kind == KindIgnoreOnCommit) return PathKey.Comparer.Equals(a.path ?? "", b.path ?? "");
            return a.title == b.title && a.message == b.message;
        }

        internal static Data Read(string file)
        {
            if (file == null || !File.Exists(file)) return null;
            var data = JsonUtility.FromJson<Data>(File.ReadAllText(file, Encoding.UTF8));
            if (data != null && data.entries == null) data.entries = new List<Entry>();
            return data;
        }

        private static Data ReadOrSetAside(string file)
        {
            try
            {
                return Read(file);
            }
            catch (ArgumentException e)
            {
                string aside = file + ".bad";
                try
                {
                    File.Copy(file, aside, true);
                    File.Delete(file);
                }
                catch (Exception)
                {
                }
                Debug.LogWarning($"[FRGVersionControl] The notice kept from the last close was damaged ({e.Message}), so a new one was started. Open {aside} to read what the old one said.");
                return null;
            }
        }

        private static void Write(string file, Data data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            string tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonUtility.ToJson(data, true), new UTF8Encoding(false));
            if (File.Exists(file)) File.Replace(tmp, file, null);
            else File.Move(tmp, file);
        }

        /// <summary>This project's notice files: its own, plus any left by this project before it was moved or renamed.</summary>
        internal static List<string> FilesToShow()
        {
            var files = new List<string>();
            if (s_Folder == null) return files;
            if (File.Exists(CurrentFile)) files.Add(CurrentFile);
            try
            {
                string root = Path.GetDirectoryName(s_Folder);
                string own = Path.GetFileName(s_Folder);
                string prefix = own.Substring(0, own.LastIndexOf('-') + 1);
                if (!Directory.Exists(root)) return files;
                foreach (var dir in Directory.GetDirectories(root, prefix + "*"))
                {
                    if (Path.GetFileName(dir) == own) continue;
                    string f = Path.Combine(dir, FileName);
                    var data = Read(f);
                    if (data != null && IsMovedProject(data.projectPath)) files.Add(f);
                }
            }
            catch (Exception)
            {
            }
            return files;
        }

        private static bool IsMovedProject(string projectPath)
        {
            if (string.IsNullOrEmpty(projectPath) || Directory.Exists(projectPath)) return false;
            string drive = Path.GetPathRoot(projectPath);
            return !string.IsNullOrEmpty(drive) && Directory.Exists(drive);
        }

        internal static void ShowIfAny() => ShowIfAny(filter: true);

        internal static void ShowIfAny(bool filter)
        {
            if (FrgDialogs.IsBatch || FrgDialogs.IsQuitting) return;
            var files = FilesToShow();
            var entries = new List<Entry>();
            foreach (var f in files)
            {
                try
                {
                    var data = Read(f);
                    if (data?.entries != null) entries.AddRange(data.entries);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[FRGVersionControl] Couldn't read the notice kept from the last close ({e.Message}). Delete {f} if this keeps happening.");
                }
            }
            bool hadEntries = entries.Count > 0;
            if (filter && BeforeShow != null) entries = BeforeShow(entries) ?? entries;
            if (entries.Count == 0)
            {
                SessionState.SetBool(ShownKey, true);
                if (hadEntries) Clear(files);
                return;
            }
            FrgDialogs.Notice(new NoticeRequest
            {
                Severity = NoticeSeverity.Warning,
                Site = "nextStart.notice",
                Title = "When Unity last closed",
                Message = Compose(entries),
                OkLabel = "OK",
                CloseLabel = "Close (show again next time)",
                NeverTimesOut = true,
                CopyToNextStartIfUnread = false,
                Actions = new List<NoticeAction>
                {
                    new NoticeAction { Label = "Show in Version Control window", OnClick = OpenVersionControlWindow },
                },
                OnOk = () =>
                {
                    SessionState.SetBool(ShownKey, true);
                    Clear(files);
                },
                OnClosedWithoutOk = () => SessionState.SetBool(ShownKey, true),
            });
        }

        internal static string Compose(List<Entry> entries)
        {
            var sb = new StringBuilder();
            var ioc = entries.Where(e => e.kind == KindIgnoreOnCommit).ToList();
            if (ioc.Count > 0)
            {
                sb.AppendLine("When Unity last closed, these files were saved into Ignore on Commit, so they can't be committed until you lock them:");
                foreach (var e in ioc)
                {
                    string holder = string.IsNullOrEmpty(e.lockHolder) ? "nobody (saved when Unity closed)" : e.lockHolder;
                    sb.AppendLine($"  {e.path}   (lock holder at start: {holder})");
                }
            }
            foreach (var e in entries.Where(e => e.kind != KindIgnoreOnCommit))
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.AppendLine(string.IsNullOrEmpty(e.title) ? e.message : $"{e.title}: {e.message}");
            }
            return sb.ToString().TrimEnd();
        }

        private static void Clear(List<string> files)
        {
            foreach (var f in files)
            {
                try
                {
                    if (File.Exists(f)) File.Delete(f);
                    string dir = Path.GetDirectoryName(f);
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[FRGVersionControl] Couldn't clear the notice kept from the last close ({e.Message}). Delete {f} by hand if it keeps appearing.");
                }
            }
        }

        private static void OpenVersionControlWindow() =>
            EditorApplication.ExecuteMenuItem("FRG Version Control/Version Control Panel");

        internal static void ResetForTests()
        {
            RootOverride = null;
            BeforeShow = s_InstalledBeforeShow;
            ReadyToFilter = s_InstalledReadyToFilter;
            s_ProjectPath = ProjectFolder.Path;
            s_Folder = FolderFor(s_ProjectPath, Root());
        }
    }
}
