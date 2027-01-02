namespace Ankus.Generators;

/// <summary>
/// Provides replication and ordinary connections from a backend through the libpq that PostgreSQL's own
/// <c>libpqwalreceiver</c> loads, connecting as the built-in logical replication subscriber connects, so extensions need
/// no client library of their own.
/// </summary>
internal static class NativeReplicationBridge
{
    /// <summary>
    /// Implements the guarded replication operations behind <c>PgReplicationConnection</c>.
    /// </summary>
    /// <remarks>
    /// Operations: 1 connects, for replication or, when the request's value is 1, as an ordinary client; 2 runs a
    /// command, with bind parameters and binary results when the request carries a parameter block, and copies its
    /// result; 3 receives one copy message, 4 sends one, 5 ends streaming, 6 closes, 7 reads a running
    /// <c>COPY ... TO STDOUT</c> into a local table through <c>BeginCopyFrom</c>, as the built-in subscriber's table
    /// synchronization does, and 8 ends a <c>COPY ... FROM STDIN</c>. Each version's <c>libpqrcv_connect</c> decides the
    /// connection's options and checks, and its query, copy and streaming functions decide how results are read.
    /// Connections are nonblocking, so every wait watches the socket, the latch and the call's deadline: a canceled or
    /// terminated backend raises its error, and a background worker asked to stop returns. A host name lookup blocks,
    /// as in libpq, so interrupts and a stop are checked before each one. Connections live in
    /// <c>TopMemoryContext</c> until closed or the backend exits; each keeps a scratch context for the result of its
    /// last call. An error raised while a connection is in use, a timeout or a stop closes it.
    /// </remarks>
    internal const string Source = """

        #include "access/table.h"
        #include "access/xact.h"
        #include "commands/copy.h"
        #include "common/connect.h"
        #include "libpq/pqformat.h"
        #include "miscadmin.h"
        #include "nodes/makefuncs.h"
        #include "parser/parse_node.h"
        #include "parser/parse_relation.h"
        #include "port/pg_bswap.h"
        #include "replication/walreceiver.h"
        #include "storage/fd.h"
        #include "storage/latch.h"
        #include "utils/acl.h"
        #include "utils/builtins.h"
        #include "utils/rel.h"
        #include "utils/rls.h"
        #include "utils/snapmgr.h"
        #include "utils/timestamp.h"
        #if PG_VERSION_NUM >= 140000
        #include "utils/wait_event.h"
        #else
        #include "pgstat.h"
        #endif
        #if PG_VERSION_NUM < 160000
        #include "getaddrinfo.h"
        #elif !defined(WIN32)
        #include <netdb.h>
        #include <sys/socket.h>
        #endif
        #ifndef WIN32
        #include <dlfcn.h>
        #endif

        typedef struct pg_conn AnkusLibpqConnection;
        typedef struct pg_result AnkusLibpqResult;

        /* libpq's PQconninfoOption; its layout is part of libpq's stable interface. */
        typedef struct AnkusLibpqOption
        {
            char *keyword;
            char *envvar;
            char *compiled;
            char *val;
            char *label;
            char *dispchar;
            int dispsize;
        } AnkusLibpqOption;

        typedef void (*AnkusLibpqNoticeReceiver)(void *, const AnkusLibpqResult *);

        /* The functions a connection uses, from the libpq that libpqwalreceiver loaded. */
        typedef struct AnkusLibpq
        {
            AnkusLibpqConnection *(*connect_start)(const char *const *, const char *const *, int);
            int (*connect_poll)(AnkusLibpqConnection *);
            int (*status)(const AnkusLibpqConnection *);
            int (*socket_of)(const AnkusLibpqConnection *);
            char *(*error_message)(const AnkusLibpqConnection *);
            char *(*port)(const AnkusLibpqConnection *);
            void (*finish)(AnkusLibpqConnection *);
            AnkusLibpqOption *(*conninfo_parse)(const char *, char **);
            AnkusLibpqOption *(*conninfo)(AnkusLibpqConnection *);
            void (*conninfo_free)(AnkusLibpqOption *);
            void (*free_memory)(void *);
            int (*library_version)(void);
            int (*server_version)(const AnkusLibpqConnection *);
            int (*set_nonblocking)(AnkusLibpqConnection *, int);
            int (*send_query)(AnkusLibpqConnection *, const char *);
            int (*send_query_params)(AnkusLibpqConnection *, const char *, int, const Oid *, const char *const *,
                const int *, const int *, int);
            int (*flush)(AnkusLibpqConnection *);
            int (*is_busy)(AnkusLibpqConnection *);
            int (*consume_input)(AnkusLibpqConnection *);
            AnkusLibpqResult *(*get_result)(AnkusLibpqConnection *);
            int (*result_status)(const AnkusLibpqResult *);
            char *(*result_error_field)(const AnkusLibpqResult *, int);
            char *(*result_error_message)(const AnkusLibpqResult *);
            void (*clear)(AnkusLibpqResult *);
            int (*field_count)(const AnkusLibpqResult *);
            int (*tuple_count)(const AnkusLibpqResult *);
            char *(*value)(const AnkusLibpqResult *, int, int);
            int (*value_length)(const AnkusLibpqResult *, int, int);
            int (*value_is_null)(const AnkusLibpqResult *, int, int);
            char *(*command_status)(AnkusLibpqResult *);
            int (*put_copy_data)(AnkusLibpqConnection *, const char *, int);
            int (*put_copy_end)(AnkusLibpqConnection *, const char *);
            int (*get_copy_data)(AnkusLibpqConnection *, char **, int);
            AnkusLibpqNoticeReceiver (*set_notice_receiver)(AnkusLibpqConnection *, AnkusLibpqNoticeReceiver, void *);
        } AnkusLibpq;

        /* libpq's ConnStatusType, PostgresPollingStatusType and ExecStatusType values, which libpq keeps stable. */
        #define ANKUS_PQ_CONNECTION_OK 0
        #define ANKUS_PQ_CONNECTION_BAD 1
        #define ANKUS_PQ_CONNECTION_STARTED 2
        #define ANKUS_PQ_POLLING_READING 1
        #define ANKUS_PQ_POLLING_WRITING 2
        #define ANKUS_PQ_POLLING_OK 3
        #define ANKUS_PGRES_EMPTY_QUERY 0
        #define ANKUS_PGRES_COMMAND_OK 1
        #define ANKUS_PGRES_TUPLES_OK 2
        #define ANKUS_PGRES_COPY_OUT 3
        #define ANKUS_PGRES_COPY_IN 4
        #define ANKUS_PGRES_FATAL_ERROR 7
        #define ANKUS_PGRES_COPY_BOTH 8
        #define ANKUS_PGRES_SINGLE_TUPLE 9
        #define ANKUS_PGRES_PIPELINE_SYNC 10
        #define ANKUS_PGRES_PIPELINE_ABORTED 11
        #define ANKUS_PGRES_TUPLES_CHUNK 12

        /* Outcomes written to a call's payload. 1 to 5 mirror WalRcvExecStatus; 6 to 8 close the connection. */
        #define ANKUS_OUTCOME_REMOTE 0
        #define ANKUS_OUTCOME_COMMAND 1
        #define ANKUS_OUTCOME_TUPLES 2
        #define ANKUS_OUTCOME_COPY_IN 3
        #define ANKUS_OUTCOME_COPY_OUT 4
        #define ANKUS_OUTCOME_COPY_BOTH 5
        #define ANKUS_OUTCOME_TIMED_OUT 6
        #define ANKUS_OUTCOME_STOPPED 7
        #define ANKUS_OUTCOME_FAILED 8
        /* A streaming copy whose server half has ended; the client still sends until it ends streaming. */
        #define ANKUS_COPY_SERVER_ENDED 6

        /* Results of the waits and reads below. */
        #define ANKUS_REPLICATION_ENDED (-1)
        #define ANKUS_REPLICATION_FAILED (-2)
        #define ANKUS_REPLICATION_TIMED_OUT (-3)
        #define ANKUS_REPLICATION_STOPPED (-4)
        /* A connection attempt that libpq would follow with its next address, or with its next host. */
        #define ANKUS_REPLICATION_NEXT_ADDRESS (-5)
        #define ANKUS_REPLICATION_NEXT_HOST (-6)

        typedef struct AnkusReplicationConnection
        {
            struct AnkusReplicationConnection *next;
            uint64 id;
            /* NULL once an error, a timeout or a stop closed the connection. */
            AnkusLibpqConnection *connection;
            MemoryContext scratch;
            /* libpq's buffer for the last copy message, freed by the next read. */
            char *received;
            /* The result a command is reading, cleared when the connection closes. */
            AnkusLibpqResult *result;
            /* A command's latest result while it waits for the next one, which an error raised in the wait leaves for
             * the connection's close to free, or a copy's error until the end of its results. */
            AnkusLibpqResult *held;
            /* The copy in progress: 0, an ANKUS_OUTCOME_COPY_* value or ANKUS_COPY_SERVER_ENDED. */
            int copy;
            /* After a copy's data ends: 1 while the command's first result is due, 2 while the end of its results is. */
            int ending;
        } AnkusReplicationConnection;

        /* Why a call failed: a remote error, a timeout, a worker's stop, or a local failure with its SQLSTATE. */
        typedef struct AnkusReplicationFailure
        {
            int outcome;
            const char *sqlstate;
            char *message;
            char *detail;
            char *hint;
            char *context;
        } AnkusReplicationFailure;

        typedef struct AnkusReplicationAttempt
        {
            char *host;
            char *hostaddr;
            char *port;
        } AnkusReplicationAttempt;

        static AnkusReplicationConnection *ankus_replication_connections = NULL;
        static uint64 ankus_replication_next = 1;
        static AnkusLibpq ankus_libpq;
        static bool ankus_libpq_loaded = false;
        static MemoryContext ankus_replication_connecting = NULL;

        static AnkusReplicationConnection *
        ankus_replication_find(intptr_t id)
        {
            for (AnkusReplicationConnection *entry = ankus_replication_connections; entry != NULL; entry = entry->next)
            {
                if (entry->id == (uint64) id)
                    return entry;
            }

            ereport(ERROR, (errcode(ERRCODE_CONNECTION_DOES_NOT_EXIST),
                errmsg("the replication connection is closed or belongs to another backend")));
            return NULL;
        }

        /* PostgreSQL's dynamic loader searches libpqwalreceiver and the libraries it depends on; on Windows a module's
         * exports exclude its dependencies, so libpq is found by name. */
        static void *
        ankus_libpq_function(const char *name)
        {
        #ifdef WIN32
            HMODULE library = GetModuleHandleA("libpq.dll");
            void *function = library != NULL ? (void *) GetProcAddress(library, name) : NULL;
        #else
            void *function = (void *) load_external_function("libpqwalreceiver", name, false, NULL);
        #endif
            if (function == NULL)
                ereport(ERROR, (errcode(ERRCODE_UNDEFINED_FUNCTION),
                    errmsg("could not find the libpq function \"%s\" that libpqwalreceiver uses", name)));
            return function;
        }

        static void
        ankus_libpq_load(void)
        {
            if (ankus_libpq_loaded)
                return;
            if (WalReceiverFunctions == NULL)
                load_file("libpqwalreceiver", false);
            ankus_libpq.connect_start = (AnkusLibpqConnection *(*)(const char *const *, const char *const *, int)) ankus_libpq_function("PQconnectStartParams");
            ankus_libpq.connect_poll = (int (*)(AnkusLibpqConnection *)) ankus_libpq_function("PQconnectPoll");
            ankus_libpq.status = (int (*)(const AnkusLibpqConnection *)) ankus_libpq_function("PQstatus");
            ankus_libpq.socket_of = (int (*)(const AnkusLibpqConnection *)) ankus_libpq_function("PQsocket");
            ankus_libpq.error_message = (char *(*)(const AnkusLibpqConnection *)) ankus_libpq_function("PQerrorMessage");
            ankus_libpq.port = (char *(*)(const AnkusLibpqConnection *)) ankus_libpq_function("PQport");
            ankus_libpq.finish = (void (*)(AnkusLibpqConnection *)) ankus_libpq_function("PQfinish");
            ankus_libpq.conninfo_parse = (AnkusLibpqOption *(*)(const char *, char **)) ankus_libpq_function("PQconninfoParse");
            ankus_libpq.conninfo = (AnkusLibpqOption *(*)(AnkusLibpqConnection *)) ankus_libpq_function("PQconninfo");
            ankus_libpq.conninfo_free = (void (*)(AnkusLibpqOption *)) ankus_libpq_function("PQconninfoFree");
            ankus_libpq.free_memory = (void (*)(void *)) ankus_libpq_function("PQfreemem");
            ankus_libpq.library_version = (int (*)(void)) ankus_libpq_function("PQlibVersion");
            ankus_libpq.server_version = (int (*)(const AnkusLibpqConnection *)) ankus_libpq_function("PQserverVersion");
            ankus_libpq.set_nonblocking = (int (*)(AnkusLibpqConnection *, int)) ankus_libpq_function("PQsetnonblocking");
            ankus_libpq.send_query = (int (*)(AnkusLibpqConnection *, const char *)) ankus_libpq_function("PQsendQuery");
            ankus_libpq.send_query_params = (int (*)(AnkusLibpqConnection *, const char *, int, const Oid *, const char *const *,
                const int *, const int *, int)) ankus_libpq_function("PQsendQueryParams");
            ankus_libpq.flush = (int (*)(AnkusLibpqConnection *)) ankus_libpq_function("PQflush");
            ankus_libpq.is_busy = (int (*)(AnkusLibpqConnection *)) ankus_libpq_function("PQisBusy");
            ankus_libpq.consume_input = (int (*)(AnkusLibpqConnection *)) ankus_libpq_function("PQconsumeInput");
            ankus_libpq.get_result = (AnkusLibpqResult *(*)(AnkusLibpqConnection *)) ankus_libpq_function("PQgetResult");
            ankus_libpq.result_status = (int (*)(const AnkusLibpqResult *)) ankus_libpq_function("PQresultStatus");
            ankus_libpq.result_error_field = (char *(*)(const AnkusLibpqResult *, int)) ankus_libpq_function("PQresultErrorField");
            ankus_libpq.result_error_message = (char *(*)(const AnkusLibpqResult *)) ankus_libpq_function("PQresultErrorMessage");
            ankus_libpq.clear = (void (*)(AnkusLibpqResult *)) ankus_libpq_function("PQclear");
            ankus_libpq.field_count = (int (*)(const AnkusLibpqResult *)) ankus_libpq_function("PQnfields");
            ankus_libpq.tuple_count = (int (*)(const AnkusLibpqResult *)) ankus_libpq_function("PQntuples");
            ankus_libpq.value = (char *(*)(const AnkusLibpqResult *, int, int)) ankus_libpq_function("PQgetvalue");
            ankus_libpq.value_length = (int (*)(const AnkusLibpqResult *, int, int)) ankus_libpq_function("PQgetlength");
            ankus_libpq.value_is_null = (int (*)(const AnkusLibpqResult *, int, int)) ankus_libpq_function("PQgetisnull");
            ankus_libpq.command_status = (char *(*)(AnkusLibpqResult *)) ankus_libpq_function("PQcmdStatus");
            ankus_libpq.put_copy_data = (int (*)(AnkusLibpqConnection *, const char *, int)) ankus_libpq_function("PQputCopyData");
            ankus_libpq.put_copy_end = (int (*)(AnkusLibpqConnection *, const char *)) ankus_libpq_function("PQputCopyEnd");
            ankus_libpq.get_copy_data = (int (*)(AnkusLibpqConnection *, char **, int)) ankus_libpq_function("PQgetCopyData");
            ankus_libpq.set_notice_receiver = (AnkusLibpqNoticeReceiver (*)(AnkusLibpqConnection *, AnkusLibpqNoticeReceiver, void *))
                ankus_libpq_function("PQsetNoticeReceiver");
            ankus_libpq_loaded = true;
        }

        /* Minor releases with the fix for CVE-2026-14661 check each option a connection string sets against the
         * backend's safelist, as libpqrcv_connect does for every connection it makes for an extension. Older minor
         * releases lack the safelist. */
        typedef bool (*AnkusProxyOptionCheck)(const char *);

        static AnkusProxyOptionCheck
        ankus_replication_proxy_check(void)
        {
            static bool resolved = false;
            static AnkusProxyOptionCheck check = NULL;
            if (!resolved)
            {
        #ifdef WIN32
                check = (AnkusProxyOptionCheck) (void *) GetProcAddress(GetModuleHandle(NULL), "libpqsrv_is_valid_proxy_option");
        #else
                void *program = dlopen(NULL, RTLD_NOW);
                if (program != NULL)
                {
                    check = (AnkusProxyOptionCheck) dlsym(program, "libpqsrv_is_valid_proxy_option");
                    dlclose(program);
                }
        #endif
                resolved = true;
            }

            return check;
        }

        /* Text crosses the boundary as UTF-8; the connection's client encoding is the database encoding. */
        static char *
        ankus_replication_server_text(intptr_t text)
        {
            const char *utf8 = (const char *) text;
            if (utf8 == NULL)
                ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE), errmsg("replication text is missing")));
            return pg_any_to_server(utf8, strlen(utf8), PG_UTF8);
        }

        static void
        ankus_replication_send_text(StringInfo buffer, const char *text, int length)
        {
            char *utf8;
            if (text == NULL)
            {
                pq_sendint32(buffer, -1);
                return;
            }

            utf8 = pg_server_to_any(text, length, PG_UTF8);
            if (utf8 != text)
                length = (int) strlen(utf8);
            pq_sendint32(buffer, length);
            pq_sendbytes(buffer, utf8, length);
            if (utf8 != text)
                pfree(utf8);
        }

        /* Messages come from libpq and the server in the database encoding; one that isn't valid there, or a SQL_ASCII
         * database's bytes, cross as ASCII so reporting a failure cannot fail. */
        static void
        ankus_replication_send_message(StringInfo buffer, const char *text)
        {
            int length;
            if (text == NULL)
            {
                pq_sendint32(buffer, -1);
                return;
            }

            length = (int) strlen(text);
            if (GetDatabaseEncoding() != PG_SQL_ASCII && pg_verifymbstr(text, length, true))
            {
                ankus_replication_send_text(buffer, text, length);
                return;
            }

            pq_sendint32(buffer, length);
            for (int index = 0; index < length; index++)
                pq_sendbyte(buffer, IS_HIGHBIT_SET(text[index]) ? '?' : text[index]);
        }

        static char *
        ankus_replication_chomp(const char *message)
        {
            return message != NULL ? pchomp(message) : pstrdup("unknown error");
        }

        static bool
        ankus_replication_stopping(void)
        {
            return ankus_worker_active && (ShutdownRequestPending || ankus_worker_term);
        }

        static TimestampTz
        ankus_replication_deadline(intptr_t milliseconds)
        {
            if (milliseconds < -1 || milliseconds == 0 || milliseconds > INT_MAX)
                ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE), errmsg("invalid replication timeout")));
            return milliseconds > 0 ? TimestampTzPlusMilliseconds(GetCurrentTimestamp(), (int64) milliseconds) : 0;
        }

        /* Waits for the socket events in io, processing interrupts first, so a cancel, statement_timeout or a
         * backend's termination raises its error here. Returns the events, or reports that the deadline passed or that
         * a background worker was asked to stop. */
        static int
        ankus_replication_wait(AnkusLibpqConnection *connection, int io, TimestampTz deadline, uint32 wait_event)
        {
            for (;;)
            {
                pgsocket descriptor = (pgsocket) ankus_libpq.socket_of(connection);
                long timeout = -1;
                int events;
                CHECK_FOR_INTERRUPTS();
                if (ankus_replication_stopping())
                    return ANKUS_REPLICATION_STOPPED;
                if (deadline != 0)
                {
                    timeout = TimestampDifferenceMilliseconds(GetCurrentTimestamp(), deadline);
                    if (timeout <= 0)
                        return ANKUS_REPLICATION_TIMED_OUT;
                }

                if (descriptor == PGINVALID_SOCKET)
                    return ANKUS_REPLICATION_FAILED;
                events = WaitLatchOrSocket(MyLatch, WL_LATCH_SET | WL_EXIT_ON_PM_DEATH | io | (deadline != 0 ? WL_TIMEOUT : 0),
                    descriptor, timeout, wait_event);
                if ((events & WL_LATCH_SET) != 0)
                    ResetLatch(MyLatch);
                if ((events & io) != 0)
                    return events & io;
            }
        }

        /* Sends what libpq has queued, reading input meanwhile so a server that is writing to this backend cannot
         * stall it, as libpq's documentation asks of nonblocking connections. */
        static int
        ankus_replication_flush(AnkusLibpqConnection *connection, TimestampTz deadline, uint32 wait_event)
        {
            for (;;)
            {
                int events;
                int pending = ankus_libpq.flush(connection);
                if (pending == 0)
                    return 0;
                if (pending < 0)
                    return ANKUS_REPLICATION_FAILED;
                events = ankus_replication_wait(connection, WL_SOCKET_READABLE | WL_SOCKET_WRITEABLE, deadline, wait_event);
                if (events < 0)
                    return events;
                if ((events & WL_SOCKET_READABLE) != 0 && ankus_libpq.consume_input(connection) == 0)
                    return ANKUS_REPLICATION_FAILED;
            }
        }

        static void
        ankus_replication_release(AnkusLibpqResult **result)
        {
            if (*result != NULL)
            {
                ankus_libpq.clear(*result);
                *result = NULL;
            }
        }

        /* Frees the connection's results. A copy's error stays until the end of its results reports it, also through a
         * command that libpq refuses meanwhile. */
        static void
        ankus_replication_clear(AnkusReplicationConnection *entry)
        {
            if (entry->ending == 0)
                ankus_replication_release(&entry->held);
            ankus_replication_release(&entry->result);
        }

        /* Collects input until libpq has the command's next result without blocking, then takes it into
         * entry->result, as libpqsrv_get_result does; NULL follows a command's last result. */
        static int
        ankus_replication_next_result(AnkusReplicationConnection *entry, TimestampTz deadline, uint32 wait_event)
        {
            ankus_replication_release(&entry->result);
            while (ankus_libpq.is_busy(entry->connection))
            {
                int events = ankus_replication_wait(entry->connection, WL_SOCKET_READABLE, deadline, wait_event);
                /* On failure libpq's next result reports the error. */
                if (events == ANKUS_REPLICATION_FAILED)
                    break;
                if (events < 0)
                    return events;
                if (ankus_libpq.consume_input(entry->connection) == 0)
                    break;
            }

            entry->result = ankus_libpq.get_result(entry->connection);
            return 0;
        }

        /* Keeps a command's last result in entry->result, stopping at a copy, as libpqsrv_get_result_last does. Each
         * result waits in entry->held while the next one arrives, so the connection's close frees it when a cancel,
         * statement_timeout or termination raises its error in that wait. */
        static int
        ankus_replication_last_result(AnkusReplicationConnection *entry, TimestampTz deadline, uint32 wait_event)
        {
            for (;;)
            {
                int state = ankus_replication_next_result(entry, deadline, wait_event);
                int status;
                if (state < 0)
                {
                    ankus_replication_release(&entry->held);
                    return state;
                }

                if (entry->result == NULL)
                {
                    entry->result = entry->held;
                    entry->held = NULL;
                    return 0;
                }

                ankus_replication_release(&entry->held);
                status = ankus_libpq.result_status(entry->result);
                if (status == ANKUS_PGRES_COPY_IN || status == ANKUS_PGRES_COPY_OUT || status == ANKUS_PGRES_COPY_BOTH ||
                    ankus_libpq.status(entry->connection) == ANKUS_PQ_CONNECTION_BAD)
                    return 0;
                entry->held = entry->result;
                entry->result = NULL;
            }
        }

        /* Closes the libpq connection and, from PostgreSQL 18, returns the file descriptor it reserved, as
         * libpqsrv_disconnect does. Raises no errors, so failure paths can call it. */
        static void
        ankus_replication_finish(AnkusLibpqConnection *connection)
        {
            if (connection == NULL)
                return;
        #if PG_VERSION_NUM >= 180000
            ReleaseExternalFD();
        #endif
            ankus_libpq.finish(connection);
        }

        static void
        ankus_replication_disconnect(AnkusReplicationConnection *entry)
        {
            if (entry->received != NULL)
            {
                ankus_libpq.free_memory(entry->received);
                entry->received = NULL;
            }

            entry->ending = 0;
            ankus_replication_clear(entry);
            ankus_replication_finish(entry->connection);
            entry->connection = NULL;
            entry->copy = 0;
        }

        /* Records a failure that ends the connection: a timeout, a worker's stop, or a local failure with libpq's
         * message after the action that failed. */
        static void
        ankus_replication_lose(AnkusReplicationConnection *entry, AnkusReplicationFailure *failure, int state,
            const char *sqlstate, const char *action)
        {
            memset(failure, 0, sizeof(*failure));
            failure->outcome = state == ANKUS_REPLICATION_TIMED_OUT ? ANKUS_OUTCOME_TIMED_OUT :
                state == ANKUS_REPLICATION_STOPPED ? ANKUS_OUTCOME_STOPPED : ANKUS_OUTCOME_FAILED;
            if (failure->outcome == ANKUS_OUTCOME_FAILED)
            {
                failure->sqlstate = sqlstate;
                failure->message = psprintf("%s: %s", action != NULL ? action : "the connection failed",
                    entry->connection != NULL ? pchomp(ankus_libpq.error_message(entry->connection)) : "connection closed");
            }

            ankus_replication_disconnect(entry);
        }

        /* Records a command's failure on the server, or libpq's own message when it has no SQLSTATE, as libpqrcv_exec
         * reports one. The connection stays open. */
        static void
        ankus_replication_remote(AnkusReplicationConnection *entry, AnkusReplicationFailure *failure, const char *message)
        {
            AnkusLibpqResult *result = entry->result;
            memset(failure, 0, sizeof(*failure));
            failure->outcome = ANKUS_OUTCOME_REMOTE;
            if (message != NULL)
            {
                failure->message = pstrdup(message);
                return;
            }

            if (result != NULL)
            {
                const char *sqlstate = ankus_libpq.result_error_field(result, PG_DIAG_SQLSTATE);
                const char *primary = ankus_libpq.result_error_field(result, PG_DIAG_MESSAGE_PRIMARY);
                const char *detail = ankus_libpq.result_error_field(result, PG_DIAG_MESSAGE_DETAIL);
                const char *hint = ankus_libpq.result_error_field(result, PG_DIAG_MESSAGE_HINT);
                const char *context = ankus_libpq.result_error_field(result, PG_DIAG_CONTEXT);
                failure->sqlstate = sqlstate != NULL ? pstrdup(sqlstate) : NULL;
                failure->message = primary != NULL ? pstrdup(primary) : ankus_replication_chomp(ankus_libpq.result_error_message(result));
                failure->detail = detail != NULL ? pstrdup(detail) : NULL;
                failure->hint = hint != NULL ? pstrdup(hint) : NULL;
                failure->context = context != NULL ? pstrdup(context) : NULL;
                return;
            }

            failure->message = ankus_replication_chomp(ankus_libpq.error_message(entry->connection));
        }

        static void
        ankus_replication_send_failure(StringInfo buffer, const AnkusReplicationFailure *failure)
        {
            pq_sendint32(buffer, failure->outcome);
            if (failure->outcome != ANKUS_OUTCOME_REMOTE && failure->outcome != ANKUS_OUTCOME_FAILED)
                return;
            ankus_replication_send_message(buffer, failure->sqlstate);
            ankus_replication_send_message(buffer, failure->message);
            ankus_replication_send_message(buffer, failure->detail);
            ankus_replication_send_message(buffer, failure->hint);
            ankus_replication_send_message(buffer, failure->context);
        }

        /* Everything a call allocates goes to the connection's scratch context, which the next call resets: outside a
         * transaction the current context lasts as long as the worker. */
        static void
        ankus_replication_scratch(AnkusReplicationConnection *entry)
        {
            MemoryContextReset(entry->scratch);
            MemoryContextSwitchTo(entry->scratch);
        }

        static void
        ankus_replication_begin(AnkusReplicationConnection *entry, StringInfo buffer)
        {
            ankus_replication_scratch(entry);
            initStringInfo(buffer);
        }

        static void
        ankus_replication_return(StringInfo buffer, AnkusMemoryResult *result)
        {
            result->data = (intptr_t) buffer->data;
            result->length = (uintptr_t) buffer->len;
        }

        /* Writes a result's rows: its width and row count, then each value's length and bytes, -1 for NULL. */
        static void
        ankus_replication_send_tuples(StringInfo buffer, const AnkusLibpqResult *result, bool binary)
        {
            int width = ankus_libpq.field_count(result);
            int rows = ankus_libpq.tuple_count(result);
            pq_sendint32(buffer, ANKUS_OUTCOME_TUPLES);
            pq_sendint32(buffer, width);
            pq_sendint32(buffer, rows);
            for (int row = 0; row < rows; row++)
            {
                for (int column = 0; column < width; column++)
                {
                    const char *value = ankus_libpq.value(result, row, column);
                    int length = ankus_libpq.value_length(result, row, column);
                    if (ankus_libpq.value_is_null(result, row, column))
                        pq_sendint32(buffer, -1);
                    else if (binary)
                    {
                        pq_sendint32(buffer, length);
                        pq_sendbytes(buffer, value, length);
                    }
                    else
                    {
                        /* A text column's input function checked its encoding before; the server sent it in this
                         * database's encoding, so a value that isn't valid there is an error. */
                        (void) pg_verifymbstr(value, length, false);
                        ankus_replication_send_text(buffer, value, length);
                    }
                }
            }
        }

        /* Writes a command's outcome as libpqrcv_exec maps its last result: rows, a copy, a completed command with its
         * tag, or a failure. */
        static void
        ankus_replication_send_outcome(AnkusReplicationConnection *entry, StringInfo buffer, bool binary)
        {
            AnkusLibpqResult *result = entry->result;
            AnkusReplicationFailure failure;
            int status = result != NULL ? ankus_libpq.result_status(result) : ANKUS_PGRES_FATAL_ERROR;
            switch (status)
            {
                case ANKUS_PGRES_TUPLES_OK:
                case ANKUS_PGRES_SINGLE_TUPLE:
                case ANKUS_PGRES_TUPLES_CHUNK:
                    ankus_replication_send_tuples(buffer, result, binary);
                    break;
                case ANKUS_PGRES_COPY_IN:
                    entry->copy = ANKUS_OUTCOME_COPY_IN;
                    pq_sendint32(buffer, entry->copy);
                    break;
                case ANKUS_PGRES_COPY_OUT:
                    entry->copy = ANKUS_OUTCOME_COPY_OUT;
                    pq_sendint32(buffer, entry->copy);
                    break;
                case ANKUS_PGRES_COPY_BOTH:
                    entry->copy = ANKUS_OUTCOME_COPY_BOTH;
                    pq_sendint32(buffer, entry->copy);
                    break;
                case ANKUS_PGRES_COMMAND_OK:
                    pq_sendint32(buffer, ANKUS_OUTCOME_COMMAND);
                    ankus_replication_send_message(buffer, ankus_libpq.command_status(result));
                    break;
                case ANKUS_PGRES_EMPTY_QUERY:
                    ankus_replication_remote(entry, &failure, "empty query");
                    ankus_replication_send_failure(buffer, &failure);
                    break;
                case ANKUS_PGRES_PIPELINE_SYNC:
                case ANKUS_PGRES_PIPELINE_ABORTED:
                    ankus_replication_remote(entry, &failure, "unexpected pipeline mode");
                    ankus_replication_send_failure(buffer, &failure);
                    break;
                default:
                    ankus_replication_remote(entry, &failure, NULL);
                    ankus_replication_send_failure(buffer, &failure);
                    break;
            }

            ankus_replication_clear(entry);
        }

        /* Sends a command and waits for its last result, as libpqsrv_exec does, with a deadline and a worker's stop.
         * A command libpq cannot send leaves no result, and its error is libpq's message. */
        static int
        ankus_replication_run(AnkusReplicationConnection *entry, const char *command, int count, const Oid *types,
            const char *const *values, const int *lengths, const int *formats, int format, bool extended, TimestampTz deadline)
        {
            int sent;
            int state;
            ankus_replication_clear(entry);
            sent = extended
                ? ankus_libpq.send_query_params(entry->connection, command, count, types, values, lengths, formats, format)
                : ankus_libpq.send_query(entry->connection, command);
            if (!sent)
                return 0;
            state = ankus_replication_flush(entry->connection, deadline, WAIT_EVENT_LIBPQWALRECEIVER_RECEIVE);
            if (state == ANKUS_REPLICATION_FAILED)
                return 0;
            if (state < 0)
                return state;
            return ankus_replication_last_result(entry, deadline, WAIT_EVENT_LIBPQWALRECEIVER_RECEIVE);
        }

        #if PG_VERSION_NUM >= 190000
        /* PostgreSQL 19's libpqsrv_notice_receiver: messages from the server go to the log, without the local
         * statement and context. */
        static void
        ankus_replication_notice(void *argument, const AnkusLibpqResult *result)
        {
            const char *message = ankus_libpq.result_error_message(result);
            int length = (int) strlen(message);
            if (length > 0 && message[length - 1] == '\n')
                length--;
            ereport(LOG, errmsg_internal("%s: %.*s", (const char *) argument, length, message), errhidestmt(true),
                errhidecontext(true));
        }
        #endif

        static const char *
        ankus_replication_option(const AnkusLibpqOption *options, const char *keyword)
        {
            const char *value = NULL;
            for (const AnkusLibpqOption *option = options; option != NULL && option->keyword != NULL; option++)
            {
                if (strcmp(option->keyword, keyword) == 0)
                    value = option->val;
            }

            return value;
        }

        static void
        ankus_replication_append_option(StringInfo text, const char *keyword, const char *value)
        {
            appendStringInfo(text, "%s='", keyword);
            for (const char *character = value; *character != '\0'; character++)
            {
                if (*character == '\\' || *character == '\'')
                    appendStringInfoChar(text, '\\');
                appendStringInfoChar(text, *character);
            }

            appendStringInfoString(text, "' ");
        }

        /* libpq's parse_comma_separated_list: elements are taken verbatim. */
        static List *
        ankus_replication_split(const char *text)
        {
            List *elements = NIL;
            const char *start = text;
            for (;;)
            {
                const char *end = strchr(start, ',');
                if (end == NULL)
                {
                    elements = lappend(elements, pstrdup(start));
                    return elements;
                }

                elements = lappend(elements, pnstrdup(start, end - start));
                start = end + 1;
            }
        }

        static uint64
        ankus_replication_random(uint64 bound)
        {
            uint64 value = 0;
            if (!pg_strong_random(&value, sizeof(value)))
                return 0;
            return value % (bound + 1);
        }

        /* Lists the hosts libpq would try, in its order, as libpq's connectOptions2 splits the host, hostaddr and port
         * lists. Returns NULL when the lists don't match, which libpq then reports. */
        static AnkusReplicationAttempt *
        ankus_replication_hosts(const char *host, const char *hostaddr, const char *port, bool shuffle, int *count)
        {
            List *hosts = host != NULL && host[0] != '\0' ? ankus_replication_split(host) : NIL;
            List *addresses = hostaddr != NULL && hostaddr[0] != '\0' ? ankus_replication_split(hostaddr) : NIL;
            List *ports = port != NULL && port[0] != '\0' ? ankus_replication_split(port) : NIL;
            int slots = addresses != NIL ? list_length(addresses) : hosts != NIL ? list_length(hosts) : 1;
            AnkusReplicationAttempt *entries = palloc(sizeof(AnkusReplicationAttempt) * slots);
            if ((hosts != NIL && list_length(hosts) != slots) ||
                (ports != NIL && list_length(ports) != 1 && list_length(ports) != slots))
                return NULL;
            for (int slot = 0; slot < slots; slot++)
            {
                char *name = hosts != NIL ? (char *) list_nth(hosts, slot) : "";
                char *address = addresses != NIL ? (char *) list_nth(addresses, slot) : "";
                entries[slot].host = name[0] != '\0' || address[0] != '\0' ? name :
                    DEFAULT_PGSOCKET_DIR[0] != '\0' ? DEFAULT_PGSOCKET_DIR : "localhost";
                entries[slot].hostaddr = address;
                entries[slot].port = ports == NIL ? "" : (char *) list_nth(ports, list_length(ports) == 1 ? 0 : slot);
            }

            /* load_balance_hosts=random shuffles the hosts, then each host's addresses, inside out. */
            for (int slot = 1; shuffle && slot < slots; slot++)
            {
                int other = (int) ankus_replication_random((uint64) slot);
                AnkusReplicationAttempt moved = entries[other];
                entries[other] = entries[slot];
                entries[slot] = moved;
            }

            *count = slots;
            return entries;
        }

        /* Whether libpq takes the port as a number from 1 to 65535, as pqParseIntParam and PQconnectPoll read it. */
        static bool
        ankus_replication_port_valid(const char *port)
        {
            char *end;
            long value;
            if (port[0] == '\0')
                return true;
            errno = 0;
            value = strtol(port, &end, 10);
            while (*end != '\0' && isspace((unsigned char) *end))
                end++;
            return end != port && *end == '\0' && errno == 0 && value >= 1 && value <= 65535;
        }

        /* Lists the addresses to try for one host when its turn comes, as PQconnectPoll resolves each host only then,
         * so every address gets its own connect_timeout as libpq's synchronous connect gives it. A host name lookup
         * blocks, so interrupts and a worker's stop are checked first; a hostaddr, a socket path or a port libpq will
         * reject needs no lookup. A failed lookup adds libpq's message to errors and lists nothing. */
        static AnkusReplicationAttempt *
        ankus_replication_addresses(const AnkusReplicationAttempt *host, bool shuffle, int *count, StringInfo errors)
        {
            AnkusReplicationAttempt *attempts;
            struct addrinfo hints;
            struct addrinfo *resolved = NULL;
            char *numeric;
            int found = 0;
            int status;
            *count = 0;
            if (host->hostaddr[0] != '\0' || is_absolute_path(host->host) || host->host[0] == '@' ||
                !ankus_replication_port_valid(host->port))
            {
                attempts = palloc(sizeof(AnkusReplicationAttempt));
                attempts[0] = *host;
                *count = 1;
                return attempts;
            }

            CHECK_FOR_INTERRUPTS();
            if (ankus_replication_stopping())
                return NULL;
            memset(&hints, 0, sizeof(hints));
            hints.ai_socktype = SOCK_STREAM;
            hints.ai_family = AF_UNSPEC;
            status = getaddrinfo(host->host, NULL, &hints, &resolved);
            if (status != 0 || resolved == NULL)
            {
                appendStringInfo(errors, "could not translate host name \"%s\" to address: %s\n", host->host, gai_strerror(status));
                return palloc(sizeof(AnkusReplicationAttempt));
            }

            for (struct addrinfo *candidate = resolved; candidate != NULL; candidate = candidate->ai_next)
                found++;
            /* One allocation that can't raise an error holds the list and each numeric address, so nothing between the
             * lookup and freeaddrinfo raises one. */
            attempts = palloc_extended((sizeof(AnkusReplicationAttempt) + NI_MAXHOST) * found, MCXT_ALLOC_NO_OOM);
            if (attempts == NULL)
            {
                freeaddrinfo(resolved);
                ereport(ERROR, (errcode(ERRCODE_OUT_OF_MEMORY), errmsg("out of memory")));
            }

            numeric = (char *) (attempts + found);
            for (struct addrinfo *candidate = resolved; candidate != NULL; candidate = candidate->ai_next)
            {
                if (getnameinfo(candidate->ai_addr, (int) candidate->ai_addrlen, numeric, NI_MAXHOST, NULL, 0, NI_NUMERICHOST) != 0)
                    continue;
                attempts[*count].host = host->host;
                attempts[*count].hostaddr = numeric;
                attempts[*count].port = host->port;
                (*count)++;
                numeric += NI_MAXHOST;
            }

            freeaddrinfo(resolved);
            for (int index = 1; shuffle && index < *count; index++)
            {
                int other = (int) ankus_replication_random((uint64) index);
                AnkusReplicationAttempt moved = attempts[other];
                attempts[other] = attempts[index];
                attempts[index] = moved;
            }

            return attempts;
        }

        /* Reads connect_timeout as libpq's synchronous connect does with pqParseIntParam, returning its seconds, 0 for
         * none, or -1 when it is not an integer. */
        static int
        ankus_replication_timeout(const char *text)
        {
            char *end;
            long value;
            if (text == NULL)
                return 0;
            errno = 0;
            value = strtol(text, &end, 10);
            if (text == end || errno != 0 || value != (int) value)
                return -1;
            while (*end != '\0' && isspace((unsigned char) *end))
                end++;
            if (*end != '\0')
                return -1;
            /* Rounding could end a wait almost at once, so libpq waits at least two seconds; negative means none. */
            return value > 0 ? Max((int) value, 2) : 0;
        }

        /* Polls one libpq connection attempt as libpqsrv_connect_internal does, until it succeeds or fails, its time
         * runs out or the worker stops. connecting tells whether it failed before the server answered: libpq leaves
         * its starting state only once the connect itself succeeds, and the server's answer always takes another poll. */
        static int
        ankus_replication_poll(AnkusLibpqConnection *connection, TimestampTz deadline, bool *connecting)
        {
            int state = ANKUS_PQ_POLLING_WRITING;
            *connecting = true;
            if (ankus_libpq.status(connection) == ANKUS_PQ_CONNECTION_BAD)
                return ANKUS_REPLICATION_FAILED;
            while (state == ANKUS_PQ_POLLING_READING || state == ANKUS_PQ_POLLING_WRITING)
            {
                int io = state == ANKUS_PQ_POLLING_READING ? WL_SOCKET_READABLE : WL_SOCKET_WRITEABLE;
                int events;
                *connecting = ankus_libpq.status(connection) == ANKUS_PQ_CONNECTION_STARTED;
        #ifdef WIN32
                /* As in libpqrcv_connect, Windows waits for the connect itself while it is in progress. */
                if (state == ANKUS_PQ_POLLING_WRITING && ankus_libpq.status(connection) == ANKUS_PQ_CONNECTION_STARTED)
                    io = WL_SOCKET_CONNECTED;
        #endif
                events = ankus_replication_wait(connection, io, deadline, WAIT_EVENT_LIBPQWALRECEIVER_CONNECT);
                if (events < 0)
                    return events;
                state = ankus_libpq.connect_poll(connection);
            }

            return state == ANKUS_PQ_POLLING_OK ? 0 : ANKUS_REPLICATION_FAILED;
        }

        /* Makes one attempt. A failed or timed-out attempt adds libpq's message to errors, as libpq's synchronous
         * connect accumulates one message per address. With a sentinel, the attempt lists one more host with port 0,
         * which libpq rejects without connecting, so a failure that leaves libpq at that host is one after which
         * PQconnectPoll would go on: to the next address after a failed connect, or to the next host after the
         * server answered, as it does after SQLSTATE 57P03 or a target_session_attrs mismatch. The sentinel's own
         * message is the last line, and is dropped. Any other failure, such as a rejected login, ends the connect. */
        static int
        ankus_replication_try(const char *const *keys, const char *const *values, int seconds, bool sentinel,
            AnkusLibpqConnection **connected, StringInfo errors)
        {
            TimestampTz deadline = seconds > 0 ? TimestampTzPlusMilliseconds(GetCurrentTimestamp(), (int64) seconds * 1000) : 0;
            AnkusLibpqConnection *connection;
            volatile int state = 0;
            bool connecting = true;
        #if PG_VERSION_NUM >= 180000
            if (!AcquireExternalFD())
            {
        #ifndef WIN32
                ereport(ERROR, (errcode(ERRCODE_SQLCLIENT_UNABLE_TO_ESTABLISH_SQLCONNECTION),
                    errmsg("could not establish connection"),
                    errdetail("There are too many open files on the local server."),
                    errhint("Raise the server's \"max_files_per_process\" and/or \"ulimit -n\" limits.")));
        #else
                ereport(ERROR, (errcode(ERRCODE_SQLCLIENT_UNABLE_TO_ESTABLISH_SQLCONNECTION),
                    errmsg("could not establish connection"),
                    errdetail("There are too many open files on the local server."),
                    errhint("Raise the server's \"max_files_per_process\" setting.")));
        #endif
            }
        #endif
            connection = ankus_libpq.connect_start(keys, values, 1);
            if (connection == NULL)
            {
        #if PG_VERSION_NUM >= 180000
                ReleaseExternalFD();
        #endif
                ereport(ERROR, (errcode(ERRCODE_OUT_OF_MEMORY), errmsg("out of memory")));
            }

        #if PG_VERSION_NUM >= 190000
            (void) ankus_libpq.set_notice_receiver(connection, ankus_replication_notice, (void *) "received message via replication");
        #endif
            PG_TRY();
            {
                state = ankus_replication_poll(connection, deadline, &connecting);
            }
            PG_CATCH();
            {
                ankus_replication_finish(connection);
                PG_RE_THROW();
            }
            PG_END_TRY();
            if (state == 0)
            {
                *connected = connection;
                return 0;
            }

            if (state == ANKUS_REPLICATION_FAILED)
            {
                const char *message = ankus_libpq.error_message(connection);
                int length = (int) strlen(message);
                if (sentinel && strcmp(ankus_libpq.port(connection), "0") == 0)
                {
                    if (length > 0)
                        length--;
                    while (length > 0 && message[length - 1] != '\n')
                        length--;
                    state = connecting ? ANKUS_REPLICATION_NEXT_ADDRESS : ANKUS_REPLICATION_NEXT_HOST;
                }

                appendBinaryStringInfo(errors, message, length);
            }
            else if (state == ANKUS_REPLICATION_TIMED_OUT)
            {
                appendStringInfoString(errors, ankus_libpq.error_message(connection));
                appendStringInfoString(errors, "timeout expired\n");
            }

            ankus_replication_finish(connection);
            return state;
        }

        /* Checks the connection string as libpqrcv_connect does before connecting: its syntax from PostgreSQL 16, and
         * each option it sets against the safelist where the backend has one. */
        static bool
        ankus_replication_check(const char *conninfo, AnkusReplicationFailure *failure)
        {
            AnkusProxyOptionCheck check = ankus_replication_proxy_check();
            char *error = NULL;
            AnkusLibpqOption *options = ankus_libpq.conninfo_parse(conninfo, &error);
            memset(failure, 0, sizeof(*failure));
            failure->outcome = ANKUS_OUTCOME_FAILED;
            if (options == NULL)
            {
                char *message = error != NULL ? pchomp(error) : pstrdup("out of memory");
                if (error != NULL)
                    ankus_libpq.free_memory(error);
        #if PG_VERSION_NUM >= 160000
                failure->sqlstate = "42601";
                failure->message = psprintf("invalid connection string syntax: %s", message);
                return false;
        #else
                if (check == NULL)
                    return true;
                failure->sqlstate = "08001";
                failure->message = pstrdup("could not establish connection");
                failure->detail = message;
                return false;
        #endif
            }

            for (const AnkusLibpqOption *option = options; check != NULL && option->keyword != NULL; option++)
            {
                if (option->val != NULL && !check(option->keyword))
                {
                    failure->sqlstate = "42501";
                    failure->message = psprintf("permission denied to set connection option \"%s\"", option->keyword);
                    ankus_libpq.conninfo_free(options);
                    return false;
                }
            }

            ankus_libpq.conninfo_free(options);
            return true;
        }

        /* libpq applies its defaults, environment and service file when it starts a connection, and rejects an
         * invalid sslmode before it resolves or connects anything, so such a start shows the options it would use. */
        static AnkusLibpqOption *
        ankus_replication_effective(const char *conninfo)
        {
            const char *keys[] = { "dbname", "sslmode", NULL };
            const char *values[] = { conninfo, "ankus-effective-options", NULL };
            AnkusLibpqConnection *probe = ankus_libpq.connect_start(keys, values, 1);
            AnkusLibpqOption *options = NULL;
            if (probe == NULL)
                return NULL;
            if (ankus_libpq.status(probe) == ANKUS_PQ_CONNECTION_BAD)
                options = ankus_libpq.conninfo(probe);
            ankus_libpq.finish(probe);
            return options;
        }

        /* Writes the connection string's own options, except those each attempt sets, as a connection string. Returns
         * NULL for a string libpq will reject. Each attempt sets load_balance_hosts itself, since the hosts are
         * already in order. */
        static char *
        ankus_replication_base(const char *conninfo, bool session_attributes)
        {
            StringInfoData base;
            char *error = NULL;
            AnkusLibpqOption *options = ankus_libpq.conninfo_parse(conninfo, &error);
            initStringInfo(&base);
            if (options == NULL)
            {
                if (error != NULL)
                    ankus_libpq.free_memory(error);
                /* libpq takes a string with no "=" and no URI prefix as a database name. */
                if (strchr(conninfo, '=') != NULL || strncmp(conninfo, "postgresql://", 13) == 0 ||
                    strncmp(conninfo, "postgres://", 11) == 0)
                    return NULL;
                ankus_replication_append_option(&base, "dbname", conninfo);
                return base.data;
            }

            for (const AnkusLibpqOption *option = options; option->keyword != NULL; option++)
            {
                if (option->val == NULL || strcmp(option->keyword, "host") == 0 || strcmp(option->keyword, "hostaddr") == 0 ||
                    strcmp(option->keyword, "port") == 0 || strcmp(option->keyword, "load_balance_hosts") == 0 ||
                    (session_attributes && strcmp(option->keyword, "target_session_attrs") == 0))
                    continue;
                ankus_replication_append_option(&base, option->keyword, option->val);
            }

            ankus_libpq.conninfo_free(options);
            return base.data;
        }

        /* Whether PQconnectPoll would go on to another address or host after an attempt. */
        static bool
        ankus_replication_go_on(int state)
        {
            return state == ANKUS_REPLICATION_TIMED_OUT || state == ANKUS_REPLICATION_NEXT_ADDRESS ||
                state == ANKUS_REPLICATION_NEXT_HOST;
        }

        /* Writes one attempt's connection string: the string's own options, the address, the sentinel host that
         * ankus_replication_try looks for, the load_balance_hosts value that keeps the sentinel last, and for
         * prefer-standby the pass's target. */
        static char *
        ankus_replication_target(const char *base, const AnkusReplicationAttempt *attempt, const char *balance,
            const char *session)
        {
            StringInfoData target;
            initStringInfo(&target);
            appendStringInfoString(&target, base);
            ankus_replication_append_option(&target, "host", psprintf("%s,", attempt->host));
            ankus_replication_append_option(&target, "hostaddr", psprintf("%s,", attempt->hostaddr));
            ankus_replication_append_option(&target, "port", psprintf("%s,0", attempt->port));
            if (balance != NULL)
                ankus_replication_append_option(&target, "load_balance_hosts", balance);
            if (session != NULL)
                ankus_replication_append_option(&target, "target_session_attrs", session);
            return target.data;
        }

        static void
        ankus_replication_setup_failed(AnkusReplicationConnection *entry, AnkusReplicationFailure *failure, int state,
            bool ordinary)
        {
            const char *reason = state == ANKUS_REPLICATION_TIMED_OUT ? "timeout expired" :
                pchomp(entry->result != NULL ? ankus_libpq.result_error_message(entry->result) :
                    ankus_libpq.error_message(entry->connection));
            memset(failure, 0, sizeof(*failure));
            failure->outcome = ANKUS_OUTCOME_FAILED;
            failure->sqlstate = "08006";
            failure->message = ordinary ? psprintf("could not configure the connection: %s", reason) :
                psprintf("could not connect for replication: could not clear search path: %s", reason);
            ankus_replication_disconnect(entry);
        }

        static void
        ankus_replication_connect(AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            bool ordinary = request->value == 1;
            AnkusReplicationFailure failure;
            AnkusReplicationConnection *entry;
            AnkusReplicationAttempt *hosts = NULL;
            AnkusLibpqOption *effective;
            AnkusLibpqConnection *connection = NULL;
            StringInfoData errors;
            StringInfoData buffer;
            char *conninfo;
            char *application;
            char *base;
            char *options = NULL;
            const char *attributes;
            const char *balance;
            bool two_passes;
            bool shuffle;
            volatile int seconds = 0;
            int count = 0;
            /* Nothing tried yet, so the connect goes on to the first host. */
            volatile int state = ANKUS_REPLICATION_NEXT_HOST;
            MemoryContext caller = CurrentMemoryContext;
            if (ankus_replication_connecting == NULL)
                ankus_replication_connecting = AllocSetContextCreate(TopMemoryContext, "Ankus replication connect", ALLOCSET_SMALL_SIZES);
            MemoryContextReset(ankus_replication_connecting);
            MemoryContextSwitchTo(ankus_replication_connecting);
            initStringInfo(&buffer);
            initStringInfo(&errors);
            ankus_libpq_load();
            conninfo = ankus_replication_server_text(request->pointer);
            application = ankus_replication_server_text(request->data);
            if (!ankus_replication_check(conninfo, &failure))
                goto failed;
            if (!ordinary && PG_VERSION_NUM >= 150000)
            {
                /* libpqrcv_connect keeps the connection string's own options and adds settings that make the
                 * publisher's output unambiguous. */
                char *error = NULL;
                AnkusLibpqOption *parsed = ankus_libpq.conninfo_parse(conninfo, &error);
                const char *option = NULL;
                if (parsed == NULL)
                {
                    memset(&failure, 0, sizeof(failure));
                    failure.outcome = ANKUS_OUTCOME_FAILED;
                    failure.sqlstate = "42601";
                    failure.message = psprintf("invalid connection string syntax: %s", error != NULL ? pchomp(error) : "out of memory");
                    if (error != NULL)
                        ankus_libpq.free_memory(error);
                    goto failed;
                }

                for (const AnkusLibpqOption *candidate = parsed; candidate != NULL && candidate->keyword != NULL; candidate++)
                {
                    if (strcmp(candidate->keyword, "options") == 0 && candidate->val != NULL && candidate->val[0] != '\0')
                        option = candidate->val;
                }

                options = psprintf("%s -c datestyle=ISO -c intervalstyle=postgres -c extra_float_digits=3", option != NULL ? option : "");
                ankus_libpq.conninfo_free(parsed);
            }

            effective = ankus_replication_effective(conninfo);
            seconds = ankus_replication_timeout(ankus_replication_option(effective, "connect_timeout"));
            if (seconds < 0)
            {
                memset(&failure, 0, sizeof(failure));
                failure.outcome = ANKUS_OUTCOME_FAILED;
                failure.sqlstate = "08006";
                failure.message = psprintf(ordinary ? "could not connect to the server: %s" : "could not connect for replication: %s",
                    psprintf("invalid integer value \"%s\" for connection option \"%s\"",
                        ankus_replication_option(effective, "connect_timeout"), "connect_timeout"));
                if (effective != NULL)
                    ankus_libpq.conninfo_free(effective);
                goto failed;
            }

            attributes = ankus_replication_option(effective, "target_session_attrs");
            /* libpq 14 and later try every host for a standby, then every host for any server. */
            two_passes = attributes != NULL && strcmp(attributes, "prefer-standby") == 0 && ankus_libpq.library_version() >= 140000;
            balance = ankus_replication_option(effective, "load_balance_hosts");
            shuffle = balance != NULL && strcmp(balance, "random") == 0;
            /* libpq 16 and later read load_balance_hosts, which may also come from a service file; an invalid value
             * stays, so libpq rejects it. */
            if (ankus_libpq.library_version() < 160000)
                balance = NULL;
            else
                balance = balance == NULL || shuffle || strcmp(balance, "disable") == 0 ? "disable" : pstrdup(balance);
            base = effective != NULL ? ankus_replication_base(conninfo, two_passes) : NULL;
            if (base != NULL)
                hosts = ankus_replication_hosts(ankus_replication_option(effective, "host"),
                    ankus_replication_option(effective, "hostaddr"), ankus_replication_option(effective, "port"), shuffle, &count);
            if (effective != NULL)
                ankus_libpq.conninfo_free(effective);
            /* PQconnectPoll's order: each host in turn, each of its addresses, and for prefer-standby a pass for a
             * standby, then one for any server. */
            for (int pass = 0; pass < (hosts != NULL && two_passes ? 2 : 1) && ankus_replication_go_on(state); pass++)
            {
                for (int host = 0; host < (hosts != NULL ? count : 1) && ankus_replication_go_on(state); host++)
                {
                    int addresses = 1;
                    AnkusReplicationAttempt *attempts = hosts != NULL ? ankus_replication_addresses(&hosts[host], shuffle,
                        &addresses, &errors) : NULL;
                    if (hosts != NULL && attempts == NULL)
                    {
                        state = ANKUS_REPLICATION_STOPPED;
                        break;
                    }

                    for (int address = 0; address < addresses; address++)
                    {
                        const char *keys[7];
                        const char *values[7];
                        int key = 0;
                        keys[key] = "dbname";
                        values[key++] = attempts != NULL ?
                            ankus_replication_target(base, &attempts[address], balance, two_passes ? (pass == 0 ? "standby" : "any") : NULL) :
                            conninfo;
                        if (!ordinary)
                        {
                            keys[key] = "replication";
                            values[key++] = "database";
                            keys[key] = "client_encoding";
                            values[key++] = GetDatabaseEncodingName();
                            if (options != NULL)
                            {
                                keys[key] = "options";
                                values[key++] = options;
                            }
                        }

                        keys[key] = "fallback_application_name";
                        values[key++] = application;
                        keys[key] = NULL;
                        values[key] = NULL;
                        state = ankus_replication_try(keys, values, seconds, attempts != NULL, &connection, &errors);
                        /* A failed or timed-out connect goes on to the host's next address; anything else ends its turn. */
                        if (state != ANKUS_REPLICATION_TIMED_OUT && state != ANKUS_REPLICATION_NEXT_ADDRESS)
                            break;
                    }
                }
            }

            if (state == ANKUS_REPLICATION_STOPPED)
            {
                memset(&failure, 0, sizeof(failure));
                failure.outcome = ANKUS_OUTCOME_STOPPED;
                goto failed;
            }

            if (state != 0)
            {
                memset(&failure, 0, sizeof(failure));
                failure.outcome = ANKUS_OUTCOME_FAILED;
                failure.sqlstate = "08006";
                failure.message = psprintf(ordinary ? "could not connect to the server: %s" : "could not connect for replication: %s",
                    errors.len > 0 ? pchomp(errors.data) : "unknown error");
                goto failed;
            }

            if (ankus_replication_next == 0)
            {
                ankus_replication_finish(connection);
                ereport(ERROR, (errcode(ERRCODE_PROGRAM_LIMIT_EXCEEDED), errmsg("replication connection identities are exhausted")));
            }

            entry = MemoryContextAllocZero(TopMemoryContext, sizeof(AnkusReplicationConnection));
            entry->connection = connection;
            PG_TRY();
            {
                TimestampTz deadline = seconds > 0 ? TimestampTzPlusMilliseconds(GetCurrentTimestamp(), (int64) seconds * 1000) : 0;
                /* A logical replication connection asks for its encoding and output settings in its startup packet. An
                 * ordinary connection sets them, and an always-secure search path, before it runs anything else. */
                const char *setup = ordinary ? psprintf("SET search_path = ''; SET client_encoding = '%s'; SET datestyle = 'ISO'; "
                    "SET intervalstyle = 'postgres'; SET extra_float_digits = 3", GetDatabaseEncodingName()) : ALWAYS_SECURE_SEARCH_PATH_SQL;
                int expected = ordinary ? ANKUS_PGRES_COMMAND_OK : ANKUS_PGRES_TUPLES_OK;
                state = ankus_libpq.set_nonblocking(connection, 1) == 0
                    ? ankus_replication_run(entry, setup, 0, NULL, NULL, NULL, NULL, 0, false, deadline)
                    : ANKUS_REPLICATION_FAILED;
                if (state == 0 && (entry->result == NULL || ankus_libpq.result_status(entry->result) != expected))
                    state = ANKUS_REPLICATION_FAILED;
                if (state == ANKUS_REPLICATION_STOPPED)
                {
                    memset(&failure, 0, sizeof(failure));
                    failure.outcome = ANKUS_OUTCOME_STOPPED;
                    ankus_replication_disconnect(entry);
                }
                else if (state != 0)
                    ankus_replication_setup_failed(entry, &failure, state, ordinary);
                ankus_replication_clear(entry);
            }
            PG_CATCH();
            {
                ankus_replication_disconnect(entry);
                pfree(entry);
                PG_RE_THROW();
            }
            PG_END_TRY();
            if (state != 0)
            {
                pfree(entry);
                goto failed;
            }

            entry->id = ankus_replication_next++;
            entry->scratch = AllocSetContextCreate(TopMemoryContext, "Ankus replication connection", ALLOCSET_SMALL_SIZES);
            entry->next = ankus_replication_connections;
            ankus_replication_connections = entry;
            result->context = (intptr_t) entry->id;
            result->value = ankus_libpq.server_version(connection);
            MemoryContextSwitchTo(caller);
            return;

        failed:
            ankus_replication_send_failure(&buffer, &failure);
            ankus_replication_return(&buffer, result);
            result->context = 0;
            MemoryContextSwitchTo(caller);
        }

        /* Reads the parameter block: a count and the result format, then each parameter's type, format and length, -1
         * for NULL, followed by its bytes, which text also ends with a zero byte. */
        static void
        ankus_replication_parameters(AnkusMemoryRequest *request, int *count, Oid **types, const char ***values,
            int **lengths, int **formats, int *format)
        {
            const char *block = (const char *) request->data;
            uintptr_t size = request->length;
            uintptr_t offset = 2 * sizeof(int32);
            int32 header[2];
            if (block == NULL || size < offset)
                goto invalid;
            memcpy(header, block, sizeof(header));
            if (header[0] < 0 || header[0] > 65535 || (header[1] != 0 && header[1] != 1))
                goto invalid;
            *count = header[0];
            *format = header[1];
            *types = palloc0(sizeof(Oid) * Max(*count, 1));
            *values = palloc0(sizeof(char *) * Max(*count, 1));
            *lengths = palloc0(sizeof(int) * Max(*count, 1));
            *formats = palloc0(sizeof(int) * Max(*count, 1));
            for (int index = 0; index < *count; index++)
            {
                uint32 type;
                int32 parameter[2];
                if (size - offset < sizeof(type) + sizeof(parameter))
                    goto invalid;
                memcpy(&type, block + offset, sizeof(type));
                memcpy(parameter, block + offset + sizeof(type), sizeof(parameter));
                offset += sizeof(type) + sizeof(parameter);
                if ((parameter[0] != 0 && parameter[0] != 1) || parameter[1] < -1)
                    goto invalid;
                (*types)[index] = (Oid) type;
                (*formats)[index] = parameter[0];
                if (parameter[1] == -1)
                    continue;
                if (size - offset < (uintptr_t) parameter[1] + (parameter[0] == 0 ? 1 : 0))
                    goto invalid;
                if (parameter[0] == 0)
                {
                    if (block[offset + parameter[1]] != '\0' || strlen(block + offset) != (size_t) parameter[1])
                        goto invalid;
                    (*values)[index] = ankus_replication_server_text((intptr_t) (block + offset));
                    offset += parameter[1] + 1;
                }
                else
                {
                    (*values)[index] = block + offset;
                    (*lengths)[index] = parameter[1];
                    offset += parameter[1];
                }
            }

            if (offset == size)
                return;
        invalid:
            ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE), errmsg("invalid replication parameters")));
        }

        /* Runs one command and writes its outcome to the connection's scratch context. */
        static void
        ankus_replication_command(AnkusReplicationConnection *entry, AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            TimestampTz deadline = ankus_replication_deadline(request->other);
            StringInfoData buffer;
            AnkusReplicationFailure failure;
            Oid *types = NULL;
            const char **values = NULL;
            int *lengths = NULL;
            int *formats = NULL;
            int count = 0;
            int format = 0;
            bool extended = request->data != 0;
            int state;
            char *command;
            if (request->value < 0 || request->value > MaxTupleAttributeNumber)
                ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE), errmsg("invalid replication result column count")));
            ankus_replication_begin(entry, &buffer);
            command = ankus_replication_server_text(request->pointer);
            if (extended)
                ankus_replication_parameters(request, &count, &types, &values, &lengths, &formats, &format);
            state = ankus_replication_run(entry, command, count, types, values, lengths, formats, format, extended, deadline);
            if (state < 0)
            {
                ankus_replication_lose(entry, &failure, state, NULL, NULL);
                ankus_replication_send_failure(&buffer, &failure);
            }
            else
                ankus_replication_send_outcome(entry, &buffer, format == 1);
            ankus_replication_return(&buffer, result);
        }

        /* Takes the results that follow a copy's data as libpqrcv_receive does, as far as libpq has them without
         * waiting: 0 while libpq needs more input, so a later read picks up where this one stopped and a timeout leaves
         * the connection open. Returns ANKUS_REPLICATION_ENDED once the copy is over. A remote error or a failure fills
         * failure and returns ANKUS_REPLICATION_FAILED; a remote error leaves the connection ready for the next
         * command. */
        static int
        ankus_replication_copy_results(AnkusReplicationConnection *entry, AnkusReplicationFailure *failure)
        {
            AnkusLibpqConnection *connection = entry->connection;
            for (;;)
            {
                int status;
                /* A failed read leaves libpq's error as the next result. */
                if (ankus_libpq.is_busy(connection) && ankus_libpq.consume_input(connection) != 0 &&
                    ankus_libpq.is_busy(connection))
                    return 0;
                ankus_replication_release(&entry->result);
                entry->result = ankus_libpq.get_result(connection);
                if (entry->ending == 2)
                {
                    /* A server that closed the connection in order ends the copy; the next call reports it. */
                    if (entry->result != NULL && ankus_libpq.status(connection) != ANKUS_PQ_CONNECTION_BAD)
                    {
                        /* The server's first error is the one reported, as libpqrcv_receive reports it. */
                        if (entry->held != NULL)
                            continue;
                        ankus_replication_clear(entry);
                        ankus_replication_lose(entry, failure, ANKUS_REPLICATION_FAILED, "08P01", "unexpected result after CommandComplete");
                        return ANKUS_REPLICATION_FAILED;
                    }

                    entry->ending = 0;
                    entry->copy = 0;
                    if (entry->held == NULL)
                    {
                        ankus_replication_clear(entry);
                        return ANKUS_REPLICATION_ENDED;
                    }

                    /* The server reported the error and is ready for the next command. */
                    ankus_replication_release(&entry->result);
                    entry->result = entry->held;
                    entry->held = NULL;
                    ankus_replication_remote(entry, failure, NULL);
                    ankus_replication_clear(entry);
                    return ANKUS_REPLICATION_FAILED;
                }

                status = entry->result != NULL ? ankus_libpq.result_status(entry->result) : ANKUS_PGRES_FATAL_ERROR;
                if (status == ANKUS_PGRES_COPY_IN)
                {
                    ankus_replication_clear(entry);
                    entry->ending = 0;
                    entry->copy = ANKUS_COPY_SERVER_ENDED;
                    return ANKUS_REPLICATION_ENDED;
                }

                if (status != ANKUS_PGRES_COMMAND_OK &&
                    (entry->result == NULL || ankus_libpq.result_error_field(entry->result, PG_DIAG_SQLSTATE) == NULL))
                {
                    ankus_replication_clear(entry);
                    ankus_replication_lose(entry, failure, ANKUS_REPLICATION_FAILED, "08P01", "could not receive data from WAL stream");
                    return ANKUS_REPLICATION_FAILED;
                }

                /* The command's results end with libpq's NULL; a server's error waits in entry->held until then. */
                if (status != ANKUS_PGRES_COMMAND_OK)
                {
                    entry->held = entry->result;
                    entry->result = NULL;
                }

                entry->ending = 2;
            }
        }

        /* Waits up to the deadline for the results a read left after the copy's data ended, so a call that ends or
         * writes to the copy reports a server's error that ended it. Returns ANKUS_REPLICATION_ENDED once they are
         * taken, or ANKUS_REPLICATION_FAILED with failure filled; a remote error leaves the connection open, and a
         * timeout, a stop or a lost connection closes it. */
        static int
        ankus_replication_copy_wait(AnkusReplicationConnection *entry, TimestampTz deadline, AnkusReplicationFailure *failure)
        {
            for (;;)
            {
                int state = ankus_replication_copy_results(entry, failure);
                int events;
                if (state != 0)
                    return state;
                events = ankus_replication_wait(entry->connection, WL_SOCKET_READABLE, deadline,
                    WAIT_EVENT_LIBPQWALRECEIVER_RECEIVE);
                /* On a failed wait libpq's next result reports the error. */
                if (events < 0 && events != ANKUS_REPLICATION_FAILED)
                {
                    ankus_replication_lose(entry, failure, events, NULL, NULL);
                    return ANKUS_REPLICATION_FAILED;
                }
            }
        }

        /* Reads the next message of a copy as libpqrcv_receive does, without waiting: its length, 0 when none is
         * complete yet, or ANKUS_REPLICATION_ENDED. A remote error or a failure fills failure and returns
         * ANKUS_REPLICATION_FAILED; a remote error leaves the connection open. */
        static int
        ankus_replication_read(AnkusReplicationConnection *entry, AnkusReplicationFailure *failure)
        {
            AnkusLibpqConnection *connection = entry->connection;
            int length;
            if (entry->received != NULL)
            {
                ankus_libpq.free_memory(entry->received);
                entry->received = NULL;
            }

            if (entry->ending != 0)
                return ankus_replication_copy_results(entry, failure);
            length = ankus_libpq.get_copy_data(connection, &entry->received, 1);
            if (length == 0)
            {
                if (ankus_libpq.consume_input(connection) == 0)
                {
                    ankus_replication_lose(entry, failure, ANKUS_REPLICATION_FAILED, "08006", "could not receive data from WAL stream");
                    return ANKUS_REPLICATION_FAILED;
                }

                length = ankus_libpq.get_copy_data(connection, &entry->received, 1);
                if (length == 0)
                    return 0;
            }

            if (length > 0)
                return length;
            if (length < -1)
            {
                ankus_replication_lose(entry, failure, ANKUS_REPLICATION_FAILED, "08P01", "could not receive data from WAL stream");
                return ANKUS_REPLICATION_FAILED;
            }

            /* The copy's data ended: a completed command, or a streaming copy whose server half ended. */
            entry->ending = 1;
            return ankus_replication_copy_results(entry, failure);
        }

        /* Returns one message, borrowed until the connection's next call, or waits for the socket or the latch.
         * result->value is the message length, 0 when none arrived in time or the latch was set, -1 when the server
         * ended the copy, -2 for a failure, whose outcome result->data holds, and -3 when no copy sends data;
         * result->context is 1 when the latch woke the wait. */
        static void
        ankus_replication_receive(AnkusReplicationConnection *entry, AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            long timeout = (long) request->value;
            TimestampTz deadline = timeout > 0 ? TimestampTzPlusMilliseconds(GetCurrentTimestamp(), timeout) : 0;
            if (request->value < -1 || request->value > INT_MAX)
                ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE), errmsg("invalid replication receive timeout")));
            if (entry->copy != ANKUS_OUTCOME_COPY_OUT && entry->copy != ANKUS_OUTCOME_COPY_BOTH)
            {
                result->value = -3;
                return;
            }

            ankus_replication_scratch(entry);
            for (;;)
            {
                AnkusReplicationFailure failure;
                int length;
                int events;
                long remaining = -1;
                CHECK_FOR_INTERRUPTS();
                length = ankus_replication_read(entry, &failure);
                if (length == ANKUS_REPLICATION_FAILED)
                {
                    StringInfoData buffer;
                    initStringInfo(&buffer);
                    ankus_replication_send_failure(&buffer, &failure);
                    ankus_replication_return(&buffer, result);
                    result->value = -2;
                    return;
                }

                if (length != 0)
                {
                    result->value = length;
                    result->data = length > 0 ? (intptr_t) entry->received : 0;
                    result->length = length > 0 ? (uintptr_t) length : 0;
                    return;
                }

                if (timeout == 0)
                    return;
                if (timeout > 0)
                {
                    remaining = TimestampDifferenceMilliseconds(GetCurrentTimestamp(), deadline);
                    if (remaining <= 0)
                        return;
                }

                events = WaitLatchOrSocket(MyLatch, WL_SOCKET_READABLE | WL_LATCH_SET | WL_EXIT_ON_PM_DEATH |
                    (remaining >= 0 ? WL_TIMEOUT : 0), (pgsocket) ankus_libpq.socket_of(entry->connection), remaining, PG_WAIT_EXTENSION);
                if ((events & WL_LATCH_SET) != 0)
                {
                    ResetLatch(MyLatch);
                    CHECK_FOR_INTERRUPTS();
                    result->context = 1;
                    return;
                }

                if ((events & WL_SOCKET_READABLE) == 0)
                    return;
            }
        }

        /* Queues one copy message and waits until it is sent. result->value is 0 when it was sent, 1 when result->data
         * holds the failure, and 2 when no copy accepts data. */
        static void
        ankus_replication_send(AnkusReplicationConnection *entry, AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            TimestampTz deadline = ankus_replication_deadline(request->value);
            AnkusReplicationFailure failure;
            StringInfoData buffer;
            int state = 0;
            if (request->data == 0 || request->length > (uintptr_t) INT_MAX)
                ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE), errmsg("invalid replication message")));
            if (entry->copy != ANKUS_OUTCOME_COPY_IN && entry->copy != ANKUS_OUTCOME_COPY_BOTH && entry->copy != ANKUS_COPY_SERVER_ENDED)
            {
                result->value = 2;
                return;
            }

            ankus_replication_scratch(entry);
            /* A read that saw the server's half end left the rest of its results: a streaming copy whose server half
             * ended still takes data, and a server's error is reported with the connection open. */
            if (entry->ending != 0)
            {
                if (ankus_replication_copy_wait(entry, deadline, &failure) == ANKUS_REPLICATION_FAILED)
                {
                    initStringInfo(&buffer);
                    ankus_replication_send_failure(&buffer, &failure);
                    ankus_replication_return(&buffer, result);
                    result->value = 1;
                    return;
                }

                if (entry->copy != ANKUS_COPY_SERVER_ENDED)
                {
                    result->value = 2;
                    return;
                }
            }

            for (int attempt = 0; attempt < 2; attempt++)
            {
                int queued = ankus_libpq.put_copy_data(entry->connection, (const char *) request->data, (int) request->length);
                if (queued > 0)
                    break;
                /* A nonblocking connection that could not grow its buffer sends what it has, then tries once more. */
                state = queued < 0 || attempt == 1 ? ANKUS_REPLICATION_FAILED :
                    ankus_replication_flush(entry->connection, deadline, PG_WAIT_EXTENSION);
                if (state < 0)
                    break;
            }

            if (state == 0)
                state = ankus_replication_flush(entry->connection, deadline, PG_WAIT_EXTENSION);
            if (state == 0)
            {
                result->value = 0;
                return;
            }

            initStringInfo(&buffer);
            ankus_replication_lose(entry, &failure, state, "08006", "could not send data to the server");
            ankus_replication_send_failure(&buffer, &failure);
            ankus_replication_return(&buffer, result);
            result->value = 1;
        }

        /* Ends a COPY ... FROM STDIN and writes the command's outcome, whose tag counts the rows, or the server's
         * error. result->value is 2 when no such copy is in progress. */
        static void
        ankus_replication_end_copy(AnkusReplicationConnection *entry, AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            TimestampTz deadline = ankus_replication_deadline(request->value);
            AnkusReplicationFailure failure;
            StringInfoData buffer;
            int state;
            if (entry->copy != ANKUS_OUTCOME_COPY_IN)
            {
                result->value = 2;
                return;
            }

            ankus_replication_begin(entry, &buffer);
            state = ankus_libpq.put_copy_end(entry->connection, NULL) > 0
                ? ankus_replication_flush(entry->connection, deadline, WAIT_EVENT_LIBPQWALRECEIVER_RECEIVE)
                : ANKUS_REPLICATION_FAILED;
            if (state == 0)
            {
                entry->copy = 0;
                state = ankus_replication_last_result(entry, deadline, WAIT_EVENT_LIBPQWALRECEIVER_RECEIVE);
            }

            if (state < 0)
            {
                ankus_replication_lose(entry, &failure, state, "08006", "could not send the end of the copy to the server");
                ankus_replication_send_failure(&buffer, &failure);
            }
            else
                ankus_replication_send_outcome(entry, &buffer, false);
            ankus_replication_return(&buffer, result);
        }

        /* Drains the server's remaining copy messages until its CopyDone, as PQendcopy discards them. */
        static int
        ankus_replication_drain(AnkusReplicationConnection *entry, TimestampTz deadline)
        {
            for (;;)
            {
                char *data = NULL;
                int length = ankus_libpq.get_copy_data(entry->connection, &data, 1);
                if (data != NULL)
                    ankus_libpq.free_memory(data);
                if (length == -1)
                    return 0;
                if (length < -1)
                    return ANKUS_REPLICATION_FAILED;
                if (length == 0)
                {
                    int events = ankus_replication_wait(entry->connection, WL_SOCKET_READABLE, deadline,
                        WAIT_EVENT_LIBPQWALRECEIVER_RECEIVE);
                    if (events < 0)
                        return events;
                    if (ankus_libpq.consume_input(entry->connection) == 0)
                        return ANKUS_REPLICATION_FAILED;
                }
            }
        }

        /* Ends a streaming copy as libpqrcv_endstreaming does. result->value is 0 when it ended, 1 when result->data
         * holds the failure, and 2 when no streaming copy is in progress. */
        static void
        ankus_replication_end_streaming(AnkusReplicationConnection *entry, AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            TimestampTz deadline = ankus_replication_deadline(request->value);
            AnkusReplicationFailure failure;
            StringInfoData buffer;
            const char *action = "could not send end-of-streaming message to primary";
            const char *sqlstate = "08006";
            int state;
            int status;
            if (entry->copy != ANKUS_OUTCOME_COPY_BOTH && entry->copy != ANKUS_COPY_SERVER_ENDED)
            {
                result->value = 2;
                return;
            }

            /* A read that saw the server's half end left the rest of its results. A streaming copy whose server half
             * ended still needs its own end; otherwise the copy is over, and a server's error that ended it is
             * reported with the connection open. */
            if (entry->ending != 0)
            {
                ankus_replication_begin(entry, &buffer);
                if (ankus_replication_copy_wait(entry, deadline, &failure) == ANKUS_REPLICATION_FAILED)
                    goto report;
                if (entry->copy != ANKUS_COPY_SERVER_ENDED)
                {
                    result->value = 0;
                    return;
                }
            }

            if (ankus_libpq.put_copy_end(entry->connection, NULL) <= 0)
            {
                state = ANKUS_REPLICATION_FAILED;
                goto failed;
            }

            state = ankus_replication_flush(entry->connection, deadline, WAIT_EVENT_LIBPQWALRECEIVER_RECEIVE);
            if (state < 0)
                goto failed;
            entry->copy = 0;
            sqlstate = "08P01";
            action = "error reading result of streaming command";
            state = ankus_replication_next_result(entry, deadline, WAIT_EVENT_LIBPQWALRECEIVER_RECEIVE);
            if (state < 0)
                goto failed;
            status = entry->result != NULL ? ankus_libpq.result_status(entry->result) : ANKUS_PGRES_FATAL_ERROR;
            if (status == ANKUS_PGRES_TUPLES_OK)
            {
                /* The next timeline's ID and starting point, which only the walreceiver uses. */
                if (ankus_libpq.field_count(entry->result) < 2 || ankus_libpq.tuple_count(entry->result) != 1)
                {
                    ankus_replication_begin(entry, &buffer);
                    ankus_replication_disconnect(entry);
                    memset(&failure, 0, sizeof(failure));
                    failure.outcome = ANKUS_OUTCOME_FAILED;
                    failure.sqlstate = "08P01";
                    failure.message = pstrdup("unexpected result set after end-of-streaming");
                    goto report;
                }

                state = ankus_replication_next_result(entry, deadline, WAIT_EVENT_LIBPQWALRECEIVER_RECEIVE);
            }
            else if (status == ANKUS_PGRES_COPY_OUT)
            {
                /* The server was still streaming: discard what it sent until its CopyDone, as PQendcopy does, and
                 * check the copy's CommandComplete. */
                action = "error while shutting down streaming COPY";
                sqlstate = "08006";
                state = ankus_replication_drain(entry, deadline);
                if (state == 0)
                    state = ankus_replication_next_result(entry, deadline, WAIT_EVENT_LIBPQWALRECEIVER_RECEIVE);
                if (state == 0 && (entry->result == NULL || ankus_libpq.result_status(entry->result) != ANKUS_PGRES_COMMAND_OK))
                    state = ANKUS_REPLICATION_FAILED;
                if (state < 0)
                    goto failed;
                action = "error reading result of streaming command";
                sqlstate = "08P01";
                state = ankus_replication_next_result(entry, deadline, WAIT_EVENT_LIBPQWALRECEIVER_RECEIVE);
            }

            if (state == 0 && (entry->result == NULL || ankus_libpq.result_status(entry->result) != ANKUS_PGRES_COMMAND_OK))
                state = ANKUS_REPLICATION_FAILED;
            if (state < 0)
                goto failed;
            action = "unexpected result after CommandComplete";
            state = ankus_replication_next_result(entry, deadline, WAIT_EVENT_LIBPQWALRECEIVER_RECEIVE);
            if (state == 0 && entry->result != NULL)
                state = ANKUS_REPLICATION_FAILED;
            if (state < 0)
                goto failed;
            result->value = 0;
            return;

        failed:
            ankus_replication_begin(entry, &buffer);
            ankus_replication_clear(entry);
            ankus_replication_lose(entry, &failure, state, sqlstate, action);
        report:
            ankus_replication_send_failure(&buffer, &failure);
            ankus_replication_return(&buffer, result);
            result->value = 1;
        }

        /* The copy being read; COPY's data source callback takes no argument, and a backend runs one copy at a time. */
        static AnkusReplicationConnection *ankus_replication_copy_source = NULL;
        static char *ankus_replication_copy_pending = NULL;
        static int ankus_replication_copy_pending_length = 0;
        static bool ankus_replication_copy_ended = false;

        /* Mirrors tablesync.c's copy_read_data: hands COPY the stream's bytes, waiting on the socket and latch, and
         * returns fewer than minread bytes only at the end of the stream. */
        static int
        ankus_replication_copy_read(void *output, int minread, int maxread)
        {
            int read = 0;
            while (maxread > 0 && read < minread)
            {
                AnkusReplicationFailure failure;
                int length;
                if (ankus_replication_copy_pending_length > 0)
                {
                    int take = Min(ankus_replication_copy_pending_length, maxread);
                    memcpy((char *) output + read, ankus_replication_copy_pending, take);
                    ankus_replication_copy_pending += take;
                    ankus_replication_copy_pending_length -= take;
                    read += take;
                    maxread -= take;
                    continue;
                }

                if (ankus_replication_copy_ended)
                    break;
                CHECK_FOR_INTERRUPTS();
                length = ankus_replication_read(ankus_replication_copy_source, &failure);
                if (length > 0)
                {
                    ankus_replication_copy_pending = ankus_replication_copy_source->received;
                    ankus_replication_copy_pending_length = length;
                }
                else if (length == ANKUS_REPLICATION_ENDED)
                    ankus_replication_copy_ended = true;
                else if (length == ANKUS_REPLICATION_FAILED)
                {
                    if (failure.outcome == ANKUS_OUTCOME_STOPPED)
                        ereport(ERROR, (errcode(ERRCODE_QUERY_CANCELED),
                            errmsg("canceling the copy because the background worker was asked to stop")));
                    ereport(ERROR, (errcode(ERRCODE_PROTOCOL_VIOLATION),
                        failure.outcome == ANKUS_OUTCOME_REMOTE
                            ? errmsg("could not receive data from WAL stream: %s", failure.message)
                            : errmsg("%s", failure.message),
                        failure.detail != NULL ? errdetail("%s", failure.detail) : 0));
                }
                else
                {
                    int events = ankus_replication_wait(ankus_replication_copy_source->connection, WL_SOCKET_READABLE, 0,
                        PG_WAIT_EXTENSION);
                    if (events == ANKUS_REPLICATION_STOPPED)
                        ereport(ERROR, (errcode(ERRCODE_QUERY_CANCELED),
                            errmsg("canceling the copy because the background worker was asked to stop")));
                }
            }

            return read;
        }

        /* Reads a running COPY ... TO STDOUT into a table. result->context is 1 when no such copy is in progress. */
        static void
        ankus_replication_copy_into(AnkusReplicationConnection *entry, AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            Relation relation;
            ParseState *state;
            List *columns = NIL;
            const char *name = (const char *) request->data;
            bool snapshot;
            char extra;
        #if PG_VERSION_NUM >= 140000
            CopyFromState copy;
        #else
            CopyState copy;
        #endif
            if (entry->copy != ANKUS_OUTCOME_COPY_OUT)
            {
                result->context = 1;
                return;
            }

            if (!IsTransactionState())
                ereport(ERROR, (errcode(ERRCODE_INVALID_TRANSACTION_STATE), errmsg("copying into a table requires a transaction")));
            if (request->value < 0 || request->value > MaxTupleAttributeNumber || (request->value > 0 && name == NULL))
                ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE), errmsg("invalid copy column list")));
            for (intptr_t index = 0; index < request->value; index++)
            {
                columns = lappend(columns, makeString(ankus_replication_server_text((intptr_t) name)));
                name += strlen(name) + 1;
            }

            relation = table_open((Oid) request->other, RowExclusiveLock);
            /* tablesync.c makes the same checks: COPY FROM applies no row-level security policies. */
            if (pg_class_aclcheck(RelationGetRelid(relation), GetUserId(), ACL_INSERT) != ACLCHECK_OK)
                aclcheck_error(ACLCHECK_NO_PRIV, OBJECT_TABLE, RelationGetRelationName(relation));
            if (check_enable_rls(RelationGetRelid(relation), InvalidOid, false) == RLS_ENABLED)
                ereport(ERROR, (errcode(ERRCODE_FEATURE_NOT_SUPPORTED),
                    errmsg("user \"%s\" cannot replicate into relation with row-level security enabled: \"%s\"",
                        GetUserNameFromId(GetUserId(), true), RelationGetRelationName(relation))));
            snapshot = !ActiveSnapshotSet();
            if (snapshot)
                PushActiveSnapshot(GetTransactionSnapshot());
            state = make_parsestate(NULL);
            (void) addRangeTableEntryForRelation(state, relation, AccessShareLock, NULL, false, false);
            ankus_replication_copy_source = entry;
            ankus_replication_copy_pending = NULL;
            ankus_replication_copy_pending_length = 0;
            ankus_replication_copy_ended = false;
        #if PG_VERSION_NUM >= 140000
            copy = BeginCopyFrom(state, relation, NULL, NULL, false, ankus_replication_copy_read, columns, NIL);
        #else
            copy = BeginCopyFrom(state, relation, NULL, false, ankus_replication_copy_read, columns, NIL);
        #endif
            result->value = (intptr_t) CopyFrom(copy);
            EndCopyFrom(copy);
            /* Text COPY can stop at an end-of-data line; data after it would leave the connection mid-copy. */
            if (ankus_replication_copy_read(&extra, 1, 1) != 0)
                ereport(ERROR, (errcode(ERRCODE_PROTOCOL_VIOLATION), errmsg("the copy sent data after its end-of-data marker")));
            ankus_replication_copy_source = NULL;
            if (snapshot)
                PopActiveSnapshot();
            free_parsestate(state);
            table_close(relation, NoLock);
        }

        static void
        ankus_replication_close(intptr_t id)
        {
            AnkusReplicationConnection **link = &ankus_replication_connections;
            AnkusReplicationConnection *entry = ankus_replication_find(id);
            while (*link != entry)
                link = &(*link)->next;
            *link = entry->next;
            MemoryContextDelete(entry->scratch);
            ankus_replication_disconnect(entry);
            pfree(entry);
        }

        static void
        ankus_memory_replication(AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            AnkusReplicationConnection *volatile entry;
            MemoryContext caller = CurrentMemoryContext;
            if (request->flags == 1)
            {
                ankus_replication_connect(request, result);
                return;
            }

            if (request->flags == 6)
            {
                ankus_replication_close(request->context);
                return;
            }

            entry = ankus_replication_find(request->context);
            if (entry->connection == NULL)
                ereport(ERROR, (errcode(ERRCODE_CONNECTION_DOES_NOT_EXIST),
                    errmsg("the replication connection was closed by an earlier failure")));
            /* An error raised while the connection is in use leaves its protocol state unknown, so it closes. */
            PG_TRY();
            {
                switch (request->flags)
                {
                    case 2:
                        ankus_replication_command(entry, request, result);
                        break;
                    case 3:
                        ankus_replication_receive(entry, request, result);
                        break;
                    case 4:
                        ankus_replication_send(entry, request, result);
                        break;
                    case 5:
                        ankus_replication_end_streaming(entry, request, result);
                        break;
                    case 7:
                        ankus_replication_copy_into(entry, request, result);
                        break;
                    case 8:
                        ankus_replication_end_copy(entry, request, result);
                        break;
                    default:
                        ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE), errmsg("unknown replication operation")));
                }
            }
            PG_CATCH();
            {
                ankus_replication_copy_source = NULL;
                ankus_replication_disconnect(entry);
                PG_RE_THROW();
            }
            PG_END_TRY();
            MemoryContextSwitchTo(caller);
        }

        """;
}
