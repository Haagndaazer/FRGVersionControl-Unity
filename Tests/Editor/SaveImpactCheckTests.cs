using System;
using System.IO;
using System.Linq;
using System.Text;
using FRGVersionControl.Core.SaveImpact;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace FRGVersionControl.Tests
{
    /// <summary>The save check on materials and uncovered files, plus its pure rules and safety nets.
    /// Ported from the 0.2.109 prototype's cases; the TextMeshPro cases are in the TextMeshPro test assembly.</summary>
    public class SaveImpactCheckTests
    {
        private const string Folder = "Assets/FrgSaveImpactTests";

        [OneTimeSetUp]
        public void CreateFolder()
        {
            if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "FrgSaveImpactTests");
        }

        [OneTimeTearDown]
        public void DeleteFolder()
        {
            AssetDatabase.DeleteAsset(Folder);
            SaveImpactCheck.ResetForTests();
        }

        [SetUp]
        public void SetUp() => SaveImpactCheck.ResetForTests();

        [TearDown]
        public void TearDown() => SaveImpactCheck.ResetForTests();

        private static Shader StandardShader()
        {
            var s = Shader.Find("Standard") ?? Shader.Find("Unlit/Color");
            Assert.IsNotNull(s, "no built-in shader to make test materials with");
            return s;
        }

        private static string MakeMaterial(string name)
        {
            string path = $"{Folder}/{name}.mat";
            AssetDatabase.DeleteAsset(path);
            AssetDatabase.CreateAsset(new Material(StandardShader()) { name = name }, path);
            AssetDatabase.SaveAssets();
            return path;
        }

        internal static SaveImpactKind Check(string path, bool reuse = false)
        {
            AssetDatabase.LoadAllAssetsAtPath(path);
            var kind = SaveImpactCheck.Classify(path, out string detail, reuse);
            TestContext.WriteLine($"{path}: {kind} ({detail})");
            return kind;
        }

        // ----- Not covered -----

        [Test]
        public void UncoveredFiles_ReadUnknown()
        {
            string tex = $"{Folder}/tex.asset";
            AssetDatabase.CreateAsset(new Texture2D(4, 4), tex);
            AssetDatabase.SaveAssets();
            Assert.AreEqual(SaveImpactKind.Unknown, Check(tex), "an .asset that isn't a TextMeshPro font");
            Assert.AreEqual(SaveImpactKind.Unknown, Check($"{Folder}/scene.unity"), "a scene");
            Assert.AreEqual(SaveImpactKind.Unknown, Check($"{Folder}/missing.mat"), "a file that isn't there");
            Assert.IsFalse(SaveImpactCheck.MightBeCovered("Assets/a.prefab"));
            Assert.IsFalse(SaveImpactCheck.MightBeCovered("Packages/p/a.mat"));
            Assert.IsTrue(SaveImpactCheck.MightBeCovered("Assets/a.mat"));
        }

        [Test]
        public void CrlfMaterial_ReadsChanged_BecauseUnityWouldRewriteTheLineEndings()
        {
            string path = MakeMaterial("crlf");
            string text = File.ReadAllText(path).Replace("\r\n", "\n").Replace("\n", "\r\n");
            File.WriteAllText(path, text, new UTF8Encoding(false));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            Assert.AreEqual(SaveImpactKind.Changed, Check(path));
        }

        // ----- Materials -----

        [Test]
        public void Material_ChangedAndChangedBack_IsUnchanged_RealChangeIsChanged()
        {
            string path = MakeMaterial("revert");
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            Assert.AreEqual(SaveImpactKind.Unchanged, Check(path));
            float g = m.GetFloat("_Glossiness");
            m.SetFloat("_Glossiness", g + 0.25f);
            Assert.AreEqual(SaveImpactKind.Changed, Check(path));
            m.SetFloat("_Glossiness", g);
            Assert.AreEqual(SaveImpactKind.Unchanged, Check(path));
        }

        [Test]
        public void Material_EveryKindOfSetting_IsSeen()
        {
            string path = MakeMaterial("extras");
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            Assert.AreEqual(SaveImpactKind.Unchanged, Check(path), "untouched");
            m.EnableKeyword("_EMISSION"); Assert.AreEqual(SaveImpactKind.Changed, Check(path), "keyword"); m.DisableKeyword("_EMISSION");
            Assert.AreEqual(SaveImpactKind.Unchanged, Check(path), "keyword removed");
            m.SetOverrideTag("RenderType", "Transparent"); Assert.AreEqual(SaveImpactKind.Changed, Check(path), "override tag"); m.SetOverrideTag("RenderType", "");
            Assert.AreEqual(SaveImpactKind.Unchanged, Check(path), "override tag cleared");
            m.SetShaderPassEnabled("ShadowCaster", false); Assert.AreEqual(SaveImpactKind.Changed, Check(path), "pass disabled"); m.SetShaderPassEnabled("ShadowCaster", true);
            m.enableInstancing = !m.enableInstancing; Assert.AreEqual(SaveImpactKind.Changed, Check(path), "instancing"); m.enableInstancing = !m.enableInstancing;
            m.doubleSidedGI = !m.doubleSidedGI; Assert.AreEqual(SaveImpactKind.Changed, Check(path), "double sided GI"); m.doubleSidedGI = !m.doubleSidedGI;
            var gi = m.globalIlluminationFlags;
            m.globalIlluminationFlags = gi == MaterialGlobalIlluminationFlags.BakedEmissive ? MaterialGlobalIlluminationFlags.RealtimeEmissive : MaterialGlobalIlluminationFlags.BakedEmissive;
            Assert.AreEqual(SaveImpactKind.Changed, Check(path), "GI flags");
            m.globalIlluminationFlags = gi;
            m.renderQueue = 2450; Assert.AreEqual(SaveImpactKind.Changed, Check(path), "render queue"); m.renderQueue = -1;
            m.name = "renamed"; Assert.AreEqual(SaveImpactKind.Changed, Check(path), "renamed"); m.name = "extras";
            Assert.AreEqual(SaveImpactKind.Unchanged, Check(path), "back to the file");
        }

        [Test]
        public void MaterialVariant_LocksParentsAndOverrides_AreSeen()
        {
            string parentPath = MakeMaterial("variantParent");
            var parent = AssetDatabase.LoadAssetAtPath<Material>(parentPath);
            string path = $"{Folder}/variant.mat";
            var v = new Material(parent) { parent = parent };
            v.SetColor("_Color", Color.yellow);
            AssetDatabase.CreateAsset(v, path);
            AssetDatabase.SaveAssets();
            var variant = AssetDatabase.LoadAssetAtPath<Material>(path);
            Assert.AreEqual(SaveImpactKind.Unchanged, Check(path), "untouched");
            variant.SetPropertyLock("_Glossiness", true); Assert.AreEqual(SaveImpactKind.Changed, Check(path), "property locked"); variant.SetPropertyLock("_Glossiness", false);
            Assert.AreEqual(SaveImpactKind.Unchanged, Check(path), "lock removed");
            variant.parent = null; Assert.AreEqual(SaveImpactKind.Changed, Check(path), "parent removed"); variant.parent = parent;
            Assert.AreEqual(SaveImpactKind.Unchanged, Check(path), "parent restored");
            variant.RevertPropertyOverride("_Color"); Assert.AreEqual(SaveImpactKind.Changed, Check(path), "override reverted"); variant.SetColor("_Color", Color.yellow);
            Assert.AreEqual(SaveImpactKind.Unchanged, Check(path), "override set again");
        }

        [Test]
        public void SubAssetAdded_IsNotUnchanged_RemovedAgain_IsUnchanged()
        {
            string path = MakeMaterial("subAsset");
            var sub = new Material(StandardShader()) { name = "sub" };
            AssetDatabase.AddObjectToAsset(sub, path);
            Assert.That(Check(path), Is.EqualTo(SaveImpactKind.Changed).Or.EqualTo(SaveImpactKind.Unknown));
            AssetDatabase.RemoveObjectFromAsset(sub);
            Object.DestroyImmediate(sub);
            Assert.AreEqual(SaveImpactKind.Unchanged, Check(path));
        }

        [Test]
        public void RememberedResult_IsReusedOnlyWhileNothingChanged()
        {
            string path = MakeMaterial("remember");
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            int hits = SaveImpactCheck.RememberedHits;
            Assert.AreEqual(SaveImpactKind.Unchanged, Check(path, reuse: true));
            Assert.AreEqual(hits, SaveImpactCheck.RememberedHits, "first check is fresh");
            Assert.AreEqual(SaveImpactKind.Unchanged, Check(path, reuse: true));
            Assert.AreEqual(hits + 1, SaveImpactCheck.RememberedHits, "nothing changed: reused");
            m.SetFloat("_Glossiness", m.GetFloat("_Glossiness") + 0.1f);
            Assert.AreEqual(SaveImpactKind.Changed, Check(path, reuse: true), "an edit after a remembered result is checked fresh");
            Assert.AreEqual(hits + 1, SaveImpactCheck.RememberedHits);
        }

        [Test, Timeout(1800000)]
        public void Fuzz_Material_NoMisses()
        {
            string path = MakeMaterial("fuzz");
            var swap = SwapCandidates();
            var r = SaveImpactFuzz.Run(path, new string[0], swap);
            TestContext.WriteLine(r.ToString());
            Assert.AreEqual(0, r.Missed, r.ToString());
            Assert.IsFalse(r.Stopped, r.ToString());
        }

        [Test, Timeout(1800000)]
        public void Fuzz_MaterialVariant_NoMisses()
        {
            string parentPath = MakeMaterial("fuzzVariantParent");
            var parent = AssetDatabase.LoadAssetAtPath<Material>(parentPath);
            string path = $"{Folder}/fuzzVariant.mat";
            var v = new Material(parent) { parent = parent };
            v.SetColor("_Color", Color.cyan);
            AssetDatabase.CreateAsset(v, path);
            AssetDatabase.SaveAssets();
            var r = SaveImpactFuzz.Run(path, new string[0], SwapCandidates());
            TestContext.WriteLine(r.ToString());
            Assert.AreEqual(0, r.Missed, r.ToString());
            Assert.IsFalse(r.Stopped, r.ToString());
        }

        private static Object[] SwapCandidates()
        {
            string tex = $"{Folder}/swapTex.asset";
            if (AssetDatabase.LoadAssetAtPath<Texture2D>(tex) == null)
            {
                AssetDatabase.CreateAsset(new Texture2D(4, 4), tex);
                AssetDatabase.SaveAssets();
            }
            string other = MakeMaterial("swapMaterial");
            return new Object[] { AssetDatabase.LoadAssetAtPath<Texture2D>(tex), AssetDatabase.LoadAssetAtPath<Material>(other), Shader.Find("Unlit/Texture") };
        }

        // ----- Safety nets -----

        [Test]
        public void Canary_ForcedToFail_EveryCheckReadsUnknown_WithOneWarning()
        {
            string path = MakeMaterial("canary");
            SaveImpactCheck.ForceCanaryFailureForTests = true;
            SaveImpactCheck.ForgetInMemoryStateForTest();
            LogAssert.Expect(LogType.Warning, "[FRGVersionControl] Couldn't verify the save check on this Unity version, so files are locked on save as before. Report this Unity version to the FRG tools team.");
            Assert.AreEqual(SaveImpactKind.Unknown, Check(path));
            Assert.AreEqual(SaveImpactKind.Unknown, Check(path), "still Unknown, and no second warning");
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void Canary_PassesOnThisUnityVersion()
        {
            string path = MakeMaterial("canaryPasses");
            Assert.AreEqual(SaveImpactKind.Unchanged, Check(path));
        }

        [Test]
        public void ErrorLoggedDuringTheCheck_ReadsUnknown_NeverUnchanged()
        {
            string path = MakeMaterial("logged");
            SaveImpactCheck.DuringCheckForTests = _ => Debug.LogError("simulated error during the check");
            LogAssert.Expect(LogType.Error, "simulated error during the check");
            Assert.AreEqual(SaveImpactKind.Unknown, Check(path));
        }

        [Test]
        public void ExceptionDuringTheCheck_ReadsUnknown_NeverUnchanged()
        {
            string path = MakeMaterial("throws");
            SaveImpactCheck.DuringCheckForTests = _ => throw new InvalidOperationException("simulated failure");
            Assert.AreEqual(SaveImpactKind.Unknown, Check(path));
            Assert.AreEqual(0, Directory.Exists(SaveImpactCheck.DefaultTempDir) ? Directory.GetFiles(SaveImpactCheck.DefaultTempDir).Length : 0, "temporary files are removed");
        }

        // ----- Pure rules -----

        [Test]
        public void PopulationMode_MustBeExplicit()
        {
            Assert.AreEqual(0, SaveImpactCheck.PopulationMode("MonoBehaviour:\n  m_AtlasPopulationMode: 0\n"));
            Assert.AreEqual(2, SaveImpactCheck.PopulationMode("MonoBehaviour:\n  m_AtlasPopulationMode: 2\n"));
            Assert.AreEqual(-1, SaveImpactCheck.PopulationMode("MonoBehaviour:\n  m_AtlasRenderMode: 4165\n"), "field missing");
            Assert.AreEqual(-1, SaveImpactCheck.PopulationMode("MonoBehaviour:\n  m_AtlasPopulationMode: 3\n"), "unknown value");
        }

        [Test]
        public void FeatureRecordShapes_InvolveTheGivenGlyphs()
        {
            const string pair = "  - m_FirstAdjustmentRecord:\n      m_GlyphIndex: 5\n      m_GlyphValueRecord:\n        m_XPlacement: 0\n    m_SecondAdjustmentRecord:\n      m_GlyphIndex: 9\n      m_GlyphValueRecord:\n        m_XPlacement: 0\n";
            Assert.IsTrue(SaveImpactCheck.RecordInvolvesAny(pair, 9), "pair, second glyph new");
            Assert.IsFalse(SaveImpactCheck.RecordInvolvesAny(pair, 7), "pair, no new glyph");
            const string markBase = "  - m_BaseGlyphID: 4\n    m_BaseGlyphAnchorPoint:\n      m_XCoordinate: 27.084\n    m_MarkGlyphID: 1759\n    m_MarkPositionAdjustment:\n      m_XPositionAdjustment: -22.2\n";
            Assert.IsTrue(SaveImpactCheck.RecordInvolvesAny(markBase, 1759), "mark-to-base, mark new");
            Assert.IsTrue(SaveImpactCheck.RecordInvolvesAny(markBase, 4), "mark-to-base, base new");
            Assert.IsFalse(SaveImpactCheck.RecordInvolvesAny(markBase, 27, 22), "an anchor value equal to a glyph index doesn't count");
            const string markMark = "  - m_BaseMarkGlyphID: 300\n    m_BaseMarkGlyphAnchorPoint:\n      m_XCoordinate: 1\n    m_CombiningMarkGlyphID: 301\n";
            Assert.IsTrue(SaveImpactCheck.RecordInvolvesAny(markMark, 301), "mark-to-mark, combining mark new");
            Assert.IsFalse(SaveImpactCheck.RecordInvolvesAny(markMark, 302), "mark-to-mark, no new glyph");
            const string liga = "  - m_ComponentGlyphIDs: 790000000c0200002e060000u\n    m_LigatureGlyphID: 1752\n";
            Assert.IsTrue(SaveImpactCheck.RecordInvolvesAny(liga, 121), "ligature (trailing u), first component");
            Assert.IsTrue(SaveImpactCheck.RecordInvolvesAny(liga, 1582), "ligature (trailing u), third component");
            Assert.IsTrue(SaveImpactCheck.RecordInvolvesAny(liga, 1752), "ligature glyph new");
            Assert.IsFalse(SaveImpactCheck.RecordInvolvesAny(liga, 5, 1753), "ligature, no new glyph");
            const string ligaNoU = "  - m_ComponentGlyphIDs: 5a00000068000000\n    m_LigatureGlyphID: 200\n";
            Assert.IsTrue(SaveImpactCheck.RecordInvolvesAny(ligaNoU, 104), "ligature (no trailing u), component 104");
            const string multi = "  - m_TargetGlyphID: 12\n    m_SubstituteGlyphIDs: 0d0000000e000000\n";
            Assert.IsTrue(SaveImpactCheck.RecordInvolvesAny(multi, 14), "multiple substitution, substitute new");
            Assert.IsFalse(SaveImpactCheck.RecordInvolvesAny(multi, 99), "multiple substitution, no new glyph");
            Assert.IsFalse(SaveImpactCheck.RecordInvolvesAny("  - m_ComponentGlyphIDs: zz000000\n    m_LigatureGlyphID: 0\n", 0x7a7a), "unreadable glyph list reads as no new glyph");
        }
    }
}
