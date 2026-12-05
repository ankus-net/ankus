/* Appended to actual selected-header call bodies by NativeRawCallFixtureCompiler. */
#include <errno.h>
#include "fmgr.h"
#include "access/htup_details.h"
#include "access/xact.h"
#include "executor/spi.h"
#include "miscadmin.h"
#include "storage/lwlock.h"
#include "utils/memutils.h"
#include "utils/builtins.h"
#include "utils/resowner.h"

PG_MODULE_MAGIC;
PGDLLEXPORT Datum ankus_test_unmarked_composite(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_unmarked_composite);
PGDLLEXPORT Datum ankus_test_raw_call_address(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_raw_call_address);
PGDLLEXPORT Datum ankus_test_raw_call_holdoffs(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_raw_call_holdoffs);
PGDLLEXPORT Datum ankus_test_raw_call_error(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_raw_call_error);
PGDLLEXPORT Datum ankus_test_raw_call_control(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_raw_call_control);
PGDLLEXPORT Datum ankus_test_raw_call_lock_held(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_raw_call_lock_held);
PGDLLEXPORT Datum ankus_test_log_arm(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_log_arm);
PGDLLEXPORT Datum ankus_test_log_holdoff(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_log_holdoff);
PGDLLEXPORT Datum ankus_test_log_prefix_arm(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_log_prefix_arm);
PGDLLEXPORT Datum ankus_test_log_prefix_calls(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_log_prefix_calls);
PGDLLEXPORT Datum ankus_test_log_prefix_active(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_log_prefix_active);
PGDLLEXPORT Datum ankus_test_log_prefix_restore(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_log_prefix_restore);
PGDLLEXPORT Datum ankus_test_pending_error_cleanup(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_pending_error_cleanup);
PGDLLEXPORT Datum ankus_test_report_under_raising_context(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_report_under_raising_context);
PGDLLEXPORT Datum ankus_test_top_memory_bytes(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_top_memory_bytes);
PGDLLEXPORT Datum ankus_test_top_allocations_arm(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_top_allocations_arm);
PGDLLEXPORT Datum ankus_test_top_allocations(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_top_allocations);
PGDLLEXPORT Datum ankus_test_alignment(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_alignment);
PGDLLEXPORT Datum ankus_test_error_identity_arm(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_error_identity_arm);
PGDLLEXPORT Datum ankus_test_error_identity(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_error_identity);
PGDLLEXPORT Datum ankus_test_errno_error(PG_FUNCTION_ARGS);
PG_FUNCTION_INFO_V1(ankus_test_errno_error);

static bool raw_holdoffs_saved = false;
static uint32 raw_interrupt_holdoff;
static uint32 raw_cancel_holdoff;
static MemoryContext raw_memory_context;
static LWLock raw_error_lock;
static bool raw_error_lock_initialized;
static emit_log_hook_type log_previous_hook;
static char log_marker[128];
static int log_mode;
static uint32 log_observed_holdoff;
static emit_log_hook_type log_prefix_previous;
static char log_prefix_marker[128];
static bool log_prefix_fail;
static bool log_prefix_installed;
static uint32 log_prefix_attempts;
static uint32 log_prefix_forwarded;

/* Unlike log_probe, this hook remains installed when its native prefix fails. */
static void
log_prefix(ErrorData *data)
{
    if (data->message != NULL && strcmp(data->message, log_prefix_marker) == 0)
    {
        log_prefix_attempts++;
        if (log_prefix_fail)
        {
            log_prefix_fail = false;
            ereport(ERROR, (errcode(MAKE_SQLSTATE('P', '7', '5', '2', '1')),
                errmsg("native failure before managed log handler"),
                errdetail("owned native prefix detail"),
                errhint("retry native prefix report")));
        }

        log_prefix_forwarded++;
    }

    if (log_prefix_previous != NULL)
    {
        log_prefix_previous(data);
    }
}

PGDLLEXPORT Datum
ankus_test_log_prefix_arm(PG_FUNCTION_ARGS)
{
    char *marker = text_to_cstring(PG_GETARG_TEXT_PP(0));
    if (strlen(marker) >= sizeof(log_prefix_marker) || log_prefix_installed)
    {
        ereport(ERROR, (errmsg("invalid or already installed persistent log prefix")));
    }

    strlcpy(log_prefix_marker, marker, sizeof(log_prefix_marker));
    pfree(marker);
    log_prefix_fail = true;
    log_prefix_attempts = 0;
    log_prefix_forwarded = 0;
    log_prefix_previous = emit_log_hook;
    log_prefix_installed = true;
    emit_log_hook = log_prefix;
    PG_RETURN_VOID();
}

PGDLLEXPORT Datum
ankus_test_log_prefix_calls(PG_FUNCTION_ARGS)
{
    (void) fcinfo;
    PG_RETURN_INT64((int64) (((uint64) log_prefix_attempts << 32) | log_prefix_forwarded));
}

PGDLLEXPORT Datum
ankus_test_log_prefix_active(PG_FUNCTION_ARGS)
{
    (void) fcinfo;
    PG_RETURN_BOOL(emit_log_hook == log_prefix);
}

PGDLLEXPORT Datum
ankus_test_log_prefix_restore(PG_FUNCTION_ARGS)
{
    (void) fcinfo;
    if (log_prefix_installed)
    {
        if (emit_log_hook != log_prefix)
        {
            PG_RETURN_BOOL(false);
        }

        emit_log_hook = log_prefix_previous;
        log_prefix_installed = false;
    }

    PG_RETURN_BOOL(emit_log_hook == log_prefix_previous);
}

/* Mode three remains installed and rejects every warning, including retries. */
static void
log_probe(ErrorData *data)
{
    if (log_previous_hook != NULL)
    {
        log_previous_hook(data);
    }

    if ((log_mode == 3 && data->elevel == WARNING) ||
        (data->message != NULL && strcmp(data->message, log_marker) == 0))
    {
        if (log_mode != 3)
        {
            emit_log_hook = log_previous_hook;
        }

        log_observed_holdoff = InterruptHoldoffCount;
        if (log_mode == 1)
        {
            QueryCancelPending = true;
            InterruptPending = true;
        }
        else if (log_mode == 2)
        {
            ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                errmsg("native report hook failure")));
        }
        else if (log_mode == 3)
        {
            ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                errmsg("native report hook failure"),
                errdetail("persistent native hook detail"),
                errhint("repair the persistent warning hook"),
                errposition(17), internalerrposition(3), internalerrquery("SELECT broken_warning_hook")));
        }
    }
}

PGDLLEXPORT Datum
ankus_test_log_arm(PG_FUNCTION_ARGS)
{
    char *marker = text_to_cstring(PG_GETARG_TEXT_PP(0));
    if (strlen(marker) >= sizeof(log_marker) || emit_log_hook == log_probe)
    {
        ereport(ERROR, (errmsg("invalid or already armed report probe")));
    }

    strlcpy(log_marker, marker, sizeof(log_marker));
    pfree(marker);
    log_mode = PG_GETARG_INT32(1);
    log_observed_holdoff = 0;
    log_previous_hook = emit_log_hook;
    emit_log_hook = log_probe;
    PG_RETURN_VOID();
}

PGDLLEXPORT Datum
ankus_test_log_holdoff(PG_FUNCTION_ARGS)
{
    (void) fcinfo;
    PG_RETURN_INT64(log_observed_holdoff);
}

PGDLLEXPORT Datum
ankus_test_raw_call_address(PG_FUNCTION_ARGS)
{
    void *address;
    switch (PG_GETARG_INT32(0))
    {
        case 0: address = (void *) ankus_native_call_FullTransactionIdFromU64; break;
        case 1: address = (void *) ankus_native_call_pg_strtoint32; break;
        case 2: address = (void *) ankus_native_call_OidFunctionCall1Coll; break;
        case 3: address = (void *) ankus_native_call_ProcessInterrupts; break;
        case 4: address = (void *) ankus_native_call_pfree; break;
        default: ereport(ERROR, (errmsg("unknown raw call fixture body"))); address = NULL; break;
    }

    PG_RETURN_INT64((int64) (intptr_t) address);
}

PGDLLEXPORT Datum
ankus_test_raw_call_holdoffs(PG_FUNCTION_ARGS)
{
    (void) fcinfo;
    PG_RETURN_INT64((int64) (((uint64) InterruptHoldoffCount << 32) | (uint32) QueryCancelHoldoffCount));
}

PGDLLEXPORT Datum
ankus_test_raw_call_error(PG_FUNCTION_ARGS)
{
    int value = PG_GETARG_INT32(0);
    if (value == 0)
    {
        if (!raw_error_lock_initialized)
        {
            int tranche;
#if PG_VERSION_NUM >= 190000
            tranche = LWLockNewTrancheId("ankus raw error fixture");
#else
            tranche = LWLockNewTrancheId();
            LWLockRegisterTranche(tranche, "ankus raw error fixture");
#endif
            LWLockInitialize(&raw_error_lock, tranche);
            raw_error_lock_initialized = true;
        }

        LWLockAcquire(&raw_error_lock, LW_EXCLUSIVE);
        MemoryContextSwitchTo(TopMemoryContext);
        HOLD_INTERRUPTS();
        HOLD_CANCEL_INTERRUPTS();
        ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
            errmsg("raw call failure"), errdetail("owned native detail"), errhint("retry with a valid value")));
    }

    PG_RETURN_INT32(value + 17);
}

PGDLLEXPORT Datum
ankus_test_raw_call_control(PG_FUNCTION_ARGS)
{
    int mode = PG_GETARG_INT32(0);
    if (mode == 1)
    {
        raw_interrupt_holdoff = InterruptHoldoffCount;
        raw_cancel_holdoff = QueryCancelHoldoffCount;
        raw_holdoffs_saved = true;
        HOLD_INTERRUPTS();
        HOLD_CANCEL_INTERRUPTS();
    }
    else if (mode == -1 && raw_holdoffs_saved)
    {
        InterruptHoldoffCount = raw_interrupt_holdoff;
        QueryCancelHoldoffCount = raw_cancel_holdoff;
        raw_holdoffs_saved = false;
    }
    else if (mode == 2)
    {
        raw_memory_context = MemoryContextSwitchTo(TopMemoryContext);
    }
    else if (mode == -2 && raw_memory_context != NULL)
    {
        MemoryContextSwitchTo(raw_memory_context);
        raw_memory_context = NULL;
    }

    PG_RETURN_INT64((int64) (((uint64) InterruptHoldoffCount << 32) | (uint32) QueryCancelHoldoffCount));
}

PGDLLEXPORT Datum
ankus_test_raw_call_lock_held(PG_FUNCTION_ARGS)
{
    (void) fcinfo;
    PG_RETURN_BOOL(raw_error_lock_initialized && LWLockHeldByMe(&raw_error_lock));
}

/* Like logical replication's apply worker, rolls back while its own error is still
 * pending, so subtransaction abort callbacks run before that error is re-thrown. */
Datum
ankus_test_pending_error_cleanup(PG_FUNCTION_ARGS)
{
    char *command = text_to_cstring(PG_GETARG_TEXT_PP(0));
    MemoryContext context = CurrentMemoryContext;
    ResourceOwner owner = CurrentResourceOwner;

    BeginInternalSubTransaction(NULL);
    PG_TRY();
    {
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "SPI_connect failed");
        if (SPI_execute(command, false, 0) < 0)
            elog(ERROR, "SPI_execute failed");
        SPI_finish();
        ereport(ERROR, (errcode(ERRCODE_RAISE_EXCEPTION), errmsg("pending failure survives cleanup")));
    }
    PG_CATCH();
    {
        RollbackAndReleaseCurrentSubTransaction();
        MemoryContextSwitchTo(context);
        CurrentResourceOwner = owner;
        PG_RE_THROW();
    }
    PG_END_TRY();
    PG_RETURN_VOID();
}

/* Returns a copy of a composite without the datum marking that releases fixing CVE-2026-6460 add, as a composite
 * formed by an earlier release and stored before the upgrade is. Earlier releases have no marking to clear. */
Datum
ankus_test_unmarked_composite(PG_FUNCTION_ARGS)
{
    HeapTupleHeader source = PG_GETARG_HEAPTUPLEHEADER(0);
    uint32 length = HeapTupleHeaderGetDatumLength(source);
    HeapTupleHeader copy = palloc(length);
    memcpy(copy, source, length);
#ifdef HEAP_IS_DATUM
    HeapTupleHeaderClearDatum(copy);
#endif
    PG_RETURN_HEAPTUPLEHEADER(copy);
}

static emit_log_hook_type identity_previous;
static bool identity_armed;
static char identity[1024];

/* Records the fields of the last ERROR that its report carries but no client sees: the untranslated message,
 * the domain of its context lines and the errno that %m expanded. */
static void
identity_probe(ErrorData *data)
{
    if (data->elevel == ERROR)
    {
        snprintf(identity, sizeof(identity), "%s|%s|%s|%d",
            data->message_id == NULL ? "(null)" : data->message_id,
            data->domain == NULL ? "(null)" : data->domain,
            data->context_domain == NULL ? "(null)" : data->context_domain,
            data->saved_errno);
    }

    if (identity_previous != NULL)
        identity_previous(data);
}

Datum
ankus_test_error_identity_arm(PG_FUNCTION_ARGS)
{
    (void) fcinfo;
    if (identity_armed)
        ereport(ERROR, (errmsg("the error identity probe is already armed")));

    identity[0] = '\0';
    identity_previous = emit_log_hook;
    emit_log_hook = identity_probe;
    identity_armed = true;
    PG_RETURN_VOID();
}

/* Returns the recorded identity and removes the probe. */
Datum
ankus_test_error_identity(PG_FUNCTION_ARGS)
{
    (void) fcinfo;
    if (!identity_armed || emit_log_hook != identity_probe)
        ereport(ERROR, (errmsg("the error identity probe is not armed")));

    emit_log_hook = identity_previous;
    identity_armed = false;
    PG_RETURN_TEXT_P(cstring_to_text(identity));
}

/* Raises an ERROR whose %m expands a known errno, outside the class 58 codes that file access uses. */
Datum
ankus_test_errno_error(PG_FUNCTION_ARGS)
{
    (void) fcinfo;
    errno = ENOENT;
    ereport(ERROR, (errcode(ERRCODE_DATA_EXCEPTION), errmsg("errno probe %s: %m", "file")));
    PG_RETURN_VOID();
}

static bool context_raised;

/* Raises an ERROR the first time PostgreSQL formats a report under it, as an error context callback may. */
static void
raising_context(void *argument)
{
    (void) argument;
    if (!context_raised)
    {
        context_raised = true;
        ereport(ERROR, (errcode(ERRCODE_DATA_EXCEPTION), errmsg("context callback failed while reporting")));
    }
}

/* Runs a query that returns one text value under an error context callback that raises during its first report. */
Datum
ankus_test_report_under_raising_context(PG_FUNCTION_ARGS)
{
    char *sql = text_to_cstring(PG_GETARG_TEXT_PP(0));
    MemoryContext caller = CurrentMemoryContext;
    ErrorContextCallback callback;
    text *volatile result = NULL;
    context_raised = false;
    callback.callback = raising_context;
    callback.arg = NULL;
    callback.previous = error_context_stack;
    error_context_stack = &callback;
    PG_TRY();
    {
        if (SPI_connect() != SPI_OK_CONNECT || SPI_execute(sql, false, 1) != SPI_OK_SELECT || SPI_processed != 1)
            ereport(ERROR, (errmsg("the report probe query did not return one row")));
        char *value = SPI_getvalue(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1);
        MemoryContextSwitchTo(caller);
        result = cstring_to_text(value == NULL ? "" : value);
        SPI_finish();
    }
    PG_FINALLY();
    {
        error_context_stack = callback.previous;
    }
    PG_END_TRY();
    PG_RETURN_TEXT_P(result);
}

/* Returns the bytes allocated beneath TopMemoryContext, which every supported major can measure. */
Datum
ankus_test_top_memory_bytes(PG_FUNCTION_ARGS)
{
    (void) fcinfo;
    PG_RETURN_INT64((int64) MemoryContextMemAllocated(TopMemoryContext, true));
}

static const MemoryContextMethods *ankus_test_top_methods;
static MemoryContextMethods ankus_test_counting_methods;
static int64 ankus_test_top_allocation_count;

/* Counts each allocation TopMemoryContext makes, then makes it with the context's own method. */
#if PG_VERSION_NUM >= 170000
static void *
ankus_test_counting_alloc(MemoryContext context, Size size, int flags)
{
    ankus_test_top_allocation_count++;
    return ankus_test_top_methods->alloc(context, size, flags);
}
#else
static void *
ankus_test_counting_alloc(MemoryContext context, Size size)
{
    ankus_test_top_allocation_count++;
    return ankus_test_top_methods->alloc(context, size);
}
#endif

/* Starts counting TopMemoryContext's allocations. Freeing and resizing keep their own methods. */
Datum
ankus_test_top_allocations_arm(PG_FUNCTION_ARGS)
{
    (void) fcinfo;
    if (ankus_test_top_methods == NULL)
    {
        ankus_test_top_methods = TopMemoryContext->methods;
        ankus_test_counting_methods = *ankus_test_top_methods;
        ankus_test_counting_methods.alloc = ankus_test_counting_alloc;
        TopMemoryContext->methods = &ankus_test_counting_methods;
    }

    ankus_test_top_allocation_count = 0;
    PG_RETURN_VOID();
}

/* Restores TopMemoryContext's methods and returns how many allocations it made while counting. */
Datum
ankus_test_top_allocations(PG_FUNCTION_ARGS)
{
    (void) fcinfo;
    if (ankus_test_top_methods != NULL)
    {
        TopMemoryContext->methods = ankus_test_top_methods;
        ankus_test_top_methods = NULL;
    }

    PG_RETURN_INT64(ankus_test_top_allocation_count);
}

/* Returns this server's alignment constants and its alignment macros applied to the given length. */
Datum
ankus_test_alignment(PG_FUNCTION_ARGS)
{
    int64 length = PG_GETARG_INT64(0);
    PG_RETURN_TEXT_P(cstring_to_text(psprintf("%d|%d|%d|%d|%d|%zu|%zu|%zu|%zu|%zu|%zu|%zu|%zu",
        ALIGNOF_SHORT, ALIGNOF_INT, ALIGNOF_DOUBLE, MAXIMUM_ALIGNOF, ALIGNOF_BUFFER,
        (size_t) TYPEALIGN(16, length), (size_t) TYPEALIGN_DOWN(16, length), (size_t) SHORTALIGN(length),
        (size_t) INTALIGN(length), (size_t) DOUBLEALIGN(length), (size_t) MAXALIGN(length),
        (size_t) MAXALIGN_DOWN(length), (size_t) BUFFERALIGN(length))));
}
