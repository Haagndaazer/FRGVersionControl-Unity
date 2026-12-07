using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using FRGVersionControl.Core.Dialogs;
using FRGVersionControl.Core.Svn;
using UnityEditor;
using UnityEngine;

namespace FRGVersionControl.UI.Dialogs
{
    /// <summary>
    /// Every plugin dialog goes through here. Notices don't block Unity; confirms and decisions are
    /// modal plugin windows whose Escape, close box, batch-mode answer and Unity CLI close all give the
    /// declared safe button. The open-dialog list and close requests are safe to use from the Unity
    /// CLI's own thread.
    /// </summary>
    [InitializeOnLoad]
    public static class FrgDialogs
    {
        private const string NextIdKey = "FRGVersionControl.Dialogs.NextId";

        private static OpenDialogInfo[] s_Modals = Array.Empty<OpenDialogInfo>();
        private static OpenDialogInfo[] s_Notices = Array.Empty<OpenDialogInfo>();
        private static readonly ConcurrentDictionary<int, long> s_CloseRequests = new ConcurrentDictionary<int, long>();
        private static readonly ConcurrentDictionary<int, string> s_Answered = new ConcurrentDictionary<int, string>();
        private static readonly ConcurrentQueue<int> s_AnsweredOrder = new ConcurrentQueue<int>();
        private static readonly ConcurrentDictionary<int, IntPtr> s_Windows = new ConcurrentDictionary<int, IntPtr>();
        private static readonly object s_ModalLock = new object();
        private static int s_NextId;
        private static volatile bool s_Quitting;
        private static readonly HashSet<(UnityEngine.Object, string)> s_AfterDrawPending = new HashSet<(UnityEngine.Object, string)>();
        private static readonly HashSet<string> s_DrawWarned = new HashSet<string>(StringComparer.Ordinal);
        private static PropertyInfo s_GuiDepth;
        private static bool s_GuiDepthLooked;

        internal static Func<DialogSpec, int> TestResponder;
        internal static Action<NoticeRequest> TestNoticeSink;
        internal static Action<Action> AfterDrawSchedulerForTests;

        static FrgDialogs()
        {
            s_NextId = SessionState.GetInt(NextIdKey, 1);
            EditorApplication.quitting += OnQuitting;
        }

        /// <summary>Lets tests run the windowed code paths inside a batch-mode test run.</summary>
        internal static bool? BatchModeOverride;

        /// <summary>Batch mode: no dialog is ever shown, every question gets its safe answer.</summary>
        internal static bool IsBatch => BatchModeOverride ?? Application.isBatchMode;

        /// <summary>True while one of the plugin's questions is open.</summary>
        internal static bool IsModalOpen => Volatile.Read(ref s_Modals).Length > 0;

        /// <summary>Where the plugin places its windows: Unity's main window, or the main display when the
        /// main window is minimized or its position can't be used.</summary>
        internal static Rect PlacementArea()
        {
            var main = EditorGUIUtility.GetMainWindowPosition();
            if (main.width >= 200f && main.height >= 150f && main.x > -10000f && main.y > -10000f) return main;
            float pointsPerPixel = 1f / Mathf.Max(EditorGUIUtility.pixelsPerPoint, 0.01f);
            var display = Screen.currentResolution;
            return new Rect(0f, 0f, display.width * pointsPerPixel, display.height * pointsPerPixel);
        }

        /// <summary>Moves <paramref name="rect"/> inside <paramref name="area"/>, keeping its size; a rect
        /// larger than the area is aligned to the area's top left.</summary>
        internal static Rect Inside(Rect rect, Rect area)
        {
            float x = Mathf.Max(area.x, Mathf.Min(rect.x, area.xMax - rect.width));
            float y = Mathf.Max(area.y, Mathf.Min(rect.y, area.yMax - rect.height));
            return new Rect(x, y, rect.width, rect.height);
        }

        /// <summary>True once Unity has started closing: plugin windows can no longer be opened.</summary>
        public static bool IsQuitting => s_Quitting;

        internal static int NewId()
        {
            int id = Interlocked.Increment(ref s_NextId) - 1;
            if (SvnCommandRunner.IsMainThread) SessionState.SetInt(NextIdKey, id + 1);
            return id;
        }

        // ----- Notices -----

        /// <summary>A notice that doesn't block Unity. Info notices close after 30 s of attention;
        /// warnings and errors stay until dismissed. The text also goes to the console and Recent notices.</summary>
        public static void Notice(NoticeSeverity severity, string site, string title, string message, bool logToConsole = true)
        {
            Notice(new NoticeRequest
            {
                Severity = severity,
                Site = site,
                Title = title,
                Message = message,
                LogToConsole = logToConsole,
            });
        }

        internal static void Notice(NoticeRequest request)
        {
            if (TestNoticeSink != null) { TestNoticeSink(request); return; }
            if (request.LogToConsole) LogNotice(request);
            if (IsBatch) return;
            if (s_Quitting)
            {
                if (request.Severity != NoticeSeverity.Info && request.CopyToNextStartIfUnread)
                    NextStartNotice.AppendMessage(request.Severity, request.Title, request.Message);
                return;
            }
            if (!SvnCommandRunner.IsMainThread)
            {
                SvnCommandRunner.s_UnityMainSync.Post(_ => NoticeStore.Add(request), null);
                return;
            }
            NoticeStore.Add(request);
        }

        private static void LogNotice(NoticeRequest r)
        {
            string text = $"[FRGVersionControl] {r.Title}: {r.Message}";
            switch (r.Severity)
            {
                case NoticeSeverity.Error: Debug.LogError(text); break;
                case NoticeSeverity.Warning: Debug.LogWarning(text); break;
                default: Debug.Log(text); break;
            }
        }

        // ----- Modal questions -----

        /// <summary>A yes/cancel question. Enter gives <paramref name="ok"/>; Escape, the close box,
        /// batch mode and a Unity CLI close give <paramref name="cancel"/>, which must be safe.</summary>
        public static bool Confirm(string site, string title, string message, string ok, string cancel, string safeOutcome = null)
        {
            return AskYes(site, title, message, ok, cancel, safeOutcome, enterButton: 0);
        }

        /// <summary>A yes/cancel question whose yes throws away work or breaks someone's lock. Enter,
        /// Escape, the close box, batch mode and a Unity CLI close all give <paramref name="cancel"/>,
        /// which must be safe, so <paramref name="destroy"/> needs a click.</summary>
        public static bool ConfirmDestructive(string site, string title, string message, string destroy, string cancel, string safeOutcome = null)
        {
            return AskYes(site, title, message, destroy, cancel, safeOutcome, enterButton: 1);
        }

        private static bool AskYes(string site, string title, string message, string yes, string cancel, string safeOutcome, int enterButton)
        {
            return Decide(new DialogSpec
            {
                Site = site,
                Title = title,
                Message = message,
                Buttons = new[] { yes, cancel },
                EnterButton = enterButton,
                SafeButton = 1,
                SafeOutcome = safeOutcome,
            }) == 0;
        }

        /// <summary>A modal question with up to three buttons. Returns the index of the chosen button.</summary>
        public static int Decide(DialogSpec spec)
        {
            spec.Validate();
            if (TestResponder != null) return TestResponder(spec);
            if (IsBatch)
            {
                Debug.Log($"[FRGVersionControl] {spec.Title}: {spec.Message}\n(Batch mode: answered \"{spec.Label(spec.SafeButton)}\" without showing a dialog.)");
                return spec.SafeButton;
            }
            if (!SvnCommandRunner.IsMainThread)
            {
                Debug.LogError($"[FRGVersionControl] {spec.Title}: {spec.Message}\n(Asked from a background thread, so no dialog was shown and \"{spec.Label(spec.SafeButton)}\" was chosen. Report it with FRG Version Control → Report a Bug.)");
                return spec.SafeButton;
            }
            if (s_Quitting) return DecideNative(spec);
            try
            {
                return FrgDialogWindow.Run(spec);
            }
            catch (ExitGUIException)
            {
                throw;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[FRGVersionControl] Couldn't open the dialog \"{spec.Title}\" as a plugin window ({e.Message}). Showing Unity's own dialog instead.");
                return DecideNative(spec);
            }
        }

        /// <summary>Shows a plugin modal window and publishes it to the Unity CLI. If ShowModal throws,
        /// the window is destroyed and the exception rethrown, so the caller can fall back.</summary>
        internal static int RunModal<T>(T window, DialogSpec spec) where T : EditorWindow, IFrgModalWindow
        {
            WarnIfAskedWhileDrawing(spec);
            var session = ModalSession.Open(spec);
            window.Session = session;
            int answer = spec.SafeButton;
            bool shown = false;
            try
            {
                window.ShowModal();
                shown = true;
                answer = window.AnswerIndex;
            }
            catch (ExitGUIException)
            {
                shown = true;
                answer = ((IFrgModalWindow)window).AnswerIndex;
                throw;
            }
            catch
            {
                if (window != null) UnityEngine.Object.DestroyImmediate(window);
                throw;
            }
            finally
            {
                session.Finish(answer, shown);
            }
            return answer;
        }

        /// <summary>Shows one of the plugin's own modal windows (for example the Ignore on Commit picker).
        /// In batch mode, after Unity starts closing, or off the main thread, the window isn't shown and
        /// the safe button is returned.</summary>
        internal static int ShowModalWindow<T>(T window, DialogSpec spec) where T : EditorWindow, IFrgModalWindow
        {
            spec.Validate();
            if (TestResponder != null)
            {
                UnityEngine.Object.DestroyImmediate(window);
                return TestResponder(spec);
            }
            if (IsBatch || s_Quitting || !SvnCommandRunner.IsMainThread)
            {
                string why = IsBatch ? "Batch mode" : s_Quitting ? "Unity is closing" : "Asked from a background thread";
                Debug.Log($"[FRGVersionControl] {spec.Title}: {spec.Message}\n({why}: answered \"{spec.Label(spec.SafeButton)}\" without showing a window.)");
                UnityEngine.Object.DestroyImmediate(window);
                return spec.SafeButton;
            }
            return RunModal(window, spec);
        }

        // ----- Window buttons that ask questions -----

        /// <summary>Runs <paramref name="work"/> just after the current window draw, unless
        /// <paramref name="owner"/> has been closed by then or work with the same owner and
        /// <paramref name="key"/> is still waiting or running. Window button handlers that may ask a
        /// plugin question go through here: Unity redraws a window while a question it asked is open,
        /// which resets that window's layout and GUI state underneath the paused handler. A script
        /// reload before the next editor update drops the work.</summary>
        internal static void AfterDraw(UnityEngine.Object owner, string key, Action work)
        {
            var entry = (owner, key);
            if (!s_AfterDrawPending.Add(entry)) return;
            void Run()
            {
                try
                {
                    if (owner != null) work();
                }
                catch (ExitGUIException)
                {
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }
                finally
                {
                    s_AfterDrawPending.Remove(entry);
                }
            }
            if (AfterDrawSchedulerForTests != null) AfterDrawSchedulerForTests(Run);
            else EditorApplication.delayCall += Run;
        }

        private static void WarnIfAskedWhileDrawing(DialogSpec spec)
        {
            try
            {
                if (!s_GuiDepthLooked)
                {
                    s_GuiDepthLooked = true;
                    s_GuiDepth = typeof(GUIUtility).GetProperty("guiDepth", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                }
                if (s_GuiDepth == null || !(s_GuiDepth.GetValue(null) is int depth) || depth <= 0) return;
                if (!s_DrawWarned.Add(spec.Site ?? spec.Title ?? "")) return;
                Debug.LogWarning($"[FRGVersionControl] The \"{spec.Title}\" question opened while a window was being redrawn. Your answer still applies, but Unity may log layout errors after it. Report it with FRG Version Control → Report a Bug.");
            }
            catch (Exception)
            {
            }
        }

        internal static int DecideNative(DialogSpec spec)
        {
            var layout = NativeLayout.For(spec);
            if (!layout.Fits)
            {
                Debug.LogWarning($"[FRGVersionControl] {spec.Title}: {spec.Message}\n(Unity is closing and this question can't be shown; answered \"{spec.Label(spec.SafeButton)}\".)");
                return spec.SafeButton;
            }
            if (layout.Cancel == null)
            {
                EditorUtility.DisplayDialog(spec.Title, spec.Message, layout.Ok);
                return layout.OkMeans;
            }
            if (layout.Complex)
                return layout.Map(EditorUtility.DisplayDialogComplex(spec.Title, spec.Message, layout.Ok, layout.Cancel, layout.Alt));
            return layout.Map(EditorUtility.DisplayDialog(spec.Title, spec.Message, layout.Ok, layout.Cancel) ? 0 : 1);
        }

        // ----- Open-dialog list and close requests (safe from any thread) -----

        internal static void PublishModalOpened(OpenDialogInfo info)
        {
            lock (s_ModalLock) s_Modals = s_Modals.Concat(new[] { info }).ToArray();
        }

        internal static void PublishModalClosed(int id, string answerLabel, bool answered = true)
        {
            if (answered) RememberAnswer(id, answerLabel);
            lock (s_ModalLock) s_Modals = s_Modals.Where(d => d.Id != id).ToArray();
            s_CloseRequests.TryRemove(id, out _);
            s_Windows.TryRemove(id, out _);
        }

        internal static void PublishNotices(OpenDialogInfo[] notices) => Volatile.Write(ref s_Notices, notices);

        internal static void RememberAnswer(int id, string label)
        {
            s_Answered[id] = label;
            s_AnsweredOrder.Enqueue(id);
            while (s_AnsweredOrder.Count > 200 && s_AnsweredOrder.TryDequeue(out int old)) s_Answered.TryRemove(old, out _);
        }

        internal static void DropCloseRequest(int id) => s_CloseRequests.TryRemove(id, out _);

        internal static void RegisterWindow(int id, IntPtr hwnd)
        {
            if (hwnd != IntPtr.Zero) s_Windows[id] = hwnd;
        }

        internal static bool TakeCloseRequest(int id) => s_CloseRequests.TryRemove(id, out _);

        internal static bool HasCloseRequest(int id) => s_CloseRequests.ContainsKey(id);

        /// <summary>The open plugin dialogs and notices, as JSON. Safe from any thread.</summary>
        public static string ListJson()
        {
            var all = Volatile.Read(ref s_Modals).Concat(Volatile.Read(ref s_Notices)).ToList();
            return DialogJson.List(all, NowUtcMs());
        }

        /// <summary>Asks one dialog (by id) or every dialog ("all") to close with its safe answer.
        /// Safe from any thread. Returns one line per dialog saying what happened.</summary>
        public static string RequestClose(string idOrAll)
        {
            var open = Volatile.Read(ref s_Modals).Concat(Volatile.Read(ref s_Notices)).ToList();
            var lines = new List<string>();
            if (string.Equals(idOrAll, "all", StringComparison.OrdinalIgnoreCase))
            {
                if (open.Count == 0) return "No plugin dialogs are open.";
                foreach (var d in open) lines.Add(RequestCloseOne(d));
                return string.Join("\n", lines);
            }
            if (!int.TryParse(idOrAll, out int id)) return $"\"{idOrAll}\" isn't a dialog id. Pass an id from frg_dialogs, or all.";
            var match = open.FirstOrDefault(d => d.Id == id);
            if (match != null) return RequestCloseOne(match);
            if (s_Answered.TryGetValue(id, out string answered)) return $"Already answered: {answered}. Nothing was closed.";
            return $"No open plugin dialog has id {id}. Nothing was closed.";
        }

        private static string RequestCloseOne(OpenDialogInfo d)
        {
            if (s_Answered.TryGetValue(d.Id, out string answered)) return $"Already answered: {answered}. Nothing was closed.";
            s_CloseRequests[d.Id] = NowUtcMs();
            if (s_Answered.TryGetValue(d.Id, out answered))
            {
                s_CloseRequests.TryRemove(d.Id, out _);
                return $"Already answered: {answered}. Nothing was closed.";
            }
            if (s_Windows.TryGetValue(d.Id, out IntPtr hwnd)) NativeWindows.Wake(hwnd);
            string safe = d.Buttons != null && d.SafeButton >= 0 && d.SafeButton < d.Buttons.Length ? d.Buttons[d.SafeButton] : "Close";
            string outcome = string.IsNullOrEmpty(d.SafeOutcome) ? "" : " " + d.SafeOutcome;
            return $"{d.Title}: {safe}.{outcome}";
        }

        internal static void LogClosedByCli(string title, string button)
        {
            Debug.LogWarning($"[FRGVersionControl] Closed by the Unity CLI: {title}: {button}");
            NoticeStore.AddRecent(NoticeSeverity.Warning, "Closed by the Unity CLI", $"{title}: {button}");
        }

        internal static long NowUtcMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        private static void OnQuitting()
        {
            s_Quitting = true;
            NoticeStore.FlushAtQuit();
        }

        internal static void ResetForTests()
        {
            TestResponder = null;
            TestNoticeSink = null;
            BatchModeOverride = null;
            s_Quitting = false;
            lock (s_ModalLock) s_Modals = Array.Empty<OpenDialogInfo>();
            Volatile.Write(ref s_Notices, Array.Empty<OpenDialogInfo>());
            s_CloseRequests.Clear();
            s_Answered.Clear();
            s_Windows.Clear();
            s_DrawWarned.Clear();
            s_AfterDrawPending.Clear();
            AfterDrawSchedulerForTests = null;
        }

        internal static void SetQuittingForTests(bool quitting) => s_Quitting = quitting;
    }
}
