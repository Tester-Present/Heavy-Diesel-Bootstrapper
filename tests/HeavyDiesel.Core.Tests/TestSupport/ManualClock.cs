using System;
using System.Threading;
using HeavyDiesel.Timing;

namespace HeavyDiesel.Tests.TestSupport
{
    /// <summary>
    /// A clock that only moves when the test says so. Lets every J1939-21 / J1939-81
    /// timer be exercised to the millisecond without sleeping.
    /// </summary>
    internal sealed class ManualClock : IMonotonicClock
    {
        private long _ticks;   // microseconds, so fractional milliseconds survive

        public ManualClock()
        {
        }

        public ManualClock(double startMs)
        {
            _ticks = (long)(startMs * 1000.0);
        }

        public double ElapsedMilliseconds
        {
            get { return Interlocked.Read(ref _ticks) / 1000.0; }
        }

        public long NowMs
        {
            get { return (long)ElapsedMilliseconds; }
        }

        public void Advance(double milliseconds)
        {
            if (milliseconds < 0)
            {
                throw new ArgumentOutOfRangeException("milliseconds", milliseconds, "A monotonic clock cannot go backwards.");
            }

            Interlocked.Add(ref _ticks, (long)(milliseconds * 1000.0));
        }
    }
}
