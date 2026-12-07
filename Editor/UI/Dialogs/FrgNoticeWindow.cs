using System;
using System.Linq;
using FRGVersionControl.Core.Dialogs;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace FRGVersionControl.UI.Dialogs
{
    /// <summary>
    /// The one small window that shows the plugin's notices. It never blocks Unity. Info notices count
    /// down from 30 s while Unity is in front and the mouse isn't over the window; warnings and errors
    /// stay until dismissed. Escape dismisses the top notice; the close box dismisses them all, each with
    /// its safe answer.
    /// </summary>
    internal sealed class FrgNoticeWindow : EditorWindow
    {
        private const string WindowTitle = "FRG Version Control notices";

        private static FrgNoticeWindow s_Instance;
        private static double s_OpenBlockedUntil;
        private static bool s_OpenFailureLogged;
        private double m_LastTick;
        private int m_LastShownSecond = -1;
        private Vector2 m_Scroll;
        private bool m_ClosingEmpty;
        private GUIStyle m_TitleStyle;

        internal static bool IsOpen => s_Instance != null;

        /// <summary>Opens the window and brings it to the front.</summary>
        internal static void ShowNotices() => Open(focus: true);

        /// <summary>Opens the window and gives keyboard focus back to the window that had it.</summary>
        internal static void ShowNoticesQuietly() => Open(focus: false);

        private static void Open(bool focus)
        {
            if (Application.isBatchMode || FrgDialogs.IsQuitting || FrgDialogs.IsModalOpen || NoticeStore.Open.Count == 0) return;
            if (s_Instance != null)
            {
                s_Instance.Repaint();
                return;
            }
            if (EditorApplication.timeSinceStartup < s_OpenBlockedUntil) return;
            FrgNoticeWindow w = null;
            try
            {
                w = CreateInstance<FrgNoticeWindow>();
                w.titleContent = new GUIContent(WindowTitle);
                var area = FrgDialogs.PlacementArea();
                const float width = 420f, height = 220f;
                w.position = FrgDialogs.Inside(new Rect(area.xMax - width - 24f, area.yMax - height - 48f, width, height), area);
                w.minSize = new Vector2(320f, 120f);
                var previous = EditorWindow.focusedWindow;
                w.ShowUtility();
                if (focus) w.Focus();
                else if (previous != null && previous != w) previous.Focus();
            }
            catch (Exception e)
            {
                if (w != null) DestroyImmediate(w);
                s_OpenBlockedUntil = EditorApplication.timeSinceStartup + 30;
                if (!s_OpenFailureLogged)
                {
                    s_OpenFailureLogged = true;
                    Debug.LogWarning($"[FRGVersionControl] Couldn't open the notices window ({e.Message}). Read notices in FRG Version Control → Version Control Panel → Notices.");
                }
            }
        }

        private void OnEnable()
        {
            s_Instance = this;
            m_LastTick = EditorApplication.timeSinceStartup;
        }

        private void OnDisable()
        {
            if (s_Instance == this) s_Instance = null;
        }

        private void OnDestroy()
        {
            if (s_Instance == this) s_Instance = null;
            if (m_ClosingEmpty || FrgDialogs.IsQuitting || NoticeStore.Open.Count == 0) return;
            NoticeStore.WindowClosedWithNotices();
        }

        private void Update()
        {
            double now = EditorApplication.timeSinceStartup;
            double dt = Math.Min(now - m_LastTick, 1.0);
            m_LastTick = now;
            if (NoticeStore.Open.Count == 0)
            {
                m_ClosingEmpty = true;
                Close();
                return;
            }
            if (InternalEditorUtility.isApplicationActive && mouseOverWindow != this && NoticeStore.Tick(dt))
            {
                Repaint();
                return;
            }
            int second = (int)now;
            if (second != m_LastShownSecond)
            {
                m_LastShownSecond = second;
                if (NoticeStore.Open.Any(n => n.Request.Severity == NoticeSeverity.Info && !n.Request.NeverTimesOut)) Repaint();
            }
        }

        private void OnGUI()
        {
            var open = NoticeStore.Open.ToList();
            if (open.Count == 0) return;

            var e = Event.current;
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape)
            {
                e.Use();
                var top = open[0];
                NoticeStore.Dismiss(top.Id, ok: top.Request.CloseLabel == null);
                GUIUtility.ExitGUI();
            }

            if (m_TitleStyle == null) m_TitleStyle = new GUIStyle(EditorStyles.boldLabel) { wordWrap = true };
            bool paused = !InternalEditorUtility.isApplicationActive || mouseOverWindow == this;
            m_Scroll = EditorGUILayout.BeginScrollView(m_Scroll);
            foreach (var n in open)
            {
                if (DrawNotice(n, paused)) GUIUtility.ExitGUI();
            }
            EditorGUILayout.EndScrollView();
        }

        private bool DrawNotice(NoticeStore.Entry n, bool paused)
        {
            var r = n.Request;
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label(Icon(r.Severity), GUILayout.Width(24), GUILayout.Height(24));
            EditorGUILayout.LabelField(r.Title ?? "", m_TitleStyle);
            EditorGUILayout.EndHorizontal();
            string text = r.Message ?? "";
            float textHeight = EditorStyles.wordWrappedLabel.CalcHeight(new GUIContent(text), position.width - 40f);
            EditorGUILayout.SelectableLabel(text, EditorStyles.wordWrappedLabel, GUILayout.Height(textHeight));

            EditorGUILayout.BeginHorizontal();
            if (r.Severity == NoticeSeverity.Info && !r.NeverTimesOut)
            {
                string countdown = paused ? $"Paused ({Math.Ceiling(n.Remaining)} s left)" : $"Closes in {Math.Ceiling(n.Remaining)} s";
                GUILayout.Label(countdown, EditorStyles.miniLabel);
            }
            GUILayout.FlexibleSpace();
            bool acted = false;
            if (r.Actions != null)
            {
                foreach (var a in r.Actions)
                {
                    if (GUILayout.Button(a.Label, GUILayout.MinWidth(80)))
                    {
                        NoticeStore.RunAction(n.Id, a);
                        acted = true;
                    }
                }
            }
            if (!acted && r.CloseLabel != null && GUILayout.Button(r.CloseLabel, GUILayout.MinWidth(80)))
            {
                NoticeStore.Dismiss(n.Id, ok: false);
                acted = true;
            }
            if (!acted && GUILayout.Button(r.OkLabel ?? "OK", GUILayout.MinWidth(60)))
            {
                NoticeStore.Dismiss(n.Id, ok: true);
                acted = true;
            }
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();
            return acted;
        }

        internal static GUIContent Icon(NoticeSeverity severity)
        {
            switch (severity)
            {
                case NoticeSeverity.Error: return EditorGUIUtility.IconContent("console.erroricon");
                case NoticeSeverity.Warning: return EditorGUIUtility.IconContent("console.warnicon");
                default: return EditorGUIUtility.IconContent("console.infoicon");
            }
        }
    }

    /// <summary>The "Notices" tab of the FRG Version Control window: this session's notices, newest first.</summary>
    internal static class RecentNoticesView
    {
        internal static void Draw(ref Vector2 scroll)
        {
            var recent = NoticeStore.Recent;
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            GUILayout.Label($"Notices this session ({recent.Count})", EditorStyles.miniLabel);
            GUILayout.FlexibleSpace();
            using (new EditorGUI.DisabledScope(NoticeStore.Open.Count == 0))
            {
                if (GUILayout.Button($"Show open notices ({NoticeStore.Open.Count})", EditorStyles.toolbarButton)) FrgNoticeWindow.ShowNotices();
            }
            using (new EditorGUI.DisabledScope(recent.Count == 0))
            {
                if (GUILayout.Button("Clear list", EditorStyles.toolbarButton, GUILayout.Width(70))) NoticeStore.ClearRecent();
            }
            EditorGUILayout.EndHorizontal();

            scroll = EditorGUILayout.BeginScrollView(scroll);
            if (recent.Count == 0)
            {
                EditorGUILayout.HelpBox("No notices yet this session. Every notice the plugin shows also appears here and in the console.", MessageType.None);
            }
            for (int i = recent.Count - 1; i >= 0; i--)
            {
                var n = recent[i];
                EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
                GUILayout.Label(FrgNoticeWindow.Icon((NoticeSeverity)n.severity), GUILayout.Width(24), GUILayout.Height(24));
                EditorGUILayout.BeginVertical();
                string when = new DateTime(n.utcTicks, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm:ss");
                EditorGUILayout.LabelField($"{when}  {n.title}", EditorStyles.boldLabel);
                string text = n.message ?? "";
                float h = EditorStyles.wordWrappedLabel.CalcHeight(new GUIContent(text), EditorGUIUtility.currentViewWidth - 60f);
                EditorGUILayout.SelectableLabel(text, EditorStyles.wordWrappedLabel, GUILayout.Height(h));
                EditorGUILayout.EndVertical();
                EditorGUILayout.EndHorizontal();
            }
            EditorGUILayout.EndScrollView();
        }
    }
}
