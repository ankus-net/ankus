using System.Runtime.InteropServices;
using Ankus.Postgres;
using NativeList = Ankus.Postgres.List;

namespace Ankus.Examples.CustomScans;

/// <summary>
/// Traces real PostgreSQL sequential and index scans through a native custom path, plan and executor.
/// </summary>
public static partial class TraceScan
{
    private static set_rel_pathlist_hook_type s_previous;
    private static unsafe CustomPathMethods* s_pathMethods;
    private static unsafe CustomScanMethods* s_scanMethods;
    private static unsafe CustomExecMethods* s_execMethods;
    private static bool s_installed;
    private static readonly long[] s_counts = new long[8];

    /// <summary>
    /// Enables tracing of sequential and index paths planned in the current backend.
    /// </summary>
    [PgGucBool("ankus_trace_scan.enabled", false, "Trace sequential and index scans with a native custom scan")]
    public static partial bool Enabled { get; }

    /// <summary>
    /// Supplies the relation path hook while retaining the exact selected-header signature.
    /// </summary>
    [PgNativeCallback(nameof(SetPaths))]
    private static partial set_rel_pathlist_hook_type Paths { get; }

    /// <summary>
    /// Converts a selected custom path into a copyable native plan.
    /// </summary>
    [PgNativeCallback(nameof(Plan))]
    private static partial CustomPathMethods_PlanCustomPathCallback Planner { get; }

    /// <summary>
    /// Allocates native execution state before PostgreSQL initializes its standard fields.
    /// </summary>
    [PgNativeCallback(nameof(Create))]
    private static partial CustomScanMethods_CreateCustomScanStateCallback Factory { get; }

    /// <summary>
    /// Starts the delegated child plan.
    /// </summary>
    [PgNativeCallback(nameof(Begin))]
    private static partial CustomExecMethods_BeginCustomScanCallback Starter { get; }

    /// <summary>
    /// Executes a tuple through PostgreSQL's scan projection machinery.
    /// </summary>
    [PgNativeCallback(nameof(Execute))]
    private static partial CustomExecMethods_ExecCustomScanCallback Executor { get; }

    /// <summary>
    /// Ends the delegated child plan.
    /// </summary>
    [PgNativeCallback(nameof(End))]
    private static partial CustomExecMethods_EndCustomScanCallback Finisher { get; }

    /// <summary>
    /// Restarts the delegated child with its current parameters.
    /// </summary>
    [PgNativeCallback(nameof(Rescan))]
    private static partial CustomExecMethods_ReScanCustomScanCallback Rescanner { get; }

    /// <summary>
    /// Reports per-node observations through real EXPLAIN output.
    /// </summary>
    [PgNativeCallback(nameof(Explain))]
    private static partial CustomExecMethods_ExplainCustomScanCallback Explainer { get; }

    /// <summary>
    /// Fetches a tuple from the actual child plan.
    /// </summary>
    [PgNativeCallback(nameof(Access))]
    private static partial ExecScanAccessMtd Reader { get; }

    /// <summary>
    /// Accepts a tuple whose child plan already performs its own recheck.
    /// </summary>
    [PgNativeCallback(nameof(Recheck))]
    private static partial ExecScanRecheckMtd Rechecker { get; }

    /// <summary>
    /// Registers backend-lived method tables and chains the previously installed relation hook.
    /// </summary>
    [PgModuleLoad]
    public static void Register()
    {
        unsafe
        {
            if (s_installed)
            {
                return;
            }

            if (s_scanMethods == null)
            {
                PgMemoryContext owner = PgMemoryContext.Create("Ankus Trace methods", PgMemoryContext.Get(PgMemoryContextKind.Top)!);
                try
                {
                    owner.Run(() =>
                    {
                        sbyte* name;
                        fixed (byte* text = "Ankus Trace\0"u8)
                        {
                            name = NativeMethods.pstrdup((sbyte*)text);
                        }

                        CustomPathMethods* paths = Allocate(new CustomPathMethods
                        {
                            CustomName = name,
                            PlanCustomPath = Planner,
                            ReparameterizeCustomPathByChild = ParameterMapper,
                        });
                        CustomExecMethods* executor = Allocate(new CustomExecMethods
                        {
                            CustomName = name,
                            BeginCustomScan = Starter,
                            ExecCustomScan = Executor,
                            EndCustomScan = Finisher,
                            ReScanCustomScan = Rescanner,
                            MarkPosCustomScan = Marker,
                            RestrPosCustomScan = Restorer,
                            ExplainCustomScan = Explainer,
                            EstimateDSMCustomScan = SharedEstimator,
                            InitializeDSMCustomScan = SharedInitializer,
                            ReInitializeDSMCustomScan = SharedReinitializer,
                            InitializeWorkerCustomScan = WorkerInitializer,
                            ShutdownCustomScan = ShutdownHandler,
                        });
                        CustomScanMethods* scans = Allocate(new CustomScanMethods { CustomName = name, CreateCustomScanState = Factory });
                        NativeMethods.RegisterCustomScanMethods(scans);
                        s_pathMethods = paths;
                        s_execMethods = executor;
                        s_scanMethods = scans;
                    });
                }
                catch
                {
                    if (s_scanMethods == null)
                    {
                        owner.Dispose();
                    }

                    throw;
                }
            }

            s_previous = NativeGlobals.set_rel_pathlist_hook;
            NativeGlobals.set_rel_pathlist_hook = Paths;
            s_installed = true;
        }
    }

    /// <summary>
    /// Reads backend-local planning, creation, begin, execution, end, rescan, unwind and context cleanup counts.
    /// </summary>
    /// <returns>Eight counters in the documented order, independent of previously returned arrays.</returns>
    [PgFunction]
    public static long[] TraceScanCounts() => [.. s_counts];

    /// <summary>
    /// Clears backend-local observations without changing any registered method or active scan.
    /// </summary>
    [PgFunction]
    public static void TraceScanReset() => Array.Clear(s_counts);

    /// <summary>
    /// Preserves previous hooks and replaces each supported scan path with an equally costed tracing path.
    /// </summary>
    private static unsafe void SetPaths(PlannerInfo* root, RelOptInfo* relation, uint index, RangeTblEntry* entry)
    {
        unsafe
        {
            if (!s_previous.IsNull)
            {
                s_previous.Invoke(root, relation, index, entry);
            }

            if (!Enabled)
            {
                return;
            }

            WrapPaths(relation->pathlist);
            WrapPaths(relation->partial_pathlist);
        }
    }

    /// <summary>
    /// Retains each original scan path as a child instead of changing its costs, order, parameters or qualifications.
    /// </summary>
    private static unsafe void WrapPaths(NativeList* paths)
    {
        unsafe
        {
            int count = NativeMethods.list_length(paths);
            for (int index = 0; index < count; index++)
            {
                ListCell* cells = paths->elements;
                var original = (Ankus.Postgres.Path*)cells[index].ptr_value;
                if (original->pathtype is not (NodeTag.T_SeqScan or NodeTag.T_IndexScan or NodeTag.T_IndexOnlyScan))
                {
                    continue;
                }

                CustomPath* path = Allocate(default(CustomPath));
                path->path = *original;
                path->path.type = NodeTag.T_CustomPath;
                path->path.pathtype = NodeTag.T_CustomScan;
                path->flags = !original->parallel_aware && NativeMethods.ExecSupportsMarkRestore(original)
                    ? 2U : 0U; // CUSTOMPATH_SUPPORT_MARK_RESTORE follows the actual child access method.
                path->custom_paths = NativeMethods.lappend(null, original);
                path->custom_private = CaptureParameters(original);
                path->methods = s_pathMethods;
                cells[index].ptr_value = path;
            }
        }
    }

    /// <summary>
    /// Builds one exact CustomScan, leaving qualifications in its real child and copying the child's output shape.
    /// </summary>
    private static unsafe Ankus.Postgres.Plan* Plan(PlannerInfo* root, RelOptInfo* relation, CustomPath* path,
        NativeList* targetList, NativeList* clauses, NativeList* children)
    {
        unsafe
        {
            _ = root;
            _ = relation;
            _ = clauses;
            s_counts[0]++;
            var child = (Ankus.Postgres.Plan*)NativeMethods.list_nth(children, 0);
            CustomScan* plan = Allocate(default(CustomScan));
            plan->scan.plan.type = NodeTag.T_CustomScan;
            plan->scan.plan.targetlist = targetList;
            plan->custom_scan_tlist = (NativeList*)NativeMethods.copyObjectImpl(child->targetlist);
            plan->custom_plans = children;
            NativeList* parameters = path->custom_private;
            if (parameters != null)
            {
                plan->custom_exprs = (NativeList*)NativeMethods.copyObjectImpl(NativeMethods.list_nth(parameters, 0));
                plan->custom_private = NativeMethods.lappend(null, NativeMethods.copyObjectImpl(NativeMethods.list_nth(parameters, 1)));
            }

            plan->flags = path->flags;
            if (NativeMethods.ExecSupportsBackwardScan(child))
            {
                plan->flags |= 1; // CUSTOMPATH_SUPPORT_BACKWARD_SCAN is a property of the finished child plan.
            }

            plan->methods = s_scanMethods;
            return &plan->scan.plan;
        }
    }

    /// <summary>
    /// Allocates a zeroed extended state with the required tag and executor table and observes its native owner cleanup.
    /// </summary>
    private static unsafe Node* Create(CustomScan* plan)
    {
        unsafe
        {
            _ = plan;
            s_counts[1]++;
            State* state = Allocate(default(State));
            state->_scan.ss.ps.type = NodeTag.T_CustomScanState;
            state->_scan.methods = s_execMethods;
            _ = PgMemoryContext.Current.RegisterResetCallback(static () => s_counts[7]++);
            return (Node*)state;
        }
    }

    /// <summary>
    /// Initializes the child and makes it visible to the executor's normal child-plan traversal.
    /// </summary>
    private static unsafe void Begin(CustomScanState* address, EState* estate, int flags)
    {
        unsafe
        {
            s_counts[2]++;
            var state = (State*)address;
            var plan = (CustomScan*)state->_scan.ss.ps.plan;
            PlanState* child = NativeMethods.ExecInitNode((Ankus.Postgres.Plan*)NativeMethods.list_nth(plan->custom_plans, 0), estate, flags);
            state->_scan.custom_ps = NativeMethods.lappend(null, child);
        }
    }

    /// <summary>
    /// Applies the native scan projection and always records managed unwind, including when a child raises ERROR.
    /// </summary>
    private static unsafe TupleTableSlot* Execute(CustomScanState* address)
    {
        unsafe
        {
            s_counts[3]++;
            var state = (State*)address;
            state->_calls++;
            try
            {
                if (state->_shared != null)
                {
                    _ = NativeMethods.pg_atomic_fetch_add_u64(&state->_shared->_calls, 1);
                }

                return NativeMethods.ExecScan(&address->ss, Reader, Rechecker);
            }
            finally
            {
                s_counts[6]++;
            }
        }
    }

    /// <summary>
    /// Reads the child in the executor's current direction and records nonempty tuples.
    /// </summary>
    private static unsafe TupleTableSlot* Access(ScanState* address)
    {
        unsafe
        {
            var state = (State*)address;
            TupleTableSlot* slot = NativeMethods.ExecProcNode((PlanState*)NativeMethods.list_nth(state->_scan.custom_ps, 0));
            TupleTableSlot* destination = state->_scan.ss.ss_ScanTupleSlot;
            if (slot == null || (slot->tts_flags & 2) != 0) // TTS_FLAG_EMPTY
            {
                return NativeMethods.ExecClearTuple(destination);
            }

            state->_rows++;
            if (state->_shared != null)
            {
                _ = NativeMethods.pg_atomic_fetch_add_u64(&state->_shared->_rows, 1);
            }

            return NativeMethods.ExecCopySlot(destination, slot);
        }
    }

    /// <summary>
    /// Fetches the child's EvalPlanQual replacement into the provider's own slot.
    /// </summary>
    private static unsafe bool Recheck(ScanState* address, TupleTableSlot* slot)
    {
        unsafe
        {
            _ = slot;
            TupleTableSlot* replacement = Access(address);
            return (replacement->tts_flags & 2) == 0;
        }
    }

    /// <summary>
    /// Propagates rescans to the child after the executor has updated its parameters.
    /// </summary>
    private static unsafe void Rescan(CustomScanState* address)
    {
        unsafe
        {
            s_counts[5]++;
            var state = (State*)address;
            state->_rescans++;
            NativeMethods.ExecScanReScan(&address->ss);
            NativeMethods.ExecReScan((PlanState*)NativeMethods.list_nth(state->_scan.custom_ps, 0));
        }
    }

    /// <summary>
    /// Ends child resources through PostgreSQL's ordinary executor cleanup.
    /// </summary>
    private static unsafe void End(CustomScanState* address)
    {
        unsafe
        {
            s_counts[4]++;
            var state = (State*)address;
            Shutdown(address);
            NativeMethods.ExecEndNode((PlanState*)NativeMethods.list_nth(state->_scan.custom_ps, 0));
        }
    }

    /// <summary>
    /// Emits counters before executor teardown, including zeros for EXPLAIN without ANALYZE.
    /// </summary>
    private static unsafe void Explain(CustomScanState* address, NativeList* ancestors, ExplainState* output)
    {
        unsafe
        {
            var state = (State*)address;
            ExplainParameters(address, ancestors, output);
            Property("Trace Rows\0"u8, state->_rows, output);
            Property("Trace Calls\0"u8, state->_calls, output);
            Property("Trace Rescans\0"u8, state->_rescans, output);
            Property("Trace Marks\0"u8, state->_marks, output);
            Property("Trace Restores\0"u8, state->_restores, output);
            if (((CustomScan*)state->_scan.ss.ps.plan)->scan.plan.parallel_aware)
            {
                Property("Shared Trace Rows\0"u8, checked((long)state->_snapshot._rows), output);
                Property("Shared Trace Calls\0"u8, checked((long)state->_snapshot._calls), output);
                Property("Trace Worker Attachments\0"u8, checked((long)state->_snapshot._workers), output);
                Property("Trace Worker Shutdowns\0"u8, checked((long)state->_snapshot._shutdowns), output);
                Property("Trace DSM Generation\0"u8, checked((long)state->_snapshot._generation), output);
            }
        }
    }

    /// <summary>
    /// Copies a numeric observation through the selected-header EXPLAIN contract.
    /// </summary>
    private static unsafe void Property(ReadOnlySpan<byte> name, long value, ExplainState* output)
    {
        unsafe
        {
            fixed (byte* label = name)
            {
                NativeMethods.ExplainPropertyInteger((sbyte*)label, null, value, output);
            }
        }
    }

    /// <summary>
    /// Allocates zeroed native storage in the current PostgreSQL context and transfers it to that context.
    /// </summary>
    private static unsafe T* Allocate<T>(T value) where T : unmanaged
    {
        unsafe
        {
            var address = (T*)NativeMethods.palloc0((ulong)sizeof(T));
            *address = value;
            return address;
        }
    }

    /// <summary>
    /// Embeds the exact selected-header executor state before provider-owned counters.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct State
    {
        /// <summary>
        /// Retains the executor's complete native prefix.
        /// </summary>
        internal CustomScanState _scan;

        /// <summary>
        /// Counts nonempty tuples returned by the child.
        /// </summary>
        internal long _rows;

        /// <summary>
        /// Counts executor entries, including end-of-scan checks.
        /// </summary>
        internal long _calls;

        /// <summary>
        /// Counts explicit rescans of this node.
        /// </summary>
        internal long _rescans;

        /// <summary>
        /// Counts positions saved in a child that supports mark and restore.
        /// </summary>
        internal long _marks;

        /// <summary>
        /// Counts positions restored in a child that supports mark and restore.
        /// </summary>
        internal long _restores;

        /// <summary>
        /// Borrows the current parallel segment only until provider shutdown.
        /// </summary>
        internal unsafe SharedState* _shared;

        /// <summary>
        /// Distinguishes a worker attachment from the leader's initialized state.
        /// </summary>
        internal bool _worker;

        /// <summary>
        /// Retains owned observations after the parallel segment is detached.
        /// </summary>
        internal ParallelSnapshot _snapshot;
    }
}
