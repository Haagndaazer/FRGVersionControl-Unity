using System.Linq;
using FRGVersionControl.UI.Dialogs;
using UnityEditor;

namespace FRGVersionControl.Core.OverrideMode
{
    /// <summary>
    /// Before the next-start notice shows, drops its Ignore on Commit entries for files that have since
    /// left Ignore on Commit. Message entries are always kept. The notice waits until the Ignore on Commit
    /// list has loaded from svn-core, so a slow start never drops an entry.
    /// </summary>
    internal static class NextStartNoticeFilter
    {
        [InitializeOnLoadMethod]
        private static void Install()
        {
            NextStartNotice.InstallFilter(
                entries => entries
                    .Where(e => e.kind != NextStartNotice.KindIgnoreOnCommit || FileLockOverrideManager.Instance.IsInOverrideMode(e.path))
                    .ToList(),
                () => FileLockManager.Instance.IsInitialized && FileLockOverrideManager.Instance.IsLoaded);
        }
    }
}
