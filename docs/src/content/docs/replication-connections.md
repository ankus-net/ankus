---
title: Replication connections
description: Connect from a backend to a PostgreSQL server to run SQL, copy tables and stream logical changes.
---

A logical replication extension needs to reach another server from inside
PostgreSQL: to read its catalog, copy a table's rows and stream changes from a
replication slot. `PgReplicationConnection` makes that connection with the
libpq that PostgreSQL's own `libpqwalreceiver` module loads, with the checks and
settings the built-in logical replication subscriber uses. The extension needs
no client library of its own, and the connection behaves the same on every
platform and supported PostgreSQL version.

pgrx has no equivalent. A pgrx extension links libpq or another client itself.

## Connecting and running SQL

```csharp
using PgReplicationConnection connection =
    PgReplicationConnection.Connect("host=provider dbname=shop user=replicator", "shop_subscriber");

IReadOnlyList<string?[]> rows = connection.Query("SELECT relname, relkind FROM pg_class LIMIT 5", columns: 2);
string? systemId = connection.Query("IDENTIFY_SYSTEM", columns: 4)[0][0];
connection.Execute("SET statement_timeout = '30s'");
```

The connection is a logical replication connection to the database the
connection string names, which also runs ordinary SQL. `Query` returns each row's
values as the server formats them, with `null` for SQL NULL, and requires the
query's exact column count. `Execute` runs a command that returns no rows.

Pass `replication: false` for an ordinary connection when the work needs no
WAL sender, such as reading another server's catalog:

```csharp
using PgReplicationConnection catalog =
    PgReplicationConnection.Connect("host=provider dbname=shop user=reader", "shop_catalog", replication: false);
```

An ordinary connection opens for a role without the `REPLICATION` attribute and
does not use one of the server's `max_wal_senders`. It runs SQL and `COPY`, with
the same search path, encoding and date settings as a replication connection,
but not replication commands such as `START_REPLICATION`. Both kinds use the
libpq that `libpqwalreceiver` loads and check the connection string as
`libpqwalreceiver` does. Every call works outside a transaction, so a
background worker can query and stream while idle.

A command that fails on the server throws `PgRemoteException` with the server's
SQLSTATE, message, `Detail`, `Hint` and `Context`. That failure belongs to the
server, so the backend's own transaction is unaffected and the connection stays
usable. A connection that cannot be made, or that breaks, throws `PgException`
with SQLSTATE `08006` and libpq's message, as the built-in subscriber reports it.

## Bind parameters and binary values

`Execute` and `Query` take bind parameters, and `QueryBinary` returns each value
in its type's binary format:

```csharp
TimeSpan timeout = TimeSpan.FromSeconds(30);
connection.Execute("INSERT INTO uploads (id, payload) VALUES ($1, $2)", timeout,
    PgReplicationParameter.Text("42", (uint)PgBuiltInOid.Int4Oid),
    PgReplicationParameter.Binary(payload, (uint)PgBuiltInOid.ByteaOid));

IReadOnlyList<byte[]?[]> batches = connection.QueryBinary(
    "SELECT payload FROM next_batches($1)", columns: 1, timeout, PgReplicationParameter.Text(cursor));
```

A text parameter is read by its type's input function and a binary one by its
receive function, so a `bytea` value travels as its bytes, with no escaping. A
type OID of zero lets the server infer the type, and a `null` value or
`default(PgReplicationParameter)` is SQL NULL. Parameters use the extended query
protocol, which a replication connection refuses with SQLSTATE `08P01`, as
PostgreSQL's WAL sender does; open the connection with `replication: false`.

## Timeouts and stopping

`connect_timeout` in the connection string limits each address a connection
tries, as libpq's own connect does, so a host that drops packets fails after the
timeout and the next host in the list is tried. Hosts are tried as libpq tries
them: a connect that fails or times out goes on to the host's next address, a
server that is starting up (SQLSTATE `57P03`) or doesn't match
`target_session_attrs` goes on to the next host, and a server that rejects the
login ends the connect with its error. Each host name is looked up when its turn
comes. The lookup blocks and can't be interrupted, as in libpq, and a `hostaddr`
in the connection string avoids it. `Execute`, `Query`,
`QueryBinary`, `StartCopy`, `Send`, `EndCopy` and `EndStreaming` each take a
timeout, or `Timeout.InfiniteTimeSpan`; the overloads without one wait without a
limit.

Each wait watches the socket and the backend's latch together. A canceled
statement or `statement_timeout` raises the usual PostgreSQL error, and a
background worker asked to stop gets `OperationCanceledException` at once. A
timeout throws `TimeoutException`. A timeout, a stop, a lost connection or a
PostgreSQL error during a call closes the connection, which then throws
`InvalidOperationException` until it is disposed. The server ends a command it
was running when it next writes to the closed connection, or at its own
`statement_timeout`.

```csharp
try
{
    rows = connection.QueryBinary("SELECT payload FROM wait_for_batches($1)", 1, TimeSpan.FromSeconds(70), cursorParameter);
}
catch (OperationCanceledException) when (!PgBackgroundWorker.CanContinue)
{
    return;
}
```

A worker between transactions can catch the `PgQueryCanceledException` that
`pg_cancel_backend` raises during a call and open a new connection.

## Copying and streaming

`StartCopy` starts `COPY ... TO STDOUT`, `COPY ... FROM STDIN` or
`START_REPLICATION`, and `Receive` returns the messages a copy sends:

```csharp
connection.StartCopy("START_REPLICATION SLOT \"shop\" LOGICAL 0/0 (proto_version '1', publication_names 'shop')");
while (PgBackgroundWorker.CanContinue)
{
    switch (connection.Receive(TimeSpan.FromSeconds(10), out ReadOnlySpan<byte> message))
    {
        case PgReplicationReceiveStatus.Message:
            Apply(message);
            break;
        case PgReplicationReceiveStatus.Ended:
            return;
    }
}

connection.EndStreaming();
```

`Receive` waits on the connection's socket and on the backend's latch together,
so a worker asked to stop wakes up (`Woken`), and query cancellation and
statement timeouts interrupt the wait. Other backends set the latch too, such as
a `DROP DATABASE` on PostgreSQL 15 and later, so a worker that wakes with no
reason to stop receives again. When its time runs out it returns `TimedOut` and
the connection stays open, also when the copy's data has ended and the server's
result for the command hasn't arrived yet; the next `Receive` picks it up.
`TimeSpan.Zero` only checks and never waits. When a server's error ended the
stream that way, `EndStreaming` or `Send` waits for the rest of the result and
throws the error as `PgRemoteException`, and the connection runs commands again.
A message is valid until the connection's next call. During streaming, `Send`
sends standby status updates and other messages to the server; `EndStreaming`
returns the connection to running commands. A `COPY ... TO STDOUT` ends by
itself, and the connection runs commands again after `Receive` returns `Ended`.

The messages are the replication protocol's: `w` for a change with its WAL
positions and the output plugin's bytes, and `k` for a keepalive that may ask
for a status update. The output plugin, such as `pgoutput`, decides what the
change bytes contain.

For `COPY ... FROM STDIN`, `Send` sends rows in COPY's format and `EndCopy`
finishes the copy and returns the server's command tag:

```csharp
connection.StartCopy("COPY staging (id, payload) FROM STDIN (FORMAT binary)");
foreach (ReadOnlyMemory<byte> chunk in chunks)
{
    connection.Send(chunk.Span, timeout);
}

string tag = connection.EndCopy(timeout); // "COPY 1000"
```

One message may hold many rows, and a row may span messages. The server reports
a row it rejects when the copy ends, so `EndCopy` throws `PgRemoteException`
with the error and its context, such as the line number, and the copy is rolled
back. A send returns once the socket has taken its data, so a server that stops
reading holds it until its timeout.

## Copying a table

A subscriber usually starts by copying each table's existing rows. `CopyInto`
reads a running `COPY ... TO STDOUT` straight into a local table, as the
built-in subscriber's table synchronization does:

```csharp
connection.StartCopy("COPY public.items (id, name) TO STDOUT");
long rows = connection.CopyInto(itemsOid, ["id", "name"]);
```

The rows go through PostgreSQL's own `COPY FROM` in the current transaction, so
constraints, indexes, partition routing and triggers behave as they do for
`COPY`. The column list names the local columns that receive the remote
columns, in order; other columns get their defaults. The copy must use COPY's
text format. It needs `INSERT` on the table and, like the built-in subscriber,
refuses a table whose row-level security applies to the user, because `COPY
FROM` does not apply policies. A failed copy raises its error in the backend and
closes the connection.

## Lifetime

A connection belongs to the backend and thread that opened it and outlives
transactions, so a worker can keep one open across many. Dispose it when done;
an error that unwinds a `using` block still closes it, and the server then
releases the replication slot it was streaming. Connections left open close when
the backend exits.

Logical replication connections need `max_wal_senders` above zero and a role with
the `REPLICATION` attribute, and streaming from a logical slot needs
`wal_level = logical` on the server. On releases with `output_plugin_libraries`,
the server must also trust the output plugin; see
[logical decoding output plugins](/logical-decoding/).
