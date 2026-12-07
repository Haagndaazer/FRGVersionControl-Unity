using System;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace FRGVersionControl.Core.SaveImpact
{
    /// <summary>
    /// TextMeshPro empties clear-on-build dynamic fonts before a player build and when Unity closes. The
    /// save check needs to know when that happened, and which glyphs each font had just before, to tell
    /// TextMeshPro's own emptying from a real edit. This runs before TextMeshPro's build step and never
    /// references TextMeshPro.
    /// </summary>
    internal sealed class TextMeshProEmptyingWatcher : IPreprocessBuildWithReport
    {
        private const string FontTypeName = "TMPro.TMP_FontAsset";

        public int callbackOrder => -1;

        public void OnPreprocessBuild(BuildReport report)
        {
            RecordClearOnBuildFonts();
            SaveImpactCheck.TextMeshProEmptiedClearOnBuildFonts = true;
        }

        /// <summary>Records the glyphs of every loaded clear-on-build dynamic font. Never throws.</summary>
        internal static void RecordClearOnBuildFonts()
        {
            try
            {
                foreach (var o in Resources.FindObjectsOfTypeAll<ScriptableObject>())
                {
                    if (o == null || o.GetType().FullName != FontTypeName || !EditorUtility.IsPersistent(o)) continue;
                    string path = AssetDatabase.GetAssetPath(o);
                    if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", StringComparison.Ordinal)) continue;
                    using (var so = new SerializedObject(o))
                    {
                        var clear = so.FindProperty("m_ClearDynamicDataOnBuild");
                        var mode = so.FindProperty("m_AtlasPopulationMode");
                        if (clear == null || !clear.boolValue || mode == null) continue;
                        int m = mode.intValue;
                        if (m != 1 && m != 2) continue;
                    }
                    SaveImpactCheck.RememberGlyphsBeforeTextMeshProEmpties(path);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[FRGVersionControl] Couldn't record TextMeshPro fonts before they were emptied ({e.Message}). Those fonts may be locked on their next save.");
            }
        }
    }
}
