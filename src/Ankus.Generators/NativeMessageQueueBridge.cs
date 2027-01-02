namespace Ankus.Generators;

/// <summary>
/// Passes messages between processes through PostgreSQL's shared memory message queues (<c>shm_mq</c>) in a dynamic
/// shared memory segment, as parallel query and pg_background do, and sets or waits on process latches.
/// </summary>
internal static class NativeMessageQueueBridge
{
    /// <summary>
    /// Implements operation 51 for <c>PgMessageChannel</c> and operation 52 for <c>PgLatch</c>.
    /// </summary>
    /// <remarks>
    /// Operation 51: 0 creates a segment holding one queue in each direction, 1 attaches to one as its other side, 2
    /// records the dynamic worker expected to attach, 3 sends, 4 receives and 5 detaches. Operation 52: 0 sets the latch
    /// of the process with a PID, 1 waits on this process's latch under the wait event in the request's data, and 2
    /// registers a custom <c>Extension</c> wait event with <c>WaitEventExtensionNew</c>, which PostgreSQL 17 added. A
    /// queue's handles and receive buffer live in its
    /// own memory context under <c>TopMemoryContext</c>, and its mapping is pinned, so it lasts until it is disposed or
    /// the process exits. Sends and receives use <c>shm_mq</c>'s no-wait mode and wait on the latch between attempts,
    /// so cancellation, timeouts and termination end the wait; a worker that is asked to stop gets a result instead.
    /// A wait resets the latch only when it reports the latch set, so a wakeup that comes as the timeout passes stays
    /// for the next wait.
    /// </remarks>
    internal const string Source = """

        #include "storage/dsm.h"
        #include "storage/procarray.h"
        #include "storage/shm_mq.h"
        #include "storage/shm_toc.h"
        #include "utils/timestamp.h"

        #if PG_VERSION_NUM >= 170000
        #define ANKUS_QUEUE_WAIT_SEND WAIT_EVENT_MESSAGE_QUEUE_SEND
        #define ANKUS_QUEUE_WAIT_RECEIVE WAIT_EVENT_MESSAGE_QUEUE_RECEIVE
        #else
        #define ANKUS_QUEUE_WAIT_SEND WAIT_EVENT_MQ_SEND
        #define ANKUS_QUEUE_WAIT_RECEIVE WAIT_EVENT_MQ_RECEIVE
        #endif

        /* "AnkusMQ1": shm_toc_attach refuses a segment that something else laid out. */
        #define ANKUS_QUEUE_MAGIC UINT64CONST(0x416e6b75734d5131)

        typedef struct AnkusQueueHeader
        {
            /* Zero until a process attaches as the creator's peer; shm_mq accepts each side only once. */
            pg_atomic_uint32 peer;
        } AnkusQueueHeader;

        struct AnkusMessageQueue
        {
            struct AnkusMessageQueue *next;
            uint64 id;
            MemoryContext context;
            dsm_segment *segment;
            shm_mq_handle *send;
            shm_mq_handle *receive;
            AnkusWorkerHandle *worker;
        };

        static struct AnkusMessageQueue *ankus_queues;
        static uint64 ankus_queue_next_id;

        /* Sends, receives, latch waits and connection calls own no transaction resources, so in an idle worker a
         * cancellation that ends one leaves nothing to roll back, as for the worker's own wait. A canceled connection
         * call has closed its connection. */
        static bool
        ankus_memory_idle_wait(const AnkusMemoryRequest *request)
        {
            return (request->operation == ANKUS_MEMORY_WORKER && request->flags == 10) ||
                request->operation == ANKUS_MEMORY_CHECK_INTERRUPTS ||
                request->operation == ANKUS_MEMORY_REPLICATION ||
                (request->operation == ANKUS_MEMORY_MESSAGE_QUEUE && (request->flags == 3 || request->flags == 4)) ||
                (request->operation == ANKUS_MEMORY_LATCH && request->flags == 1);
        }

        static struct AnkusMessageQueue *
        ankus_queue_find(intptr_t id)
        {
            for (struct AnkusMessageQueue *queue = ankus_queues; queue != NULL; queue = queue->next)
            {
                if (queue->id == (uint64) id)
                    return queue;
            }

            return NULL;
        }

        static const char *
        ankus_queue_check(AnkusMemoryRequest *request)
        {
            struct AnkusMessageQueue *queue;
            if (request->flags == 0 || request->flags == 1)
            {
                if (MyProc == NULL || !IsUnderPostmaster)
                    return "a message channel needs a backend or background-worker process";
                if (request->flags == 1 && dsm_find_mapping((dsm_handle) request->value) != NULL)
                    return "this process already has the message channel's segment attached";
                return NULL;
            }

            if (request->flags < 2 || request->flags > 5)
                return "unknown message channel operation";
            queue = ankus_queue_find(request->context);
            if (queue == NULL)
                return request->flags == 5 ? NULL : "the message channel is detached or belongs to another process";
            if (request->flags == 2)
            {
                AnkusWorkerHandle *worker = ankus_worker_find(request->value, false);
                if (worker == NULL)
                    return "the background-worker handle is no longer live";
                if (worker->notify_pid != MyProcPid)
                    return "the worker must notify this backend; set NotifyProcessId to this backend's process ID";
                if (queue->worker != NULL || worker->queue != NULL)
                    return "a message channel and a background worker can be paired only once";
            }

            if (request->flags == 3 && request->length != 0 && request->data == 0)
                return "the message to send is missing";
            if ((request->flags == 3 || request->flags == 4) && (request->value < -1 || request->value > INT_MAX))
                return "invalid message channel timeout";
            return NULL;
        }

        static void
        ankus_queue_publish(struct AnkusMessageQueue *queue, AnkusMemoryResult *result)
        {
            queue->id = ++ankus_queue_next_id;
            queue->next = ankus_queues;
            ankus_queues = queue;
            result->value = 1;
            result->context = (intptr_t) queue->id;
            result->length = (uintptr_t) dsm_segment_handle(queue->segment);
        }

        /* The creator sends on the first queue and receives on the second. */
        static void
        ankus_queue_create(AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            Size capacity = (Size) request->length;
            MemoryContext caller = CurrentMemoryContext;
            MemoryContext volatile owner = NULL;
            dsm_segment *volatile segment = NULL;
            struct AnkusMessageQueue *volatile queue = NULL;
            if (capacity < shm_mq_minimum_size)
            {
                result->value = -1;
                result->length = (uintptr_t) shm_mq_minimum_size;
                return;
            }

            PG_TRY();
            {
                shm_toc_estimator estimator;
                shm_toc *toc;
                AnkusQueueHeader *header;
                shm_mq *forward;
                shm_mq *backward;
                Size size;
                owner = AllocSetContextCreate(TopMemoryContext, "Ankus message channel", ALLOCSET_SMALL_SIZES);
                shm_toc_initialize_estimator(&estimator);
                shm_toc_estimate_chunk(&estimator, sizeof(AnkusQueueHeader));
                shm_toc_estimate_chunk(&estimator, capacity);
                shm_toc_estimate_chunk(&estimator, capacity);
                shm_toc_estimate_keys(&estimator, 3);
                size = shm_toc_estimate(&estimator);
                segment = dsm_create(size, 0);
                toc = shm_toc_create(ANKUS_QUEUE_MAGIC, dsm_segment_address(segment), size);
                header = shm_toc_allocate(toc, sizeof(AnkusQueueHeader));
                pg_atomic_init_u32(&header->peer, 0);
                shm_toc_insert(toc, 1, header);
                forward = shm_mq_create(shm_toc_allocate(toc, capacity), capacity);
                shm_toc_insert(toc, 2, forward);
                backward = shm_mq_create(shm_toc_allocate(toc, capacity), capacity);
                shm_toc_insert(toc, 3, backward);
                shm_mq_set_sender(forward, MyProc);
                shm_mq_set_receiver(backward, MyProc);
                MemoryContextSwitchTo(owner);
                queue = palloc0(sizeof(struct AnkusMessageQueue));
                queue->context = owner;
                queue->segment = segment;
                queue->send = shm_mq_attach(forward, segment, NULL);
                queue->receive = shm_mq_attach(backward, segment, NULL);
                MemoryContextSwitchTo(caller);
                /* The mapping leaves the resource owner, so it outlives the transaction and the SQL call. */
                dsm_pin_mapping(segment);
            }
            PG_CATCH();
            {
                MemoryContextSwitchTo(caller);
                if (segment != NULL)
                    dsm_detach(segment);
                if (owner != NULL)
                    MemoryContextDelete(owner);
                PG_RE_THROW();
            }
            PG_END_TRY();
            ankus_queue_publish(queue, result);
        }

        /* The peer receives on the first queue and sends on the second. A segment that no longer exists leaves the
         * result empty. */
        static void
        ankus_queue_attach(AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            MemoryContext caller = CurrentMemoryContext;
            MemoryContext volatile owner = NULL;
            struct AnkusMessageQueue *volatile queue = NULL;
            dsm_segment *segment = dsm_attach((dsm_handle) request->value);
            if (segment == NULL)
                return;
            PG_TRY();
            {
                shm_toc *toc = shm_toc_attach(ANKUS_QUEUE_MAGIC, dsm_segment_address(segment));
                AnkusQueueHeader *header;
                shm_mq *forward;
                shm_mq *backward;
                uint32 expected = 0;
                if (toc == NULL)
                {
                    ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                        errmsg("the dynamic shared memory segment is not an Ankus message channel")));
                }

                header = shm_toc_lookup(toc, 1, false);
                forward = shm_toc_lookup(toc, 2, false);
                backward = shm_toc_lookup(toc, 3, false);
                if (!pg_atomic_compare_exchange_u32(&header->peer, &expected, 1))
                {
                    ereport(ERROR, (errcode(ERRCODE_OBJECT_IN_USE),
                        errmsg("another process has already attached to the message channel")));
                }

                shm_mq_set_receiver(forward, MyProc);
                shm_mq_set_sender(backward, MyProc);
                owner = AllocSetContextCreate(TopMemoryContext, "Ankus message channel", ALLOCSET_SMALL_SIZES);
                MemoryContextSwitchTo(owner);
                queue = palloc0(sizeof(struct AnkusMessageQueue));
                queue->context = owner;
                queue->segment = segment;
                queue->send = shm_mq_attach(backward, segment, NULL);
                queue->receive = shm_mq_attach(forward, segment, NULL);
                MemoryContextSwitchTo(caller);
                dsm_pin_mapping(segment);
            }
            PG_CATCH();
            {
                MemoryContextSwitchTo(caller);
                dsm_detach(segment);
                if (owner != NULL)
                    MemoryContextDelete(owner);
                PG_RE_THROW();
            }
            PG_END_TRY();
            ankus_queue_publish(queue, result);
        }

        /* shm_mq checks the worker's handle while the worker has not attached, so a worker that fails to start or stops
         * first ends this side's waits. The queue keeps the handle's memory once the SQL call's lease is released. */
        static void
        ankus_queue_set_worker(struct AnkusMessageQueue *queue, AnkusWorkerHandle *worker)
        {
            shm_mq_set_handle(queue->send, worker->handle);
            shm_mq_set_handle(queue->receive, worker->handle);
            MemoryContextSetParent(worker->owner, queue->context);
            worker->queue = queue;
            queue->worker = worker;
        }

        static bool
        ankus_queue_stopping(void)
        {
            return ankus_worker_active && (ShutdownRequestPending || ankus_worker_term || !PostmasterIsAlive());
        }

        /* Waits once on the latch for a send or receive. Returns 0 when the timeout has passed, 1 to try again after
         * the timeout's own wakeup, 2 when the latch was set and 3 when a worker has been asked to stop. A backend
         * whose postmaster has died exits as other backends do. The latch is reset only when the wait reports it, as
         * the logical apply worker does, because a reset after a timeout would lose a wakeup that came just then. */
        static int
        ankus_queue_wait(long timeout, TimestampTz deadline, uint32 wait_event)
        {
            long remaining = -1;
            int events;
            if (ankus_queue_stopping())
                return 3;
            if (timeout == 0)
                return 0;
            if (timeout > 0)
            {
                remaining = TimestampDifferenceMilliseconds(GetCurrentTimestamp(), deadline);
                if (remaining <= 0)
                    return 0;
            }

            events = WaitLatch(MyLatch, WL_LATCH_SET | WL_POSTMASTER_DEATH | (remaining >= 0 ? WL_TIMEOUT : 0),
                remaining, wait_event);
            if ((events & WL_LATCH_SET) != 0)
                ResetLatch(MyLatch);
            if ((events & WL_POSTMASTER_DEATH) != 0)
            {
                if (ankus_worker_active)
                    return 3;
                ereport(FATAL, (errcode(ERRCODE_ADMIN_SHUTDOWN),
                    errmsg("terminating connection due to unexpected postmaster exit")));
            }

            CHECK_FOR_INTERRUPTS();
            return (events & WL_LATCH_SET) != 0 ? 2 : 1;
        }

        /* result->value: 0 sent, 1 timed out with the message possibly partly written, 2 the receiver has detached and
         * 3 this worker has been asked to stop. A send keeps waiting after a latch wakeup, which it clears, because the
         * receiver sets the latch as it reads. */
        static void
        ankus_queue_send(struct AnkusMessageQueue *queue, AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            long timeout = (long) request->value;
            TimestampTz deadline = timeout > 0 ? TimestampTzPlusMilliseconds(GetCurrentTimestamp(), timeout) : 0;
            for (;;)
            {
                shm_mq_result sent;
                int waited;
                CHECK_FOR_INTERRUPTS();
                /* Each call continues a message that an earlier one began; the caller passes the same bytes. */
        #if PG_VERSION_NUM >= 150000
                sent = shm_mq_send(queue->send, (Size) request->length, (const void *) request->data, true, true);
        #else
                sent = shm_mq_send(queue->send, (Size) request->length, (const void *) request->data, true);
        #endif
                if (sent != SHM_MQ_WOULD_BLOCK)
                {
                    result->value = sent == SHM_MQ_SUCCESS ? 0 : 2;
                    return;
                }

                waited = ankus_queue_wait(timeout, deadline, ANKUS_QUEUE_WAIT_SEND);
                if (waited == 0 || waited == 3)
                {
                    result->value = waited == 0 ? 1 : 3;
                    return;
                }
            }
        }

        /* result->value as for sends, or 4 when the latch was set and no whole message was ready, such as after
         * PgLatch.Set; the sender also sets it as it writes. A wakeup that comes with a message, or with the other
         * side's detach, is reset and reported as that result. A received message is borrowed until the queue's next
         * receive. A sender that detaches after writing whole messages leaves them to be received first. */
        static void
        ankus_queue_receive(struct AnkusMessageQueue *queue, AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            long timeout = (long) request->value;
            TimestampTz deadline = timeout > 0 ? TimestampTzPlusMilliseconds(GetCurrentTimestamp(), timeout) : 0;
            bool woken = false;
            for (;;)
            {
                shm_mq_result received;
                Size length = 0;
                void *data = NULL;
                int waited;
                CHECK_FOR_INTERRUPTS();
                received = shm_mq_receive(queue->receive, &length, &data, true);
                if (received == SHM_MQ_SUCCESS)
                {
                    result->value = 0;
                    result->data = (intptr_t) data;
                    result->length = (uintptr_t) length;
                    return;
                }

                if (received == SHM_MQ_DETACHED)
                {
                    result->value = 2;
                    return;
                }

                /* The wakeup is reported once the queue has been checked again, and a stop request, which also sets the
                 * latch, takes precedence. */
                if (woken)
                {
                    result->value = ankus_queue_stopping() ? 3 : 4;
                    return;
                }

                waited = ankus_queue_wait(timeout, deadline, ANKUS_QUEUE_WAIT_RECEIVE);
                if (waited == 2)
                {
                    woken = true;
                }
                else if (waited != 1)
                {
                    result->value = waited == 0 ? 1 : 3;
                    return;
                }
            }
        }

        /* Detaching marks both queues detached and wakes the other side before the mapping goes; PostgreSQL removes the
         * segment when its last process detaches. */
        static void
        ankus_queue_detach(struct AnkusMessageQueue *queue)
        {
            struct AnkusMessageQueue **position = &ankus_queues;
            while (*position != NULL && *position != queue)
                position = &(*position)->next;
            if (*position == queue)
                *position = queue->next;
            shm_mq_detach(queue->send);
            shm_mq_detach(queue->receive);
            dsm_detach(queue->segment);
            if (queue->worker != NULL && !queue->worker->released)
            {
                /* The worker's observation handle is still open in this call, so its memory goes back to it. */
                MemoryContextSetParent(queue->worker->owner, TopMemoryContext);
                queue->worker->queue = NULL;
            }

            MemoryContextDelete(queue->context);
        }

        static void
        ankus_memory_message_queue(AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            struct AnkusMessageQueue *queue;
            if (request->flags == 0)
            {
                ankus_queue_create(request, result);
                return;
            }

            if (request->flags == 1)
            {
                ankus_queue_attach(request, result);
                return;
            }

            queue = ankus_queue_find(request->context);
            if (queue == NULL)
            {
                if (request->flags == 5)
                    return;
                ereport(ERROR, (errcode(ERRCODE_OBJECT_NOT_IN_PREREQUISITE_STATE),
                    errmsg("the message channel is detached or belongs to another process")));
            }

            switch (request->flags)
            {
                case 2:
                    ankus_queue_set_worker(queue, ankus_worker_find(request->value, true));
                    break;
                case 3:
                    ankus_queue_send(queue, request, result);
                    break;
                case 4:
                    ankus_queue_receive(queue, request, result);
                    break;
                case 5:
                    ankus_queue_detach(queue);
                    break;
                default:
                    ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE), errmsg("unknown message channel operation")));
            }
        }

        static const char *
        ankus_latch_check(AnkusMemoryRequest *request)
        {
            if (request->flags == 0)
                return request->value <= 0 || request->value > INT_MAX ? "invalid process ID" : NULL;
            if (request->flags == 1)
            {
                if (request->value < -1 || request->value > INT_MAX)
                    return "invalid latch timeout";
                return request->data == 0 || (uintptr_t) request->data > PG_UINT32_MAX ? "invalid wait event" : NULL;
            }

            if (request->flags == 2)
                return request->pointer == 0 ? "invalid wait event name" : NULL;
            return "unknown latch operation";
        }

        static void
        ankus_memory_latch(AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            if (request->flags == 0)
            {
                int pid = (int) request->value;
                PGPROC *proc = BackendPidGetProc(pid);
                if (proc == NULL)
                {
                    /* A worker without a database connection, and an auxiliary process, have a PGPROC that is not in
                     * the process array. */
                    for (uint32 index = 0; index < ProcGlobal->allProcCount; index++)
                    {
                        PGPROC *candidate = GetPGProcByNumber(index);
                        if (candidate->pid == pid)
                        {
                            proc = candidate;
                            break;
                        }
                    }
                }

                /* The process may exit, and another reuse its PGPROC, before the latch is set; that is a spurious
                 * wakeup, which every latch wait allows. */
                if (proc != NULL)
                    SetLatch(&proc->procLatch);
                result->value = proc != NULL ? 1 : 0;
                return;
            }

            if (request->flags == 2)
            {
        #if PG_VERSION_NUM >= 170000
                /* The names live in shared memory, which PostgreSQL has not created while it loads
                 * shared_preload_libraries. A name is shown in every database, so it keeps its UTF-8 bytes, as shared
                 * memory and lock names do, and the same name gives the same event in every process. */
                if (process_shared_preload_libraries_in_progress)
                    result->context = 2;
                else
                    result->value = (intptr_t) WaitEventExtensionNew((const char *) request->pointer);
        #else
                result->context = 1;
        #endif
                return;
            }

            if (ankus_queue_stopping())
            {
                result->value = 1;
                return;
            }

            {
                long timeout = (long) request->value;
                int events = WaitLatch(MyLatch, WL_LATCH_SET | WL_POSTMASTER_DEATH | (timeout >= 0 ? WL_TIMEOUT : 0),
                    timeout >= 0 ? timeout : 0, (uint32) request->data);
                /* As for queue waits, a wakeup that comes as the timeout passes stays for the next wait. */
                if ((events & WL_LATCH_SET) != 0)
                    ResetLatch(MyLatch);
                if ((events & WL_POSTMASTER_DEATH) != 0)
                {
                    if (ankus_worker_active)
                    {
                        result->value = 1;
                        return;
                    }

                    ereport(FATAL, (errcode(ERRCODE_ADMIN_SHUTDOWN),
                        errmsg("terminating connection due to unexpected postmaster exit")));
                }

                CHECK_FOR_INTERRUPTS();
                result->value = (events & WL_LATCH_SET) != 0 ? 1 : 0;
            }
        }

        """;
}
