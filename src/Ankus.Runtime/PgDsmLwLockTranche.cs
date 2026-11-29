using System;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Names the lock tranche of <see cref="PgDsmLwLock{T}"/> values, which live in dynamic shared memory such as a parallel
/// custom scan's, as pgrx's <c>DsmLwLockTranche</c> does.
/// </summary>
/// <remarks>
/// Keep this descriptor in a static field and register it with <see cref="PgSharedMemory.Initialize(PgDsmLwLockTranche)"/>
/// during shared preload. PostgreSQL gives the tranche one ID for the whole server, and wait events report its locks by
/// this name.
/// </remarks>
public sealed class PgDsmLwLockTranche
{
    private readonly NativeSharedMemoryRegistration _registration;
    private int _id;

    /// <summary>
    /// Creates an unregistered tranche with a cluster-wide name.
    /// </summary>
    /// <param name="name">A nonempty, exact UTF-8 name without a zero byte.</param>
    public PgDsmLwLockTranche(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("A PostgreSQL lock tranche name cannot contain a zero byte.", nameof(name));
        }

        Name = name;
        _registration = new NativeSharedMemoryRegistration(name, typeof(PgDsmLwLockTranche).AssemblyQualifiedName!, 1);
    }

    /// <summary>
    /// Gets the tranche's name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the tranche's ID, which PostgreSQL assigned at shared-memory startup.
    /// </summary>
    internal int Id => _id != 0 ? _id : _id = _registration.GetTranche();

    /// <summary>
    /// Registers the named tranche, which PostgreSQL creates with one lock of its own.
    /// </summary>
    internal unsafe void Register() => _registration.Register(static (destination, length) =>
    {
        if (destination == 0 || length != 1)
        {
            throw new InvalidOperationException("The PostgreSQL shared-memory initializer has invalid value storage.");
        }

        *(byte*)destination = 0;
    });
}
