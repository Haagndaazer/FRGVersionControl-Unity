using System;
using System.Collections.Generic;
using System.Text;

namespace FRGVersionControl.Core.Dialogs
{
    /// <summary>How serious a notice is. Info notices close themselves; warnings and errors wait to be dismissed.</summary>
    public enum NoticeSeverity { Info, Warning, Error }

    /// <summary>What kind of plugin dialog an entry in the open-dialog list is.</summary>
    public enum DialogKind { Notice, Confirm, Decision }

    /// <summary>
    /// A modal question: its buttons, which one Enter gives, and which one is safe. The safe
    /// button changes nothing and loses nothing; Escape, the close box, a Unity CLI close and
    /// batch mode can only ever give it.
    /// </summary>
    public sealed class DialogSpec
    {
        public string Site;
        public string Title;
        public string Message;
        public string[] Buttons;
        public int EnterButton = -1;
        public int SafeButton;
        public string SafeOutcome;

        public DialogKind Kind => VisibleCount(Buttons) <= 2 ? DialogKind.Confirm : DialogKind.Decision;

        public static int VisibleCount(string[] buttons)
        {
            int n = 0;
            if (buttons == null) return 0;
            foreach (var b in buttons) if (!string.IsNullOrEmpty(b)) n++;
            return n;
        }

        public bool IsVisible(int index) =>
            Buttons != null && index >= 0 && index < Buttons.Length && !string.IsNullOrEmpty(Buttons[index]);

        /// <summary>Throws when the spec could not be shown safely.</summary>
        public void Validate()
        {
            if (string.IsNullOrEmpty(Site)) throw new ArgumentException("Dialog has no call site id.");
            if (Buttons == null || VisibleCount(Buttons) == 0) throw new ArgumentException($"Dialog '{Site}' has no buttons.");
            if (!IsVisible(SafeButton)) throw new ArgumentException($"Dialog '{Site}' has no visible safe button.");
            if (EnterButton != -1 && !IsVisible(EnterButton)) throw new ArgumentException($"Dialog '{Site}' maps Enter to a hidden button.");
            if (VisibleCount(Buttons) > 3) throw new ArgumentException($"Dialog '{Site}' has more than three buttons.");
        }

        public string Label(int index) => IsVisible(index) ? Buttons[index] : "";
    }

    /// <summary>
    /// How a modal spec maps onto Unity's own DisplayDialog / DisplayDialogComplex when a plugin
    /// window can't be opened (after Unity starts closing). Unity gives Enter to "ok" and Escape and
    /// the close box to "cancel", so the safe button always sits in "cancel" and Enter's button in
    /// "ok". When Enter is the safe button too, the cancel slot gets an extra "Cancel" that also
    /// means the safe button.
    /// </summary>
    public sealed class NativeLayout
    {
        public string Ok;
        public string Cancel;
        public string Alt;
        public int OkMeans = -1;
        public int CancelMeans = -1;
        public int AltMeans = -1;
        public bool Fits = true;
        public bool Complex => !string.IsNullOrEmpty(Alt);

        public static NativeLayout For(DialogSpec spec)
        {
            var visible = new List<int>();
            for (int i = 0; i < spec.Buttons.Length; i++) if (spec.IsVisible(i)) visible.Add(i);
            var layout = new NativeLayout { Cancel = spec.Label(spec.SafeButton), CancelMeans = spec.SafeButton };
            int enter = spec.EnterButton;
            var rest = new List<int>();
            foreach (int i in visible) if (i != spec.SafeButton && i != enter) rest.Add(i);

            if (enter == -1 || enter == spec.SafeButton)
            {
                if (rest.Count == 0)
                {
                    layout.Ok = layout.Cancel;
                    layout.OkMeans = spec.SafeButton;
                    layout.Cancel = null;
                    layout.CancelMeans = -1;
                    return layout;
                }
                layout.Ok = spec.Label(spec.SafeButton);
                layout.OkMeans = spec.SafeButton;
                layout.Cancel = "Cancel";
                layout.CancelMeans = spec.SafeButton;
                layout.Alt = spec.Label(rest[0]);
                layout.AltMeans = rest[0];
                layout.Fits = rest.Count == 1;
                return layout;
            }
            layout.Ok = spec.Label(enter);
            layout.OkMeans = enter;
            if (rest.Count > 0)
            {
                layout.Alt = spec.Label(rest[0]);
                layout.AltMeans = rest[0];
            }
            return layout;
        }

        /// <summary>Maps DisplayDialogComplex's 0/1/2 (or DisplayDialog's true/false as 0/1) back to a spec button.</summary>
        public int Map(int nativeResult)
        {
            if (Cancel == null) return OkMeans;
            switch (nativeResult)
            {
                case 0: return OkMeans;
                case 2: return AltMeans >= 0 ? AltMeans : CancelMeans;
                default: return CancelMeans;
            }
        }
    }

    /// <summary>One row of the open-dialog list the Unity CLI reads. Immutable once published.</summary>
    public sealed class OpenDialogInfo
    {
        public int Id;
        public DialogKind Kind;
        public NoticeSeverity Severity;
        public string Site;
        public string Title;
        public string Message;
        public string[] Buttons;
        public int SafeButton;
        public string SafeOutcome;
        public long OpenedAtUtcMs;
    }

    /// <summary>Hand-built JSON for the CLI thread, which can't use Unity's JSON tools.</summary>
    public static class DialogJson
    {
        public static string List(IReadOnlyList<OpenDialogInfo> open, long nowUtcMs)
        {
            var sb = new StringBuilder("[");
            for (int i = 0; i < open.Count; i++)
            {
                var d = open[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(d.Id)
                  .Append(",\"kind\":").Append(Str(d.Kind.ToString().ToLowerInvariant()));
                if (d.Kind == DialogKind.Notice) sb.Append(",\"severity\":").Append(Str(d.Severity.ToString().ToLowerInvariant()));
                sb.Append(",\"site\":").Append(Str(d.Site))
                  .Append(",\"title\":").Append(Str(d.Title))
                  .Append(",\"message\":").Append(Str(d.Message))
                  .Append(",\"buttons\":[");
                bool first = true;
                if (d.Buttons != null)
                {
                    foreach (var b in d.Buttons)
                    {
                        if (string.IsNullOrEmpty(b)) continue;
                        if (!first) sb.Append(',');
                        sb.Append(Str(b));
                        first = false;
                    }
                }
                sb.Append("],\"safeButton\":").Append(Str(d.Buttons != null && d.SafeButton >= 0 && d.SafeButton < d.Buttons.Length ? d.Buttons[d.SafeButton] : ""))
                  .Append(",\"safeOutcome\":").Append(Str(d.SafeOutcome ?? ""))
                  .Append(",\"secondsOpen\":").Append(Math.Max(0, (nowUtcMs - d.OpenedAtUtcMs) / 1000))
                  .Append('}');
            }
            return sb.Append(']').ToString();
        }

        public static string Str(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder("\"");
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }
    }

    /// <summary>
    /// Decides whether an Enter key-down answers a modal dialog. A key still held from before the dialog
    /// opened keeps repeating, so Enter counts only after a release seen by the dialog, or once the dialog
    /// has been open a while and the key isn't repeating.
    /// </summary>
    internal sealed class EnterGate
    {
        internal const double QuietSeconds = 1.5;
        internal const double RepeatSeconds = 0.25;

        private readonly double m_ShownAt;
        private double m_LastDown;
        private bool m_Released;

        public EnterGate(double shownAt)
        {
            m_ShownAt = shownAt;
            m_LastDown = shownAt;
        }

        public void KeyUp() => m_Released = true;

        public bool KeyDown(double now)
        {
            bool accept = m_Released || (now - m_ShownAt >= QuietSeconds && now - m_LastDown >= RepeatSeconds);
            m_LastDown = now;
            return accept;
        }
    }
}
