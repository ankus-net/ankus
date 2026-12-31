namespace Ankus.IntegrationTests;

/// <summary>
/// Gives timers that fire only when a test expires them, so a cluster's startup budget ends at a chosen moment.
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<ManualTimer> _timers = [];

    /// <inheritdoc/>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_lock)
        {
            _timers.Add(timer);
        }

        return timer;
    }

    /// <summary>
    /// Fires every timer that has not been disposed.
    /// </summary>
    /// <returns>The number of timers fired.</returns>
    internal int Expire()
    {
        ManualTimer[] timers;
        lock (_lock)
        {
            timers = [.. _timers];
            _timers.Clear();
        }

        foreach (ManualTimer timer in timers)
        {
            timer.Fire();
        }

        return timers.Length;
    }

    private void Remove(ManualTimer timer)
    {
        lock (_lock)
        {
            _timers.Remove(timer);
        }
    }

    /// <summary>
    /// A timer that runs its callback once when its provider expires it.
    /// </summary>
    /// <param name="owner">The provider that tracks the timer until it is disposed.</param>
    /// <param name="callback">The callback to run.</param>
    /// <param name="state">The callback's state.</param>
    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        /// <summary>
        /// Runs the callback.
        /// </summary>
        public void Fire() => callback(state);

        /// <inheritdoc/>
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        /// <inheritdoc/>
        public void Dispose() => owner.Remove(this);

        /// <inheritdoc/>
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
