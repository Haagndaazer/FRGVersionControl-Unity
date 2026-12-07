using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using FRGVersionControl.Core.SaveImpact;
using NUnit.Framework;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.TextCore;
using UnityEngine.TextCore.LowLevel;
using Object = UnityEngine.Object;

namespace FRGVersionControl.Tests
{
    /// <summary>
    /// The save check on TextMeshPro fonts and materials, ported from the 0.2.109 prototype's cases. Fonts are
    /// generated at test time from the Inter font Unity's editor ships, in a temporary Assets folder.
    /// </summary>
    public class SaveImpactFontTests
    {
        private const string Folder = "Assets/FrgSaveImpactFontTests";
        private const string SourceFontPath = Folder + "/Inter-Regular.ttf";
        private const string Latin = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        private static Font s_SourceFont;

        [OneTimeSetUp]
        public void CreateFolder()
        {
            if (Resources.Load<TMP_Settings>("TMP Settings") == null || Shader.Find("TextMeshPro/Distance Field") == null)
                Assert.Ignore("TextMeshPro's Essential Resources aren't in this project. Import them (Window → TextMeshPro → Import TMP Essential Resources) to run the font checks.");
            if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "FrgSaveImpactFontTests");
            string shipped = Path.Combine(EditorApplication.applicationContentsPath, "Resources", "Fonts", "Inter-Regular.ttf");
            if (!File.Exists(shipped)) Assert.Ignore($"This Unity version doesn't ship {shipped}, which the font tests copy as their source font.");
            File.Copy(shipped, SourceFontPath, true);
            AssetDatabase.ImportAsset(SourceFontPath, ImportAssetOptions.ForceUpdate);
            s_SourceFont = AssetDatabase.LoadAssetAtPath<Font>(SourceFontPath);
            Assert.IsNotNull(s_SourceFont, "the copied Inter font didn't import");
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

        // ----- Fixtures -----

        private static string MakeFont(string name, string chars, bool clearOnBuild = false, bool emptied = false, bool makeStatic = false, int atlasSize = 512, bool multiAtlas = false)
        {
            string path = $"{Folder}/{name}.asset";
            AssetDatabase.DeleteAsset(path);
            var font = TMP_FontAsset.CreateFontAsset(s_SourceFont, 36, 4, GlyphRenderMode.SDFAA, atlasSize, atlasSize, AtlasPopulationMode.Dynamic, multiAtlas);
            Assert.IsNotNull(font, "TextMeshPro could not make a font from the copied Inter font");
            font.name = name;
            AssetDatabase.CreateAsset(font, path);
            font.material.name = name + " Material";
            AssetDatabase.AddObjectToAsset(font.material, font);
            foreach (var tex in font.atlasTextures)
            {
                tex.name = name + " Atlas";
                AssetDatabase.AddObjectToAsset(tex, font);
            }
            if (!string.IsNullOrEmpty(chars)) font.TryAddCharacters(chars, out _, true);
            if (emptied) font.ClearFontAssetData(true);
            using (var so = new SerializedObject(font))
            {
                so.FindProperty("m_ClearDynamicDataOnBuild").boolValue = clearOnBuild;
                if (makeStatic) so.FindProperty("m_AtlasPopulationMode").intValue = 0;
                so.ApplyModifiedPropertiesWithoutUndo();
            }
            EditorUtility.SetDirty(font);
            AssetDatabase.SaveAssets();
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            return path;
        }

        private static string CopyOf(string path, string name)
        {
            string copy = $"{Folder}/{name}{Path.GetExtension(path)}";
            AssetDatabase.DeleteAsset(copy);
            Assert.IsTrue(AssetDatabase.CopyAsset(path, copy), "copy " + path);
            return copy;
        }

        private static TMP_FontAsset Load(string path) => AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(path);

        private static void SaveFont(string path)
        {
            EditorUtility.SetDirty(Load(path));
            AssetDatabase.SaveAssets();
        }

        private static void RewriteFile(string path, string text)
        {
            File.WriteAllText(path, text, new UTF8Encoding(false));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
        }

        private static int UnitsPerEm(string path)
        {
            using (var so = new SerializedObject(Load(path))) return so.FindProperty("m_FaceInfo.m_UnitsPerEM").intValue;
        }

        private static int LigatureComponents(string path)
        {
            using (var so = new SerializedObject(Load(path)))
            {
                var records = so.FindProperty("m_FontFeatureTable.m_LigatureSubstitutionRecords");
                int n = 0;
                for (int i = 0; i < records.arraySize; i++) n += records.GetArrayElementAtIndex(i).FindPropertyRelative("m_ComponentGlyphIDs").arraySize;
                return n;
            }
        }

        private static SaveImpactKind Check(string path, bool reuse = false)
        {
            AssetDatabase.LoadAllAssetsAtPath(path);
            var kind = SaveImpactCheck.Classify(path, out string detail, reuse);
            TestContext.WriteLine($"{Path.GetFileName(path)}: {kind} ({detail})");
            return kind;
        }

        private static void Expect(string label, string path, params SaveImpactKind[] expected)
        {
            var got = Check(path);
            Assert.That(expected, Has.Member(got), $"{label}: expected {string.Join("/", expected)}, got {got}");
        }

        private static void ExpectRemembered(string label, string path, bool reused, params SaveImpactKind[] expected)
        {
            int hits = SaveImpactCheck.RememberedHits;
            var got = Check(path, reuse: true);
            Assert.That(expected, Has.Member(got), $"{label}: expected {string.Join("/", expected)}, got {got}");
            Assert.AreEqual(reused, SaveImpactCheck.RememberedHits != hits, $"{label}: expected {(reused ? "the earlier result reused" : "a fresh check")}");
        }

        private static int DrawNew(string path, string text)
        {
            var font = Load(path);
            int before = font.glyphTable.Count;
            var go = new GameObject("save check probe text") { hideFlags = HideFlags.HideAndDontSave };
            var t = go.AddComponent<TextMeshPro>();
            t.font = font;
            t.text = text;
            t.ForceMeshUpdate(true, true);
            Object.DestroyImmediate(go);
            return font.glyphTable.Count - before;
        }

        private static readonly string[] s_FeatureTables =
        {
            "m_GlyphPairAdjustmentRecords", "m_MarkToBaseAdjustmentRecords", "m_MarkToMarkAdjustmentRecords",
            "m_LigatureSubstitutionRecords", "m_MultipleSubstitutionRecords",
        };

        private static int FeatureRecords(TMP_FontAsset f, string only = null)
        {
            using (var so = new SerializedObject(f))
            {
                int n = 0;
                foreach (var k in s_FeatureTables)
                {
                    if (only != null && k != only) continue;
                    var p = so.FindProperty("m_FontFeatureTable." + k);
                    if (p != null) n += p.arraySize;
                }
                return n;
            }
        }

        private static int ImportFeatures(TMP_FontAsset f)
        {
            int before = FeatureRecords(f);
            typeof(TMP_FontAsset).GetMethod("ImportFontFeatures", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Invoke(f, null);
            return FeatureRecords(f) - before;
        }

        private static void ClearDynamicDataByHand(TMP_FontAsset f) =>
            typeof(TMP_FontAsset).GetMethod("ClearCharacterAndGlyphTablesInternal", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Invoke(f, null);

        // ----- Dynamic font -----

        [Test]
        public void DynamicFont_RuntimeGlyphsAreSetAside_RealEditsAreSeen()
        {
            string keep = MakeFont("keep", Latin);
            string other = MakeFont("keepFallback", "abc");
            SaveImpactCheck.CheckFontEditFlag = false;
            var fk = Load(keep);
            Expect("untouched", keep, SaveImpactKind.Unchanged);
            fk.TryAddCharacters("Привет мир ΑΒΓ", out _);
            Expect("new glyphs appended", keep, SaveImpactKind.RuntimeDataOnly);
            var s = new SerializedObject(fk);
            var g0 = s.FindProperty("m_GlyphTable").GetArrayElementAtIndex(0).FindPropertyRelative("m_Metrics.m_HorizontalAdvance");
            float adv = g0.floatValue; g0.floatValue = adv + 1; s.ApplyModifiedPropertiesWithoutUndo();
            Expect("existing glyph metric edited", keep, SaveImpactKind.Changed);
            g0.floatValue = adv; s.ApplyModifiedPropertiesWithoutUndo();
            Expect("glyph metric restored", keep, SaveImpactKind.RuntimeDataOnly);
            fk.material.SetFloat("_FaceDilate", 0.3f);
            Expect("material face dilate", keep, SaveImpactKind.Changed);
            fk.material.SetFloat("_FaceDilate", 0f);
            fk.material.SetFloat("_ScaleRatioA", 0.5f);
            Expect("material scale ratio only", keep, SaveImpactKind.RuntimeDataOnly);
            var fallback = s.FindProperty("m_FallbackFontAssetTable"); int fbn = fallback.arraySize;
            fallback.arraySize = fbn + 1; fallback.GetArrayElementAtIndex(fbn).objectReferenceValue = Load(other); s.ApplyModifiedPropertiesWithoutUndo();
            Expect("fallback added", keep, SaveImpactKind.Changed);
            fallback.arraySize = fbn; s.ApplyModifiedPropertiesWithoutUndo();
            var asc = s.FindProperty("m_FaceInfo.m_AscentLine"); float ascv = asc.floatValue; asc.floatValue = ascv + 2; s.ApplyModifiedPropertiesWithoutUndo();
            Expect("face info edited", keep, SaveImpactKind.Changed);
            asc.floatValue = ascv; s.ApplyModifiedPropertiesWithoutUndo();
            Expect("face info restored", keep, SaveImpactKind.RuntimeDataOnly);
        }

        [Test]
        public void FeatureRecords_ExistingOnesMustNotChange_AddedOnesMustInvolveANewGlyph()
        {
            string keep = MakeFont("pairs", Latin);
            SaveImpactCheck.CheckFontEditFlag = false;
            var fk = Load(keep);
            var s = new SerializedObject(fk);
            var pairs = s.FindProperty("m_FontFeatureTable.m_GlyphPairAdjustmentRecords");
            pairs.arraySize = 1;
            var rec = pairs.GetArrayElementAtIndex(0);
            rec.FindPropertyRelative("m_FirstAdjustmentRecord.m_GlyphIndex").intValue = (int)fk.glyphTable[0].index;
            rec.FindPropertyRelative("m_SecondAdjustmentRecord.m_GlyphIndex").intValue = (int)fk.glyphTable[1].index;
            rec.FindPropertyRelative("m_FirstAdjustmentRecord.m_GlyphValueRecord.m_XAdvance").floatValue = -2f;
            s.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(fk);
            AssetDatabase.SaveAssets();
            Expect("after saving the pair record", keep, SaveImpactKind.Unchanged);
            s.Update();
            pairs = s.FindProperty("m_FontFeatureTable.m_GlyphPairAdjustmentRecords");
            var xadv = pairs.GetArrayElementAtIndex(0).FindPropertyRelative("m_FirstAdjustmentRecord.m_GlyphValueRecord.m_XAdvance");
            xadv.floatValue = -4f; s.ApplyModifiedPropertiesWithoutUndo();
            Expect("existing kerning pair edited", keep, SaveImpactKind.Changed);
            xadv.floatValue = -2f; s.ApplyModifiedPropertiesWithoutUndo();
            pairs.arraySize = 2; s.ApplyModifiedPropertiesWithoutUndo();
            Expect("kerning pair appended by hand, no glyph added", keep, SaveImpactKind.Changed);
            pairs.arraySize = 0; s.ApplyModifiedPropertiesWithoutUndo();
            Expect("kerning pair removed", keep, SaveImpactKind.Changed);
            pairs.arraySize = 1; s.ApplyModifiedPropertiesWithoutUndo();
            var gt = s.FindProperty("m_GlyphTable");
            gt.DeleteArrayElementAtIndex(0); s.ApplyModifiedPropertiesWithoutUndo();
            Expect("committed glyph removed", keep, SaveImpactKind.Changed, SaveImpactKind.Unknown);
        }

        [Test]
        public void ClearOnBuildFont_SavedEmpty_GrowsAsRuntimeData()
        {
            string clear = MakeFont("clear", "", clearOnBuild: true, emptied: true);
            var fc = Load(clear);
            Expect("untouched", clear, SaveImpactKind.Unchanged);
            fc.TryAddCharacters("Hello World", out _);
            Expect("glyphs appended (atlas grows from its emptied 1 by 1 size)", clear, SaveImpactKind.RuntimeDataOnly);
            fc.ClearFontAssetData(true);
            Expect("cleared again", clear, SaveImpactKind.Unchanged, SaveImpactKind.RuntimeDataOnly);
        }

        [Test]
        public void StaticFont_MustMatchExactly()
        {
            string stat = MakeFont("static", Latin, makeStatic: true);
            Expect("untouched", stat, SaveImpactKind.Unchanged);
            Load(stat).TryAddCharacters("Привет", out _);
            Expect("static font asked for new characters", stat, SaveImpactKind.Unchanged, SaveImpactKind.RuntimeDataOnly);
            SaveImpactCheck.CheckFontEditFlag = false;
            var sb = new SerializedObject(Load(stat));
            var bg = sb.FindProperty("m_GlyphTable"); int bn = bg.arraySize; bg.arraySize = bn + 1; sb.ApplyModifiedPropertiesWithoutUndo();
            Expect("glyph appended to a static font", stat, SaveImpactKind.Changed);
            bg.arraySize = bn; sb.ApplyModifiedPropertiesWithoutUndo();
        }

        // ----- Deliberate edits (the font's edited flag is checked, as in production) -----

        [Test]
        public void DeliberateEdits_MarkedEdited_AreChanged()
        {
            string keep2 = MakeFont("keep2", Latin);
            var k2 = Load(keep2);
            DrawNew(keep2, "Привет мир");
            Expect("drawn with new text, font itself not edited", keep2, SaveImpactKind.RuntimeDataOnly);
            k2.TryAddCharacters("ΑΒΓΔ", out _);
            Expect("characters added by a script that doesn't mark the font edited (accepted limitation)", keep2, SaveImpactKind.RuntimeDataOnly);
            EditorUtility.SetDirty(k2);
            Expect("script marks the font edited after adding characters", keep2, SaveImpactKind.Changed);
            AssetDatabase.SaveAssetIfDirty(k2);
            Expect("after saving", keep2, SaveImpactKind.Unchanged);
            var s2 = new SerializedObject(k2);
            var p2 = s2.FindProperty("m_FontFeatureTable.m_GlyphPairAdjustmentRecords");
            int n = p2.arraySize;
            p2.arraySize = n + 1; s2.ApplyModifiedProperties();
            Expect("kerning pair added in the Inspector", keep2, SaveImpactKind.Changed);
            p2.arraySize = n; s2.ApplyModifiedProperties();
            Expect("kerning pair added then removed (still counts as an edit)", keep2, SaveImpactKind.Changed);
            AssetDatabase.SaveAssetIfDirty(k2);
            Expect("after saving again", keep2, SaveImpactKind.Unchanged);
        }

        [Test]
        public void ClearOnBuildFont_EmptiedByTextMeshPro_IsRuntimeData_EmptiedByHand_IsChanged()
        {
            string clear = MakeFont("clearQuit", "", clearOnBuild: true, emptied: true);
            var fc = Load(clear);
            DrawNew(clear, "AVATAR Tower WAVE");
            int records = FeatureRecords(fc);
            Expect("drawn", clear, SaveImpactKind.RuntimeDataOnly);
            SaveImpactCheck.RememberGlyphsBeforeTextMeshProEmpties(clear);
            ClearDynamicDataByHand(fc);
            if (records > 0) Expect($"emptied by hand during the session ({records} runtime records left behind)", clear, SaveImpactKind.Changed);
            else Expect("emptied by hand, no runtime records were added", clear, SaveImpactKind.Unchanged, SaveImpactKind.RuntimeDataOnly);
            SaveImpactCheck.TextMeshProEmptiedClearOnBuildFonts = true;
            Expect("the same state after TextMeshPro's build or quit step", clear, SaveImpactKind.RuntimeDataOnly, SaveImpactKind.Unchanged);
            SaveImpactCheck.ForgetInMemoryStateForTest();
            Assert.IsTrue(SaveImpactCheck.TextMeshProEmptiedClearOnBuildFonts, "the build/quit record survives a script reload");
            Expect("checked again after a script reload", clear, SaveImpactKind.RuntimeDataOnly, SaveImpactKind.Unchanged);
            int imported = ImportFeatures(fc);
            Expect($"Import Font Features after the build ({imported} records)", clear, imported > 0 ? SaveImpactKind.Changed : SaveImpactKind.RuntimeDataOnly);
        }

        [Test]
        public void ClearOnBuildFontCommittedWithData_BuildRules()
        {
            string ru = MakeFont("clearWithData", Latin + "АБВГДЕЖЗИЙКЛМНОПабвгдежзийклмноп", clearOnBuild: true);
            Assert.AreEqual(1, Load(ru).atlasTextures.Length, "one atlas texture, like the clear-on-build fonts this check was designed against");
            var f = Load(ru);
            int before = f.glyphTable.Count;
            SaveImpactCheck.RememberGlyphsBeforeTextMeshProEmpties(ru);
            ClearDynamicDataByHand(f);
            Expect($"Clear Dynamic Data by hand during the session ({before} glyphs in memory)", ru, SaveImpactKind.Changed);
            SaveImpactCheck.TextMeshProEmptiedClearOnBuildFonts = true;
            Expect("the same emptied state after TextMeshPro's build or quit step", ru, SaveImpactKind.RuntimeDataOnly);
            int rebuilt = DrawNew(ru, "Привет мир, как дела? Hello");
            Expect($"text drawn again after the build ({rebuilt} glyphs rebuilt)", ru, SaveImpactKind.RuntimeDataOnly);
            int imported = ImportFeatures(f);
            Expect($"Import Font Features after the build ({imported} records)", ru, imported > 0 ? SaveImpactKind.Changed : SaveImpactKind.RuntimeDataOnly);
            SaveImpactCheck.TextMeshProEmptiedClearOnBuildFonts = false;
            Expect("the rebuilt tables without a build or quit this session", ru, SaveImpactKind.Changed);
            AssetDatabase.ImportAsset(ru, ImportAssetOptions.ForceUpdate);
            f = Load(ru);
            f.ClearFontAssetData(true);
            Expect("Reset by hand during the session", ru, SaveImpactKind.Changed);
            SaveImpactCheck.TextMeshProEmptiedClearOnBuildFonts = true;
            Expect("Reset by hand after a build (Reset also empties the feature records in the file)", ru, SaveImpactKind.Changed);
        }

        [Test]
        public void ClearOnBuildFont_AtlasColourSpace_OnlyTextMeshProsEmptyingIsRuntimeData()
        {
            string path = MakeFont("clearColourSpace", Latin, clearOnBuild: true);
            var f = Load(path);
            SaveImpactCheck.CheckFontEditFlag = false;
            SaveImpactCheck.TextMeshProEmptiedClearOnBuildFonts = true;
            var tex = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Texture2D>().First();
            var so = new SerializedObject(tex);
            var cs = so.FindProperty("m_ColorSpace");
            Assert.IsNotNull(cs, "the atlas texture has a colour space setting");
            int saved = cs.intValue;
            cs.intValue = saved == 0 ? 1 : 0;
            so.ApplyModifiedPropertiesWithoutUndo();
            Assert.AreNotEqual(saved, new SerializedObject(tex).FindProperty("m_ColorSpace").intValue, "the colour space change stuck");
            Expect("atlas colour space changed by a script, atlas not emptied", path, SaveImpactKind.Changed);
            cs.intValue = saved;
            so.ApplyModifiedPropertiesWithoutUndo();
            Expect("colour space put back", path, SaveImpactKind.Unchanged);
            SaveImpactCheck.RememberGlyphsBeforeTextMeshProEmpties(path);
            ClearDynamicDataByHand(f);
            Expect("emptied the way TextMeshPro's build or quit step does it", path, SaveImpactKind.RuntimeDataOnly);
            int rebuilt = DrawNew(path, "Hello again");
            Assert.Greater(Load(path).atlasTextures[0].width, 1, "the atlas grew back");
            Expect($"text drawn after the emptying, atlas grown back with TextMeshPro's colour space ({rebuilt} glyphs)", path, SaveImpactKind.RuntimeDataOnly);
            string other = MakeFont("clearColourSpaceNoRecord", Latin, clearOnBuild: true);
            var otherTex = AssetDatabase.LoadAllAssetsAtPath(other).OfType<Texture2D>().First();
            var otherSo = new SerializedObject(otherTex);
            var otherCs = otherSo.FindProperty("m_ColorSpace");
            Assert.AreEqual(1, otherCs.intValue, "a fresh atlas is saved with colour space 1");
            otherCs.intValue = 0;
            otherSo.ApplyModifiedPropertiesWithoutUndo();
            Expect("TextMeshPro's colour-space value set by a script on a font it didn't empty", other, SaveImpactKind.Changed);
        }

        [Test]
        public void ClearOnBuildFontWithSeveralAtlasTextures_EmptiedByTextMeshPro_ReadsChanged()
        {
            string multi = MakeFont("clearMultiAtlas", Latin + "АБВГДЕЖЗИЙКЛМНОПабвгдежзийклмноп", clearOnBuild: true, atlasSize: 256, multiAtlas: true);
            var f = Load(multi);
            if (f.atlasTextures.Length < 2) Assert.Ignore("the font fitted one atlas texture, so this can't check the several-textures case");
            SaveImpactCheck.RememberGlyphsBeforeTextMeshProEmpties(multi);
            ClearDynamicDataByHand(f);
            SaveImpactCheck.TextMeshProEmptiedClearOnBuildFonts = true;
            Expect("emptied after a build with its extra atlas textures removed (accepted: an extra lock, never a lost change)", multi, SaveImpactKind.Changed);
        }

        [Test]
        public void MenuActionsThatSkipTheEditedFlag_AreChanged()
        {
            string imports = MakeFont("menuImport", Latin);
            var f = Load(imports);
            int imported = ImportFeatures(f);
            Assert.Greater(imported, 0, "Inter has kerning, so Import Font Features adds records");
            Assert.IsFalse(EditorUtility.IsDirty(f), "Import Font Features doesn't mark the font edited");
            Expect($"Import Font Features ({imported} records)", imports, SaveImpactKind.Changed);

            string keep = MakeFont("menuActions", Latin);
            var k2 = Load(keep);

            var cs = k2.creationSettings; string seq = cs.characterSequence;
            cs.characterSequence = seq + "Ж"; k2.creationSettings = cs;
            Assert.IsFalse(EditorUtility.IsDirty(k2), "creation settings assignment doesn't mark the font edited");
            Expect("Font Asset Creator style update: creation settings replaced", keep, SaveImpactKind.Changed);
            cs.characterSequence = seq; k2.creationSettings = cs;
            Expect("creation settings restored", keep, SaveImpactKind.Unchanged, SaveImpactKind.RuntimeDataOnly);

            var glyph0 = k2.glyphTable[0]; var rect0 = glyph0.glyphRect;
            glyph0.glyphRect = new GlyphRect(rect0.x + 1, rect0.y, rect0.width, rect0.height);
            Expect("Font Asset Creator style update: an existing glyph repacked", keep, SaveImpactKind.Changed);
            glyph0.glyphRect = rect0;
            Expect("glyph rectangle restored", keep, SaveImpactKind.Unchanged, SaveImpactKind.RuntimeDataOnly);

            string swapTex = $"{Folder}/swapTex.asset";
            if (AssetDatabase.LoadAssetAtPath<Texture2D>(swapTex) == null) { AssetDatabase.CreateAsset(new Texture2D(4, 4), swapTex); AssetDatabase.SaveAssets(); }
            var mat = k2.material; var tex = mat.GetTexture("_MainTex");
            mat.SetTexture("_MainTex", AssetDatabase.LoadAssetAtPath<Texture>(swapTex));
            Expect("font material's main texture swapped to a texture that isn't the font's atlas", keep, SaveImpactKind.Changed);
            mat.SetTexture("_MainTex", tex);
            Expect("main texture restored to the atlas", keep, SaveImpactKind.Unchanged, SaveImpactKind.RuntimeDataOnly);
        }

        // ----- Remembered results -----

        [Test]
        public void RememberedResult_NotReusedAfterMenuActionsThatMoveNoDirtyCounter()
        {
            string source = MakeFont("rememberSource", Latin);
            foreach (var action in new[] { "Import Font Features", "Clear Dynamic Data", "Reset" })
            {
                string copy = CopyOf(source, "rememberCopy");
                var f = Load(copy);
                int added = 0;
                if (action != "Import Font Features")
                {
                    int before = f.glyphTable.Count;
                    f.TryAddCharacters("Привет", out _);
                    added = f.glyphTable.Count - before;
                    Assert.Greater(added, 0);
                }
                var expectedBefore = added > 0 ? SaveImpactKind.RuntimeDataOnly : SaveImpactKind.Unchanged;
                ExpectRemembered($"copy before {action}", copy, false, expectedBefore);
                ExpectRemembered("copy, nothing changed since", copy, true, expectedBefore);
                if (action == "Import Font Features") Assert.Greater(ImportFeatures(f), 0);
                else if (action == "Clear Dynamic Data") ClearDynamicDataByHand(f);
                else f.ClearFontAssetData(true);
                Assert.IsFalse(EditorUtility.IsDirty(f), $"{action} doesn't mark the font edited");
                ExpectRemembered($"copy: {action} after a remembered result", copy, false, SaveImpactKind.Changed);
                AssetDatabase.DeleteAsset(copy);
            }
        }

        [Test]
        public void RememberedResult_FaceInfoCreationSettingsRedrawsAndInPlaceEdits()
        {
            string path = MakeFont("rememberEdits", Latin);
            var sf = Load(path);
            Assert.Greater(DrawNew(path, "Привет мир"), 0);
            ExpectRemembered("with new glyphs", path, false, SaveImpactKind.RuntimeDataOnly);
            ExpectRemembered("nothing changed since", path, true, SaveImpactKind.RuntimeDataOnly);
            int redrawn = DrawNew(path, "Привет мир Привет");
            Assert.AreEqual(0, redrawn);
            ExpectRemembered("the same characters drawn again", path, true, SaveImpactKind.RuntimeDataOnly);
            var fi = sf.faceInfo; float lineH = fi.lineHeight; fi.lineHeight = lineH + 1; sf.faceInfo = fi;
            Assert.IsFalse(EditorUtility.IsDirty(sf), "face info assignment doesn't mark the font edited");
            ExpectRemembered("face info replaced by assignment", path, false, SaveImpactKind.Changed);
            fi.lineHeight = lineH; sf.faceInfo = fi;
            ExpectRemembered("face info restored", path, false, SaveImpactKind.RuntimeDataOnly);
            var cs = sf.creationSettings; string seq = cs.characterSequence; cs.characterSequence = seq + "Ж"; sf.creationSettings = cs;
            ExpectRemembered("creation settings replaced by assignment", path, false, SaveImpactKind.Changed);
            cs.characterSequence = seq; sf.creationSettings = cs;
            ExpectRemembered("creation settings restored", path, false, SaveImpactKind.RuntimeDataOnly);
            var g = sf.glyphTable[0]; var r = g.glyphRect;
            g.glyphRect = new GlyphRect(r.x + 1, r.y, r.width, r.height);
            ExpectRemembered("a script edits a glyph in place without marking the font edited (accepted limitation: reused)", path, true, SaveImpactKind.RuntimeDataOnly);
            Expect("the same in-place edit, checked fresh", path, SaveImpactKind.Changed);
            g.glyphRect = r;
            var material = sf.material;
            material.SetFloat("_FaceDilate", material.GetFloat("_FaceDilate") + 0.1f);
            ExpectRemembered("material edited after a remembered result", path, false, SaveImpactKind.Changed);
        }

        // ----- Atlas textures -----

        [Test]
        public void AtlasTexture_PixelsAreRuntimeData_SettingsAreNot()
        {
            string dyn = MakeFont("atlas", Latin);
            string stat = MakeFont("atlasStatic", Latin, makeStatic: true);
            SaveImpactCheck.CheckFontEditFlag = false;
            Expect("saved", dyn, SaveImpactKind.Unchanged);
            int added = DrawNew(dyn, "Привет мир ΑΒΓΔ");
            Expect($"atlas pixels from drawing ({added} new glyphs)", dyn, SaveImpactKind.RuntimeDataOnly);
            var tex = AssetDatabase.LoadAllAssetsAtPath(dyn).OfType<Texture2D>().First();
            var ts = new SerializedObject(tex); var fm = ts.FindProperty("m_TextureSettings.m_FilterMode"); int fmv = fm.intValue;
            fm.intValue = fmv == 0 ? 1 : 0; ts.ApplyModifiedPropertiesWithoutUndo();
            Expect("atlas filter mode changed", dyn, SaveImpactKind.Changed);
            fm.intValue = fmv; ts.ApplyModifiedPropertiesWithoutUndo();
            Expect("atlas filter mode restored", dyn, SaveImpactKind.RuntimeDataOnly);
            var stex = AssetDatabase.LoadAllAssetsAtPath(stat).OfType<Texture2D>().First();
            var ss = new SerializedObject(stex); var an = ss.FindProperty("m_TextureSettings.m_Aniso"); int anv = an.intValue;
            an.intValue = anv + 2; ss.ApplyModifiedPropertiesWithoutUndo();
            Expect("static atlas aniso changed", stat, SaveImpactKind.Changed);
            an.intValue = anv; ss.ApplyModifiedPropertiesWithoutUndo();
            Expect("static atlas aniso restored", stat, SaveImpactKind.Unchanged, SaveImpactKind.RuntimeDataOnly);
        }

        [Test]
        public void AtlasTexture_StaticFontPixelsAndAScriptResize_AreChanged()
        {
            string stat = MakeFont("atlasStaticPixels", Latin, makeStatic: true);
            string dyn = MakeFont("atlasResized", Latin);
            SaveImpactCheck.CheckFontEditFlag = false;
            var stex = AssetDatabase.LoadAllAssetsAtPath(stat).OfType<Texture2D>().First();
            Assert.IsTrue(stex.isReadable, "the static atlas is readable");
            var px = stex.GetPixel(1, 1);
            stex.SetPixel(1, 1, new Color(1f - px.r, 1f - px.g, 1f - px.b, 1f - px.a));
            stex.Apply();
            Expect("pixels changed in a static font's atlas", stat, SaveImpactKind.Changed);
            var dtex = AssetDatabase.LoadAllAssetsAtPath(dyn).OfType<Texture2D>().First();
            int size = dtex.width;
            Assert.IsTrue(dtex.Reinitialize(size * 2, size * 2), "the atlas was resized");
            Expect("a dynamic font's atlas resized by a script, not emptied", dyn, SaveImpactKind.Changed);
        }

        // ----- Standalone TextMeshPro materials and older file formats -----

        [Test]
        public void TextMeshProPreset_ScaleRatiosAreDerived_OtherPropertiesAreNot()
        {
            string font = MakeFont("presetFont", Latin);
            string preset = $"{Folder}/preset.mat";
            AssetDatabase.CreateAsset(new Material(Load(font).material) { name = "preset" }, preset);
            AssetDatabase.SaveAssets();
            var pm = AssetDatabase.LoadAssetAtPath<Material>(preset);
            Expect("preset untouched", preset, SaveImpactKind.Unchanged);
            float ra = pm.GetFloat("_ScaleRatioA"); pm.SetFloat("_ScaleRatioA", ra * 0.5f + 0.1f);
            Expect("preset scale ratio only", preset, SaveImpactKind.RuntimeDataOnly);
            pm.SetFloat("_ScaleRatioA", ra);
            float ux = pm.GetFloat("_UnderlayOffsetX"); pm.SetFloat("_UnderlayOffsetX", ux + 0.25f);
            Expect("preset underlay offset", preset, SaveImpactKind.Changed);
            pm.SetFloat("_UnderlayOffsetX", ux);
        }

        [Test]
        public void OlderFileFormats_FormatOnlyDifferencesReadUnchanged()
        {
            const string tmp = "Assets/TextMesh Pro/Resources/Fonts & Materials/";
            string ds = tmp + "LiberationSans SDF - Drop Shadow.mat", ol = tmp + "LiberationSans SDF - Outline.mat", fb = tmp + "LiberationSans SDF - Fallback.asset";
            if (!File.Exists(ds) || !File.Exists(ol) || !File.Exists(fb)) Assert.Ignore("TextMeshPro's LiberationSans examples aren't in this project.");
            string dropShadow = CopyOf(ds, "oldDropShadow"), outline = CopyOf(ol, "oldOutline"), fallback = CopyOf(fb, "oldFallback");
            Expect("older-format preset untouched", dropShadow, SaveImpactKind.Unchanged);
            var m = AssetDatabase.LoadAssetAtPath<Material>(dropShadow);
            float x = m.GetFloat("_UnderlayOffsetX"); m.SetFloat("_UnderlayOffsetX", x + 0.25f);
            Expect("older-format preset real change", dropShadow, SaveImpactKind.Changed);
            m.SetFloat("_UnderlayOffsetX", x);
            Expect("older-format outline preset untouched", outline, SaveImpactKind.Unchanged);
            Expect("font in TextMeshPro's examples, untouched (an older layout is accepted to read Changed)", fallback, SaveImpactKind.Unchanged, SaveImpactKind.Changed);
        }

        [Test]
        public void FontFileForms_LigatureIdsWithoutTheHexSuffix_ReadUnchanged()
        {
            string path = MakeFont("olderHexSuffix", "ABCDEFGHIJ");
            DrawNew(path, "office affluent fjord");
            SaveFont(path);
            string text = File.ReadAllText(path);
            const string ids = @"(m_ComponentGlyphIDs: [0-9a-f]+)u\n";
            if (!Regex.IsMatch(text, ids)) Assert.Ignore("TextMeshPro saved no ligature records in the current hex form for this font, so the other form can't be checked.");
            int components = LigatureComponents(path);
            RewriteFile(path, Regex.Replace(text, ids, "$1\n"));
            Assert.AreEqual(components, LigatureComponents(path), "Unity read the hex form without the suffix back the same");
            Expect("ligature glyph ids written without the 'u' suffix (files exist in both forms), untouched", path, SaveImpactKind.Unchanged);
        }

        [Test]
        public void OlderFontLayout_UnitsPerEmSavedAsZero_ReadsUnchanged()
        {
            string path = MakeFont("olderUnitsPerEm", Latin);
            string text = File.ReadAllText(path);
            var em = Regex.Match(text, @"\n    m_UnitsPerEM: (\d+)\n");
            Assert.IsTrue(em.Success && em.Groups[1].Value != "0", "the saved font has its units per EM");
            RewriteFile(path, text.Replace(em.Value, "\n    m_UnitsPerEM: 0\n"));
            Load(path).ReadFontAssetDefinition();
            if (UnitsPerEm(path) == 0) DrawNew(path, "Привет");
            if (UnitsPerEm(path) == 0) Assert.Ignore("This TextMeshPro version doesn't fill in a units per EM of 0, so the older form can't arise.");
            SaveImpactCheck.CheckFontEditFlag = false;
            Expect("units per EM saved as 0 by an older TextMeshPro, filled in when the font loads", path, SaveImpactKind.Unchanged, SaveImpactKind.RuntimeDataOnly);
        }

        [Test]
        public void FontFileForms_TextEscapedAnotherWay_ReadsUnchanged()
        {
            string path = MakeFont("olderQuoted", Latin);
            foreach (string family in new[] { "Caf\u00e9\tTab", "Line\nBreak \u00e9", "Quote \" \u00e9", " Lead \u00e9" })
            {
                using (var so = new SerializedObject(Load(path)))
                {
                    so.FindProperty("m_FaceInfo.m_FamilyName").stringValue = family;
                    so.ApplyModifiedPropertiesWithoutUndo();
                }
                SaveFont(path);
                string text = File.ReadAllText(path);
                var line = Regex.Match(text, "\n    m_FamilyName: (.*)\n");
                TestContext.WriteLine($"family name of {family.Length} characters written as: {line.Groups[1].Value}");
                if (!line.Groups[1].Value.StartsWith("\"")) continue;
                string older = Regex.Replace(line.Value, @"\\u00([0-9A-F]{2})", m => "\\x" + m.Groups[1].Value).Replace("\\t", "\\x09").Replace("\\n", "\\x0A");
                if (older == line.Value) continue;
                RewriteFile(path, text.Replace(line.Value, older));
                using (var so = new SerializedObject(Load(path)))
                    Assert.AreEqual(family, so.FindProperty("m_FaceInfo.m_FamilyName").stringValue, "Unity read the other escape form back the same");
                Expect("family name escaped another equivalent way, untouched", path, SaveImpactKind.Unchanged);
                return;
            }
            Assert.Ignore("Unity wrote none of the sample family names as escaped text, so another escape form can't be checked.");
        }

        // ----- Ligatures TextMeshPro adds at runtime (C33) -----

        [Test]
        public void RuntimeLigatureRecords_ForNewGlyphs_AreRuntimeData()
        {
            string path = MakeFont("ligatures", "ABCDEFGHIJ");
            var f = Load(path);
            int before = FeatureRecords(f, "m_LigatureSubstitutionRecords");
            DrawNew(path, "office affluent fjord");
            int added = FeatureRecords(f, "m_LigatureSubstitutionRecords") - before;
            if (added == 0) Assert.Ignore("TextMeshPro added no ligature records at runtime for this font, so this can't confirm the ligature rule.");
            Expect($"{added} ligature records added at runtime", path, SaveImpactKind.RuntimeDataOnly);
        }

        // ----- Fuzz (edited flag off: the comparison alone) -----

        private Object[] FontSwapCandidates()
        {
            string tex = $"{Folder}/swapTex.asset";
            if (AssetDatabase.LoadAssetAtPath<Texture2D>(tex) == null) { AssetDatabase.CreateAsset(new Texture2D(4, 4), tex); AssetDatabase.SaveAssets(); }
            string otherMat = $"{Folder}/swapMaterial.mat";
            if (AssetDatabase.LoadAssetAtPath<Material>(otherMat) == null) { AssetDatabase.CreateAsset(new Material(Shader.Find("Unlit/Texture")), otherMat); AssetDatabase.SaveAssets(); }
            string otherFont = $"{Folder}/swapFont.asset";
            if (Load(otherFont) == null) MakeFont("swapFont", "abc");
            return new Object[]
            {
                AssetDatabase.LoadAssetAtPath<Texture2D>(tex), AssetDatabase.LoadAssetAtPath<Material>(otherMat), Load(otherFont), s_SourceFont, Shader.Find("Unlit/Texture"),
            };
        }

        private static void AssertNoMiss(SaveImpactFuzz.Result r)
        {
            TestContext.WriteLine(r.ToString());
            Assert.AreEqual(0, r.Missed, r.ToString());
            Assert.IsFalse(r.Stopped, r.ToString());
        }

        [Test, Timeout(3600000)]
        public void Fuzz_DynamicFont_MainObject()
        {
            string path = MakeFont("fuzzFont", Latin, atlasSize: 256);
            SaveImpactCheck.CheckFontEditFlag = false;
            AssertNoMiss(SaveImpactFuzz.Run(path, new[] { "m_AtlasTextureIndex", "m_UsedGlyphRects", "m_FreeGlyphRects" }, FontSwapCandidates()));
        }

        [Test, Timeout(3600000)]
        public void Fuzz_DynamicFont_Material()
        {
            string path = MakeFont("fuzzFontMaterial", Latin, atlasSize: 256);
            SaveImpactCheck.CheckFontEditFlag = false;
            AssertNoMiss(SaveImpactFuzz.Run(path, new[] { "_ScaleRatioA", "_ScaleRatioB", "_ScaleRatioC", "_MainTex|.m_Texture" }, FontSwapCandidates(), objs => objs.OfType<Material>().First()));
        }

        [Test, Timeout(3600000)]
        public void Fuzz_DynamicFont_AtlasTexture()
        {
            string path = MakeFont("fuzzFontAtlas", Latin, atlasSize: 256);
            SaveImpactCheck.CheckFontEditFlag = false;
            AssertNoMiss(SaveImpactFuzz.Run(path, new[] { "image data", "_typelessdata" }, FontSwapCandidates(), objs => objs.OfType<Texture2D>().First(), SaveImpactFuzz.UnsafeTextureFields));
        }

        [Test, Timeout(3600000)]
        public void Fuzz_StaticFont_MainObjectAndAtlas()
        {
            string path = MakeFont("fuzzStatic", Latin, makeStatic: true, atlasSize: 256);
            SaveImpactCheck.CheckFontEditFlag = false;
            AssertNoMiss(SaveImpactFuzz.Run(path, new string[0], FontSwapCandidates()));
            AssertNoMiss(SaveImpactFuzz.Run(path, new string[0], FontSwapCandidates(), objs => objs.OfType<Texture2D>().First(), SaveImpactFuzz.UnsafeTextureFields));
        }

        [Test, Timeout(3600000)]
        public void Fuzz_TextMeshProPreset()
        {
            string font = MakeFont("fuzzPresetFont", Latin, atlasSize: 256);
            string preset = $"{Folder}/fuzzPreset.mat";
            AssetDatabase.CreateAsset(new Material(Load(font).material) { name = "fuzzPreset" }, preset);
            AssetDatabase.SaveAssets();
            AssertNoMiss(SaveImpactFuzz.Run(preset, new[] { "_ScaleRatioA", "_ScaleRatioB", "_ScaleRatioC" }, FontSwapCandidates()));
        }
    }
}
