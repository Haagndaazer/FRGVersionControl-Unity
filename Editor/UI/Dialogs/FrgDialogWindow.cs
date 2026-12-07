using FRGVersionControl.Core.Dialogs;
using UnityEditor;
using UnityEngine;

namespace FRGVersionControl.UI.Dialogs
{
    /// <summary>
    /// The plugin's modal question window. Escape and the close box give the safe button, Enter gives
    /// the declared Enter button, and a close request from the Unity CLI gives the safe button.
    /// </summary>
    internal sealed class FrgDialogWindow : EditorWindow, IFrgModalWindow
    {
        private const float Width = 480f;

        private DialogSpec m_Spec;
        private int m_Answer = -1;
        private Vector2 m_Scroll;
        private GUIStyle m_EnterStyle;
        private EnterGate m_EnterGate;

        public ModalSession Session { get; set; }

        public int AnswerIndex => m_Answer >= 0 ? m_Answer : m_Spec.SafeButton;

        internal static int Run(DialogSpec spec)
        {
            var w = CreateInstance<FrgDialogWindow>();
            w.m_Spec = spec;
            w.titleContent = new GUIContent(spec.Title);
            float messageHeight = EditorStyles.wordWrappedLabel.CalcHeight(new GUIContent(spec.Message ?? ""), Width - 28f);
            float height = Mathf.Clamp(messageHeight + 70f, 120f, 560f);
            w.minSize = new Vector2(Width, height);
            w.maxSize = new Vector2(Width * 2f, Mathf.Max(height, 900f));
            var area = FrgDialogs.PlacementArea();
            w.position = FrgDialogs.Inside(new Rect(area.center.x - Width / 2f, area.center.y - height / 2f, Width, height), area);
            return FrgDialogs.RunModal(w, spec);
        }

        private void OnGUI()
        {
            if (m_Spec == null || Session == null)
            {
                Close();
                return;
            }
            if (m_Answer < 0 && Session.PollCloseRequest(m_Spec.Title))
            {
                Answer(m_Spec.SafeButton);
                return;
            }

            var e = Event.current;
            if (m_EnterGate == null) m_EnterGate = new EnterGate(EditorApplication.timeSinceStartup);
            if (e.type == EventType.KeyUp && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter)) m_EnterGate.KeyUp();
            if (e.type == EventType.KeyDown)
            {
                if (e.keyCode == KeyCode.Escape)
                {
                    e.Use();
                    Answer(m_Spec.SafeButton);
                    return;
                }
                if ((e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) && m_Spec.EnterButton >= 0)
                {
                    e.Use();
                    if (m_EnterGate.KeyDown(EditorApplication.timeSinceStartup))
                    {
                        Answer(m_Spec.EnterButton);
                        return;
                    }
                }
            }

            if (m_EnterStyle == null) m_EnterStyle = new GUIStyle(GUI.skin.button) { fontStyle = FontStyle.Bold };
            GUILayout.Space(8);
            m_Scroll = EditorGUILayout.BeginScrollView(m_Scroll);
            EditorGUILayout.SelectableLabel(m_Spec.Message ?? "", EditorStyles.wordWrappedLabel,
                GUILayout.MinHeight(EditorStyles.wordWrappedLabel.CalcHeight(new GUIContent(m_Spec.Message ?? ""), position.width - 28f)));
            EditorGUILayout.EndScrollView();
            GUILayout.Space(6);
            EditorGUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            for (int i = 0; i < m_Spec.Buttons.Length; i++)
            {
                if (!m_Spec.IsVisible(i)) continue;
                var style = i == m_Spec.EnterButton ? m_EnterStyle : GUI.skin.button;
                if (GUILayout.Button(m_Spec.Buttons[i], style, GUILayout.MinWidth(90), GUILayout.Height(24)))
                {
                    Answer(i);
                    return;
                }
            }
            GUILayout.Space(4);
            EditorGUILayout.EndHorizontal();
            GUILayout.Space(8);
        }

        private void Answer(int button)
        {
            if (m_Answer >= 0) return;
            m_Answer = button;
            Close();
            GUIUtility.ExitGUI();
        }
    }
}
