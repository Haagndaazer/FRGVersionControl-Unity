using System;
using System.IO;
using FRGVersionControl.Core;
using FRGVersionControl.Core.OverrideMode;
using FRGVersionControl.Core.Svn;

namespace FRGVersionControl.Hooks
{
    /// <summary>What a save does with one path, before the save check runs.</summary>
    internal enum SaveRoute
    {
        /// <summary>In Ignore on Commit: saved without a lock, whoever holds the lock.</summary>
        IgnoreOnCommit,
        /// <summary>Nothing to lock (not a lockable type, not committed yet, a conflict file's .meta).</summary>
        NothingToLock,
        /// <summary>Already locked by me: saved with everything in it.</summary>
        LockedByMe,
        /// <summary>Locked by someone else: the save check runs, then the Ignore on Commit picker.</summary>
        LockedByOther,
        /// <summary>Would be auto-locked: the save check runs, then the lock.</summary>
        WouldAutoLock,
    }

    /// <summary>
    /// The one place that decides whether a save would lock a file, shared by the save hook and the quit
    /// prompt. Ignore on Commit is checked first, for every path.
    /// </summary>
    internal static class SaveRouting
    {
        internal const string ReasonNewFile = "new file, not written yet";
        internal const string ReasonUncommitted = "not committed yet";

        internal static SaveRoute Route(string path, out FileLock existingLock, out string reason)
        {
            existingLock = null;
            reason = null;

            if (FileLockOverrideManager.Instance.IsInOverrideMode(path))
            {
                reason = "In Ignore on Commit";
                return SaveRoute.IgnoreOnCommit;
            }

            bool isMeta = path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);
            string lockabilityPath = isMeta ? path.Substring(0, path.Length - ".meta".Length) : path;

            if (isMeta && SvnStatusCache.IsSvnConflictSidecar(lockabilityPath))
            {
                reason = "Conflict sidecar";
                return SaveRoute.NothingToLock;
            }

            if (!FileLockManager.Instance.IsLockableFileType(lockabilityPath))
            {
                reason = isMeta ? ".meta of non-lockable asset" : "Non-lockable file type";
                return SaveRoute.NothingToLock;
            }

            string fullPath = Path.IsPathRooted(path) ? path : Path.Combine(SvnCommandRunner.ProjectRoot, path);
            if (!File.Exists(fullPath))
            {
                reason = ReasonNewFile;
                return SaveRoute.NothingToLock;
            }

            if (SvnCommandRunner.IsFileUncommitted(path))
            {
                reason = ReasonUncommitted;
                return SaveRoute.NothingToLock;
            }

            existingLock = FileLockManager.Instance.GetFileLock(path);
            if (existingLock == null) return SaveRoute.WouldAutoLock;
            if (FileLockManager.Instance.IsLockedByOther(path)) return SaveRoute.LockedByOther;
            return SaveRoute.LockedByMe;
        }
    }
}
