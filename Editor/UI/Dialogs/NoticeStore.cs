using System;
using System.Collections.Generic;
using System.Linq;
using FRGVersionControl.Core.Dialogs;
using UnityEditor;
using UnityEngine;

namespace FRGVersionControl.UI.Dialogs
{
    /// <summary>A button on a notice besides OK. It can only be clicked.</summary>
    public sealed class NoticeAction
    {
        public string Label;
        public Action OnClick;
        public bool Dismisses;
    }

    /// <summary>What a caller asks for when it raises a notice.</summary>
    public sealed class NoticeRequest
    {
        public NoticeSeverity Severity;
        public string Site;
        public string Title;
        public string Message;
        public bool LogToConsole = true;
        public string OkLabel = "OK";
        public string CloseLabel;
        /// <summary>Extra buttons. A notice with buttons or callbacks isn't kept across a script reload: raise
        /// it again after the reload if it still applies.</summary>
        public List<NoticeAction> Actions;
        public Action OnOk;
        public Action OnClosedWithoutOk;
        public bool CopyToNextStartIfUnread = true;
        public bool NeverTimesOut;
    }

    /// <summary>
    /// The notices currently showing and the session's Recent notices. Notices live here, not in
    /// their window: a script reload rebuilds the window from session memory, and when Unity starts
    /// closing the unread warnings and errors are read from here (the windows are already gone).
    /// Main thread only.
    /// </summary>
    internal static class NoticeStore
    {
        internal const double InfoSeconds = 30;
        private const int RecentLimit = 100;
        private const string OpenKey = "FRGVersionControl.Notices.Open";
        private const string RecentKey = "FRGVersionControl.Notices.Recent";

        internal sealed class Entry
        {
            public int Id;
            public NoticeRequest Request;
            public double Remaining = InfoSeconds;
            public DateTime RaisedUtc;
        }

        [Serializable]
        internal sealed class Saved
        {
            public int id;
            public int severity;
            public string site;
            public string title;
            public string message;
            public double remaining;
            public long raisedUtcTicks;
            public bool neverTimesOut;
            public bool copyAtQuit;
        }

        [Serializable]
        internal sealed class RecentEntry
        {
            public long utcTicks;
            public int severity;
            public string title;
            public string message;
        }

        [Serializable] private sealed class SavedList { public List<Saved> items = new List<Saved>(); }
        [Serializable] private sealed class RecentList { public List<RecentEntry> items = new List<RecentEntry>(); }

        private static readonly List<Entry> s_Open = new List<Entry>();
        private static List<RecentEntry> s_Recent;
        private static bool s_Restored;
        private static bool s_UpdateHooked;
        private static List<int> s_DismissAfterClose;

        internal static IReadOnlyList<Entry> Open { get { EnsureRestored(); return s_Open; } }

        internal static IReadOnlyList<RecentEntry> Recent { get { EnsureRestored(); return s_Recent; } }

        [InitializeOnLoadMethod]
        private static void RestoreAfterReload()
        {
            EnsureRestored();
            HookUpdate();
            if (s_Open.Count > 0 && !Application.isBatchMode) EditorApplication.delayCall += FrgNoticeWindow.ShowNoticesQuietly;
        }

        private static void HookUpdate()
        {
            if (s_UpdateHooked) return;
            s_UpdateHooked = true;
            EditorApplication.update += OnEditorUpdate;
            AssemblyReloadEvents.beforeAssemblyReload += Save;
        }

        /// <summary>Applies Unity CLI close requests to notices, and reopens the window if notices are
        /// still open without one (for example after a quit another plugin cancelled).</summary>
        internal static void OnEditorUpdate()
        {
            if (s_Open.Count == 0 || FrgDialogs.IsQuitting || s_DismissAfterClose != null) return;
            foreach (var e in s_Open.ToList())
            {
                if (!FrgDialogs.TakeCloseRequest(e.Id)) continue;
                string label = e.Request.CloseLabel ?? e.Request.OkLabel;
                Dismiss(e.Id, ok: e.Request.CloseLabel == null);
                FrgDialogs.LogClosedByCli(e.Request.Title, label);
            }
            if (s_Open.Count > 0 && !Application.isBatchMode && !FrgNoticeWindow.IsOpen) FrgNoticeWindow.ShowNoticesQuietly();
        }

        private static void EnsureRestored()
        {
            if (s_Restored) return;
            s_Restored = true;
            s_Recent = new List<RecentEntry>();
            try
            {
                var recent = JsonUtility.FromJson<RecentList>(SessionState.GetString(RecentKey, ""));
                if (recent?.items != null) s_Recent = recent.items;
                var saved = JsonUtility.FromJson<SavedList>(SessionState.GetString(OpenKey, ""));
                if (saved?.items != null)
                {
                    foreach (var s in saved.items)
                    {
                        s_Open.Add(new Entry
                        {
                            Id = s.id,
                            Remaining = s.remaining,
                            RaisedUtc = new DateTime(s.raisedUtcTicks, DateTimeKind.Utc),
                            Request = new NoticeRequest
                            {
                                Severity = (NoticeSeverity)s.severity,
                                Site = s.site,
                                Title = s.title,
                                Message = s.message,
                                NeverTimesOut = s.neverTimesOut,
                                CopyToNextStartIfUnread = s.copyAtQuit,
                            },
                        });
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[FRGVersionControl] Couldn't restore notices after a script reload ({e.Message}). They are still in the console.");
            }
            Publish();
        }

        internal static void Add(NoticeRequest request)
        {
            if (FrgDialogs.IsQuitting)
            {
                if (request.Severity != NoticeSeverity.Info && request.CopyToNextStartIfUnread)
                    NextStartNotice.AppendMessage(request.Severity, request.Title, request.Message);
                return;
            }
            EnsureRestored();
            HookUpdate();
            var entry = new Entry { Id = FrgDialogs.NewId(), Request = request, RaisedUtc = DateTime.UtcNow };
            s_Open.Add(entry);
            AddRecent(request.Severity, request.Title, request.Message);
            Save();
            Publish();
            EditorApplication.delayCall -= FrgNoticeWindow.ShowNoticesQuietly;
            EditorApplication.delayCall += FrgNoticeWindow.ShowNoticesQuietly;
        }

        internal static void AddRecent(NoticeSeverity severity, string title, string message)
        {
            EnsureRestored();
            s_Recent.Add(new RecentEntry { utcTicks = DateTime.UtcNow.Ticks, severity = (int)severity, title = title, message = message });
            if (s_Recent.Count > RecentLimit) s_Recent.RemoveRange(0, s_Recent.Count - RecentLimit);
            try { SessionState.SetString(RecentKey, JsonUtility.ToJson(new RecentList { items = s_Recent })); } catch { }
        }

        /// <summary>Removes a notice. <paramref name="ok"/> says whether it was acknowledged with OK;
        /// otherwise it was closed with its safe answer.</summary>
        internal static void Dismiss(int id, bool ok)
        {
            int i = s_Open.FindIndex(e => e.Id == id);
            if (i < 0) return;
            var entry = s_Open[i];
            s_Open.RemoveAt(i);
            FrgDialogs.DropCloseRequest(id);
            FrgDialogs.RememberAnswer(id, ok ? entry.Request.OkLabel : (entry.Request.CloseLabel ?? "Close"));
            Save();
            Publish();
            try
            {
                if (ok) entry.Request.OnOk?.Invoke();
                else entry.Request.OnClosedWithoutOk?.Invoke();
            }
            catch (Exception e)
            {
                Debug.LogError($"[FRGVersionControl] A notice's follow-up action failed: {e.Message}. Report it with FRG Version Control → Report a Bug.\n{e}");
            }
        }

        /// <summary>Counts info notices down. Called by the notice window only while Unity is in front and
        /// the mouse isn't over the window. Returns true when a notice timed out.</summary>
        internal static bool Tick(double seconds)
        {
            bool changed = false;
            foreach (var e in s_Open.ToList())
            {
                if (e.Request.Severity != NoticeSeverity.Info || e.Request.NeverTimesOut) continue;
                e.Remaining -= seconds;
                if (e.Remaining <= 0)
                {
                    Dismiss(e.Id, ok: false);
                    changed = true;
                }
            }
            return changed;
        }

        /// <summary>Runs the action of a notice's extra button. Dismisses the notice with its safe answer
        /// when the button says so.</summary>
        internal static void RunAction(int id, NoticeAction action)
        {
            try
            {
                action.OnClick?.Invoke();
            }
            catch (Exception e)
            {
                Debug.LogError($"[FRGVersionControl] \"{action.Label}\" failed: {e.Message}. Report it with FRG Version Control → Report a Bug.\n{e}");
            }
            if (action.Dismisses) Dismiss(id, ok: false);
        }

        /// <summary>The notice window was closed with notices still in it. They get their safe answer on
        /// the next editor tick, unless Unity is closing (it destroys windows before it reports quitting,
        /// and then runs no more ticks), in which case they are kept for the next start. Nothing reopens
        /// the window meanwhile.</summary>
        internal static void WindowClosedWithNotices()
        {
            if (s_DismissAfterClose != null) return;
            s_DismissAfterClose = s_Open.Select(e => e.Id).ToList();
            EditorApplication.delayCall += DismissAfterWindowClosed;
        }

        internal static void DismissAfterWindowClosed()
        {
            var ids = s_DismissAfterClose;
            s_DismissAfterClose = null;
            if (ids == null || FrgDialogs.IsQuitting) return;
            foreach (int id in ids)
            {
                var e = s_Open.FirstOrDefault(x => x.Id == id);
                if (e != null) Dismiss(id, ok: e.Request.CloseLabel == null);
            }
        }

        /// <summary>Unity is closing: warnings and errors nobody dismissed go to the next-start notice.</summary>
        internal static void FlushAtQuit()
        {
            EnsureRestored();
            if (FrgDialogs.IsBatch) return;
            var unread = s_Open.Where(e => e.Request.Severity != NoticeSeverity.Info && e.Request.CopyToNextStartIfUnread).ToList();
            if (unread.Count == 0) return;
            NextStartNotice.Append(unread.Select(e => new NextStartNotice.Entry
            {
                kind = NextStartNotice.KindMessage,
                severity = (int)e.Request.Severity,
                title = e.Request.Title,
                message = e.Request.Message,
                recordedUtcTicks = e.RaisedUtc.Ticks,
            }));
        }

        private static void Save()
        {
            var list = new SavedList();
            foreach (var e in s_Open)
            {
                if (e.Request.Actions != null && e.Request.Actions.Count > 0) continue;
                if (e.Request.OnOk != null || e.Request.OnClosedWithoutOk != null) continue;
                list.items.Add(new Saved
                {
                    id = e.Id,
                    severity = (int)e.Request.Severity,
                    site = e.Request.Site,
                    title = e.Request.Title,
                    message = e.Request.Message,
                    remaining = e.Remaining,
                    raisedUtcTicks = e.RaisedUtc.Ticks,
                    neverTimesOut = e.Request.NeverTimesOut,
                    copyAtQuit = e.Request.CopyToNextStartIfUnread,
                });
            }
            try { SessionState.SetString(OpenKey, JsonUtility.ToJson(list)); } catch { }
        }

        internal static void ClearRecent()
        {
            EnsureRestored();
            s_Recent.Clear();
            try { SessionState.EraseString(RecentKey); } catch { }
        }

        private static void Publish()
        {
            FrgDialogs.PublishNotices(s_Open.Select(e => new OpenDialogInfo
            {
                Id = e.Id,
                Kind = DialogKind.Notice,
                Severity = e.Request.Severity,
                Site = e.Request.Site,
                Title = e.Request.Title,
                Message = e.Request.Message,
                Buttons = new[] { e.Request.CloseLabel ?? e.Request.OkLabel },
                SafeButton = 0,
                SafeOutcome = e.Request.CloseLabel != null ? "It will be shown again next time." : null,
                OpenedAtUtcMs = new DateTimeOffset(e.RaisedUtc).ToUnixTimeMilliseconds(),
            }).ToArray());
        }

        internal static void ResetForTests()
        {
            s_Open.Clear();
            s_Recent = new List<RecentEntry>();
            s_Restored = true;
            s_DismissAfterClose = null;
            try
            {
                SessionState.EraseString(OpenKey);
                SessionState.EraseString(RecentKey);
            }
            catch
            {
            }
            Publish();
        }
    }
}
