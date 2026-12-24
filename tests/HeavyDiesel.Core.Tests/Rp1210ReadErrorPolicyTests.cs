using HeavyDiesel.Rp1210;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>
    /// What the RP1210 receive loop does with RP1210_ReadMessage errors: rate-limited reporting,
    /// and when a persistent or terminal error takes the link down. Driven with explicit
    /// millisecond readings, so no clock and no sleeps.
    /// </summary>
    public class Rp1210ReadErrorPolicyTests
    {
        private const short TxQueueFull = 137;     // ERR_TX_QUEUE_FULL - not terminal
        private const short BusOff = 151;          // ERR_BUS_OFF - a bus condition, not a dead client

        [Fact]
        public void First_error_is_reported_and_repeats_inside_the_interval_are_counted_not_logged()
        {
            var policy = new Rp1210ReadErrorPolicy();

            Assert.Equal(Rp1210ReadErrorVerdict.Report, policy.OnError(TxQueueFull, 0));
            Assert.Equal(Rp1210ReadErrorVerdict.Suppress, policy.OnError(TxQueueFull, 5));
            Assert.Equal(Rp1210ReadErrorVerdict.Suppress, policy.OnError(TxQueueFull, 10));
            Assert.Equal(2L, policy.SuppressedErrors);

            Assert.Equal(Rp1210ReadErrorVerdict.Report,
                         policy.OnError(TxQueueFull, Rp1210ReadErrorPolicy.MinReportIntervalMs));
            Assert.Equal(2L, policy.TakeSuppressedForReport());
            Assert.Equal(0L, policy.SuppressedErrors);
        }

        [Fact]
        public void A_different_code_does_not_bypass_the_rate_limit()
        {
            // Two codes alternating every poll would flood the log just as surely as one.
            var policy = new Rp1210ReadErrorPolicy();

            Assert.Equal(Rp1210ReadErrorVerdict.Report, policy.OnError(TxQueueFull, 0));
            Assert.Equal(Rp1210ReadErrorVerdict.Suppress, policy.OnError(BusOff, 5));
            Assert.Equal(Rp1210ReadErrorVerdict.Suppress, policy.OnError(TxQueueFull, 10));
        }

        [Fact]
        public void Intermittent_errors_between_good_reads_are_rate_limited_too()
        {
            var policy = new Rp1210ReadErrorPolicy();

            Assert.Equal(Rp1210ReadErrorVerdict.Report, policy.OnError(TxQueueFull, 0));
            policy.OnSuccess();
            Assert.Equal(Rp1210ReadErrorVerdict.Suppress, policy.OnError(TxQueueFull, 20));
            policy.OnSuccess();
            Assert.Equal(1L, policy.SuppressedErrors);
        }

        [Theory]
        [InlineData((short)128)]   // ERR_DLL_NOT_INITIALIZED
        [InlineData((short)129)]   // ERR_INVALID_CLIENT_ID
        [InlineData((short)142)]   // ERR_HARDWARE_NOT_RESPONDING
        [InlineData((short)148)]   // ERR_CLIENT_DISCONNECTED
        public void Terminal_codes_take_the_link_down_at_once(short code)
        {
            var policy = new Rp1210ReadErrorPolicy();

            Assert.True(Rp1210Error.IsFatalForClient(code));
            Assert.Equal(Rp1210ReadErrorVerdict.LinkDown, policy.OnError(code, 0));
        }

        [Theory]
        [InlineData(TxQueueFull)]
        [InlineData(BusOff)]
        public void Transient_codes_are_not_terminal(short code)
        {
            Assert.False(Rp1210Error.IsFatalForClient(code));
        }

        [Fact]
        public void Persistent_errors_take_the_link_down_at_the_threshold_and_not_before()
        {
            var policy = new Rp1210ReadErrorPolicy();
            long now = 0;

            for (int i = 1; i < Rp1210ReadErrorPolicy.LinkDownAfterConsecutiveErrors; i++)
            {
                Assert.NotEqual(Rp1210ReadErrorVerdict.LinkDown, policy.OnError(BusOff, now));
                now += 5;
            }

            Assert.Equal(Rp1210ReadErrorVerdict.LinkDown, policy.OnError(BusOff, now));
            Assert.Equal(Rp1210ReadErrorPolicy.LinkDownAfterConsecutiveErrors, policy.ConsecutiveErrors);
        }

        [Fact]
        public void A_good_read_ends_the_consecutive_run()
        {
            var policy = new Rp1210ReadErrorPolicy();
            int half = Rp1210ReadErrorPolicy.LinkDownAfterConsecutiveErrors - 1;

            for (int i = 0; i < half; i++) policy.OnError(BusOff, i * 5L);
            policy.OnSuccess();
            Assert.Equal(0, policy.ConsecutiveErrors);

            for (int i = 0; i < half; i++)
                Assert.NotEqual(Rp1210ReadErrorVerdict.LinkDown, policy.OnError(BusOff, 10000L + i * 5L));
            Assert.Equal(half, policy.ConsecutiveErrors);
        }
    }
}
