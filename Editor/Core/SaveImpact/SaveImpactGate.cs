using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEditor;
using Debug = UnityEngine.Debug;

namespace FRGVersionControl.Core.SaveImpact
{
    /// <summary>
    /// Runs the save check over the paths a save or a quit would lock, within a time budget, with a
    /// progress bar once the checks take a moment. Paths the check doesn't cover, and paths left when
    /// the budget runs out, go on as before (they are locked).
    /// </summary>
    internal static class SaveImpactGate
    {
        internal const double DefaultBudgetSeconds = 5.0;
        internal const double ProgressAfterSeconds = 0.3;
        private const string AnnouncedKey = "FRGVersionControl.SaveImpact.AnnouncedRuntimeDataOnly";

        /// <summary>Tests shorten this to force the budget.</summary>
        internal static double BudgetSeconds = DefaultBudgetSeconds;

        internal sealed class Result
        {
            public readonly List<string> Unchanged = new List<string>();
            public readonly List<string> RuntimeDataOnly = new List<string>();
            public readonly List<string> GoOn = new List<string>();
            public int OutOfBudget;

            public bool LeavesOut(string path) => Has(Unchanged, path) || Has(RuntimeDataOnly, path);
        }

        /// <summary>Checks each path. Never throws: a path whose check fails goes on as before.</summary>
        internal static Result Check(IReadOnlyList<string> paths, string progressTitle)
        {
            var result = new Result();
            if (paths == null) return result;
            var clock = Stopwatch.StartNew();
            bool bar = false;
            try
            {
                for (int i = 0; i < paths.Count; i++)
                {
                    string path = paths[i];
                    bool covered;
                    try
                    {
                        covered = SaveImpactCheck.MightBeCovered(path);
                    }
                    catch (Exception)
                    {
                        covered = false;
                    }
                    if (!covered)
                    {
                        result.GoOn.Add(path);
                        continue;
                    }
                    double elapsed = clock.Elapsed.TotalSeconds;
                    if (elapsed >= BudgetSeconds)
                    {
                        result.OutOfBudget++;
                        result.GoOn.Add(path);
                        continue;
                    }
                    if (elapsed >= ProgressAfterSeconds)
                    {
                        bar = true;
                        EditorUtility.DisplayProgressBar(progressTitle, $"Checking which files really changed: {Path.GetFileName(path)}", i / (float)paths.Count);
                    }
                    SaveImpactKind kind;
                    try
                    {
                        kind = SaveImpactCheck.Classify(path, out _, reuseEarlierResult: true);
                    }
                    catch (Exception)
                    {
                        kind = SaveImpactKind.Unknown;
                    }
                    switch (kind)
                    {
                        case SaveImpactKind.Unchanged: result.Unchanged.Add(path); break;
                        case SaveImpactKind.RuntimeDataOnly: result.RuntimeDataOnly.Add(path); break;
                        default: result.GoOn.Add(path); break;
                    }
                }
            }
            finally
            {
                if (bar) EditorUtility.ClearProgressBar();
            }
            if (result.OutOfBudget > 0)
                Debug.LogWarning($"[FRGVersionControl] Checking which files really changed took over {BudgetSeconds:0.#} seconds, so {result.OutOfBudget} file(s) were locked on save as before. Report this with FRG Version Control → Report a Bug if it keeps happening.");
            return result;
        }

        /// <summary>The console line for a file left out because only TextMeshPro's runtime data changed,
        /// written once per file per Unity session.</summary>
        internal static void AnnounceRuntimeDataOnly(string path)
        {
            string key = PathKey.Normalize(path);
            string known = SessionState.GetString(AnnouncedKey, "");
            foreach (var line in known.Split('\n'))
                if (PathKey.Comparer.Equals(line, key)) return;
            SessionState.SetString(AnnouncedKey, known.Length == 0 ? key : known + "\n" + key);
            Debug.Log($"[FRGVersionControl] Didn't save {path}: only TextMeshPro's runtime data changed. Lock the file first if you want to keep that data.");
        }

        internal static void ResetForTests()
        {
            BudgetSeconds = DefaultBudgetSeconds;
            SessionState.EraseString(AnnouncedKey);
        }

        private static bool Has(List<string> list, string path)
        {
            foreach (var p in list)
                if (PathKey.Same(p, path)) return true;
            return false;
        }
    }
}
