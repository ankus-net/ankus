using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Ankus.Postgres;

namespace Ankus.Examples.ParallelScanLwLock;

/// <summary>
/// Produces the integers 1 to N for tables whose names start with <c>counted</c>, split among the processes of a parallel
/// scan, which claim each integer from a counter under a lightweight lock in the scan's dynamic shared memory.
/// </summary>
/// <remarks>
/// pgrx's <c>parallel_scan_lwlock</c> example does the same through a parallel foreign scan. The lock's tranche is
/// registered at shared preload; the leader initializes the lock in the scan's memory before workers start, and again
/// before a rescan, so a rescan counts from 1 again.
/// </remarks>
[PgCustomScan]
public sealed partial class CounterScan : IPgParallelCustomScan<CounterScan.State, CounterScan.Counter>
{
    private static readonly PgDsmLwLockTranche s_tranche = new("ankus_parallel_scan_lwlock");

    /// <summary>
    /// Gets how many integers a counted table produces; zero leaves those tables to PostgreSQL's own scans.
    /// </summary>
    [PgGucInt("ankus_parallel_scan_lwlock.rows", 0, "Integers produced by the counter scan", Minimum = 0, Maximum = 1_000_000)]
    public static partial int Rows { get; }

    /// <summary>
    /// Registers the lock tranche, which needs shared preload.
    /// </summary>
    [PgModuleLoad]
    public static void Initialize()
    {
        bool preloading;
        unsafe
        {
            preloading = NativeGlobals.process_shared_preload_libraries_in_progress;
        }

        if (!preloading)
        {
            PgLog.Error("this extension must be loaded via shared_preload_libraries.");
        }

        PgSharedMemory.Initialize(s_tranche);
    }

    /// <inheritdoc />
    public static void Plan(PgCustomScanPlanner planner)
    {
        int count = Rows;
        if (count == 0 || !planner.RelationName.StartsWith("counted", StringComparison.Ordinal))
        {
            return;
        }

        byte[] data = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(data, count);
        planner.AddParallelPath(new PgCustomScanPath(0, count * 0.001) { Rows = count, Data = data }, workers: 2);
    }

    /// <inheritdoc />
    public static State Begin(PgCustomScanContext context)
        => new(BinaryPrimitives.ReadInt32LittleEndian(context.Data), context.Descriptor.GetOrdinal("value"),
            context.Descriptor.GetOrdinal("process"));

    /// <inheritdoc />
    public static bool Read(State state, PgHeapTuple row)
    {
        long value;
        if (state.Memory is { } memory)
        {
            using PgLwLockExclusiveGuard<long> next = memory.Exclusive(static (ref Counter counter) => ref counter.Next);
            value = next.Value + 1;
            if (value <= state.Count)
            {
                next.Value = value;
            }
        }
        else
        {
            value = ++state.Position;
        }

        if (value > state.Count)
        {
            return false;
        }

        row.Set(state.Value, value);
        row.Set(state.Process, Environment.ProcessId);
        return true;
    }

    /// <inheritdoc />
    public static void InitializeShared(State state, ref Counter memory) => memory.Next.Initialize(s_tranche, 0);

    /// <inheritdoc />
    public static void AttachShared(State state, PgCustomScanSharedMemory<Counter> memory) => state.Memory = memory;

    /// <summary>
    /// Lays out the scan's dynamic shared memory: the last integer claimed, under its lock.
    /// </summary>
    public struct Counter
    {
        private PgDsmLwLock<long> _next;

        /// <summary>
        /// Gets the lock and the last integer claimed.
        /// </summary>
        [UnscopedRef]
        public ref PgDsmLwLock<long> Next => ref _next;
    }

    /// <summary>
    /// Holds one process's scan.
    /// </summary>
    /// <param name="count">The number of integers the scan produces.</param>
    /// <param name="value">The ordinal of the <c>value</c> column.</param>
    /// <param name="process">The ordinal of the <c>process</c> column.</param>
    public sealed class State(int count, int value, int process)
    {
        /// <summary>
        /// Gets the number of integers the scan produces.
        /// </summary>
        public int Count { get; } = count;

        /// <summary>
        /// Gets the last integer this process read when it reads them all itself.
        /// </summary>
        public long Position
        {
            get;
            set;
        }

        /// <summary>
        /// Gets the scan's shared memory, or null when this process reads every integer itself.
        /// </summary>
        public PgCustomScanSharedMemory<Counter>? Memory
        {
            get;
            set;
        }

        internal int Value { get; } = value;

        internal int Process { get; } = process;
    }
}
