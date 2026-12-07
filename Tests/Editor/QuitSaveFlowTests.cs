using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FRGVersionControl.Core;
using FRGVersionControl.Core.Dialogs;
using FRGVersionControl.Core.SaveImpact;
using FRGVersionControl.Hooks;
using FRGVersionControl.UI.Dialogs;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace FRGVersionControl.Tests
{
    /// <summary>Leaves one path out of every save while armed, the way the save hook leaves out a file
    /// whose save would change nothing.</summary>
    public class LeaveOutOnSaveForTests : AssetModificationProcessor
    {
        internal static string LeaveOut;

        private static string[] OnWillSaveAssets(string[] paths) =>
            LeaveOut == null ? paths : paths.Where(p => !PathKey.Same(p, LeaveOut)).ToArray();
    }

    /// <summary>
    /// The 0.2.109 quit prompt, the answer Unity's closing saves follow, and the save check's time budget.
    /// Locks and Ignore on Commit are replaced by test stand-ins; the save check runs for real on materials
    /// in a temporary folder.
    /// </summary>
    public class QuitSaveFlowTests
    {
        private const string Folder = "Assets/FrgQuitFlowTests";
        private string m_TempRoot;
        private readonly List<DialogSpec> m_Asked = new List<DialogSpec>();
        private readonly Dictionary<string, SaveRoute> m_Routes = new Dictionary<string, SaveRoute>(PathKey.Comparer);
        private readonly HashSet<string> m_LockFails = new HashSet<string>(PathKey.Comparer);
        private readonly HashSet<string> m_ParkFails = new HashSet<string>(PathKey.Comparer);
        private readonly List<string> m_Locked = new List<string>();
        private readonly List<(string path, string holder)> m_Parked = new List<(string, string)>();

        [SetUp]
        public void SetUp()
        {
            if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "FrgQuitFlowTests");
            m_TempRoot = Path.Combine(Path.GetTempPath(), "frg-quit-tests-" + Guid.NewGuid().ToString("N"));
            NextStartNotice.UseFolderForTests("C:/Projects/Quit Flow Test", m_TempRoot);
            SaveImpactCheck.ResetForTests();
            SaveImpactGate.ResetForTests();
            QuitSaveFlow.ResetForTests();
            QuitSaveFlow.RouteForTests = p => (m_Routes.TryGetValue(p, out var r) ? r : SaveRoute.NothingToLock, Holder(p));
            QuitSaveFlow.LockForTests = paths => paths.Select(p =>
            {
                bool ok = !m_LockFails.Contains(p);
                if (ok) m_Locked.Add(p);
                return new QuitSaveFlow.LockOutcome { Path = p, Locked = ok, Error = ok ? null : "the server couldn't be reached" };
            }).ToList();
            QuitSaveFlow.ParkForTests = (p, holder) =>
            {
                if (m_ParkFails.Contains(p)) return (false, "Could not start the override on " + p + ", so nothing was changed. Run cleanup, then try again.");
                m_Parked.Add((p, holder));
                return (true, null);
            };
            FrgDialogs.BatchModeOverride = false;
            m_Asked.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            QuitSaveFlow.ResetForTests();
            SaveImpactGate.ResetForTests();
            SaveImpactCheck.ResetForTests();
            FrgDialogs.ResetForTests();
            NextStartNotice.ResetForTests();
            LeaveOutOnSaveForTests.LeaveOut = null;
            AssetDatabase.DeleteAsset(Folder);
            if (Directory.Exists(m_TempRoot)) Directory.Delete(m_TempRoot, true);
            m_Routes.Clear();
            m_LockFails.Clear();
            m_ParkFails.Clear();
            m_Locked.Clear();
            m_Parked.Clear();
        }

        private static FileLock Holder(string path) =>
            path.Contains("Other") ? new FileLock(path, "lainey", "Lainey", "ART-PC") { lockId = "opaquelocktoken:1" } : null;

        private void Answer(int button) => FrgDialogs.TestResponder = spec => { m_Asked.Add(spec); return button; };

        private void Answers(params int[] buttons)
        {
            int i = 0;
            FrgDialogs.TestResponder = spec => { m_Asked.Add(spec); return buttons[Math.Min(i++, buttons.Length - 1)]; };
        }

        private static string NewMaterial(string name)
        {
            string path = $"{Folder}/{name}.mat";
            var shader = Shader.Find("Standard") ?? Shader.Find("Unlit/Color");
            AssetDatabase.CreateAsset(new Material(shader) { color = Color.white }, path);
            AssetDatabase.SaveAssetIfDirty(AssetDatabase.GUIDFromAssetPath(path));
            return path;
        }

        private static string Changed(string name)
        {
            string path = NewMaterial(name);
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            m.color = Color.red;
            EditorUtility.SetDirty(m);
            return path;
        }

        private static string ChangedAndChangedBack(string name)
        {
            string path = NewMaterial(name);
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            m.color = Color.red;
            m.color = Color.white;
            EditorUtility.SetDirty(m);
            return path;
        }

        private string Lockable(string path, SaveRoute route = SaveRoute.WouldAutoLock)
        {
            m_Routes[path] = route;
            return path;
        }

        // ----- The prompt -----

        [Test]
        public void Prompt_EnterLocksAndSaves_EscapeCancels_ThrowAwayIsClickOnly()
        {
            var spec = QuitSaveFlow.PromptSpec(new[] { "Assets/a.mat" }, new (string, string)[0]);
            spec.Validate();
            Assert.AreEqual("Lock and save, then quit", spec.Label(spec.EnterButton));
            Assert.AreEqual("Cancel quit", spec.Label(spec.SafeButton));
            Assert.AreEqual(QuitChoice.LockAndSave, QuitSaveFlow.ChoiceFor(spec.EnterButton));
            Assert.AreEqual(QuitChoice.CancelQuit, QuitSaveFlow.ChoiceFor(spec.SafeButton));
            int throwAway = Array.IndexOf(spec.Buttons, "Throw away these changes, then quit");
            Assert.AreEqual(QuitChoice.ThrowAway, QuitSaveFlow.ChoiceFor(throwAway));
            Assert.AreNotEqual(throwAway, spec.EnterButton);
            Assert.AreNotEqual(throwAway, spec.SafeButton);

            var fallback = NativeLayout.For(spec);
            Assert.AreEqual(spec.SafeButton, fallback.Map(1), "Unity's own dialog gives Escape to cancel, which must mean Cancel quit");
        }

        [Test]
        public void Prompt_ListsFifteenFiles_ThenHowManyMore_AndLocksHeldBySomeoneElse()
        {
            var many = Enumerable.Range(1, 20).Select(i => $"Assets/m{i:00}.mat").ToList();
            string message = QuitSaveFlow.PromptMessage(many, new[] { ("Assets/held.mat", "Lainey") });
            StringAssert.Contains("Assets/m15.mat", message);
            StringAssert.DoesNotContain("Assets/m16.mat", message);
            StringAssert.Contains("and 6 more (the full list is in the console)", message);

            string few = QuitSaveFlow.PromptMessage(new[] { "Assets/a.mat" }, new[] { ("Assets/held.mat", "Lainey") });
            StringAssert.Contains("Locked by someone else", few);
            StringAssert.Contains("Assets/held.mat   (locked by Lainey)", few);
            StringAssert.DoesNotContain("more (the full list", few);
        }

        [Test]
        public void CouldNotSaveWindow_EnterAndEscapeCancelTheQuit_ThrowAwayIsClickOnly()
        {
            var spec = QuitSaveFlow.CouldNotSaveSpec(new[] { ("Assets/a.mat", "Run cleanup, then try again.") });
            spec.Validate();
            Assert.AreEqual("Cancel quit", spec.Label(spec.EnterButton));
            Assert.AreEqual("Cancel quit", spec.Label(spec.SafeButton));
            StringAssert.Contains("Assets/a.mat: Run cleanup, then try again.", spec.Message);
        }

        // ----- Asking at quit -----

        [Test]
        public void OnlyUnchangedOrRuntimeDataFiles_NoPrompt_LeftOutOfTheSave()
        {
            string same = Lockable(ChangedAndChangedBack("same"));
            Answer(0);
            Assert.IsTrue(QuitSaveFlow.Ask(new[] { same }));
            Assert.AreEqual(0, m_Asked.Count, "nothing to ask about");
            Assert.IsTrue(QuitSaveFlow.Current.LeaveOut.Contains(same));
            Assert.AreEqual(0, m_Locked.Count);
        }

        [Test]
        public void FilesThatNeedNoLock_AreNotAskedAbout()
        {
            string notLockable = Changed("notLockable");
            m_Routes[notLockable] = SaveRoute.NothingToLock;
            string mine = Lockable(Changed("mine"), SaveRoute.LockedByMe);
            string parked = Lockable(Changed("parked"), SaveRoute.IgnoreOnCommit);
            Answer(0);
            Assert.IsTrue(QuitSaveFlow.Ask(new[] { notLockable, mine, parked }));
            Assert.AreEqual(0, m_Asked.Count);
            Assert.AreEqual(0, QuitSaveFlow.Current.LeaveOut.Count);
            CollectionAssert.AreEquivalent(new[] { notLockable, mine, parked }, QuitSaveFlow.ApplyToSave(new[] { notLockable, mine, parked }, QuitSaveFlow.Current));
        }

        [Test]
        public void CancelQuit_KeepsUnityOpen_NothingLockedOrLeftOut()
        {
            string changed = Lockable(Changed("changed"));
            string same = Lockable(ChangedAndChangedBack("same"));
            Answer(2);
            Assert.IsFalse(QuitSaveFlow.Ask(new[] { changed, same }));
            Assert.AreEqual(1, m_Asked.Count);
            StringAssert.Contains(changed, m_Asked[0].Message);
            StringAssert.DoesNotContain(same, m_Asked[0].Message, "an unchanged file isn't listed");
            Assert.IsNull(QuitSaveFlow.Current);
            Assert.AreEqual(0, m_Locked.Count);
            Assert.IsTrue(EditorUtility.IsDirty(AssetDatabase.LoadAssetAtPath<Material>(changed)), "still edited in memory");
        }

        [Test]
        public void ThrowAway_LeavesTheListedFilesOutOfTheSave_WithoutLocking()
        {
            string changed = Lockable(Changed("changed"));
            Answer(1);
            Assert.IsTrue(QuitSaveFlow.Ask(new[] { changed }));
            Assert.AreEqual(0, m_Locked.Count);
            Assert.AreEqual(0, m_Parked.Count);
            CollectionAssert.IsEmpty(QuitSaveFlow.ApplyToSave(new[] { changed }, QuitSaveFlow.Current));
        }

        [Test]
        public void LockAndSave_LocksWhatItCan_ParksTheRest_WithTheOtherUsersLockHolder()
        {
            string ok = Lockable(Changed("ok"));
            string offline = Lockable(Changed("offline"));
            string held = Lockable(Changed("heldByOther"), SaveRoute.LockedByOther);
            m_LockFails.Add(offline);
            Answer(0);
            Assert.IsTrue(QuitSaveFlow.Ask(new[] { ok, offline, held }));
            CollectionAssert.AreEqual(new[] { ok }, m_Locked);
            CollectionAssert.AreEquivalent(new[] { (offline, (string)null), (held, "lainey") }, m_Parked);
            var answer = QuitSaveFlow.Current;
            CollectionAssert.AreEquivalent(new[] { ok, offline, held }, QuitSaveFlow.ApplyToSave(new[] { ok, offline, held }, answer));
            Assert.AreEqual(2, answer.Pending.Count, "parked files are kept for the next-start notice");
            Assert.IsNull(NextStartNotice.Read(NextStartNotice.CurrentFile), "nothing is written until Unity reports it is quitting");
        }

        [Test]
        public void LockAndSave_ParkFails_EscapeCancelsTheQuit_ClickThrowsAway()
        {
            string bad = Lockable(Changed("bad"));
            string good = Lockable(Changed("goodOther"), SaveRoute.LockedByOther);
            m_LockFails.Add(bad);
            m_ParkFails.Add(bad);
            Answers(0, 1);
            Assert.IsFalse(QuitSaveFlow.Ask(new[] { bad, good }));
            Assert.AreEqual("quit.couldNotSave", m_Asked[1].Site);
            Assert.IsNull(QuitSaveFlow.Current);

            m_Asked.Clear();
            m_Parked.Clear();
            Answers(0, 0);
            Assert.IsTrue(QuitSaveFlow.Ask(new[] { bad, good }));
            var answer = QuitSaveFlow.Current;
            Assert.IsTrue(answer.LeaveOut.Contains(bad));
            CollectionAssert.AreEqual(new[] { good }, QuitSaveFlow.ApplyToSave(new[] { bad, good }, answer));
        }

        // ----- Saves after the answer -----

        [Test]
        public void LatePaths_ChangedGoIntoIgnoreOnCommit_UnchangedStayOut_NoWindow()
        {
            string late = Lockable(Changed("late"));
            string same = Lockable(ChangedAndChangedBack("lateSame"));
            var answer = new QuitSaveFlow.Answer();
            FrgDialogs.TestResponder = spec => { m_Asked.Add(spec); return spec.SafeButton; };
            CollectionAssert.AreEqual(new[] { late }, QuitSaveFlow.ApplyToSave(new[] { late, same }, answer));
            Assert.AreEqual(0, m_Asked.Count, "no window after the prompt");
            CollectionAssert.AreEqual(new[] { (late, (string)null) }, m_Parked);
            Assert.AreEqual(1, answer.Pending.Count);

            answer.Quitting = true;
            string afterQuitting = Lockable(Changed("afterQuitting"));
            QuitSaveFlow.ApplyToSave(new[] { afterQuitting }, answer);
            var kept = NextStartNotice.Read(NextStartNotice.CurrentFile);
            Assert.IsNotNull(kept);
            Assert.AreEqual(afterQuitting, kept.entries.Single().path, "after quitting, records go straight to the next-start notice");
        }

        [Test]
        public void LatePath_ThatCantBeParked_IsLeftOut_AndNamedAsLostAtTheNextStart()
        {
            string late = Lockable(Changed("lost"));
            m_ParkFails.Add(late);
            var answer = new QuitSaveFlow.Answer { Quitting = true };
            LogAssert.Expect(LogType.Error, new Regex("Unity couldn't save .*lost\\.mat when it closed, so its change was lost: .*Open it and make the change again\\."));
            CollectionAssert.IsEmpty(QuitSaveFlow.ApplyToSave(new[] { late }, answer));
            var kept = NextStartNotice.Read(NextStartNotice.CurrentFile);
            Assert.AreEqual(NextStartNotice.KindMessage, kept.entries.Single().kind);
            StringAssert.Contains("so its change was lost", kept.entries.Single().message);
        }

        [Test]
        public void Answer_IsForgottenOnlyAfterBothTwoSecondsAndTenUpdates()
        {
            var answer = new QuitSaveFlow.Answer { AnsweredAt = 100 };
            answer.Updates = 50;
            Assert.IsFalse(QuitSaveFlow.Expired(answer, 101.9));
            answer.Updates = 9;
            Assert.IsFalse(QuitSaveFlow.Expired(answer, 130));
            answer.Updates = 10;
            Assert.IsTrue(QuitSaveFlow.Expired(answer, 102));
            answer.Quitting = true;
            Assert.IsFalse(QuitSaveFlow.Expired(answer, 500), "once Unity reports it is quitting, the answer is kept through the final save");
        }

        [Test]
        public void SaveWhileTheQuitQuestionIsOpen_KeepsFilesThatNeedALockInMemory()
        {
            m_Routes["Assets/a.mat"] = SaveRoute.WouldAutoLock;
            m_Routes["Assets/b.mat"] = SaveRoute.LockedByOther;
            m_Routes["Assets/c.mat"] = SaveRoute.LockedByMe;
            m_Routes["Assets/d.mat"] = SaveRoute.IgnoreOnCommit;
            LogAssert.Expect(LogType.Log, new Regex("Not saving these while the quit question is open: Assets/a\\.mat, Assets/b\\.mat\\. They are still edited in memory"));
            var kept = QuitSaveFlow.WhileAsking(new[] { "Assets/a.mat", "Assets/b.mat", "Assets/c.mat", "Assets/d.mat", "Assets/e.mat" });
            CollectionAssert.AreEqual(new[] { "Assets/c.mat", "Assets/d.mat", "Assets/e.mat" }, kept);
            Assert.IsEmpty(m_Locked, "nothing is locked while the question is open");
            Assert.IsEmpty(m_Parked, "nothing is put into Ignore on Commit while the question is open");
        }

        [Test]
        public void DamagedNextStartFile_IsSetAside_AndTheNewEntryIsKept()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(NextStartNotice.CurrentFile));
            File.WriteAllText(NextStartNotice.CurrentFile, "{ this is not json");
            LogAssert.Expect(LogType.Warning, new Regex("The notice kept from the last close was damaged .*so a new one was started\\. Open .*\\.bad to read"));
            NextStartNotice.AppendMessage(NoticeSeverity.Warning, "Kept", "A warning kept for the next start.");
            Assert.IsTrue(File.Exists(NextStartNotice.CurrentFile + ".bad"), "the damaged file is kept beside the new one");
            var kept = NextStartNotice.Read(NextStartNotice.CurrentFile);
            Assert.AreEqual("Kept", kept.entries.Single().title);
        }

        [Test]
        public void ForgottenAnswer_DropsTheRecords_AndListsTheParkedFiles()
        {
            var answer = new QuitSaveFlow.Answer();
            answer.Parked.Add("Assets/x.mat");
            answer.Pending.Add(new NextStartNotice.Entry { kind = NextStartNotice.KindIgnoreOnCommit, path = "Assets/x.mat" });
            QuitSaveFlow.SetCurrentForTests(answer);
            LogAssert.Expect(LogType.Warning, new Regex("another tool cancelled the quit.*Assets/x\\.mat.*Lock them"));
            QuitSaveFlow.Forget(answer);
            Assert.IsNull(QuitSaveFlow.Current);
            Assert.IsNull(NextStartNotice.Read(NextStartNotice.CurrentFile));
        }

        // ----- The save check's budget and failures -----

        [Test]
        public void Budget_ForcedToZero_EveryFileGoesOnAsBefore()
        {
            string a = ChangedAndChangedBack("budgetA");
            string b = ChangedAndChangedBack("budgetB");
            var normal = SaveImpactGate.Check(new[] { a, b }, "test");
            CollectionAssert.AreEquivalent(new[] { a, b }, normal.Unchanged);

            SaveImpactGate.BudgetSeconds = 0;
            LogAssert.Expect(LogType.Warning, new Regex("took over 0 seconds, so 2 file\\(s\\) were locked on save as before\\. Report this"));
            var forced = SaveImpactGate.Check(new[] { a, b }, "test");
            CollectionAssert.AreEquivalent(new[] { a, b }, forced.GoOn);
            Assert.AreEqual(2, forced.OutOfBudget);
        }

        [Test]
        public void CheckThatThrows_GoesOnAsBefore()
        {
            string a = ChangedAndChangedBack("throws");
            SaveImpactCheck.DuringCheckForTests = _ => throw new InvalidOperationException("test failure inside the check");
            var r = SaveImpactGate.Check(new[] { a }, "test");
            CollectionAssert.AreEqual(new[] { a }, r.GoOn);
        }

        [Test]
        public void FilesTheCheckDoesntCover_GoOnWithoutBeingChecked()
        {
            var r = SaveImpactGate.Check(new[] { "Assets/x.prefab", "Assets/x.mat.meta", "Assets/x.unity" }, "test");
            Assert.AreEqual(3, r.GoOn.Count);
            Assert.AreEqual(0, r.OutOfBudget);
        }

        [Test]
        public void RuntimeDataLine_IsWrittenOncePerFilePerSession()
        {
            LogAssert.Expect(LogType.Log, new Regex("Didn't save Assets/f\\.asset: only TextMeshPro's runtime data changed\\. Lock the file first"));
            SaveImpactGate.AnnounceRuntimeDataOnly("Assets/f.asset");
            SaveImpactGate.AnnounceRuntimeDataOnly("Assets/f.asset");
            SaveImpactGate.AnnounceRuntimeDataOnly("assets\\F.asset");
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void FileLeftOutOfASave_IsWrittenWithEverythingWhenSavedLater()
        {
            string path = NewMaterial("leftOut");
            byte[] before = File.ReadAllBytes(path);
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            m.color = Color.green;
            m.SetFloat("_Glossiness", 0.25f);

            LeaveOutOnSaveForTests.LeaveOut = path;
            AssetDatabase.SaveAssets();
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path), "left out: the file is untouched");
            Assert.IsTrue(EditorUtility.IsDirty(m), "left out: still edited in memory");

            LeaveOutOnSaveForTests.LeaveOut = null;
            AssetDatabase.SaveAssets();
            string text = File.ReadAllText(path);
            StringAssert.Contains("{r: 0, g: 1, b: 0, a: 1}", text);
            Assert.IsFalse(EditorUtility.IsDirty(m));
        }

        // ----- Every dialog goes through the dialog service -----

        [Test]
        public void NoDialogOutsideTheDialogService()
        {
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(FrgDialogs).Assembly);
            Assert.IsNotNull(info, "the plugin must be installed as a package for this check");
            var direct = new Regex(@"EditorUtility\.DisplayDialog(Complex)?\s*\(|\.ShowModal\s*\(\s*\)|\.ShowModalUtility\s*\(");
            var found = new List<string>();
            foreach (var file in Directory.GetFiles(Path.Combine(info.resolvedPath, "Editor"), "*.cs", SearchOption.AllDirectories))
            {
                if (file.Replace('\\', '/').Contains("/UI/Dialogs/")) continue;
                var lines = File.ReadAllLines(file);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].TrimStart();
                    if (line.StartsWith("//")) continue;
                    if (direct.IsMatch(line)) found.Add($"{Path.GetFileName(file)}:{i + 1}");
                }
            }
            CollectionAssert.IsEmpty(found, "open dialogs through FrgDialogs so the Unity CLI can see and close them");
        }
    }
}
