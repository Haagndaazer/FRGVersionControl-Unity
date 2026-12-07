using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FRGVersionControl.Core.SaveImpact
{
    /// <summary>What saving a file would change on disk.</summary>
    internal enum SaveImpactKind { Unchanged, RuntimeDataOnly, Changed, Unknown }

    /// <summary>
    /// Decides whether saving a material or TextMeshPro font would change its file, by serializing copies
    /// of the objects in memory and comparing them with the file. Only .mat files and TextMeshPro font
    /// .asset files are covered; everything else, and any doubt, reads Unknown so the caller keeps today's
    /// behaviour. TextMeshPro is detected by type name, so the plugin takes no dependency on it.
    /// The two files are compared as UTF-8 bytes in place, and no file text is kept between checks.
    /// Main thread only.
    /// </summary>
    internal static class SaveImpactCheck
    {
        const long MaxMaterialFileBytes = 8L * 1024 * 1024;
        const long MaxFontFileBytes = 64L * 1024 * 1024;
        const string TmpFontAssetType = "TMPro.TMP_FontAsset";
        const string ImportLogType = "UnityEditor.AssetImporters.ImportLog";
        const int MaterialClass = 21, MonoBehaviourClass = 114, Texture2DClass = 28;
        const char Backslash = '\\';
        const string MaterialTextureKey = "        m_Texture: ";
        static readonly byte[] DocToken = Utf8.Bytes("--- !u!");
        static readonly byte[] LineDocToken = Utf8.Bytes("\n--- !u!");
        static readonly byte[] YamlStart = Utf8.Bytes("%YAML");
        static readonly byte[] HeaderAmp = Utf8.Bytes(" &");
        static readonly byte[] FileIdOpen = Utf8.Bytes("{fileID: ");
        static readonly byte[] PopulationModePrefix = Utf8.Bytes("\n  m_AtlasPopulationMode: ");
        static readonly byte[] ClearOnBuildPrefix = Utf8.Bytes("\n  m_ClearDynamicDataOnBuild: ");
        static readonly byte[] UnitsPerEmPrefix = Utf8.Bytes("\n    m_UnitsPerEM: ");
        static readonly byte[] UnitsPerEmZero = Utf8.Bytes("\n    m_UnitsPerEM: 0\n");
        static readonly byte[] GlyphIndexPrefix = Utf8.Bytes("  - m_Index: ");
        static readonly byte[] MainTexLine = Utf8.Bytes("    - _MainTex:");
        static readonly byte[] MaterialTexturePrefix = Utf8.Bytes(MaterialTextureKey);
        static readonly byte[] MaterialTextureSetAside = Utf8.Bytes(MaterialTextureKey + "~");
        static readonly byte[][] s_DerivedMaterialFloatPrefixes;
        static readonly byte[][] s_DerivedMaterialFloatSetAside;
        static readonly string[] s_PrefabLinkFields = { "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset" };
        static readonly string[] s_AppendOnlyTables = { "m_GlyphTable", "m_CharacterTable", "m_AtlasTextures" };
        static readonly string[] s_DerivedFontFields = { "m_UsedGlyphRects", "m_FreeGlyphRects", "m_AtlasTextureIndex" };
        static readonly string[] s_DerivedMaterialFloats = { "_ScaleRatioA", "_ScaleRatioB", "_ScaleRatioC" };
        static readonly string[] s_HexArrayFontFields = { "m_ComponentGlyphIDs" };
        static readonly string[] s_RebuiltAfterTmpClear = { "m_GlyphTable", "m_CharacterTable" };
        static readonly string[] s_AtlasPixelFields = { "image data", "_typelessdata", "m_CompleteImageSize" };
        static readonly string[] s_AtlasSizeFields = { "m_Width", "m_Height" };
        static readonly char[] s_DashSpace = { ' ', '-' };

        static SaveImpactCheck()
        {
            s_DerivedMaterialFloatPrefixes = s_DerivedMaterialFloats.Select(f => Utf8.Bytes("    - " + f + ": ")).ToArray();
            s_DerivedMaterialFloatSetAside = s_DerivedMaterialFloats.Select(f => Utf8.Bytes("    - " + f + ": ~")).ToArray();
        }

        sealed class DiskFile
        {
            public Seg All;
            public Seg Header;
            public readonly List<Seg> Docs = new List<Seg>();
            public readonly List<long> AllIds = new List<long>();
            public readonly List<long> KeptIds = new List<long>();
            public readonly List<int> KeptClasses = new List<int>();
        }

        sealed class Remembered
        {
            public string Key;
            public SaveImpactKind Kind;
            public string Detail;
        }

        static readonly Dictionary<string, Remembered> s_Remembered = new Dictionary<string, Remembered>(StringComparer.OrdinalIgnoreCase);
        internal static int RememberedHits;
        internal static bool CheckFontEditFlag = true;
        static bool? s_CanaryPassed;
        internal static bool ForceCanaryFailureForTests;
        internal static Action<string> DuringCheckForTests;
        const string EmptiedFlagKey = "FRGVersionControl.SaveImpact.TextMeshProEmptiedFonts";
        const string GlyphsKey = "FRGVersionControl.SaveImpact.GlyphsBeforeTextMeshProEmptied";
        static Dictionary<string, HashSet<long>> s_GlyphsBeforeTmpClear;
        static HashSet<long> s_CurrentGlyphsBeforeClear;

        /// <summary>True once TextMeshPro has emptied clear-on-build fonts this session (a player build or a quit).</summary>
        internal static bool TextMeshProEmptiedClearOnBuildFonts
        {
            get => SessionState.GetBool(EmptiedFlagKey, false);
            set => SessionState.SetBool(EmptiedFlagKey, value);
        }

        static Dictionary<string, HashSet<long>> GlyphsBeforeTmpClear
        {
            get
            {
                if (s_GlyphsBeforeTmpClear != null) return s_GlyphsBeforeTmpClear;
                s_GlyphsBeforeTmpClear = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in SessionState.GetString(GlyphsKey, "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int tab = entry.IndexOf('\t');
                    if (tab <= 0) continue;
                    var set = new HashSet<long>();
                    foreach (var n in entry.Substring(tab + 1).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                        if (long.TryParse(n, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v)) set.Add(v);
                    s_GlyphsBeforeTmpClear[entry.Substring(0, tab)] = set;
                }
                return s_GlyphsBeforeTmpClear;
            }
        }

        internal static void ForgetInMemoryStateForTest()
        {
            s_GlyphsBeforeTmpClear = null;
            s_Remembered.Clear();
            s_CanaryPassed = null;
        }

        internal static void ResetForTests()
        {
            ForgetInMemoryStateForTest();
            SessionState.EraseBool(EmptiedFlagKey);
            SessionState.EraseString(GlyphsKey);
            CheckFontEditFlag = true;
            ForceCanaryFailureForTests = false;
            DuringCheckForTests = null;
        }

        /// <summary>Records the glyphs a clear-on-build font has just before TextMeshPro empties it.</summary>
        internal static void RememberGlyphsBeforeTextMeshProEmpties(string assetPath)
        {
            var font = AssetDatabase.LoadMainAssetAtPath(assetPath);
            if (font == null) return;
            var table = new SerializedObject(font).FindProperty("m_GlyphTable");
            if (table == null || !table.isArray) return;
            var all = GlyphsBeforeTmpClear;
            if (!all.TryGetValue(assetPath, out var set)) all[assetPath] = set = new HashSet<long>();
            for (int i = 0; i < table.arraySize; i++)
            {
                var index = table.GetArrayElementAtIndex(i).FindPropertyRelative("m_Index");
                if (index != null) set.Add(index.longValue);
            }
            var sb = new StringBuilder();
            foreach (var e in all) sb.Append(e.Key).Append('\t').Append(string.Join(",", e.Value.Select(v => v.ToString(CultureInfo.InvariantCulture)))).Append('\n');
            SessionState.SetString(GlyphsKey, sb.ToString());
        }

        internal static string StateKeyForTest(string assetPath) => StateKey(assetPath);

        internal static bool RecordInvolvesAny(string element, params long[] glyphs) => RefersToNewGlyph(element, new HashSet<long>(glyphs));

        static readonly Dictionary<Type, FieldInfo[]> s_FingerprintFields = new Dictionary<Type, FieldInfo[]>();

        static FieldInfo[] FingerprintFields(Type type)
        {
            if (s_FingerprintFields.TryGetValue(type, out var fields)) return fields;
            var list = new List<FieldInfo>();
            for (var t = type; t != null && t != typeof(ScriptableObject) && t != typeof(MonoBehaviour) && t != typeof(Object) && t != typeof(object) && t != typeof(ValueType); t = t.BaseType)
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.IsNotSerialized || !(f.IsPublic || f.IsDefined(typeof(SerializeField), false))) continue;
                    var ft = f.FieldType;
                    if (typeof(IList).IsAssignableFrom(ft) || ft.IsPrimitive || ft.IsEnum || ft == typeof(string) || ft.IsValueType || (ft.IsClass && !typeof(Object).IsAssignableFrom(ft)))
                        list.Add(f);
                }
            return s_FingerprintFields[type] = list.ToArray();
        }

        static void AppendFingerprint(StringBuilder sb, object o, int depth)
        {
            if (o == null || depth > 2) return;
            foreach (var f in FingerprintFields(o.GetType()))
            {
                object v = f.GetValue(o);
                if (v is IList list) sb.Append(',').Append(list.Count).Append('#').Append(RuntimeHelpers.GetHashCode(list));
                else if (f.FieldType.IsPrimitive || f.FieldType.IsEnum) sb.Append(',').Append(v);
                else if (v is string str) sb.Append(",\"").Append(str.Length).Append('~').Append(str.GetHashCode());
                else if (f.FieldType.IsValueType) { sb.Append(",("); AppendFingerprint(sb, v, depth + 1); sb.Append(')'); }
                else if (v != null) { sb.Append(",{").Append(RuntimeHelpers.GetHashCode(v)); AppendFingerprint(sb, v, depth + 1); sb.Append('}'); }
            }
        }

        internal static int PopulationMode(string fontDoc)
        {
            if (fontDoc == null) return -1;
            var bytes = Utf8.Bytes(fontDoc);
            return PopulationMode(new Seg(bytes, 0, bytes.Length));
        }

        static int PopulationMode(Seg fontDoc)
        {
            string v = ScalarAfter(fontDoc, PopulationModePrefix);
            return v == "0" ? 0 : v == "1" ? 1 : v == "2" ? 2 : -1;
        }

        static string StateKey(string assetPath)
        {
            var info = new FileInfo(Path.GetFullPath(assetPath));
            if (!info.Exists) return null;
            var sb = new StringBuilder().Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('|').Append(TextMeshProEmptiedClearOnBuildFonts ? 'B' : '-');
            foreach (var o in AssetDatabase.LoadAllAssetsAtPath(assetPath))
            {
                if (o == null) return null;
                sb.Append('|').Append(o.GetHashCode()).Append(':').Append(EditorUtility.GetDirtyCount(o));
                if (o is Texture2D tex) sb.Append(',').Append(tex.width).Append('x').Append(tex.height);
                else if (o is ScriptableObject || o is MonoBehaviour)
                {
                    try { AppendFingerprint(sb, o, 0); }
                    catch (Exception) { return null; }
                }
            }
            return sb.ToString();
        }

        /// <summary>The folder for temporary files: Library/FRGVersionControl/SaveImpact under the project.</summary>
        internal static string DefaultTempDir => Path.Combine(ProjectFolder.Path, "Library", "FRGVersionControl", "SaveImpact");

        /// <summary>True for the file kinds the check can ever say something other than Unknown about.</summary>
        internal static bool MightBeCovered(string assetPath)
        {
            string ext = Path.GetExtension(assetPath ?? "").ToLowerInvariant();
            return (ext == ".mat" || ext == ".asset") && assetPath.StartsWith("Assets/", StringComparison.Ordinal);
        }

        internal static SaveImpactKind Classify(string assetPath, out string detail, bool reuseEarlierResult = false) =>
            Classify(assetPath, DefaultTempDir, out detail, reuseEarlierResult);

        internal static SaveImpactKind Classify(string assetPath, string tempDir, out string detail, bool reuseEarlierResult = false)
        {
            if (!CanaryPassed())
            {
                detail = "the save check couldn't be verified on this Unity version";
                return SaveImpactKind.Unknown;
            }
            string before = StateKey(assetPath);
            if (reuseEarlierResult && before != null && s_Remembered.TryGetValue(assetPath, out var r) && r.Key == before)
            {
                RememberedHits++;
                detail = r.Detail + " (earlier result, nothing changed since)";
                return r.Kind;
            }
            var kind = ClassifyFresh(assetPath, tempDir, out detail);
            string after = StateKey(assetPath);
            if (kind != SaveImpactKind.Unknown && before != null && before == after)
                s_Remembered[assetPath] = new Remembered { Key = after, Kind = kind, Detail = detail };
            else
                s_Remembered.Remove(assetPath);
            return kind;
        }

        /// <summary>
        /// Proves once per script domain that serializing a changed object gives different bytes and serializing
        /// it back gives the same bytes. If not, every check reads Unknown (files are locked on save as before).
        /// </summary>
        static bool CanaryPassed()
        {
            if (s_CanaryPassed.HasValue) return s_CanaryPassed.Value;
            bool passed = false;
            string dir = null;
            Material probe = null;
            try
            {
                if (!ForceCanaryFailureForTests)
                {
                    dir = Path.Combine(DefaultTempDir, "canary-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(dir);
                    var shader = Shader.Find("Hidden/Internal-Colored");
                    if (shader != null)
                    {
                        probe = new Material(shader) { name = "FRG save check canary", hideFlags = HideFlags.HideAndDontSave };
                        probe.color = Color.white;
                        byte[] a = SerializeForCanary(probe, dir);
                        probe.color = Color.red;
                        byte[] b = SerializeForCanary(probe, dir);
                        probe.color = Color.white;
                        byte[] c = SerializeForCanary(probe, dir);
                        passed = a != null && b != null && c != null && !a.AsSpan().SequenceEqual(b) && a.AsSpan().SequenceEqual(c);
                    }
                }
            }
            catch (Exception)
            {
                passed = false;
            }
            finally
            {
                if (probe != null) Object.DestroyImmediate(probe);
                try { if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
            s_CanaryPassed = passed;
            if (!passed)
                Debug.LogWarning("[FRGVersionControl] Couldn't verify the save check on this Unity version, so files are locked on save as before. Report this Unity version to the FRG tools team.");
            return passed;
        }

        static byte[] SerializeForCanary(Material m, string dir)
        {
            string file = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".yaml");
            var copy = Object.Instantiate(m);
            try
            {
                copy.name = m.name;
                InternalEditorUtility.SaveToSerializedFileAndForget(new Object[] { copy }, file, true);
                return File.Exists(file) ? ReadValidated(file) : null;
            }
            finally
            {
                Object.DestroyImmediate(copy);
            }
        }

        static SaveImpactKind ClassifyFresh(string assetPath, string tempDir, out string detail)
        {
            var created = new List<Object>();
            var tempFiles = new List<string>();
            string loggedError = null;
            Application.LogCallback onLog = (msg, stack, type) =>
            {
                if (loggedError == null && type != LogType.Log && type != LogType.Warning) loggedError = msg;
            };
            Application.logMessageReceived += onLog;
            try
            {
                Directory.CreateDirectory(tempDir);
                var kind = ClassifyCore(assetPath, tempDir, created, tempFiles, out detail);
                DestroyAll(created);
                if (loggedError != null) { detail = "error logged during check: " + loggedError; return SaveImpactKind.Unknown; }
                return kind;
            }
            catch (Exception e)
            {
                detail = e.GetType().Name + ": " + e.Message;
                return SaveImpactKind.Unknown;
            }
            finally
            {
                DestroyAll(created);
                Application.logMessageReceived -= onLog;
                foreach (var f in tempFiles) { try { if (File.Exists(f)) File.Delete(f); } catch { } }
            }
        }

        static SaveImpactKind ClassifyCore(string assetPath, string tempDir, List<Object> created, List<string> tempFiles, out string detail)
        {
            string ext = Path.GetExtension(assetPath).ToLowerInvariant();
            if (ext != ".mat" && ext != ".asset") { detail = "type not covered"; return SaveImpactKind.Unknown; }
            var main = AssetDatabase.LoadMainAssetAtPath(assetPath);
            if (main == null) { detail = "not loaded"; return SaveImpactKind.Unknown; }
            DuringCheckForTests?.Invoke(assetPath);
            bool isFont = main.GetType().FullName == TmpFontAssetType;
            bool isMaterialFile = ext == ".mat" && main is Material;
            if (!isFont && !isMaterialFile) { detail = "type not covered"; return SaveImpactKind.Unknown; }

            string full = Path.GetFullPath(assetPath);
            var info = new FileInfo(full);
            if (!info.Exists) { detail = "not on disk"; return SaveImpactKind.Unknown; }
            if (info.Length > (isMaterialFile ? MaxMaterialFileBytes : MaxFontFileBytes)) { detail = "file too large"; return SaveImpactKind.Unknown; }
            var disk = ReadDisk(full);
            if (disk == null) { detail = "not a text-serialized file"; return SaveImpactKind.Unknown; }

            var live = AssetDatabase.LoadAllAssetsAtPath(assetPath).Where(o => o == null || o.GetType().FullName != ImportLogType).ToArray();
            foreach (var o in live)
            {
                bool covered = o != null && (o is Material || (isFont && (o is Texture2D || o.GetType().FullName == TmpFontAssetType)));
                if (!covered) { detail = "object type not covered"; return SaveImpactKind.Unknown; }
            }
            var byId = new Dictionary<long, Object>();
            foreach (var o in live)
            {
                if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out string _, out long id) || byId.ContainsKey(id)) { detail = "no file id"; return SaveImpactKind.Changed; }
                byId[id] = o;
            }
            if (byId.Count != disk.AllIds.Count || !disk.AllIds.All(byId.ContainsKey)) { detail = $"object set differs (memory {byId.Count}, disk {disk.AllIds.Count})"; return SaveImpactKind.Changed; }
            if (isFont && CheckFontEditFlag && EditorUtility.IsDirty(main)) { detail = "the font itself was edited (in the Inspector or by a script)"; return SaveImpactKind.Changed; }
            var kept = disk.KeptIds.Select(id => byId[id]).ToArray();
            foreach (var o in kept)
                if (HasPrefabLink(o)) { detail = "prefab link fields set"; return SaveImpactKind.Unknown; }

            var clones = new Object[kept.Length];
            for (int i = 0; i < kept.Length; i++)
            {
                if (kept[i] is Texture2D)
                {
                    var copy = new Texture2D(1, 1);
                    created.Add(copy);
                    EditorUtility.CopySerialized(kept[i], copy);
                    clones[i] = copy;
                }
                else
                {
                    clones[i] = Object.Instantiate(kept[i]);
                    created.Add(clones[i]);
                }
                clones[i].name = kept[i].name;
                clones[i].hideFlags = kept[i].hideFlags;
            }
            string outFile = TempPath(tempDir, tempFiles);
            InternalEditorUtility.SaveToSerializedFileAndForget(clones, outFile, true);
            if (!File.Exists(outFile)) { detail = "serialization produced no file"; return SaveImpactKind.Unknown; }
            string guid = AssetDatabase.AssetPathToGUID(assetPath);
            if (!Normalize(ReadValidated(outFile), disk.KeptIds, disk.KeptClasses, guid, out Seg mem, out string why)) { detail = why; return SaveImpactKind.Unknown; }
            if (mem.SameAs(disk.All)) { detail = "identical"; return SaveImpactKind.Unchanged; }

            bool tmpMaterial = isMaterialFile && ((Material)main).shader != null && ((Material)main).shader.name.StartsWith("TextMeshPro/", StringComparison.Ordinal);
            GlyphsBeforeTmpClear.TryGetValue(assetPath, out s_CurrentGlyphsBeforeClear);
            return CompareDocuments(mem, disk, isFont, tmpMaterial, guid, tempDir, created, tempFiles, out detail);
        }

        static string TempPath(string tempDir, List<string> tempFiles)
        {
            string p = Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".yaml");
            tempFiles.Add(p);
            return p;
        }

        static bool HasPrefabLink(Object o)
        {
            if (!(o is Material)) return PrefabUtility.GetCorrespondingObjectFromSource(o) != null;
            using (var so = new SerializedObject(o))
                foreach (var f in s_PrefabLinkFields)
                {
                    var id = so.FindProperty(f + ".m_FileID");
                    if (id != null && id.longValue != 0) return true;
                    var p = so.FindProperty(f);
                    if (p != null && p.objectReferenceValue != null) return true;
                }
            return false;
        }

        static void DestroyAll(List<Object> created)
        {
            foreach (var o in created)
            {
                if (o == null || EditorUtility.IsPersistent(o)) continue;
                var t = o.GetType();
                if (t.FullName == TmpFontAssetType)
                {
                    t.GetProperty("atlasTextures")?.SetValue(o, new Texture2D[0]);
                    t.GetProperty("material")?.SetValue(o, null);
                }
                Object.DestroyImmediate(o);
            }
            created.Clear();
        }

        static byte[] ReadValidated(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            Utf8.Validate(bytes);
            return bytes;
        }

        static DiskFile ReadDisk(string full)
        {
            byte[] bytes = ReadValidated(full);
            var all = new Seg(bytes, 0, bytes.Length);
            if (!Utf8.At(all, 0, YamlStart)) return null;
            int first = IndexOfLineStart(all, 0);
            if (first < 0) return null;
            var d = new DiskFile { All = all, Header = all.Sub(0, first) };
            int pos = first;
            while (pos < all.E)
            {
                int eol = Utf8.IndexOf(all, (byte)'\n', pos, all.E);
                if (eol < 0 || !TryParseHeader(all, pos, eol, out int cls, out long id)) return null;
                int next = IndexOfLineStart(all, eol + 1);
                if (next < 0) next = all.E;
                d.AllIds.Add(id);
                d.KeptIds.Add(id);
                d.KeptClasses.Add(cls);
                d.Docs.Add(all.Sub(pos, next));
                pos = next;
            }
            return d;
        }

        static bool TryParseHeader(Seg text, int start, int eol, out int cls, out long id)
        {
            cls = 0; id = 0;
            int p = start + DocToken.Length;
            int amp = Utf8.IndexOf(text, HeaderAmp, p, eol);
            if (amp < 0 || !int.TryParse(Utf8.Text(text, p, amp), out cls)) return false;
            return long.TryParse(Utf8.Text(text, amp + 2, eol), out id);
        }

        /// <summary>The first document header at or after <paramref name="from"/> that starts a line, or -1.</summary>
        static int IndexOfLineStart(Seg text, int from)
        {
            if (from == text.S && Utf8.At(text, from, DocToken)) return from;
            int i = Utf8.IndexOf(text, LineDocToken, Math.Max(text.S, from - 1), text.E);
            return i < 0 ? -1 : i + 1;
        }

        /// <summary>
        /// Rewrites the serialized copies to the file's object IDs, in document order, and writes references
        /// to the asset itself in local form, as the file has them.
        /// </summary>
        static bool Normalize(byte[] written, IList<long> ids, IList<int> classes, string guid, out Seg result, out string why)
        {
            result = default;
            byte[] selfRef = Utf8.Bytes(", guid: " + guid + ", type: 2}");
            var w = new Seg(written, 0, written.Length);
            int first = IndexOfLineStart(w, 0);
            if (first < 0) { why = "serialized text has no documents"; return false; }
            var sb = new ByteBuilder(written.Length + 64 * (ids.Count + 1));
            AppendWithoutSelfRefs(sb, w, 0, first, selfRef);
            int pos = first, doc = 0;
            while (pos < w.E)
            {
                int eol = Utf8.IndexOf(w, (byte)'\n', pos, w.E);
                if (eol < 0 || !TryParseHeader(w, pos, eol, out int cls, out long _)) { why = "unexpected document header"; return false; }
                if (doc >= ids.Count || classes[doc] != cls) { why = "documents do not line up with the file"; return false; }
                sb.Append(DocToken);
                sb.Append(Utf8.Bytes(cls.ToString()));
                sb.Append(HeaderAmp);
                sb.Append(Utf8.Bytes(ids[doc].ToString()));
                int next = IndexOfLineStart(w, eol + 1);
                if (next < 0) next = w.E;
                AppendWithoutSelfRefs(sb, w, eol, next, selfRef);
                pos = next;
                doc++;
            }
            if (doc != ids.Count) { why = "document count differs"; return false; }
            why = null;
            result = sb.ToSeg();
            return true;
        }

        static void AppendWithoutSelfRefs(ByteBuilder sb, Seg s, int start, int end, byte[] selfRef)
        {
            int pos = start;
            while (pos < end)
            {
                int i = Utf8.IndexOf(s, selfRef, pos, end);
                if (i < 0) break;
                sb.Append(s.B, pos, i - pos);
                sb.Append((byte)'}');
                pos = i + selfRef.Length;
            }
            sb.Append(s.B, pos, end - pos);
        }

        static List<Seg> SplitDocs(Seg text, out Seg header)
        {
            var docs = new List<Seg>();
            int pos = IndexOfLineStart(text, text.S);
            header = pos > text.S ? text.Sub(text.S, pos) : text.Sub(text.S, text.S);
            while (pos >= 0 && pos < text.E)
            {
                int eol = Utf8.IndexOf(text, (byte)'\n', pos, text.E);
                int next = eol < 0 ? -1 : IndexOfLineStart(text, eol + 1);
                int end = next < 0 ? text.E : next;
                docs.Add(text.Sub(pos, end));
                pos = next;
            }
            return docs;
        }

        static bool DocHeader(Seg doc, out int cls, out long id)
        {
            cls = -1; id = 0;
            if (!Utf8.At(doc, doc.S, DocToken)) return false;
            int eol = Utf8.IndexOf(doc, (byte)'\n', doc.S, doc.E);
            return TryParseHeader(doc, doc.S, eol < 0 ? doc.E : eol, out cls, out id);
        }

        static SaveImpactKind CompareDocuments(Seg mem, DiskFile disk, bool isFont, bool tmpMaterial, string guid, string tempDir, List<Object> created, List<string> tempFiles, out string detail)
        {
            var memDocs = SplitDocs(mem, out Seg memHeader);
            var diskDocs = disk.Docs;
            if (memDocs.Count != diskDocs.Count || !memHeader.SameAs(disk.Header)) { detail = "file layout differs"; return SaveImpactKind.Changed; }
            int fontDoc = -1;
            if (isFont)
            {
                for (int i = 0; i < memDocs.Count; i++)
                    if (DocHeader(memDocs[i], out int c, out long _) && c == MonoBehaviourClass)
                    {
                        if (fontDoc >= 0) { detail = "more than one script object"; return SaveImpactKind.Unknown; }
                        fontDoc = i;
                    }
                if (fontDoc < 0) { detail = "font document missing"; return SaveImpactKind.Unknown; }
            }
            int mode = isFont ? PopulationMode(memDocs[fontDoc]) : 0;
            if (mode < 0) { detail = "font population mode not recognised"; return SaveImpactKind.Unknown; }
            bool dynamic = mode != 0;
            bool clearOnBuild = fontDoc >= 0 && ScalarAfter(memDocs[fontDoc], ClearOnBuildPrefix) == "1";
            bool tmpEmptied = dynamic && clearOnBuild && TextMeshProEmptiedClearOnBuildFonts;
            bool runtimeOnly = false, formatOnly = false;
            for (int i = 0; i < memDocs.Count; i++)
            {
                Seg a = memDocs[i], b = diskDocs[i];
                if (a.SameAs(b)) continue;
                if (!DocHeader(a, out int cls, out long id) || !DocHeader(b, out int bcls, out long bid) || cls != bcls || id != bid) { detail = "document headers differ"; return SaveImpactKind.Changed; }
                if (cls == MaterialClass)
                {
                    bool roundTripped = RoundTripMaterial(disk.Header, b, id, guid, tempDir, created, tempFiles, out Seg rt);
                    if (roundTripped && a.SameAs(rt)) { formatOnly = true; continue; }
                    if (!isFont && !tmpMaterial) { detail = "material differs"; return SaveImpactKind.Changed; }
                    var atlasIds = new HashSet<long>();
                    for (int k = 0; k < disk.KeptIds.Count; k++) if (disk.KeptClasses[k] == Texture2DClass) atlasIds.Add(disk.KeptIds[k]);
                    byte[] a2 = SetAsideMaterial(a, isFont && dynamic, atlasIds), b2 = SetAsideMaterial(roundTripped ? rt : b, isFont && dynamic, null);
                    if (a2.AsSpan().SequenceEqual(b2)) { runtimeOnly = true; continue; }
                    detail = "material differs outside TextMeshPro derived values";
                    return SaveImpactKind.Changed;
                }
                if (i == fontDoc)
                {
                    a = CanonicalFontDoc(a);
                    b = CanonicalFontDoc(b);
                    if (a.SameAs(b)) { formatOnly = true; continue; }
                    if (FontDiffersOnlyInRuntimeData(a, b, dynamic, tmpEmptied, out string why)) { runtimeOnly = true; continue; }
                    detail = why;
                    return SaveImpactKind.Changed;
                }
                if (isFont && cls == Texture2DClass)
                {
                    if (dynamic && AtlasDiffersOnlyInRuntimeData(a, b, tmpEmptied)) { runtimeOnly = true; continue; }
                    detail = dynamic ? "atlas texture differs outside TextMeshPro runtime data" : "atlas texture of a static font differs";
                    return SaveImpactKind.Changed;
                }
                detail = $"document {i} (class {cls}) differs";
                return SaveImpactKind.Changed;
            }
            if (runtimeOnly) { detail = dynamic ? "only TextMeshPro runtime data differs" : "only TextMeshPro derived values differ"; return SaveImpactKind.RuntimeDataOnly; }
            detail = formatOnly ? "only the file format differs" : "identical";
            return SaveImpactKind.Unchanged;
        }

        /// <summary>The file's material document after Unity loads it and writes it again, or false.</summary>
        static bool RoundTripMaterial(Seg header, Seg doc, long id, string guid, string tempDir, List<Object> created, List<string> tempFiles, out Seg result)
        {
            result = default;
            if (!LocalRefsToSelfGuid(doc, guid, out Seg selfRefs)) return false;
            string input = TempPath(tempDir, tempFiles);
            using (var fs = File.Create(input))
            {
                fs.Write(header.B, header.S, header.Length);
                fs.Write(selfRefs.B, selfRefs.S, selfRefs.Length);
            }
            var loaded = InternalEditorUtility.LoadSerializedFileAndForget(input);
            created.AddRange(loaded);
            if (loaded.Length != 1 || !(loaded[0] is Material)) return false;
            string output = TempPath(tempDir, tempFiles);
            InternalEditorUtility.SaveToSerializedFileAndForget(loaded, output, true);
            if (!File.Exists(output)) return false;
            if (!Normalize(ReadValidated(output), new[] { id }, new[] { MaterialClass }, guid, out Seg text, out string _)) return false;
            int first = IndexOfLineStart(text, text.S);
            if (first < 0) return false;
            result = text.Sub(first, text.E);
            return true;
        }

        static bool LocalRefsToSelfGuid(Seg doc, string guid, out Seg result)
        {
            result = default;
            byte[] tail = Utf8.Bytes(", guid: " + guid + ", type: 2}");
            var sb = new ByteBuilder(doc.Length + 256);
            int pos = doc.S;
            while (true)
            {
                int i = Utf8.IndexOf(doc, FileIdOpen, pos, doc.E);
                if (i < 0) { sb.Append(doc.B, pos, doc.E - pos); break; }
                int close = Utf8.IndexOf(doc, (byte)'}', i, doc.E);
                if (close < 0) return false;
                int inner = i + FileIdOpen.Length;
                sb.Append(doc.B, pos, i - pos);
                bool zero = close - inner == 1 && doc.B[inner] == (byte)'0';
                bool hasComma = Utf8.IndexOf(doc, (byte)',', inner, close) >= 0;
                if (!zero && !hasComma)
                {
                    sb.Append(FileIdOpen);
                    sb.Append(doc.B, inner, close - inner);
                    sb.Append(tail);
                }
                else sb.Append(doc.B, i, close - i + 1);
                pos = close + 1;
            }
            result = sb.ToSeg();
            return true;
        }

        /// <summary>The font document with the format differences older files carry written the current way.</summary>
        static Seg CanonicalFontDoc(Seg doc)
        {
            foreach (var f in s_HexArrayFontFields) doc = StripHexSuffix(doc, f);
            return CanonicalQuotedScalars(doc, out Seg canonical) ? canonical : doc;
        }

        static bool CanonicalQuotedScalars(Seg doc, out Seg result)
        {
            result = doc;
            ByteBuilder sb = null;
            var enc = new StringBuilder();
            int copied = doc.S, search = doc.S;
            while (true)
            {
                int q = Utf8.IndexOf(doc, (byte)'"', search, doc.E);
                if (q < 0) break;
                bool valueStart = q - 2 >= doc.S && doc.B[q - 1] == (byte)' ' && (doc.B[q - 2] == (byte)':' || doc.B[q - 2] == (byte)'-');
                if (!valueStart) { search = q + 1; continue; }
                int end = QuotedScalarEnd(doc, q);
                if (end < 0 || !TryDecodeDoubleQuoted(Utf8.Text(doc, q, end), 0, out string value, out int _)) return false;
                enc.Clear().Append('"');
                foreach (char ch in value)
                {
                    if (ch == Backslash) enc.Append(Backslash).Append(Backslash);
                    else if (ch == '"') enc.Append(Backslash).Append('"');
                    else if (ch < 0x20 || ch >= 0x7f) enc.Append(Backslash).Append('u').Append(((int)ch).ToString("X4"));
                    else enc.Append(ch);
                }
                enc.Append('"');
                byte[] e = Utf8.Bytes(enc.ToString());
                if (e.Length != end - q || !new ReadOnlySpan<byte>(doc.B, q, e.Length).SequenceEqual(e))
                {
                    if (sb == null) sb = new ByteBuilder(doc.Length + 64);
                    sb.Append(doc.B, copied, q - copied);
                    sb.Append(e);
                    copied = end;
                }
                search = end;
            }
            if (sb == null) return true;
            sb.Append(doc.B, copied, doc.E - copied);
            result = sb.ToSeg();
            return true;
        }

        /// <summary>The offset just past the closing quote of the double-quoted scalar opening at <paramref name="open"/>, or -1.</summary>
        static int QuotedScalarEnd(Seg doc, int open)
        {
            int i = open + 1;
            while (i < doc.E)
            {
                byte c = doc.B[i];
                if (c == (byte)'"') return i + 1;
                i += c == (byte)Backslash ? 2 : 1;
            }
            return -1;
        }

        static bool TryDecodeDoubleQuoted(string text, int open, out string value, out int end)
        {
            var sb = new StringBuilder();
            var pendingWhite = new StringBuilder();
            value = null; end = -1;
            int i = open + 1;
            while (i < text.Length)
            {
                char ch = text[i];
                if (ch == '"')
                {
                    sb.Append(pendingWhite);
                    value = sb.ToString();
                    end = i + 1;
                    return true;
                }
                if (ch == ' ' || ch == '\t') { pendingWhite.Append(ch); i++; continue; }
                if (ch == '\r' || ch == '\n')
                {
                    sb.Append(pendingWhite);
                    pendingWhite.Clear();
                    int breaks = 0;
                    while (i < text.Length && (text[i] == '\r' || text[i] == '\n' || text[i] == ' ' || text[i] == '\t'))
                    {
                        if (text[i] == '\n') breaks++;
                        i++;
                    }
                    if (breaks <= 1) sb.Append(' ');
                    else sb.Append('\n', breaks - 1);
                    continue;
                }
                sb.Append(pendingWhite);
                pendingWhite.Clear();
                if (ch != Backslash) { sb.Append(ch); i++; continue; }
                if (i + 1 >= text.Length) return false;
                char e = text[i + 1];
                i += 2;
                switch (e)
                {
                    case '0': sb.Append('\0'); break;
                    case 'a': sb.Append('\a'); break;
                    case 'b': sb.Append('\b'); break;
                    case 't': case '\t': sb.Append('\t'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'v': sb.Append('\v'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'e': sb.Append((char)0x1B); break;
                    case ' ': sb.Append(' '); break;
                    case '"': sb.Append('"'); break;
                    case '/': sb.Append('/'); break;
                    case Backslash: sb.Append(Backslash); break;
                    case 'N': sb.Append((char)0x85); break;
                    case '_': sb.Append((char)0xA0); break;
                    case 'L': sb.Append((char)0x2028); break;
                    case 'P': sb.Append((char)0x2029); break;
                    case 'x':
                    case 'u':
                    case 'U':
                    {
                        int len = e == 'x' ? 2 : e == 'u' ? 4 : 8;
                        if (i + len > text.Length) return false;
                        if (!int.TryParse(text.Substring(i, len), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code)) return false;
                        if (e == 'U') sb.Append(char.ConvertFromUtf32(code)); else sb.Append((char)code);
                        i += len;
                        break;
                    }
                    case '\r':
                    case '\n':
                        while (i < text.Length && (text[i] == '\n' || text[i] == ' ' || text[i] == '\t')) i++;
                        break;
                    default: return false;
                }
            }
            return false;
        }

        static Seg StripHexSuffix(Seg doc, string key)
        {
            byte[] token = Utf8.Bytes(key + ": ");
            ByteBuilder sb = null;
            int copied = doc.S, search = doc.S;
            while (true)
            {
                int i = Utf8.IndexOf(doc, token, search, doc.E);
                if (i < 0) break;
                int valueStart = i + token.Length;
                int eol = Utf8.IndexOf(doc, (byte)'\n', valueStart, doc.E);
                if (eol < 0) eol = doc.E;
                int last = eol - 1;
                bool hexWithSuffix = last > valueStart && doc.B[last] == (byte)'u';
                for (int k = valueStart; k < last && hexWithSuffix; k++) hexWithSuffix = IsHexDigit(doc.B[k]);
                if (hexWithSuffix)
                {
                    if (sb == null) sb = new ByteBuilder(doc.Length);
                    sb.Append(doc.B, copied, last - copied);
                    copied = last + 1;
                }
                search = eol;
            }
            if (sb == null) return doc;
            sb.Append(doc.B, copied, doc.E - copied);
            return sb.ToSeg();
        }

        static bool IsHexDigit(byte b) => (b >= '0' && b <= '9') || (b >= 'a' && b <= 'f') || (b >= 'A' && b <= 'F');

        static string ScalarAfter(Seg doc, byte[] prefix)
        {
            int i = Utf8.IndexOf(doc, prefix, doc.S, doc.E);
            if (i < 0) return null;
            int s = i + prefix.Length;
            int e = Utf8.IndexOf(doc, (byte)'\n', s, doc.E);
            return Utf8.Text(doc, s, e < 0 ? doc.E : e);
        }

        static Seg ReplaceAll(Seg doc, byte[] find, byte[] with)
        {
            ByteBuilder sb = null;
            int copied = doc.S;
            while (true)
            {
                int i = Utf8.IndexOf(doc, find, copied, doc.E);
                if (i < 0) break;
                if (sb == null) sb = new ByteBuilder(doc.Length + with.Length);
                sb.Append(doc.B, copied, i - copied);
                sb.Append(with);
                copied = i + find.Length;
            }
            if (sb == null) return doc;
            sb.Append(doc.B, copied, doc.E - copied);
            return sb.ToSeg();
        }

        /// <summary>The material document with TextMeshPro's derived values replaced by a placeholder.</summary>
        static byte[] SetAsideMaterial(Seg doc, bool clearMainTex, HashSet<long> mustPointToAtlas)
        {
            var lines = Utf8.Lines(doc);
            for (int i = 0; i < lines.Count; i++)
            {
                for (int f = 0; f < s_DerivedMaterialFloatPrefixes.Length; f++)
                    if (Utf8.At(lines[i], lines[i].S, s_DerivedMaterialFloatPrefixes[f])) lines[i] = Whole(s_DerivedMaterialFloatSetAside[f]);
                if (clearMainTex && lines[i].Span.SequenceEqual(MainTexLine) && i + 1 < lines.Count && Utf8.At(lines[i + 1], lines[i + 1].S, MaterialTexturePrefix)
                    && (mustPointToAtlas == null || PointsToLocal(Utf8.Text(lines[i + 1], lines[i + 1].S + MaterialTexturePrefix.Length, lines[i + 1].E), mustPointToAtlas)))
                    lines[i + 1] = Whole(MaterialTextureSetAside);
            }
            int total = lines.Count - 1;
            foreach (var l in lines) total += l.Length;
            var joined = new byte[total];
            int pos = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                if (i > 0) joined[pos++] = (byte)'\n';
                Buffer.BlockCopy(lines[i].B, lines[i].S, joined, pos, lines[i].Length);
                pos += lines[i].Length;
            }
            return joined;
        }

        static Seg Whole(byte[] bytes) => new Seg(bytes, 0, bytes.Length);

        static bool PointsToLocal(string value, HashSet<long> ids)
        {
            const string open = "{fileID: ";
            if (!value.StartsWith(open, StringComparison.Ordinal) || !value.EndsWith("}", StringComparison.Ordinal)) return false;
            return long.TryParse(value.Substring(open.Length, value.Length - open.Length - 1), out long id) && ids.Contains(id);
        }

        /// <summary>
        /// True when the atlas texture differs only in its pixels, in its size when width and height change
        /// together from or to TextMeshPro's emptied size, and in the colour space TextMeshPro resets (1 on
        /// disk, 0 in memory) when it empties a clear-on-build font. The reset is accepted while the atlas
        /// is emptied, or after it grows back when TextMeshPro's emptying of this font was recorded.
        /// </summary>
        static bool AtlasDiffersOnlyInRuntimeData(Seg mem, Seg disk, bool tmpEmptied)
        {
            int mp = mem.S, dp = disk.S, sizeChanges = 0, emptiedInMemory = 0;
            bool colorSpaceReset = false;
            while (true)
            {
                int me = Utf8.IndexOf(mem, (byte)'\n', mp, mem.E), de = Utf8.IndexOf(disk, (byte)'\n', dp, disk.E);
                if ((me < 0) != (de < 0)) return false;
                Seg ml = mem.Sub(mp, me < 0 ? mem.E : me), dl = disk.Sub(dp, de < 0 ? disk.E : de);
                if (!ml.SameAs(dl))
                {
                    string key = TopLevelKey(ml, out int mValue);
                    if (key == null || key != TopLevelKey(dl, out int dValue)) return false;
                    if (tmpEmptied && key == "m_ColorSpace" && Utf8.Text(ml, mValue, ml.E) == "0" && Utf8.Text(dl, dValue, dl.E) == "1")
                        colorSpaceReset = true;
                    else if (!s_AtlasPixelFields.Contains(key))
                    {
                        if (!s_AtlasSizeFields.Contains(key)) return false;
                        if (!long.TryParse(Utf8.Text(ml, mValue, ml.E), out long m) || !long.TryParse(Utf8.Text(dl, dValue, dl.E), out long d)) return false;
                        if (!(d <= 1 || (tmpEmptied && m <= 1))) return false;
                        sizeChanges++;
                        if (m <= 1) emptiedInMemory++;
                    }
                }
                if (me < 0) break;
                mp = me + 1;
                dp = de + 1;
            }
            if (colorSpaceReset && emptiedInMemory != s_AtlasSizeFields.Length && s_CurrentGlyphsBeforeClear == null) return false;
            return sizeChanges == 0 || sizeChanges == s_AtlasSizeFields.Length;
        }

        /// <summary>The key of a line indented by exactly two spaces, and where its value starts; null otherwise.</summary>
        static string TopLevelKey(Seg line, out int valueStart)
        {
            valueStart = -1;
            int s = line.S;
            if (line.Length < 4 || line.B[s] != (byte)' ' || line.B[s + 1] != (byte)' ' || line.B[s + 2] == (byte)' ' || line.B[s + 2] == (byte)'-') return null;
            int colon = Utf8.IndexOf(line, s_ColonSpace, s + 2, line.E);
            if (colon < 0) return null;
            valueStart = colon + 2;
            return Utf8.Text(line, s + 2, colon);
        }

        static readonly byte[] s_ColonSpace = Utf8.Bytes(": ");

        struct Block { public int Start, End, Indent; }

        static bool FindBlock(Seg doc, string key, int indent, int from, int to, out Block block)
        {
            byte[] token = Utf8.Bytes("\n" + new string(' ', indent) + key + ":");
            block = default;
            int i = Utf8.IndexOf(doc, token, from, to);
            if (i < 0) return false;
            int start = i + 1;
            int afterColon = start + token.Length - 1;
            if (afterColon < doc.E && doc.B[afterColon] != (byte)'\n' && doc.B[afterColon] != (byte)' ') return false;
            int lineEnd = Utf8.IndexOf(doc, (byte)'\n', start, doc.E);
            int pos = lineEnd < 0 ? doc.E : lineEnd + 1;
            while (pos < to && LineContinuesBlock(doc, pos, indent))
            {
                int e = Utf8.IndexOf(doc, (byte)'\n', pos, doc.E);
                pos = e < 0 ? doc.E : e + 1;
            }
            block = new Block { Start = start, End = Math.Min(pos, to), Indent = indent };
            return true;
        }

        static bool LineContinuesBlock(Seg doc, int pos, int indent)
        {
            for (int k = 0; k < indent; k++) if (pos + k >= doc.E || doc.B[pos + k] != (byte)' ') return false;
            if (pos + indent >= doc.E) return false;
            byte c = doc.B[pos + indent];
            return c == (byte)' ' || (c == (byte)'-' && pos + indent + 1 < doc.E && doc.B[pos + indent + 1] == (byte)' ');
        }

        static List<Seg> Elements(Seg doc, Block b)
        {
            int firstLineEnd = Utf8.IndexOf(doc, (byte)'\n', b.Start, doc.E);
            return ElementsIn(doc, firstLineEnd < 0 ? b.End : firstLineEnd + 1, b);
        }

        static List<Seg> ElementsIn(Seg doc, int pos, Block b)
        {
            var result = new List<Seg>();
            int elementStart = -1;
            byte[] dash = Utf8.Bytes(new string(' ', b.Indent) + "- ");
            while (pos < b.End)
            {
                if (Utf8.At(doc, pos, dash))
                {
                    if (elementStart >= 0) result.Add(doc.Sub(elementStart, pos));
                    elementStart = pos;
                }
                int e = Utf8.IndexOf(doc, (byte)'\n', pos, doc.E);
                pos = e < 0 ? b.End : e + 1;
            }
            if (elementStart >= 0) result.Add(doc.Sub(elementStart, b.End));
            return result;
        }

        static bool FontDiffersOnlyInRuntimeData(Seg mem, Seg disk, bool dynamic, bool tmpEmptied, out string why)
        {
            why = "font differs outside TextMeshPro runtime data";
            string memEm = ScalarAfter(mem, UnitsPerEmPrefix), diskEm = ScalarAfter(disk, UnitsPerEmPrefix);
            if (diskEm == "0" && memEm != null && memEm != "0")
                disk = ReplaceAll(disk, UnitsPerEmZero, Utf8.Bytes("\n    m_UnitsPerEM: " + memEm + "\n"));
            if (!dynamic) return mem.SameAs(disk);

            var pairs = new List<(Block mem, Block disk)>();
            var tables = new List<(string key, int indent)>();
            foreach (var t in s_AppendOnlyTables) tables.Add((t, 2));
            bool memHasFeatures = FindBlock(mem, "m_FontFeatureTable", 2, mem.S, mem.E, out var memFeatures);
            bool diskHasFeatures = FindBlock(disk, "m_FontFeatureTable", 2, disk.S, disk.E, out var diskFeatures);
            if (memHasFeatures && diskHasFeatures)
                foreach (var sub in SubKeys(mem, memFeatures, 4)) tables.Add((sub, 4));
            HashSet<long> newGlyphs = null;
            foreach (var (key, indent) in tables)
            {
                int mf = indent == 2 ? mem.S : memFeatures.Start - 1, mt = indent == 2 ? mem.E : memFeatures.End;
                int df = indent == 2 ? disk.S : diskFeatures.Start - 1, dt = indent == 2 ? disk.E : diskFeatures.End;
                bool inMem = FindBlock(mem, key, indent, mf, mt, out var mb), onDisk = FindBlock(disk, key, indent, df, dt, out var db);
                if (!inMem && !onDisk) continue;
                if (inMem != onDisk) { why = $"{key}: present on only one side"; return false; }
                if (tmpEmptied && s_RebuiltAfterTmpClear.Contains(key)) { pairs.Add((mb, db)); continue; }
                var appended = indent == 4 ? new List<Seg>() : null;
                if (!AppendOnly(mem, mb, disk, db, indent == 2 && tmpEmptied, key, appended)) { why = $"{key}: an existing entry was changed or removed"; return false; }
                if (appended != null && appended.Count > 0)
                {
                    if (newGlyphs == null)
                    {
                        newGlyphs = GlyphIndices(mem);
                        if (tmpEmptied && s_CurrentGlyphsBeforeClear != null) newGlyphs.UnionWith(s_CurrentGlyphsBeforeClear);
                        newGlyphs.ExceptWith(GlyphIndices(disk));
                    }
                    foreach (var e in appended)
                        if (!RefersToNewGlyph(e.Text(), newGlyphs)) { why = $"{key}: a record was added that involves no glyph TextMeshPro added since the last save (a deliberate import)"; return false; }
                }
                pairs.Add((mb, db));
            }
            foreach (var f in s_DerivedFontFields)
            {
                bool inMem = FindBlock(mem, f, 2, mem.S, mem.E, out var mb), onDisk = FindBlock(disk, f, 2, disk.S, disk.E, out var db);
                if (inMem != onDisk) { why = $"{f}: present on only one side"; return false; }
                if (inMem) pairs.Add((mb, db));
            }
            return SameOutside(mem, disk, pairs);
        }

        static int ElementsStart(Seg doc, Block b)
        {
            int e = Utf8.IndexOf(doc, (byte)'\n', b.Start, b.End);
            return e < 0 ? b.End : e + 1;
        }

        static bool IsElementStart(Seg doc, int pos, int indent)
        {
            if (pos + indent + 1 >= doc.E) return false;
            for (int k = 0; k < indent; k++) if (doc.B[pos + k] != (byte)' ') return false;
            return doc.B[pos + indent] == (byte)'-' && doc.B[pos + indent + 1] == (byte)' ';
        }

        static bool AppendOnly(Seg mem, Block mb, Seg disk, Block db, bool allowEmptied, string key, List<Seg> appended)
        {
            int mFirst = ElementsStart(mem, mb), dFirst = ElementsStart(disk, db);
            int mLen = mb.End - mFirst, dLen = db.End - dFirst;
            if (dLen == 0) { appended?.AddRange(Elements(mem, mb)); return true; }
            if (mLen == 0) return allowEmptied;
            if (dLen <= mLen && Utf8.Same(mem, mFirst, disk, dFirst, dLen) && (dLen == mLen || IsElementStart(mem, mFirst + dLen, mb.Indent)))
            {
                if (appended != null && dLen < mLen) appended.AddRange(ElementsIn(mem, mFirst + dLen, mb));
                return true;
            }
            if (key == "m_AtlasTextures") return false;
            return ContainsAll(Elements(mem, mb), Elements(disk, db), appended);
        }

        static HashSet<long> GlyphIndices(Seg fontDoc)
        {
            var set = new HashSet<long>();
            if (!FindBlock(fontDoc, "m_GlyphTable", 2, fontDoc.S, fontDoc.E, out var b)) return set;
            foreach (var e in Elements(fontDoc, b))
            {
                if (!Utf8.At(e, e.S, GlyphIndexPrefix)) continue;
                int eol = Utf8.IndexOf(e, (byte)'\n', e.S, e.E);
                if (long.TryParse(Utf8.Text(e, e.S + GlyphIndexPrefix.Length, eol < 0 ? e.E : eol), out long n)) set.Add(n);
            }
            return set;
        }

        static bool RefersToNewGlyph(string element, HashSet<long> newGlyphs)
        {
            foreach (var raw in element.Split('\n'))
            {
                string line = raw.TrimStart(s_DashSpace);
                int colon = line.IndexOf(": ", StringComparison.Ordinal);
                if (colon < 0) continue;
                string k = line.Substring(0, colon), v = line.Substring(colon + 2).Trim();
                if (k.EndsWith("GlyphIndex", StringComparison.Ordinal) || k.EndsWith("GlyphID", StringComparison.Ordinal))
                {
                    if (long.TryParse(v, out long n) && newGlyphs.Contains(n)) return true;
                }
                else if (k.EndsWith("GlyphIDs", StringComparison.Ordinal))
                {
                    if (v.EndsWith("u", StringComparison.Ordinal)) v = v.Substring(0, v.Length - 1);
                    for (int i = 0; i + 8 <= v.Length; i += 8)
                    {
                        long n = 0;
                        for (int b = 3; b >= 0; b--)
                        {
                            if (!int.TryParse(v.Substring(i + b * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int by)) return false;
                            n = (n << 8) | (long)by;
                        }
                        if (newGlyphs.Contains(n)) return true;
                    }
                }
            }
            return false;
        }

        static bool SameOutside(Seg mem, Seg disk, List<(Block mem, Block disk)> pairs)
        {
            pairs.Sort((x, y) => x.mem.Start.CompareTo(y.mem.Start));
            int pm = mem.S, pd = disk.S;
            foreach (var (mb, db) in pairs)
            {
                if (mb.Start < pm || db.Start < pd) return false;
                int lm = mb.Start - pm, ld = db.Start - pd;
                if (lm != ld || !Utf8.Same(mem, pm, disk, pd, lm)) return false;
                pm = mb.End;
                pd = db.End;
            }
            int tm = mem.E - pm, td = disk.E - pd;
            return tm == td && Utf8.Same(mem, pm, disk, pd, tm);
        }

        static List<string> SubKeys(Seg doc, Block parent, int indent)
        {
            var keys = new List<string>();
            int firstLineEnd = Utf8.IndexOf(doc, (byte)'\n', parent.Start, doc.E);
            int pos = firstLineEnd < 0 ? parent.End : firstLineEnd + 1;
            while (pos < parent.End)
            {
                bool atIndent = pos + indent < doc.E && doc.B[pos + indent] != (byte)' ' && doc.B[pos + indent] != (byte)'-';
                for (int k = 0; k < indent && atIndent; k++) if (doc.B[pos + k] != (byte)' ') atIndent = false;
                if (atIndent)
                {
                    int colon = Utf8.IndexOf(doc, (byte)':', pos + indent, doc.E);
                    if (colon >= 0) keys.Add(Utf8.Text(doc, pos + indent, colon));
                }
                int e = Utf8.IndexOf(doc, (byte)'\n', pos, doc.E);
                pos = e < 0 ? parent.End : e + 1;
            }
            return keys;
        }

        static bool ContainsAll(List<Seg> mem, List<Seg> disk, List<Seg> appended)
        {
            if (disk.Count > mem.Count) return false;
            bool prefix = true;
            for (int i = 0; i < disk.Count && prefix; i++) prefix = mem[i].SameAs(disk[i]);
            if (prefix) { appended?.AddRange(mem.Skip(disk.Count)); return true; }
            var counts = new Dictionary<Seg, int>(SegContent.Instance);
            foreach (var d in disk) counts[d] = counts.TryGetValue(d, out int n) ? n + 1 : 1;
            foreach (var m in mem)
            {
                if (counts.TryGetValue(m, out int n) && n > 0) counts[m] = n - 1;
                else appended?.Add(m);
            }
            return counts.Values.All(n => n == 0);
        }
    }
}
