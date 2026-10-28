using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace QuickAI.UnitTests.TestDoubles;

/// <summary>A clock that only moves on <see cref="Advance"/>; due timers fire synchronously then.</summary>
internal sealed class ManualClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
    private TimeSpan _elapsed;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _start + _elapsed;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan amount)
    {
        ManualTimer[] timers;
        lock (_gate)
        {
            _elapsed += amount;
            timers = [.. _timers];
        }

        foreach (var timer in timers)
        {
            timer.FireIfDue();
        }
    }

    private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan _due = Timeout.InfiniteTimeSpan;
        private TimeSpan _period = Timeout.InfiniteTimeSpan;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                _due = dueTime == Timeout.InfiniteTimeSpan ? dueTime : clock._elapsed + dueTime;
                _period = period;
            }

            return true;
        }

        public void FireIfDue()
        {
            lock (clock._gate)
            {
                if (_due == Timeout.InfiniteTimeSpan || _due > clock._elapsed)
                {
                    return;
                }

                _due = _period == Timeout.InfiniteTimeSpan ? Timeout.InfiniteTimeSpan : clock._elapsed + _period;
            }

            callback(state);
        }

        public void Dispose()
        {
            lock (clock._gate)
            {
                _due = Timeout.InfiniteTimeSpan;
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
