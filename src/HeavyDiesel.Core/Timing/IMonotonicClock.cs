// =============================================================================
//  IMonotonicClock.cs - the one source of elapsed time for every protocol timer.
//
//  WHY AN INTERFACE
//  ----------------
//  J1939-21 transport timers (Tr, Th, T1..T4) and the J1939-81 listen and
//  contention windows are safety-relevant: a timer that fires early tears down a
//  live transfer or puts a claim on the bus before the listen window has really
//  elapsed. Those timers used to read a private Stopwatch inside each state
//  machine, which made them correct in production but impossible to verify: the
//  only way to test "abort after T1" was to sleep 750 ms of wall time and hope
//  the scheduler cooperated.
//
//  Every state machine that measures time now takes an IMonotonicClock. Production
//  code passes nothing and gets MonotonicClock.System (a Stopwatch, exactly what
//  it had before). Tests pass a manual clock and step it, so a timer test is
//  deterministic, instant and runs the same on a loaded CI agent as on a laptop.
//
//  CONTRACT
//  --------
//  * ElapsedMilliseconds never decreases. An implementation that cannot promise
//    that (a clock derived from adapter ticks, say) must clamp, not go backwards.
//  * The origin is arbitrary and private to the clock instance. Only differences
//    between two readings of the SAME clock are meaningful.
//  * Safe to read from any thread.
//  * Never derived from DateTime.Now / DateTime.UtcNow: NTP steps and manual
//    clock changes move wall time backwards and forwards.
// =============================================================================

using System.Diagnostics;

namespace HeavyDiesel.Timing
{
    /// <summary>
    /// A monotonic millisecond clock. Injected into every J1939 state machine that
    /// measures an interval, so protocol timers can be driven deterministically in
    /// tests and from one shared timebase in production.
    /// </summary>
    public interface IMonotonicClock
    {
        /// <summary>
        /// Milliseconds since an arbitrary, instance-private origin. Never decreases.
        /// Safe to read from any thread.
        /// </summary>
        double ElapsedMilliseconds { get; }
    }

    /// <summary>Factory and default implementation for <see cref="IMonotonicClock"/>.</summary>
    public static class MonotonicClock
    {
        private static readonly IMonotonicClock _system = new StopwatchClock();

        /// <summary>
        /// The process-wide high-resolution clock (a <see cref="Stopwatch"/> started
        /// when this type was first used). The default for every component that takes
        /// an optional clock.
        /// </summary>
        public static IMonotonicClock System
        {
            get { return _system; }
        }

        /// <summary>
        /// A new, independently started high-resolution clock whose origin is "now".
        /// Use when a component wants elapsed time relative to its own start.
        /// </summary>
        /// <returns>A started clock.</returns>
        public static IMonotonicClock StartNew()
        {
            return new StopwatchClock();
        }

        /// <summary>Returns <paramref name="clock"/>, or <see cref="System"/> when it is null.</summary>
        /// <param name="clock">Caller-supplied clock, may be null.</param>
        /// <returns>A non-null clock.</returns>
        public static IMonotonicClock OrSystem(IMonotonicClock clock)
        {
            return clock ?? _system;
        }

        private sealed class StopwatchClock : IMonotonicClock
        {
            // Stopwatch.Elapsed is safe to read concurrently once the watch is started
            // and nobody calls Stop/Reset/Restart on it; this instance is never exposed.
            private readonly Stopwatch _watch = Stopwatch.StartNew();

            public double ElapsedMilliseconds
            {
                get { return _watch.Elapsed.TotalMilliseconds; }
            }
        }
    }
}
