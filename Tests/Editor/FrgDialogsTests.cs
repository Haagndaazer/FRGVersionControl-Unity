using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using FRGVersionControl.Core.Dialogs;
using FRGVersionControl.UI.Dialogs;
using FRGVersionControl.Core.OverrideMode;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace FRGVersionControl.Tests
{
    public class FrgDialogsTests
    {
        private string m_TempRoot;

        [SetUp]
        public void SetUp()
        {
            FrgDialogs.ResetForTests();
            NoticeStore.ResetForTests();
            NextStartNotice.ResetForTests();
            NextStartNotice.BeforeShow = null;
            NextStartNotice.ReadyToFilter = null;
            m_TempRoot = Path.Combine(Path.GetTempPath(), "frg-dialogs-tests-" + Guid.NewGuid().ToString("N"));
            NextStartNotice.UseFolderForTests("C:/Projects/Sample Game", m_TempRoot);
        }

        [TearDown]
        public void TearDown()
        {
            FrgDialogs.ResetForTests();
            NoticeStore.ResetForTests();
            NextStartNotice.ResetForTests();
            if (Directory.Exists(m_TempRoot)) Directory.Delete(m_TempRoot, true);
        }

        private static DialogSpec Spec(string[] buttons, int enter, int safe, string site = "test.dialog") =>
            new DialogSpec { Site = site, Title = "Title", Message = "Message", Buttons = buttons, EnterButton = enter, SafeButton = safe };

        // ----- Spec validation -----

        [Test]
        public void Validate_RejectsSpecsThatCannotBeShownSafely()
        {
            Assert.Throws<ArgumentException>(() => Spec(new[] { "OK", "Cancel" }, 0, 1, site: null).Validate());
            Assert.Throws<ArgumentException>(() => Spec(new[] { "OK", null }, 0, 1).Validate());
            Assert.Throws<ArgumentException>(() => Spec(new[] { "OK", "Cancel" }, 2, 1).Validate());
            Assert.Throws<ArgumentException>(() => Spec(new[] { "A", "B", "C", "D" }, 0, 1).Validate());
            Assert.DoesNotThrow(() => Spec(new[] { "A", "B", null }, -1, 1).Validate());
        }

        [Test]
        public void Kind_IsConfirmForTwoVisibleButtons_DecisionForThree()
        {
            Assert.AreEqual(DialogKind.Confirm, Spec(new[] { "A", "B", "" }, 0, 1).Kind);
            Assert.AreEqual(DialogKind.Decision, Spec(new[] { "A", "B", "C" }, 0, 1).Kind);
        }

        // ----- Unity's own dialog after Unity starts closing -----

        [Test]
        public void NativeLayout_EnterAndSafeDiffer_SafeSitsInCancel()
        {
            var layout = NativeLayout.For(Spec(new[] { "Yes", "Cancel" }, 0, 1));
            Assert.AreEqual("Yes", layout.Ok);
            Assert.AreEqual("Cancel", layout.Cancel);
            Assert.IsFalse(layout.Complex);
            Assert.AreEqual(0, layout.Map(0));
            Assert.AreEqual(1, layout.Map(1));
        }

        [Test]
        public void NativeLayout_EnterIsSafe_AddsACancelThatAlsoMeansSafe()
        {
            var layout = NativeLayout.For(Spec(new[] { "Skip These Files", "Save Anyway (without a lock)" }, 0, 0));
            Assert.AreEqual("Skip These Files", layout.Ok);
            Assert.AreEqual("Cancel", layout.Cancel);
            Assert.AreEqual("Save Anyway (without a lock)", layout.Alt);
            Assert.IsTrue(layout.Fits);
            Assert.AreEqual(0, layout.Map(0));
            Assert.AreEqual(0, layout.Map(1), "Escape and the close box give cancel, which must mean the safe button");
            Assert.AreEqual(1, layout.Map(2));
        }

        [Test]
        public void NativeLayout_EnterIsSafe_WithTwoOtherButtons_DoesNotFit()
        {
            var layout = NativeLayout.For(Spec(new[] { "Keep", "Mute", "Discard" }, 0, 0));
            Assert.IsFalse(layout.Fits);
        }

        [Test]
        public void NativeLayout_ThreeButtons_EnterOtherThanSafe()
        {
            var layout = NativeLayout.For(Spec(new[] { "Cancel", "Revert Changes", "Keep Changes" }, 0, 0));
            Assert.IsFalse(layout.Fits);
            layout = NativeLayout.For(Spec(new[] { "Unlock All", "Cancel", "Unlock Unmodified Only" }, 0, 1));
            Assert.AreEqual("Unlock All", layout.Ok);
            Assert.AreEqual("Cancel", layout.Cancel);
            Assert.AreEqual("Unlock Unmodified Only", layout.Alt);
            Assert.AreEqual(0, layout.Map(0));
            Assert.AreEqual(1, layout.Map(1));
            Assert.AreEqual(2, layout.Map(2));
        }

        [Test]
        public void NativeLayout_SingleButton()
        {
            var layout = NativeLayout.For(Spec(new[] { "OK" }, -1, 0));
            Assert.AreEqual("OK", layout.Ok);
            Assert.IsNull(layout.Cancel);
            Assert.AreEqual(0, layout.Map(1));
        }

        // ----- Batch mode -----

        [Test]
        public void Decide_InBatchMode_ReturnsTheSafeButtonWithoutAWindow()
        {
            FrgDialogs.BatchModeOverride = true;
            Assert.AreEqual(2, FrgDialogs.Decide(Spec(new[] { "Revert Changes", "Keep Changes", "Cancel" }, 2, 2)));
            Assert.IsFalse(FrgDialogs.Confirm("test.confirm", "Delete?", "Delete it?", "Delete", "Cancel"));
            Assert.AreEqual("[]", FrgDialogs.ListJson());
        }

        [Test]
        public void ShowModalWindow_InBatchMode_DestroysTheWindowAndReturnsSafe()
        {
            FrgDialogs.BatchModeOverride = true;
            var w = ScriptableObject.CreateInstance<FrgDialogWindow>();
            Assert.AreEqual(1, FrgDialogs.ShowModalWindow(w, Spec(new[] { "Save", "Cancel" }, 0, 1)));
            Assert.IsTrue(w == null, "the window must not be left behind");
        }

        [Test]
        public void Notice_InBatchMode_IsLoggedButNeverQueued()
        {
            FrgDialogs.BatchModeOverride = true;
            FrgDialogs.Notice(NoticeSeverity.Info, "test.notice", "Done", "It worked.");
            Assert.AreEqual(0, NoticeStore.Open.Count);
        }

        // ----- The list the Unity CLI reads, and close requests -----

        [Test]
        public void ListJson_EscapesTextAndListsOnlyVisibleButtons()
        {
            FrgDialogs.PublishModalOpened(new OpenDialogInfo
            {
                Id = 7,
                Kind = DialogKind.Decision,
                Site = "test.site",
                Title = "Say \"hi\"",
                Message = "line1\nline2\\end",
                Buttons = new[] { "A", null, "C" },
                SafeButton = 2,
                SafeOutcome = "Nothing changes.",
                OpenedAtUtcMs = FrgDialogs.NowUtcMs(),
            });
            string json = FrgDialogs.ListJson();
            StringAssert.Contains("\"id\":7", json);
            StringAssert.Contains("\"title\":\"Say \\\"hi\\\"\"", json);
            StringAssert.Contains("\"message\":\"line1\\nline2\\\\end\"", json);
            StringAssert.Contains("\"buttons\":[\"A\",\"C\"]", json);
            StringAssert.Contains("\"safeButton\":\"C\"", json);
            StringAssert.DoesNotContain("severity", json);
        }

        [Test]
        public void RequestClose_NamesTheSafeButton_ThenReportsAlreadyAnswered()
        {
            int id = FrgDialogs.NewId();
            FrgDialogs.PublishModalOpened(new OpenDialogInfo
            {
                Id = id, Kind = DialogKind.Confirm, Site = "test.site", Title = "Lock Failed",
                Buttons = new[] { "Skip These Files", "Save Anyway (without a lock)" }, SafeButton = 0,
                SafeOutcome = "The edits are still unsaved in memory; save again after locking.",
            });
            Assert.AreEqual("Lock Failed: Skip These Files. The edits are still unsaved in memory; save again after locking.",
                FrgDialogs.RequestClose(id.ToString()));
            Assert.IsTrue(FrgDialogs.TakeCloseRequest(id));
            FrgDialogs.PublishModalClosed(id, "Skip These Files");
            Assert.AreEqual("Already answered: Skip These Files. Nothing was closed.", FrgDialogs.RequestClose(id.ToString()));
            Assert.IsFalse(FrgDialogs.HasCloseRequest(id));
        }

        [Test]
        public void RequestClose_AfterAPersonAnswered_DoesNothing()
        {
            int id = FrgDialogs.NewId();
            FrgDialogs.PublishModalOpened(new OpenDialogInfo { Id = id, Title = "Quit", Buttons = new[] { "Lock and save, then quit", "Cancel quit" }, SafeButton = 1 });
            FrgDialogs.PublishModalClosed(id, "Lock and save, then quit");
            Assert.AreEqual("Already answered: Lock and save, then quit. Nothing was closed.", FrgDialogs.RequestClose(id.ToString()));
            Assert.IsFalse(FrgDialogs.HasCloseRequest(id), "a late close request must not leak to the next dialog");
        }

        [Test]
        public void RequestClose_UnknownOrMalformed()
        {
            Assert.AreEqual("No plugin dialogs are open.", FrgDialogs.RequestClose("all"));
            Assert.AreEqual("No open plugin dialog has id 99999. Nothing was closed.", FrgDialogs.RequestClose("99999"));
            StringAssert.StartsWith("\"abc\" isn't a dialog id", FrgDialogs.RequestClose("abc"));
        }

        [Test]
        public void NewId_NeverRepeats()
        {
            var ids = Enumerable.Range(0, 50).Select(_ => FrgDialogs.NewId()).ToList();
            Assert.AreEqual(ids.Count, ids.Distinct().Count());
        }

        // ----- Notices -----

        private static void RaiseQuietly(NoticeSeverity severity, string title, string message = "text") =>
            FrgDialogs.Notice(new NoticeRequest { Severity = severity, Site = "test.notice", Title = title, Message = message, LogToConsole = false });

        [Test]
        public void InfoNotice_ClosesAfter30SecondsOfAttention_WarningStays()
        {
            FrgDialogs.BatchModeOverride = false;
            RaiseQuietly(NoticeSeverity.Info, "Done");
            RaiseQuietly(NoticeSeverity.Warning, "Partly failed");
            Assert.AreEqual(2, NoticeStore.Open.Count);
            NoticeStore.Tick(29.0);
            Assert.AreEqual(2, NoticeStore.Open.Count);
            NoticeStore.Tick(1.5);
            Assert.AreEqual(1, NoticeStore.Open.Count);
            NoticeStore.Tick(1000);
            Assert.AreEqual("Partly failed", NoticeStore.Open[0].Request.Title);
        }

        [Test]
        public void EveryNotice_GoesToRecentNotices_AndTheCliList()
        {
            FrgDialogs.BatchModeOverride = false;
            RaiseQuietly(NoticeSeverity.Error, "Unlock Failed", "Could not unlock.");
            Assert.AreEqual("Unlock Failed", NoticeStore.Recent.Last().title);
            string json = FrgDialogs.ListJson();
            StringAssert.Contains("\"kind\":\"notice\"", json);
            StringAssert.Contains("\"severity\":\"error\"", json);
        }

        [Test]
        public void CliClose_OnANotice_DismissesItWithItsSafeAnswer()
        {
            FrgDialogs.BatchModeOverride = false;
            bool ok = false, closed = false;
            FrgDialogs.Notice(new NoticeRequest
            {
                Severity = NoticeSeverity.Warning, Site = "test.notice", Title = "When Unity last closed", Message = "m",
                LogToConsole = false, CloseLabel = "Close (show again next time)", OnOk = () => ok = true, OnClosedWithoutOk = () => closed = true,
            });
            int id = NoticeStore.Open[0].Id;
            Assert.AreEqual("When Unity last closed: Close (show again next time). It will be shown again next time.", FrgDialogs.RequestClose("all"));
            UnityEngine.TestTools.LogAssert.Expect(LogType.Warning, new Regex("Closed by the Unity CLI: When Unity last closed: Close \\(show again next time\\)"));
            NoticeStore.OnEditorUpdate();
            Assert.AreEqual(0, NoticeStore.Open.Count);
            Assert.IsFalse(ok);
            Assert.IsTrue(closed);
            StringAssert.StartsWith("Already answered", FrgDialogs.RequestClose(id.ToString()));
        }

        // ----- Next-start notice -----

        [Test]
        public void UnreadWarnings_AtQuit_GoToTheNextStartNotice_InfoDoesNot()
        {
            FrgDialogs.BatchModeOverride = false;
            RaiseQuietly(NoticeSeverity.Info, "Done", "info text");
            RaiseQuietly(NoticeSeverity.Warning, "Override ended with a warning", "warning text");
            NoticeStore.FlushAtQuit();
            NoticeStore.FlushAtQuit();
            var data = NextStartNotice.Read(NextStartNotice.CurrentFile);
            Assert.AreEqual(1, data.entries.Count, "info is left out and a second flush doesn't duplicate");
            Assert.AreEqual(NextStartNotice.KindMessage, data.entries[0].kind);
            Assert.AreEqual("warning text", data.entries[0].message);
            Assert.AreEqual("C:/Projects/Sample Game", data.projectPath);
        }

        [Test]
        public void FlushAtQuit_InBatchMode_WritesNothing()
        {
            FrgDialogs.BatchModeOverride = false;
            RaiseQuietly(NoticeSeverity.Error, "Failed");
            FrgDialogs.BatchModeOverride = true;
            NoticeStore.FlushAtQuit();
            Assert.IsFalse(File.Exists(NextStartNotice.CurrentFile));
        }

        [Test]
        public void NoticeRaisedAfterUnityStartsClosing_GoesStraightToTheFile()
        {
            FrgDialogs.BatchModeOverride = false;
            FrgDialogs.SetQuittingForTests(true);
            RaiseQuietly(NoticeSeverity.Info, "Files Locked");
            RaiseQuietly(NoticeSeverity.Error, "Unlock Failed", "late error");
            Assert.AreEqual(0, NoticeStore.Open.Count);
            var data = NextStartNotice.Read(NextStartNotice.CurrentFile);
            Assert.AreEqual(1, data.entries.Count);
            Assert.AreEqual("late error", data.entries[0].message);
        }

        [Test]
        public void NoticeQueuedFromAnotherThread_ArrivingAfterUnityStartsClosing_GoesToTheFile()
        {
            FrgDialogs.BatchModeOverride = false;
            FrgDialogs.SetQuittingForTests(true);
            NoticeStore.Add(new NoticeRequest { Severity = NoticeSeverity.Warning, Site = "test.late", Title = "Lock Failed", Message = "posted late" });
            NoticeStore.Add(new NoticeRequest { Severity = NoticeSeverity.Info, Site = "test.late", Title = "Files Locked", Message = "info" });
            Assert.AreEqual(0, NoticeStore.Open.Count);
            var data = NextStartNotice.Read(NextStartNotice.CurrentFile);
            Assert.AreEqual(1, data.entries.Count);
            Assert.AreEqual("posted late", data.entries[0].message);
        }

        [Test]
        public void ClosingTheNoticeWindow_DismissesOnTheNextTick_ButNotWhenUnityIsClosing()
        {
            FrgDialogs.BatchModeOverride = false;
            NoticeStore.Add(new NoticeRequest { Severity = NoticeSeverity.Warning, Site = "test.a", Title = "A", Message = "a" });
            NoticeStore.Add(new NoticeRequest { Severity = NoticeSeverity.Warning, Site = "test.b", Title = "B", Message = "b", CloseLabel = "Close (show again next time)" });
            bool closedWithoutOk = false;
            NoticeStore.Open[1].Request.OnClosedWithoutOk = () => closedWithoutOk = true;

            NoticeStore.WindowClosedWithNotices();
            NoticeStore.Add(new NoticeRequest { Severity = NoticeSeverity.Warning, Site = "test.c", Title = "C", Message = "arrived after the close" });
            NoticeStore.DismissAfterWindowClosed();
            Assert.AreEqual(1, NoticeStore.Open.Count, "a notice raised after the window closed is not dismissed with the others");
            Assert.AreEqual("C", NoticeStore.Open[0].Request.Title);
            Assert.IsTrue(closedWithoutOk, "a notice with its own close button gets its safe close, not OK");

            NoticeStore.WindowClosedWithNotices();
            FrgDialogs.SetQuittingForTests(true);
            NoticeStore.DismissAfterWindowClosed();
            Assert.AreEqual(1, NoticeStore.Open.Count, "Unity closing keeps the notices for the next start");
        }

        [Test]
        public void CliCloseRequest_IsDroppedWhenAPersonDismissesTheNoticeFirst()
        {
            FrgDialogs.BatchModeOverride = false;
            NoticeStore.Add(new NoticeRequest { Severity = NoticeSeverity.Warning, Site = "test.a", Title = "A", Message = "a" });
            int id = NoticeStore.Open[0].Id;
            FrgDialogs.RequestClose(id.ToString());
            Assert.IsTrue(FrgDialogs.HasCloseRequest(id));
            NoticeStore.Dismiss(id, ok: true);
            Assert.IsFalse(FrgDialogs.HasCloseRequest(id));
            StringAssert.StartsWith("Already answered: OK", FrgDialogs.RequestClose(id.ToString()));
        }

        [Test]
        public void EnterGate_IgnoresAHeldKey_AcceptsAFreshPress()
        {
            var held = new EnterGate(100.0);
            for (double t = 100.3; t < 104.0; t += 0.033)
                Assert.IsFalse(held.KeyDown(t), "auto-repeat of a key held since before the dialog opened");
            held.KeyUp();
            Assert.IsTrue(held.KeyDown(104.5), "a press after the release");

            var quick = new EnterGate(100.0);
            Assert.IsFalse(quick.KeyDown(100.4), "a key-down right after opening could be a repeat");
            quick.KeyUp();
            Assert.IsTrue(quick.KeyDown(100.7), "a release seen by the dialog arms Enter");

            var calm = new EnterGate(100.0);
            Assert.IsTrue(calm.KeyDown(102.0), "a single press after the dialog has been open a while");
        }

        [Test]
        public void NextStartNotice_OnlyOkClearsIt()
        {
            FrgDialogs.BatchModeOverride = false;
            NextStartNotice.AppendMessage(NoticeSeverity.Warning, "Unlock Failed", "Could not unlock a.png.");
            NextStartNotice.Append(new[] { new NextStartNotice.Entry { kind = NextStartNotice.KindIgnoreOnCommit, path = "Assets/a.mat" } });
            NoticeRequest shown = null;
            FrgDialogs.TestNoticeSink = r => shown = r;

            NextStartNotice.ShowIfAny();
            Assert.IsNotNull(shown);
            Assert.AreEqual("Close (show again next time)", shown.CloseLabel);
            Assert.IsTrue(shown.NeverTimesOut);
            StringAssert.Contains("Assets/a.mat   (lock holder at start: nobody (saved when Unity closed))", shown.Message);
            StringAssert.Contains("Unlock Failed: Could not unlock a.png.", shown.Message);
            shown.OnClosedWithoutOk?.Invoke();
            Assert.IsTrue(File.Exists(NextStartNotice.CurrentFile));

            shown.OnOk();
            Assert.IsFalse(File.Exists(NextStartNotice.CurrentFile));
        }

        [Test]
        public void NextStartNotice_DropsFilesNoLongerInIgnoreOnCommit_KeepsMessages_AndClearsWhenNothingIsLeft()
        {
            FrgDialogs.BatchModeOverride = false;
            NextStartNotice.Append(new[]
            {
                new NextStartNotice.Entry { kind = NextStartNotice.KindIgnoreOnCommit, path = "Assets/still.mat" },
                new NextStartNotice.Entry { kind = NextStartNotice.KindIgnoreOnCommit, path = "Assets/gone.mat" },
            });
            NextStartNotice.AppendMessage(NoticeSeverity.Error, "Change lost", "Unity couldn't save Assets/x.mat when it closed.");
            NextStartNotice.BeforeShow = entries => entries.Where(e => e.kind != NextStartNotice.KindIgnoreOnCommit || e.path == "Assets/still.mat").ToList();
            NoticeRequest shown = null;
            FrgDialogs.TestNoticeSink = r => shown = r;

            NextStartNotice.ShowIfAny();
            StringAssert.Contains("Assets/still.mat", shown.Message);
            StringAssert.DoesNotContain("Assets/gone.mat", shown.Message);
            StringAssert.Contains("Change lost: Unity couldn't save Assets/x.mat when it closed.", shown.Message);

            shown = null;
            NextStartNotice.ShowIfAny(filter: false);
            StringAssert.Contains("Assets/gone.mat", shown.Message, "without the Ignore on Commit list, nothing is dropped");

            shown.OnOk();
            NextStartNotice.Append(new[] { new NextStartNotice.Entry { kind = NextStartNotice.KindIgnoreOnCommit, path = "Assets/gone.mat" } });
            shown = null;
            NextStartNotice.ShowIfAny();
            Assert.IsNull(shown, "nothing left to show");
            Assert.IsFalse(File.Exists(NextStartNotice.CurrentFile), "a notice with nothing left in it is cleared");
        }

        [Test]
        public void NextStartNotice_FolderIgnoresCaseAndSlashes_AndFindsAMovedProject()
        {
            string a = NextStartNotice.FolderFor("C:/Projects/Sample Game", m_TempRoot);
            string b = NextStartNotice.FolderFor("c:\\projects\\sample game\\", m_TempRoot);
            Assert.AreEqual(a, b);
            StringAssert.StartsWith("sample game-", Path.GetFileName(a));

            FrgDialogs.BatchModeOverride = false;
            NextStartNotice.UseFolderForTests("C:/Old Place/Sample Game", m_TempRoot);
            NextStartNotice.AppendMessage(NoticeSeverity.Warning, "Old", "from before the move");
            NextStartNotice.UseFolderForTests("C:/Projects/Sample Game", m_TempRoot);
            var files = NextStartNotice.FilesToShow();
            Assert.AreEqual(1, files.Count, "a notice whose project no longer exists is offered to the moved project");
        }

        // ----- Call sites -----

        private static string EditorSourceFolder()
        {
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(FrgDialogs).Assembly);
            Assert.IsNotNull(info, "the plugin must be installed as a package for this check");
            return Path.Combine(info.resolvedPath, "Editor");
        }

        private static readonly Regex s_SpecButtons = new Regex(
            @"Site\s*=\s*""(?<site>[^""]+)""(?:(?!Site\s*=)[\s\S]){0,2500}?EnterButton\s*=\s*(?<enter>-?\d+)(?:(?!Site\s*=)[\s\S]){0,400}?SafeButton\s*=\s*(?<safe>\d+)");

        private static readonly Dictionary<string, (int enter, int safe)> s_ChangedOnPurpose = new Dictionary<string, (int, int)>
        {
            { "manager.unlockWithChanges", (1, 1) },
            { "manager.unlockFilesWithChanges", (1, 1) },
            { "override.changedOnServer", (0, 0) },
            { "saveHook.lockFailed", (0, 0) },
            { "saveHook.ignoreOnCommitPicker", (-1, 1) },
            { "quit.unsavedChanges", (0, 2) },
            { "quit.couldNotSave", (1, 1) },
            { "panel.revertSelectedWithAdded", (1, 1) },
            { "panel.deleteShelfWithLocks", (1, 1) },
            { "panel.batchUnlockConfirm", (1, 1) },
        };

        [Test]
        public void EveryDecision_KeepsTodaysBatchAnswer_ExceptDeliberateChanges()
        {
            var found = new Dictionary<string, (int enter, int safe)>();
            foreach (var file in Directory.GetFiles(EditorSourceFolder(), "*.cs", SearchOption.AllDirectories))
            {
                if (file.Replace('\\', '/').Contains("/UI/Dialogs/")) continue;
                foreach (Match m in s_SpecButtons.Matches(File.ReadAllText(file)))
                    found[m.Groups["site"].Value] = (int.Parse(m.Groups["enter"].Value), int.Parse(m.Groups["safe"].Value));
            }
            foreach (var kv in s_ChangedOnPurpose)
            {
                Assert.IsTrue(found.ContainsKey(kv.Key), $"{kv.Key} not found");
                Assert.AreEqual(kv.Value, found[kv.Key], kv.Key);
            }
            foreach (var kv in found.Where(f => !s_ChangedOnPurpose.ContainsKey(f.Key)))
            {
                Assert.AreEqual(1, kv.Value.safe, $"{kv.Key}: Unity's own dialog answered with its cancel button (index 1) in batch mode and on Escape; keep that the safe button");
                Assert.AreEqual(0, kv.Value.enter, $"{kv.Key}: Enter gave the first button before; keep it");
            }
        }

        private static readonly string[] s_ThrowAwayOrBreakALock =
        {
            "menu.revertFiles", "panel.revertSelected", "panel.revertUnlockLock", "panel.revertUnlockSelected",
            "menu.clearIgnoreOnCommit", "panel.clearOverride", "panel.clearOverrideSelected",
            "panel.deleteShelf", "panel.restoreShelfConflicts", "restore.confirmOverwrite",
            "menu.forceUnlock", "panel.forceUnlock",
        };

        private static readonly Regex s_ConfirmCall = new Regex(
            @"FrgDialogs\.(?<kind>Confirm|ConfirmDestructive)\(\s*""(?<site>[^""]+)""");

        [Test]
        public void QuestionsThatThrowAwayWorkOrBreakALock_AreAskedWithEnterOnCancel()
        {
            var destructive = new List<string>();
            var plain = new List<string>();
            foreach (var file in Directory.GetFiles(EditorSourceFolder(), "*.cs", SearchOption.AllDirectories))
            {
                if (file.Replace('\\', '/').Contains("/UI/Dialogs/")) continue;
                foreach (Match m in s_ConfirmCall.Matches(File.ReadAllText(file)))
                    (m.Groups["kind"].Value == "ConfirmDestructive" ? destructive : plain).Add(m.Groups["site"].Value);
            }
            CollectionAssert.AreEquivalent(s_ThrowAwayOrBreakALock, destructive,
                "a question whose yes throws away work or breaks a lock uses FrgDialogs.ConfirmDestructive, and is listed here");
            CollectionAssert.IsNotEmpty(plain);
        }

        [Test]
        public void ConfirmDestructive_EnterEscapeAndBatchModeAllGiveCancel()
        {
            DialogSpec shown = null;
            FrgDialogs.TestResponder = spec => { shown = spec; return spec.EnterButton; };
            Assert.IsFalse(FrgDialogs.ConfirmDestructive("test.destructive", "Revert?", "Discard your changes?", "Revert", "Cancel"));
            Assert.AreEqual("Cancel", shown.Label(shown.EnterButton));
            Assert.AreEqual(shown.SafeButton, shown.EnterButton);

            FrgDialogs.TestResponder = spec => 0;
            Assert.IsTrue(FrgDialogs.ConfirmDestructive("test.destructive", "Revert?", "Discard your changes?", "Revert", "Cancel"),
                "a click on the destructive button still goes ahead");

            FrgDialogs.TestResponder = spec => { shown = spec; return spec.EnterButton; };
            Assert.IsTrue(FrgDialogs.Confirm("test.plain", "Restore?", "Restore the file?", "Restore", "Cancel"));
            Assert.AreEqual("Restore", shown.Label(shown.EnterButton), "an ordinary Confirm keeps Enter on its first button");

            var layout = NativeLayout.For(Spec(new[] { "Revert", "Cancel" }, 1, 1));
            Assert.AreEqual(1, layout.Map(0), "while Unity quits, Enter on Unity's own dialog gives Cancel");
            Assert.AreEqual(1, layout.Map(1));
            Assert.AreEqual(0, layout.Map(2));
            Assert.AreEqual("Revert", layout.Alt);

            FrgDialogs.TestResponder = null;
            FrgDialogs.BatchModeOverride = true;
            Assert.IsFalse(FrgDialogs.ConfirmDestructive("test.destructive", "Revert?", "Discard your changes?", "Revert", "Cancel"));
        }

        [Test]
        public void FileChangedOnTheServer_SafeAnswerKeepsEditsWithoutMuting()
        {
            const string muteKey = "FRGVersionControl.IgnoreOnCommit.ModeAMutedThisSession";
            bool mutedBefore = SessionState.GetBool(muteKey, false);
            SessionState.SetBool(muteKey, false);
            string path = "Assets/__frg_test_modeA_" + Guid.NewGuid().ToString("N") + ".mat";
            var shown = new List<DialogSpec>();
            FrgDialogs.TestResponder = spec => { shown.Add(spec); return spec.SafeButton; };
            try
            {
                var method = typeof(OverrideReconciler).GetMethod("CheckModeA_UpstreamChanged",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                Assert.IsNotNull(method);
                method.Invoke(null, new object[] { new OverrideEntry { path = path, pre_ignore_on_commit_revision = 3 } });
                Assert.AreEqual(1, shown.Count, "the safe answer must not lead to the discard confirmation");
                Assert.AreEqual("override.changedOnServer", shown[0].Site);
                Assert.AreEqual("Keep my edits", shown[0].Label(shown[0].SafeButton));
                Assert.AreEqual(shown[0].SafeButton, shown[0].EnterButton);
                Assert.IsFalse(SessionState.GetBool(muteKey, false), "the safe answer must not mute every file's warning");
            }
            finally
            {
                SessionState.EraseBool($"FRGVersionControl.IgnoreOnCommit.NotifiedModeA.{path}");
                SessionState.SetBool(muteKey, mutedBefore);
            }
        }

        private static readonly Regex s_SiteLiteral = new Regex(
            @"FrgDialogs\.(?:Confirm(?:Destructive)?|Notice)\(\s*(?:NoticeSeverity\.\w+\s*,\s*)?""(?<site>[^""]+)""|Site\s*=\s*""(?<site>[^""]+)""");

        [Test]
        public void EveryCallSite_HasAUniqueWellFormedSiteId()
        {
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(FrgDialogs).Assembly);
            Assert.IsNotNull(info, "the plugin must be installed as a package for this check");
            string editor = Path.Combine(info.resolvedPath, "Editor");
            var seen = new Dictionary<string, string>();
            foreach (var file in Directory.GetFiles(editor, "*.cs", SearchOption.AllDirectories))
            {
                foreach (Match m in s_SiteLiteral.Matches(File.ReadAllText(file)))
                {
                    string site = m.Groups["site"].Value;
                    StringAssert.IsMatch(@"^[a-z][A-Za-z0-9]*(\.[a-z][A-Za-z0-9]*)+$", site, $"site id in {file}");
                    Assert.IsFalse(seen.ContainsKey(site), $"site id '{site}' is used in {file} and {(seen.TryGetValue(site, out var f) ? f : "")}");
                    seen[site] = file;
                }
            }
            Assert.Greater(seen.Count, 0);
        }

        [Test]
        public void WindowPlacement_StaysInsideTheArea_AndKeepsItsSize()
        {
            var area = new Rect(100, 50, 1000, 600);
            Assert.AreEqual(new Rect(300, 200, 400, 200), FrgDialogs.Inside(new Rect(300, 200, 400, 200), area), "already inside: unchanged");
            Assert.AreEqual(new Rect(700, 450, 400, 200), FrgDialogs.Inside(new Rect(900, 580, 400, 200), area), "past the bottom right: moved back in");
            Assert.AreEqual(new Rect(100, 50, 400, 200), FrgDialogs.Inside(new Rect(-30000, -30000, 400, 200), area), "far off-screen: moved to the top left");
            Assert.AreEqual(new Rect(100, 50, 1200, 700), FrgDialogs.Inside(new Rect(500, 300, 1200, 700), area), "larger than the area: aligned to its top left");
        }

        [Test]
        public void AfterDraw_RunsLater_OncePerOwnerAndKey()
        {
            var queued = new List<Action>();
            FrgDialogs.AfterDrawSchedulerForTests = queued.Add;
            var owner = new Texture2D(1, 1);
            try
            {
                int runs = 0;
                FrgDialogs.AfterDraw(owner, "k", () => runs++);
                FrgDialogs.AfterDraw(owner, "k", () => runs++);
                FrgDialogs.AfterDraw(owner, "other", () => runs += 10);
                Assert.AreEqual(0, runs, "the work waits for the next editor update");
                Assert.AreEqual(2, queued.Count, "a second click on the same button before its work ran is dropped");
                foreach (var run in queued.ToArray()) run();
                Assert.AreEqual(11, runs);
                FrgDialogs.AfterDraw(owner, "k", () => runs++);
                Assert.AreEqual(3, queued.Count, "the same button works again once its work has run");
                queued[2]();
                Assert.AreEqual(12, runs);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(owner);
            }
        }

        [Test]
        public void AfterDraw_SkipsWorkForAClosedWindow_AndLogsAnException()
        {
            var queued = new List<Action>();
            FrgDialogs.AfterDrawSchedulerForTests = queued.Add;
            var closed = new Texture2D(1, 1);
            var open = new Texture2D(1, 1);
            try
            {
                bool closedRan = false, afterRan = false;
                FrgDialogs.AfterDraw(closed, "k", () => closedRan = true);
                FrgDialogs.AfterDraw(open, "throws", () => throw new InvalidOperationException("after-draw probe failure"));
                FrgDialogs.AfterDraw(open, "after", () => afterRan = true);
                UnityEngine.Object.DestroyImmediate(closed);
                LogAssert.Expect(LogType.Exception, new Regex("after-draw probe failure"));
                foreach (var run in queued.ToArray()) run();
                Assert.IsFalse(closedRan, "work for a closed window doesn't run");
                Assert.IsTrue(afterRan, "work queued after one that threw still runs");
                FrgDialogs.AfterDraw(open, "throws", () => { });
                Assert.AreEqual(4, queued.Count, "a button whose work threw can be used again");
            }
            finally
            {
                if (closed != null) UnityEngine.Object.DestroyImmediate(closed);
                UnityEngine.Object.DestroyImmediate(open);
            }
        }

        private static readonly Regex s_ButtonIf = new Regex(@"^(\s*)(else\s+)?if\s*\(.*\b(GUILayout|GUI|EditorGUILayout)\.Button\(");
        private static readonly Regex s_Ask = new Regex(@"FrgDialogs\.(Confirm|Decide|ShowModalWindow)\(");
        private static readonly Regex s_Method = new Regex(@"^(\s*)(private|internal|public|protected)\b[^=;(]*\b(\w+)\s*\([^;]*$");

        private static int BlockEnd(string[] lines, int from, int limit, string indent, string text)
        {
            for (int j = from; j < Math.Min(limit, lines.Length); j++)
                if (lines[j].TrimEnd() == indent + text) return j;
            return -1;
        }

        [Test]
        public void WindowButtonsAskQuestionsOnlyAfterTheDraw()
        {
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(FrgDialogs).Assembly);
            Assert.IsNotNull(info, "the plugin must be installed as a package for this check");
            var found = new List<string>();
            int buttons = 0;
            foreach (var file in Directory.GetFiles(Path.Combine(info.resolvedPath, "Editor"), "*.cs", SearchOption.AllDirectories))
            {
                if (file.Replace('\\', '/').Contains("/UI/Dialogs/")) continue;
                var lines = File.ReadAllLines(file);
                var askers = new HashSet<string>();
                for (int i = 0; i < lines.Length; i++)
                {
                    var m = s_Method.Match(lines[i]);
                    if (!m.Success) continue;
                    int start = BlockEnd(lines, i, i + 6, m.Groups[1].Value, "{");
                    int end = start < 0 ? -1 : BlockEnd(lines, start + 1, lines.Length, m.Groups[1].Value, "}");
                    if (end > start && s_Ask.IsMatch(string.Join("\n", lines, start, end - start))) askers.Add(m.Groups[3].Value);
                }
                var callsAsker = askers.Count == 0 ? null : new Regex(@"\b(" + string.Join("|", askers) + @")\s*\(");
                for (int i = 0; i < lines.Length; i++)
                {
                    var m = s_ButtonIf.Match(lines[i]);
                    if (!m.Success) continue;
                    buttons++;
                    int start = BlockEnd(lines, i, i + 10, m.Groups[1].Value, "{");
                    int end = start < 0 ? -1 : BlockEnd(lines, start + 1, lines.Length, m.Groups[1].Value, "}");
                    if (end <= start) continue;
                    string block = string.Join("\n", lines, start, end - start);
                    if (block.Contains("AfterDraw(")) continue;
                    if (s_Ask.IsMatch(block) || (callsAsker != null && callsAsker.IsMatch(block)))
                        found.Add($"{Path.GetFileName(file)}:{i + 1}");
                }
            }
            Assert.Greater(buttons, 20, "the check found the plugin's window buttons");
            CollectionAssert.IsEmpty(found, "a window button whose handler can ask a question must run it through FrgDialogs.AfterDraw");
        }
    }
}
