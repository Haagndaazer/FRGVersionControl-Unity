using System.Collections.Generic;
using NUnit.Framework;
using FRGVersionControl.Core;
using FRGVersionControl.Core.IpcClient;
using FRGVersionControl.Core.OverrideMode;
using FRGVersionControl.Core.Svn;

namespace FRGVersionControl.Tests
{
    /// <summary>The pieces that keep background refreshes from freezing the editor or showing stale
    /// state: publish ordering, single-flight, the focus throttle, lock-failure classification,
    /// the one-read upstream snapshot and the Mode A dialog mapping.</summary>
    public class BackgroundRefreshTests
    {
        // ---- CacheSequencer ----

        [Test]
        public void Sequencer_RefreshThatStartedEarlier_IsDroppedWhenALaterOneLandedFirst()
        {
            var seq = new CacheSequencer();
            string cache = "initial";
            long older = seq.Begin();
            long newer = seq.Begin();

            Assert.IsTrue(seq.TryPublish(newer, () => cache = "newer"));
            Assert.IsFalse(seq.TryPublish(older, () => cache = "older"));
            Assert.AreEqual("newer", cache);
        }

        [Test]
        public void Sequencer_RefreshesLandingInStartOrder_BothPublish()
        {
            var seq = new CacheSequencer();
            string cache = "initial";
            long first = seq.Begin();
            long second = seq.Begin();

            Assert.IsTrue(seq.TryPublish(first, () => cache = "first"));
            Assert.IsTrue(seq.TryPublish(second, () => cache = "second"));
            Assert.AreEqual("second", cache);
        }

        [Test]
        public void Sequencer_LocalEdit_DropsARefreshThatStartedBeforeIt()
        {
            var seq = new CacheSequencer();
            var locks = new HashSet<string>();
            long inFlight = seq.Begin();

            seq.PublishLocalEdit(() => locks = new HashSet<string> { "Assets/Hero.prefab" });

            Assert.IsFalse(seq.TryPublish(inFlight, () => locks = new HashSet<string>()));
            CollectionAssert.Contains(locks, "Assets/Hero.prefab");
        }

        [Test]
        public void Sequencer_RefreshStartedAfterALocalEdit_Publishes()
        {
            var seq = new CacheSequencer();
            string cache = "initial";
            seq.PublishLocalEdit(() => cache = "local");
            long after = seq.Begin();

            Assert.IsTrue(seq.TryPublish(after, () => cache = "server"));
            Assert.AreEqual("server", cache);
        }

        // ---- SingleFlight ----

        [Test]
        public void SingleFlight_SecondStartWhileRunning_IsRefusedAndOwesOneRerun()
        {
            var flight = new SingleFlight();
            Assert.IsTrue(flight.TryStart());
            Assert.IsFalse(flight.TryStart());
            Assert.IsFalse(flight.TryStart());
            Assert.IsFalse(flight.TryStart());

            Assert.IsTrue(flight.Finish(), "requests during the run owe exactly one re-run");
            Assert.IsTrue(flight.IsRunning);
            Assert.IsFalse(flight.Finish(), "no request arrived during the re-run");
            Assert.IsFalse(flight.IsRunning);
            Assert.IsTrue(flight.TryStart(), "a new run can start once the flight ended");
        }

        [Test]
        public void SingleFlight_NoRequestDuringRun_EndsTheFlight()
        {
            var flight = new SingleFlight();
            Assert.IsTrue(flight.TryStart());
            Assert.IsFalse(flight.Finish());
            Assert.IsFalse(flight.IsRunning);
        }

        // ---- FocusSyncThrottle ----

        [Test]
        public void Throttle_FirstFocus_StartsImmediately()
        {
            var t = new FocusSyncThrottle(15);
            Assert.IsTrue(t.OnFocusGained(100));
            Assert.IsFalse(t.TrailingOwed);
        }

        [Test]
        public void Throttle_FocusInsideWindow_OwesExactlyOneTrailingRunAtTheWindowEnd()
        {
            var t = new FocusSyncThrottle(15);
            Assert.IsTrue(t.OnFocusGained(100));
            Assert.IsFalse(t.OnFocusGained(102));
            Assert.IsFalse(t.OnFocusGained(104));
            Assert.IsFalse(t.OnFocusGained(110));

            Assert.IsFalse(t.Tick(114.9), "not before the window ends");
            Assert.IsTrue(t.Tick(115), "trailing run at the window end");
            Assert.IsFalse(t.Tick(115.1), "only one trailing run");
            Assert.IsFalse(t.Tick(200));
        }

        [Test]
        public void Throttle_TrailingRunOpensANewWindow()
        {
            var t = new FocusSyncThrottle(15);
            t.OnFocusGained(100);
            t.OnFocusGained(101);
            Assert.IsTrue(t.Tick(115));

            Assert.IsFalse(t.OnFocusGained(120), "inside the window the trailing run opened");
            Assert.IsTrue(t.Tick(130));
        }

        [Test]
        public void Throttle_FocusAfterTheWindow_StartsImmediatelyAndClearsAnyTrailingRun()
        {
            var t = new FocusSyncThrottle(15);
            t.OnFocusGained(100);
            t.OnFocusGained(101);
            Assert.IsTrue(t.OnFocusGained(116));
            Assert.IsFalse(t.TrailingOwed);
            Assert.IsFalse(t.Tick(140));
        }

        [Test]
        public void Throttle_NoFocusInsideWindow_NoTrailingRun()
        {
            var t = new FocusSyncThrottle(15);
            t.OnFocusGained(100);
            Assert.IsFalse(t.Tick(115));
            Assert.IsFalse(t.Tick(300));
        }

        // ---- Lock failures ----

        [Test]
        public void LockFailure_HeldByMe_IsMineWhateverTheCase()
        {
            var f = new LockFailure { path = "Assets/a.mat", svnCode = "W160035", heldBy = "Colto" };
            Assert.AreEqual(LockFailureKind.HeldByMe, LockFailureClassifier.Classify(f, "colto"));
        }

        [Test]
        public void LockFailure_HeldBySomeoneElse_IsHeldByOther()
        {
            var f = new LockFailure { path = "Assets/a.mat", svnCode = "W160035", heldBy = "mateo" };
            Assert.AreEqual(LockFailureKind.HeldByOther, LockFailureClassifier.Classify(f, "colto"));
        }

        [Test]
        public void LockFailure_NoHolder_IsOther()
        {
            Assert.AreEqual(LockFailureKind.Other, LockFailureClassifier.Classify(new LockFailure { path = "a", svnCode = "E155010" }, "colto"));
            Assert.AreEqual(LockFailureKind.Other, LockFailureClassifier.Classify(null, "colto"));
            Assert.AreEqual(LockFailureKind.HeldByOther, LockFailureClassifier.Classify(new LockFailure { path = "a", heldBy = "colto" }, null),
                "with no known username nothing is assumed to be mine");
        }

        [Test]
        public void LockOutcome_ResultFrame_ReadsAcquiredAndFailuresWithHolder()
        {
            const string raw = @"{""v"":1,""id"":""u1"",""ok"":true,""result"":{""acquired"":[""Assets/a.mat""],""failed"":[{""path"":""Assets/b.mat"",""svnCode"":""W160035"",""heldBy"":""mateo"",""line"":""svn: warning: W160035: Path '/b.mat' is already locked by user 'mateo'""}]}}";
            var o = new LockOutcome();
            BatchOutcomes.MergeLock(o, raw);

            Assert.IsTrue(o.WasAcquired("Assets/a.mat"));
            Assert.AreEqual("mateo", o.FailureFor("Assets/b.mat").heldBy);
            Assert.IsNull(o.FailureFor("Assets/a.mat"));
        }

        [Test]
        public void LockOutcome_ErrorFrame_ReadsPerPathHolder()
        {
            const string raw = @"{""v"":1,""id"":""u1"",""ok"":false,""error"":{""kind"":""lock_conflict"",""message"":""x"",""perPath"":[{""path"":""Assets/b.mat"",""svnCode"":""W160035"",""heldBy"":""colto"",""line"":""l""}]}}";
            var perPath = BatchOutcomes.ParseLockErrorPerPath(raw);

            Assert.AreEqual(1, perPath.Count);
            Assert.AreEqual("colto", perPath[0].heldBy);
            Assert.AreEqual("W160035", perPath[0].svnCode);
        }

        // ---- Upstream snapshot ----

        [Test]
        public void UpstreamSnapshot_ReadsOutOfDatePathsAndTheSameLockMap()
        {
            const string raw = @"{""v"":1,""id"":""u1"",""ok"":true,""result"":{""entries"":[" +
                @"{""path"":""Assets\\Hero.prefab"",""wcStatus"":""modified"",""propStatus"":""none"",""lockState"":""None"",""lockedRev"":0,""outOfDate"":true}," +
                @"{""path"":""Assets/Locked.mat"",""wcStatus"":""normal"",""propStatus"":""none"",""lockState"":""O"",""lockOwner"":""mateo"",""lockedRev"":0,""outOfDate"":false}," +
                @"{""path"":""Assets/Old.mat"",""wcStatus"":""modified"",""propStatus"":""none"",""lockState"":""None"",""lockedRev"":0}]}}";

            var snap = IpcResponseParsers.ParseUpstreamSnapshot(raw);

            Assert.IsTrue(snap.IsOutOfDate("Assets/Hero.prefab"), "backslash spelling normalised");
            Assert.IsFalse(snap.IsOutOfDate("Assets/Locked.mat"));
            Assert.IsFalse(snap.IsOutOfDate("Assets/Old.mat"), "absent field (older core) is not out of date");
            CollectionAssert.AreEquivalent(IpcResponseParsers.ParseLockMap(raw).Keys, snap.Locks.Keys);
            Assert.AreEqual("mateo", snap.Locks["Assets/Locked.mat"].lockOwner);
        }

        [Test]
        public void StatusEntry_CarriesOutOfDate()
        {
            const string raw = @"{""v"":1,""id"":""u1"",""ok"":true,""result"":{""entries"":[{""path"":""a.mat"",""wcStatus"":""normal"",""propStatus"":""none"",""lockState"":""None"",""lockedRev"":0,""outOfDate"":true}]}}";
            Assert.IsTrue(IpcResponseParsers.ParseFirstStatusEntry(raw).outOfDate);
        }

        // ---- Mode A dialog ----

        [TestCase(0, false, "KeepForNow")]
        [TestCase(0, true, "KeepForNow")]
        [TestCase(1, false, "KeepAndMuteForSession")]
        [TestCase(1, true, "KeepAndMuteForSession")]
        [TestCase(2, false, "KeepForNow")]
        [TestCase(2, true, "Discard")]
        [TestCase(-1, true, "KeepForNow")]
        public void ModeA_OnlyAnExplicitConfirmedDiscardDiscards(int button, bool confirmed, string expected)
        {
            Assert.AreEqual(expected, OverrideReconciler.MapModeAChoice(button, confirmed).ToString());
        }

        [TestCase(0, false)]
        [TestCase(1, false)]
        [TestCase(-1, false)]
        [TestCase(2, true)]
        public void ModeA_DiscardConfirmation_OnlyTheExplicitDiscardButtonConfirms(int button, bool expected)
        {
            Assert.AreEqual(expected, OverrideReconciler.IsDiscardConfirmed(button));
        }
    }
}
