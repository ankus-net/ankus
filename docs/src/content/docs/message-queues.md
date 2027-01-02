---
title: Message queues and latches
description: Pass messages between a backend and its background worker through PostgreSQL's shared memory message queues, and wake processes by PID.
---

`PgMessageChannel` passes messages both ways between two PostgreSQL processes,
usually a backend and a dynamic background worker it starts. It is built from
PostgreSQL's shared memory message queues (`shm_mq`), the mechanism parallel
query uses, placed in a dynamic shared memory segment that the backend creates.
The segment holds one queue in each direction, and a message may be larger than
a queue: it passes through in pieces while the other side reads.

## Start a worker with a channel

A backend creates the channel, passes its handle as the worker's argument and
keeps the channel in a static field, so later SQL calls in the same session use
it again:

```csharp
public static class Apply
{
    private static PgMessageChannel? s_channel;

    [PgFunction]
    public static void Upload(byte[] batch)
    {
        s_channel ??= StartWorker();
        if (s_channel.Send(batch) != PgMessageChannelResult.Success)
        {
            s_channel.Dispose();
            s_channel = null;
            throw new InvalidOperationException("The apply worker has stopped.");
        }
    }

    private static PgMessageChannel StartWorker()
    {
        PgMessageChannel channel = PgMessageChannel.Create(64 * 1024);
        var options = new PgBackgroundWorkerOptions("apply worker", "MyExtension", nameof(Run))
        {
            DatabaseAccess = true,
            Argument = channel.Handle,
            Extra = Spi.ExecuteScalar<string>("SELECT current_database()::text"),
            NotifyProcessId = Environment.ProcessId,
        };
        if (!PgBackgroundWorker.TryStart(options, out PgBackgroundWorkerHandle? worker))
        {
            channel.Dispose();
            throw new InvalidOperationException("No PostgreSQL worker slot is available.");
        }

        using (worker)
        {
            channel.SetWorker(worker);
        }

        return channel;
    }

    [PgBackgroundWorker]
    public static void Run(nuint handle)
    {
        PgBackgroundWorker.Connect(PgBackgroundWorker.Extra);
        using PgMessageChannel channel = PgMessageChannel.Attach((uint)handle);
        while (true)
        {
            // Another process sets a flag and then this worker's latch. A receive
            // can clear that wakeup whatever it returns, so the flag is checked
            // before every receive.
            FlushIfRequested();
            PgMessageChannelResult result = channel.Receive(out byte[] batch);
            if (result == PgMessageChannelResult.Woken)
            {
                continue;
            }

            if (result != PgMessageChannelResult.Success)
            {
                break;
            }

            PgBackgroundWorker.RunTransaction(() => ApplyBatch(batch));
        }
    }
}
```

`Create` takes the bytes each queue uses in shared memory. Each message also
uses eight bytes of the ring for its length. PostgreSQL's minimum is a few dozen
bytes, and `Create` reports it when the capacity is smaller. A message can be
empty, and at most 1 GB minus one byte.

`SetWorker` lets the backend notice a worker that fails to start, or stops
before it attaches: the backend's sends and receives then return `Detached`.
The worker must notify this backend, so set `NotifyProcessId` to its process
ID. The channel keeps watching the worker after the handle is released at the
end of the SQL call.

A channel lives in one process, so another backend cannot use it. To find a
backend's worker again from another session, record its process ID, or the
channel's handle, in [shared memory](/shared-memory/).

## Results and waits

`Send` and `Receive` wait on the process's latch while the queue is full or
empty. Their optional timeout takes whole milliseconds; null waits until done
and zero does not wait. They return a `PgMessageChannelResult`:

| Result | Meaning |
| --- | --- |
| `Success` | The whole message was sent or received. |
| `TimedOut` | The timeout passed first. |
| `Woken` | A receive found the latch set and no whole message ready. |
| `Detached` | The other side detached or exited, or its worker stopped before attaching. |
| `Terminated` | This background worker was asked to stop, or the postmaster exited. |

`Woken` lets a process wait for a message and a [`PgLatch.Set`](#waking-other-processes)
wakeup at once. A receive clears the latch each time its wait finds it set, and
it may then return a message, `Detached` or `Terminated`. When a message arrives
as another process sets the latch, `Receive` returns `Success` and the wakeup is
gone. So check what a wakeup may be for after every `Receive`, as the sample's
worker does at the top of its loop. A send keeps waiting when the latch is set
and clears the wakeup, so check the same thing after a send. The queue sets the
latch too, when the other side writes part of a long message or reads what this
side sent.

A wait that times out leaves the latch alone, so a wakeup that arrives as the
timeout passes stays for the next wait.

A receive returns every whole message the other side sent before it reports
`Detached`. A message the other side had only partly sent when it left is
dropped.

In a backend, query cancellation and `statement_timeout` end a wait with a
`PgQueryCanceledException`, and `pg_terminate_backend` ends the session, as for
any other wait in a SQL call. The channel survives a cancellation and can be
used in the same session's next call. In a background worker with database
access, cancellation raises the same exception outside a transaction, and the
worker can catch it and wait again. Termination makes the wait return
`Terminated`, so the worker can detach and exit. Inside `RunTransaction`,
cancellation rolls the transaction back and termination ends the worker, as for
any statement.

After a send returns `TimedOut` or `Terminated`, or throws, part of the message
may already be in the queue. The next `Send` must pass the same bytes to finish
it; another message throws `InvalidOperationException`.

`pg_stat_activity` shows these waits as `MessageQueueSend` and
`MessageQueueReceive`.

## Lifetime

The channel belongs to the process and thread that created or attached it, and
lasts across transactions and SQL calls until it is disposed or the process
exits. Only one process can attach to a channel; a second attach throws.
`Dispose` detaches this side, which wakes the other side's wait with `Detached`.
PostgreSQL removes the segment once both sides have detached, including when a
session ends or a worker exits without disposing its channel.

`TryAttach` returns false when the segment no longer exists, for example because
the backend detached before the worker started.

## Waking other processes

`PgLatch.Set` sets the latch of another PostgreSQL process by its process ID, as
PostgreSQL's `SetLatch` does. It finds backends and background workers,
including workers without database access, and returns false when no PostgreSQL
process has that ID. A process that has just started is found once PostgreSQL
has set up its process entry.

A process waiting in `PgMessageChannel.Receive` returns `Woken`, or a message
that arrived at the same time.
`PgLatch.Wait` waits on this process's latch in a SQL call or a background
worker. It returns true when the latch is set and false when the timeout
passes. Cancellation and `statement_timeout` end it with an exception, and a
worker that is asked to stop gets true and then sees `CanContinue` turn false.
The wait shows as `Extension` in `pg_stat_activity`.

From PostgreSQL 17, a wait can show under a name of its own, a custom wait event
of the type `Extension`:

```csharp
private static PgWaitEvent? s_holdEvent;

public static bool WaitForRecovery(TimeSpan timeout)
{
    s_holdEvent ??= PgWaitEvent.RegisterExtension("MyExtensionRecovery");
    return PgLatch.Wait(s_holdEvent.Value, timeout);
}
```

`RegisterExtension` calls `WaitEventExtensionNew`, which keeps the name in
shared memory, so every process that registers the same name gets the same
event, and `pg_wait_events` lists it. Register in each process before it waits,
and keep the event in a static field. The postmaster has no shared memory while
it loads `shared_preload_libraries`, so registration there raises `55000`.
Servers before PostgreSQL 17 raise `0A000`; wait with `PgWaitEvent.Extension`
there. Names are cluster-wide UTF-8 strings shorter than `NAMEDATALEN`, 64 bytes
by default, and a name outside ASCII shows correctly only in UTF-8 databases.

A set latch stays set until its process waits, so a wakeup that arrives first
is not lost. PostgreSQL also sets latches for its own reasons, and a backend
clears its latch while it is idle between statements. Keep the condition itself
somewhere both processes can read it, and check it again after every wakeup:

```csharp
[PgFunction]
public static bool WaitForWork(int timeoutMilliseconds)
{
    long deadline = Environment.TickCount64 + timeoutMilliseconds;
    while (!WorkPending())
    {
        long remaining = deadline - Environment.TickCount64;
        if (remaining <= 0)
        {
            return false;
        }

        PgLatch.Wait(TimeSpan.FromMilliseconds(remaining));
    }

    return true;
}
```

The process that adds work records it, for example in shared memory or a
table, and then calls `PgLatch.Set` with the waiting backend's process ID.

## Worker arguments

`Argument` carries one native-sized value, which holds a channel's handle.
`ExtraData` on `PgBackgroundWorkerOptions` carries up to 128 bytes of binary
data in PostgreSQL's `bgw_extra` field in place of `Extra` text, and the worker
reads all 128 bytes from `PgBackgroundWorker.ExtraData`. PostgreSQL uses that
field to pass a segment handle when the argument holds something else.

pgrx has no wrapper for message queues or dynamic shared memory segments; a
pgrx extension calls `shm_mq` and `dsm` functions through `pg_sys` itself.
