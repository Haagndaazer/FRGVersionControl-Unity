using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FRGVersionControl.Core.SaveImpact;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FRGVersionControl.Tests
{
    /// <summary>
    /// Changes every leaf property of an object in turn and checks the save check never calls a real change
    /// Unchanged or RuntimeDataOnly: when it does, the object is saved and the file compared, and a file
    /// Unity rewrote is a miss. Fields the check sets aside on purpose are named by the caller.
    /// </summary>
    public static class SaveImpactFuzz
    {
        public sealed class Result
        {
            public int Covered, Total, Missed, Unknown, ByDesign, Rebaselined, NotApplied, Invisible, SampledArrays;
            public bool Stopped;
            public readonly List<string> Lines = new List<string>();
            public override string ToString() =>
                $"{Covered}/{Total} leaf properties, missed={Missed}, unknown={Unknown}, set-aside-by-design={ByDesign}, " +
                $"re-baselined={Rebaselined}, did-not-stick={NotApplied}, invisible-to-save={Invisible}, sampled arrays={SampledArrays}" +
                (Stopped ? ", STOPPED" : "") + (Lines.Count > 0 ? "\n" + string.Join("\n", Lines) : "");
        }

        public static readonly string[] UnsafeTextureFields =
        {
            "m_Width", "m_Height", "m_CompleteImageSize", "m_TextureFormat", "m_MipCount", "m_ImageCount", "m_TextureDimension",
            "m_StreamData", "m_PlatformBlob", "m_IsReadable", "m_MipsStripped", "m_IsPreProcessed",
        };

        private static readonly SerializedPropertyType[] s_LeafTypes =
        {
            SerializedPropertyType.Integer, SerializedPropertyType.Float, SerializedPropertyType.Boolean, SerializedPropertyType.String,
            SerializedPropertyType.Enum, SerializedPropertyType.LayerMask, SerializedPropertyType.Color, SerializedPropertyType.Vector2,
            SerializedPropertyType.Vector3, SerializedPropertyType.Vector4, SerializedPropertyType.Rect, SerializedPropertyType.ObjectReference,
            SerializedPropertyType.Vector2Int, SerializedPropertyType.Vector3Int, SerializedPropertyType.RectInt, SerializedPropertyType.Bounds,
            SerializedPropertyType.Hash128,
        };

        private static readonly string[] s_ObjectHeaderLinks =
        {
            "m_Script", "m_GameObject", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_PrefabParentObject", "m_PrefabInternal",
        };

        public static Result Run(string path, string[] setAsideByDesign, Object[] swap, Func<Object[], Object> pick = null, string[] skip = null)
        {
            var r = new Result();
            skip = skip ?? new string[0];
            var target = Pick(path, pick);
            var so = new SerializedObject(target);
            var paths = LeafPaths(so, skip, out r.SampledArrays);
            r.Total = paths.Count;
            foreach (var p in paths)
            {
                if (target == null)
                {
                    target = Reload(path, pick);
                    if (target == null) { r.Stopped = true; r.Lines.Add("reload returned null before " + p); break; }
                    so = new SerializedObject(target);
                }
                r.Covered++;
                so.Update();
                var prop = so.FindProperty(p);
                if (prop == null) continue;
                object old = Read(prop);
                if (!Mutate(prop, swap)) continue;
                so.ApplyModifiedPropertiesWithoutUndo();
                if (target == null) continue;
                var verify = new SerializedObject(target).FindProperty(p);
                if (verify == null || Equals(Read(verify), old)) { r.NotApplied++; so.Update(); continue; }
                var got = SaveImpactCheck.Classify(path, out string detail);
                bool designed = Designed(setAsideByDesign, p, EntryName(so, p));
                if (got == SaveImpactKind.Unchanged || got == SaveImpactKind.RuntimeDataOnly)
                {
                    if (designed) r.ByDesign++;
                    else
                    {
                        byte[] before = File.ReadAllBytes(path);
                        EditorUtility.SetDirty(target);
                        AssetDatabase.SaveAssetIfDirty(target);
                        bool written = !before.SequenceEqual(File.ReadAllBytes(path));
                        if (written) { r.Missed++; r.Lines.Add($"MISS {p}: changed but read {got} ({detail}), and Unity's save changed the file"); }
                        else r.Invisible++;
                        target = Reload(path, pick);
                        if (target == null) { r.Stopped = true; r.Lines.Add("reload returned null after " + p); break; }
                        so = new SerializedObject(target);
                        continue;
                    }
                }
                else if (got == SaveImpactKind.Unknown) r.Unknown++;
                so.Update();
                prop = so.FindProperty(p);
                if (prop != null) { Write(prop, old); so.ApplyModifiedPropertiesWithoutUndo(); }
                var back = SaveImpactCheck.Classify(path, out string _);
                if (back != SaveImpactKind.Unchanged && back != SaveImpactKind.RuntimeDataOnly)
                {
                    r.Rebaselined++;
                    EditorUtility.SetDirty(target);
                    AssetDatabase.SaveAssetIfDirty(target);
                    target = Reload(path, pick);
                    if (target == null) { r.Stopped = true; r.Lines.Add("reload returned null after re-baselining " + p); break; }
                    so = new SerializedObject(target);
                }
            }
            return r;
        }

        private static Object Pick(string path, Func<Object[], Object> pick)
        {
            if (pick == null) return AssetDatabase.LoadMainAssetAtPath(path);
            var all = AssetDatabase.LoadAllAssetsAtPath(path);
            return all.Length == 0 ? null : pick(all);
        }

        private static Object Reload(string path, Func<Object[], Object> pick)
        {
            var o = Pick(path, pick);
            if (o != null) return o;
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            return Pick(path, pick);
        }

        private static List<string> LeafPaths(SerializedObject so, string[] skip, out int sampledArrays)
        {
            var paths = new List<string>();
            sampledArrays = 0;
            var it = so.GetIterator();
            bool enter = true;
            while (it.Next(enter))
            {
                enter = false;
                string p = it.propertyPath;
                if (p.EndsWith(".Array.size") || s_ObjectHeaderLinks.Any(h => p == h || p.StartsWith(h + ".")) || skip.Any(s => p == s || p.StartsWith(s + "."))) continue;
                if (it.isArray && it.propertyType == SerializedPropertyType.Generic && it.arraySize > 64)
                {
                    sampledArrays++;
                    foreach (int idx in new[] { 0, it.arraySize / 2, it.arraySize - 1 }.Distinct())
                        AddLeaves(it.GetArrayElementAtIndex(idx), paths);
                    continue;
                }
                if (s_LeafTypes.Contains(it.propertyType)) { paths.Add(p); continue; }
                enter = it.propertyType == SerializedPropertyType.Generic;
            }
            return paths;
        }

        private static void AddLeaves(SerializedProperty el, List<string> paths)
        {
            if (s_LeafTypes.Contains(el.propertyType)) { paths.Add(el.propertyPath); return; }
            var c = el.Copy();
            var end = el.GetEndProperty();
            bool enter = true;
            while (c.Next(enter) && !SerializedProperty.EqualContents(c, end))
            {
                enter = false;
                if (c.propertyPath.EndsWith(".Array.size")) continue;
                if (s_LeafTypes.Contains(c.propertyType)) { paths.Add(c.propertyPath); continue; }
                enter = c.propertyType == SerializedPropertyType.Generic;
            }
        }

        private static bool Designed(string[] setAsideByDesign, string p, string entryName)
        {
            foreach (var d in setAsideByDesign)
            {
                int bar = d.IndexOf('|');
                if (bar >= 0) { if (entryName == d.Substring(0, bar) && p.EndsWith(d.Substring(bar + 1))) return true; }
                else if (p.Contains(d) || entryName == d) return true;
            }
            return false;
        }

        private static string EntryName(SerializedObject so, string path)
        {
            int k = path.LastIndexOf(".second", StringComparison.Ordinal);
            if (k < 0) return null;
            var first = so.FindProperty(path.Substring(0, k) + ".first");
            return first != null && first.propertyType == SerializedPropertyType.String ? first.stringValue : null;
        }

        private static object Read(SerializedProperty p)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: case SerializedPropertyType.LayerMask: return p.longValue;
                case SerializedPropertyType.Float: return p.doubleValue;
                case SerializedPropertyType.Boolean: return p.boolValue;
                case SerializedPropertyType.String: return p.stringValue;
                case SerializedPropertyType.Enum: return p.intValue;
                case SerializedPropertyType.Color: return p.colorValue;
                case SerializedPropertyType.Vector2: return p.vector2Value;
                case SerializedPropertyType.Vector3: return p.vector3Value;
                case SerializedPropertyType.Vector4: return p.vector4Value;
                case SerializedPropertyType.Rect: return p.rectValue;
                case SerializedPropertyType.Vector2Int: return p.vector2IntValue;
                case SerializedPropertyType.Vector3Int: return p.vector3IntValue;
                case SerializedPropertyType.RectInt: return p.rectIntValue;
                case SerializedPropertyType.Bounds: return p.boundsValue;
                case SerializedPropertyType.Hash128: return p.hash128Value;
                case SerializedPropertyType.ObjectReference: return p.objectReferenceValue;
            }
            return null;
        }

        private static bool Mutate(SerializedProperty p, Object[] swap)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: case SerializedPropertyType.LayerMask: p.longValue = p.longValue + 1; return true;
                case SerializedPropertyType.Float: p.doubleValue = p.doubleValue + 0.5; return true;
                case SerializedPropertyType.Boolean: p.boolValue = !p.boolValue; return true;
                case SerializedPropertyType.String: p.stringValue = p.stringValue + "x"; return true;
                case SerializedPropertyType.Enum: p.intValue = p.intValue + 1; return true;
                case SerializedPropertyType.Color: { var c = p.colorValue; c.r = c.r > 0.5f ? c.r - 0.25f : c.r + 0.25f; p.colorValue = c; return true; }
                case SerializedPropertyType.Vector2: p.vector2Value = p.vector2Value + new Vector2(0.5f, 0f); return true;
                case SerializedPropertyType.Vector3: p.vector3Value = p.vector3Value + new Vector3(0.5f, 0f, 0f); return true;
                case SerializedPropertyType.Vector4: p.vector4Value = p.vector4Value + new Vector4(0.5f, 0f, 0f, 0f); return true;
                case SerializedPropertyType.Rect: { var r = p.rectValue; r.x += 1f; p.rectValue = r; return true; }
                case SerializedPropertyType.Vector2Int: p.vector2IntValue = p.vector2IntValue + new Vector2Int(1, 0); return true;
                case SerializedPropertyType.Vector3Int: p.vector3IntValue = p.vector3IntValue + new Vector3Int(1, 0, 0); return true;
                case SerializedPropertyType.RectInt: { var r = p.rectIntValue; r.x += 1; p.rectIntValue = r; return true; }
                case SerializedPropertyType.Bounds: { var b = p.boundsValue; b.center += new Vector3(0.5f, 0f, 0f); p.boundsValue = b; return true; }
                case SerializedPropertyType.Hash128: p.hash128Value = Hash128.Compute(p.hash128Value.ToString() + "x"); return true;
                case SerializedPropertyType.ObjectReference:
                    foreach (var cand in swap ?? new Object[0])
                    {
                        if (cand == null || cand == p.objectReferenceValue) continue;
                        p.objectReferenceValue = cand;
                        if (p.objectReferenceValue == cand) return true;
                    }
                    return false;
            }
            return false;
        }

        private static void Write(SerializedProperty p, object v)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: case SerializedPropertyType.LayerMask: p.longValue = (long)v; break;
                case SerializedPropertyType.Float: p.doubleValue = (double)v; break;
                case SerializedPropertyType.Boolean: p.boolValue = (bool)v; break;
                case SerializedPropertyType.String: p.stringValue = (string)v; break;
                case SerializedPropertyType.Enum: p.intValue = (int)v; break;
                case SerializedPropertyType.Color: p.colorValue = (Color)v; break;
                case SerializedPropertyType.Vector2: p.vector2Value = (Vector2)v; break;
                case SerializedPropertyType.Vector3: p.vector3Value = (Vector3)v; break;
                case SerializedPropertyType.Vector4: p.vector4Value = (Vector4)v; break;
                case SerializedPropertyType.Rect: p.rectValue = (Rect)v; break;
                case SerializedPropertyType.Vector2Int: p.vector2IntValue = (Vector2Int)v; break;
                case SerializedPropertyType.Vector3Int: p.vector3IntValue = (Vector3Int)v; break;
                case SerializedPropertyType.RectInt: p.rectIntValue = (RectInt)v; break;
                case SerializedPropertyType.Bounds: p.boundsValue = (Bounds)v; break;
                case SerializedPropertyType.Hash128: p.hash128Value = (Hash128)v; break;
                case SerializedPropertyType.ObjectReference: p.objectReferenceValue = (Object)v; break;
            }
        }
    }
}
