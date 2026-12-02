using System;

namespace FRGVersionControl.Core
{
    /// <summary>Orders publishes into a cache that is refreshed from several threads. A refresh takes a
    /// number when it starts and lands only if no refresh that started later, and no local edit, has
    /// landed already; a local edit always lands and outranks every refresh that started before it.</summary>
    internal sealed class CacheSequencer
    {
        private readonly object m_Gate = new object();
        private long m_Next;
        private long m_Published;

        public long Begin()
        {
            lock (m_Gate) return ++m_Next;
        }

        /// <summary>Runs <paramref name="publish"/> and returns true when the refresh numbered
        /// <paramref name="seq"/> is still the newest; otherwise drops it and returns false.</summary>
        public bool TryPublish(long seq, Action publish)
        {
            lock (m_Gate)
            {
                if (seq <= m_Published) return false;
                m_Published = seq;
                publish();
                return true;
            }
        }

        public void PublishLocalEdit(Action publish)
        {
            lock (m_Gate)
            {
                m_Published = ++m_Next;
                publish();
            }
        }
    }

    /// <summary>At most one run in flight. A request while a run is in flight is never dropped: it owes
    /// exactly one more run after the current one, however many requests arrive meanwhile.</summary>
    internal sealed class SingleFlight
    {
        private readonly object m_Gate = new object();
        private bool m_Running;
        private bool m_Again;

        /// <summary>True when the caller must start a run now; false when one is in flight (a re-run
        /// is then owed).</summary>
        public bool TryStart()
        {
            lock (m_Gate)
            {
                if (m_Running)
                {
                    m_Again = true;
                    return false;
                }
                m_Running = true;
                return true;
            }
        }

        /// <summary>Called when a run ends, success or not. True when a re-run is owed: the caller keeps
        /// the flight and runs again.</summary>
        public bool Finish()
        {
            lock (m_Gate)
            {
                if (m_Again)
                {
                    m_Again = false;
                    return true;
                }
                m_Running = false;
                return false;
            }
        }

        public bool IsRunning
        {
            get { lock (m_Gate) return m_Running; }
        }
    }

    /// <summary>Focus-gain sync throttle: at most one sync starts per window; a focus gain inside the
    /// window owes exactly one trailing sync at the window's end, so a change made elsewhere is still
    /// seen within one window. Main thread only.</summary>
    internal sealed class FocusSyncThrottle
    {
        public const double DefaultWindowSeconds = 15.0;

        private readonly double m_Window;
        private double m_LastStart = double.NegativeInfinity;
        private bool m_TrailingOwed;

        public FocusSyncThrottle(double windowSeconds = DefaultWindowSeconds)
        {
            m_Window = windowSeconds;
        }

        public bool TrailingOwed => m_TrailingOwed;

        /// <summary>True when a sync starts now.</summary>
        public bool OnFocusGained(double now)
        {
            if (now - m_LastStart >= m_Window)
            {
                m_LastStart = now;
                m_TrailingOwed = false;
                return true;
            }
            m_TrailingOwed = true;
            return false;
        }

        /// <summary>True when the owed trailing sync is due now.</summary>
        public bool Tick(double now)
        {
            if (!m_TrailingOwed || now - m_LastStart < m_Window) return false;
            m_TrailingOwed = false;
            m_LastStart = now;
            return true;
        }
    }
}
