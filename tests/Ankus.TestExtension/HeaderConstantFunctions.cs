using Ankus.Postgres;

namespace Ankus.TestExtension;

/// <summary>
/// Reads macro constants generated from the selected PostgreSQL headers, as pgrx exposes them in <c>pg_sys</c>.
/// </summary>
public static class HeaderConstantFunctions
{
    /// <summary>
    /// Returns header constants the server also reports, for comparison.
    /// </summary>
    /// <returns>The block size, NAMEDATALEN, the version number and the major version.</returns>
    [PgFunction]
    public static string HeaderConstants()
        => $"{NativeConstants.BLCKSZ}|{NativeConstants.NAMEDATALEN}|{NativeConstants.PG_VERSION_NUM}|{NativeConstants.PG_MAJORVERSION}";

    /// <summary>
    /// Locks and unlocks a real buffer of <c>pg_class</c> through <c>LockBuffer</c> with the generated lock modes, and
    /// checks that the B-tree lock constants name the same modes, as pgrx 0.20.1's test does on every major.
    /// </summary>
    /// <returns>Whether a share lock was held on 19, where PostgreSQL can tell, and whether BT_READ and BT_WRITE agree.</returns>
    [PgFunction]
    public static unsafe string LockAndUnlockBuffer()
    {
        int accessShare = (int)NativeConstants.AccessShareLock;
        RelationData* relation = NativeMethods.relation_open(1259, accessShare);
        int buffer = NativeMethods.ReadBuffer(relation, 0);
        string held;
        try
        {
#if ANKUS_PG19
            NativeMethods.LockBuffer(buffer, NativeConstants.BUFFER_LOCK_SHARE);
            held = NativeMethods.BufferIsLockedByMeInMode(buffer, NativeConstants.BUFFER_LOCK_SHARE).ToString();
            NativeMethods.LockBuffer(buffer, NativeConstants.BUFFER_LOCK_UNLOCK);
            bool agree = NativeConstants.BT_READ == (int)NativeConstants.BUFFER_LOCK_SHARE &&
                NativeConstants.BT_WRITE == (int)NativeConstants.BUFFER_LOCK_EXCLUSIVE;
#else
            NativeMethods.LockBuffer(buffer, (int)NativeConstants.BUFFER_LOCK_SHARE);
            held = "n/a";
            NativeMethods.LockBuffer(buffer, (int)NativeConstants.BUFFER_LOCK_UNLOCK);
            // The headers define BT_READ and BT_WRITE as the lock modes, so the values are compared as data.
            static bool Same(long left, long right) => left == right;
            bool agree = Same(NativeConstants.BT_READ, NativeConstants.BUFFER_LOCK_SHARE) &&
                Same(NativeConstants.BT_WRITE, NativeConstants.BUFFER_LOCK_EXCLUSIVE);
#endif
            return held + "|" + agree;
        }
        finally
        {
            NativeMethods.ReleaseBuffer(buffer);
            NativeMethods.relation_close(relation, accessShare);
        }
    }
}
