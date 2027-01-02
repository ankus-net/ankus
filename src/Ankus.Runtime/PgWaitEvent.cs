using System;
using System.Text;

namespace Ankus;

/// <summary>
/// Names what a process waits for, as <c>pg_stat_activity</c> shows it in <c>wait_event_type</c> and
/// <c>wait_event</c> while the process waits on its latch.
/// </summary>
/// <remarks>
/// PostgreSQL keeps a wait event as a 32-bit <c>wait_event_info</c> value whose high byte is its type. Every event here
/// has the type <c>Extension</c>: <see cref="Extension"/> itself, or a custom event that
/// <see cref="RegisterExtension"/> adds from PostgreSQL 17 on.
/// </remarks>
public readonly record struct PgWaitEvent
{
    private const uint ExtensionClass = 0x07000000;
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private PgWaitEvent(uint info)
    {
        Info = info;
    }

    /// <summary>
    /// Gets the wait event named <c>Extension</c>, which PostgreSQL's <c>PG_WAIT_EXTENSION</c> reports and which
    /// <see cref="PgLatch.Wait(TimeSpan?)"/> uses.
    /// </summary>
    public static PgWaitEvent Extension { get; } = new(ExtensionClass);

    /// <summary>
    /// Gets PostgreSQL's <c>wait_event_info</c> value, or zero for the default value, which names no wait event.
    /// </summary>
    public uint Info { get; }

    /// <summary>
    /// Registers a custom wait event of the type <c>Extension</c>, or finds the one registered with the same name, as
    /// <c>WaitEventExtensionNew</c> does.
    /// </summary>
    /// <param name="name">
    /// The event's case-sensitive name, which <c>pg_stat_activity</c> and <c>pg_wait_events</c> show. It is shared by
    /// the whole cluster and stored as UTF-8, so a name outside ASCII shows correctly only in UTF-8 databases.
    /// </param>
    /// <returns>The event, which has the same <see cref="Info"/> in every process that registers the name.</returns>
    /// <remarks>
    /// PostgreSQL keeps the names in shared memory until the server stops, so registering the same name again, in any
    /// process, returns the same event. Register in each process before its first wait, in a backend or background
    /// worker, or in a <c>ClientAuthentication_hook</c>; the postmaster has no shared memory yet while it loads
    /// <c>shared_preload_libraries</c>. Keep the event in a static field to register it once per process.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">The name contains a zero character or is not valid UTF-16.</exception>
    /// <exception cref="PgException">
    /// The server is older than PostgreSQL 17, the name is too long for <c>NAMEDATALEN</c>, or PostgreSQL has no room
    /// for another custom wait event.
    /// </exception>
    public static PgWaitEvent RegisterExtension(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("Wait event names cannot contain a zero character.", nameof(name));
        }

        byte[] bytes = new byte[s_utf8.GetByteCount(name) + 1];
        s_utf8.GetBytes(name, bytes);
        return new(PgLatch.Register(bytes));
    }
}
