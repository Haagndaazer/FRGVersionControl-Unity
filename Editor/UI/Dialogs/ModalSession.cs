using System;
using System.Collections.Generic;
using FRGVersionControl.Core.Dialogs;

namespace FRGVersionControl.UI.Dialogs
{
    /// <summary>
    /// One open plugin modal window as the Unity CLI sees it: its id, its entry in the open-dialog
    /// list, and its window handle for waking it. The window calls <see cref="PollCloseRequest"/> at
    /// the top of every OnGUI and answers with its safe button when it returns true.
    /// </summary>
    internal sealed class ModalSession
    {
        private static readonly HashSet<IntPtr> s_TakenHandles = new HashSet<IntPtr>();

        public readonly int Id;
        public readonly DialogSpec Spec;
        public bool ClosedByCli { get; private set; }
        private IntPtr m_Handle;
        private double m_NextHandleSearch;
        private bool m_Finished;
        private HashSet<IntPtr> m_Before;

        private ModalSession(int id, DialogSpec spec)
        {
            Id = id;
            Spec = spec;
        }

        public static ModalSession Open(DialogSpec spec)
        {
            var session = new ModalSession(FrgDialogs.NewId(), spec);
            session.m_Before = NativeWindows.OwnWindows(spec.Title);
            FrgDialogs.PublishModalOpened(new OpenDialogInfo
            {
                Id = session.Id,
                Kind = spec.Kind,
                Site = spec.Site,
                Title = spec.Title,
                Message = spec.Message,
                Buttons = spec.Buttons,
                SafeButton = spec.SafeButton,
                SafeOutcome = spec.SafeOutcome,
                OpenedAtUtcMs = FrgDialogs.NowUtcMs(),
            });
            return session;
        }

        /// <summary>Records the window's handle (a window with this title that wasn't there before the
        /// dialog opened) and reports a pending CLI close request.</summary>
        public bool PollCloseRequest(string windowTitle)
        {
            if (m_Finished) return false;
            double now = UnityEditor.EditorApplication.timeSinceStartup;
            if (m_Handle == IntPtr.Zero && now >= m_NextHandleSearch)
            {
                m_NextHandleSearch = now + 0.2;
                m_Handle = NativeWindows.FindOwnWindow(windowTitle, h => s_TakenHandles.Contains(h) || (m_Before != null && m_Before.Contains(h)));
                if (m_Handle != IntPtr.Zero)
                {
                    s_TakenHandles.Add(m_Handle);
                    FrgDialogs.RegisterWindow(Id, m_Handle);
                }
            }
            if (!FrgDialogs.TakeCloseRequest(Id)) return false;
            ClosedByCli = true;
            return true;
        }

        /// <summary>Takes the dialog off the open list. <paramref name="answered"/> is false when the
        /// window never showed, so the CLI isn't told it was answered.</summary>
        public void Finish(int answer, bool answered = true)
        {
            if (m_Finished) return;
            m_Finished = true;
            if (m_Handle != IntPtr.Zero) s_TakenHandles.Remove(m_Handle);
            string label = Spec.Label(answer);
            FrgDialogs.PublishModalClosed(Id, label, answered);
            if (ClosedByCli && answered) FrgDialogs.LogClosedByCli(Spec.Title, label);
        }
    }

    /// <summary>A plugin EditorWindow shown modally through <see cref="FrgDialogs.ShowModalWindow"/>.</summary>
    internal interface IFrgModalWindow
    {
        ModalSession Session { get; set; }

        /// <summary>The button index the window's current result stands for.</summary>
        int AnswerIndex { get; }
    }
}
