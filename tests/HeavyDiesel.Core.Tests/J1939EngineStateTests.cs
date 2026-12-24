using HeavyDiesel.J1939;
using HeavyDiesel.Tests.TestSupport;
using HeavyDiesel.Timing;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>
    /// J1939EngineState - SPN 190 / SPN 110 scaling, the J1939-71 data ranges, ageing on an
    /// injected clock, and the optional source-address filter.
    /// </summary>
    public class J1939EngineStateTests
    {
        private static byte[] Eec1WithSpeedRaw(int raw)
        {
            // SPN 190 sits in bytes 3..4, little-endian.
            return new byte[] { 0xFF, 0xFF, 0xFF, (byte)(raw & 0xFF), (byte)((raw >> 8) & 0xFF), 0xFF, 0xFF, 0xFF };
        }

        private static byte[] Et1WithCoolantRaw(byte raw)
        {
            return new byte[] { raw, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
        }

        /// <summary>A clock a test can set anywhere, including backwards - which IMonotonicClock forbids.</summary>
        private sealed class SettableClock : IMonotonicClock
        {
            private double _now;

            public double ElapsedMilliseconds
            {
                get { return _now; }
            }

            public void Set(double ms)
            {
                _now = ms;
            }
        }

        // -----------------------------------------------------------------
        // Scaling
        // -----------------------------------------------------------------

        [Fact]
        public void Nothing_seen_is_unknown()
        {
            J1939EngineState engine = new J1939EngineState(new ManualClock());

            Assert.Null(engine.EngineSpeedRpm);
            Assert.Null(engine.CoolantTemperatureC);
            Assert.Null(engine.EngineRunning);
            Assert.Null(engine.CoolantAtRegenTemperature);
            Assert.Equal("Engine state unknown - no EEC1 or ET1 broadcast seen in the last 5 s.", engine.DescribeRegenReadiness());
        }

        [Fact]
        public void Engine_speed_is_0_125_rpm_per_bit_from_bytes_3_and_4()
        {
            J1939EngineState engine = new J1939EngineState(new ManualClock());
            engine.Observe(J1939EngineState.Eec1Pgn, Eec1WithSpeedRaw(6240));    // 0x1860

            Assert.Equal(780.0, engine.EngineSpeedRpm.Value, 9);
            Assert.True(engine.EngineRunning.Value);
        }

        [Fact]
        public void Coolant_is_1_degc_per_bit_with_a_minus_40_offset()
        {
            J1939EngineState engine = new J1939EngineState(new ManualClock());
            engine.Observe(J1939EngineState.Et1Pgn, Et1WithCoolantRaw(126));

            Assert.Equal(86.0, engine.CoolantTemperatureC.Value, 9);
            Assert.True(engine.CoolantAtRegenTemperature.Value);
            Assert.Contains("Coolant 86", engine.DescribeRegenReadiness());
            Assert.Contains("at or above the 80", engine.DescribeRegenReadiness());
        }

        [Fact]
        public void A_cold_running_engine_is_reported_below_the_regen_temperature()
        {
            J1939EngineState engine = new J1939EngineState(new ManualClock());
            engine.Observe(J1939EngineState.Eec1Pgn, Eec1WithSpeedRaw(6240));
            engine.Observe(J1939EngineState.Et1Pgn, Et1WithCoolantRaw(90));    // 50 degC

            string text = engine.DescribeRegenReadiness();
            Assert.False(engine.CoolantAtRegenTemperature.Value);
            Assert.StartsWith("Engine 780 rpm", text);
            Assert.Contains("BELOW the 80", text);
            Assert.Contains("Regeneration also expects the engine at IDLE.", text);
        }

        [Fact]
        public void Stopped_engine_reads_stopped_not_zero_rpm()
        {
            J1939EngineState engine = new J1939EngineState(new ManualClock());
            engine.Observe(J1939EngineState.Eec1Pgn, Eec1WithSpeedRaw(0));

            Assert.False(engine.EngineRunning.Value);
            Assert.StartsWith("Engine STOPPED", engine.DescribeRegenReadiness());
        }

        [Fact]
        public void Other_groups_short_payloads_and_null_are_ignored()
        {
            J1939EngineState engine = new J1939EngineState(new ManualClock());
            engine.Observe(65263u, Et1WithCoolantRaw(126));
            engine.Observe(J1939EngineState.Eec1Pgn, new byte[4]);
            engine.Observe(J1939EngineState.Et1Pgn, new byte[0]);
            engine.Observe(J1939EngineState.Et1Pgn, null);

            Assert.Null(engine.EngineSpeedRpm);
            Assert.Null(engine.CoolantTemperatureC);
        }

        // -----------------------------------------------------------------
        // Item 5: only the J1939-71 data range is data
        // -----------------------------------------------------------------

        [Theory]
        [InlineData(0x00, -40.0)]
        [InlineData(0xFA, 210.0)]
        public void One_byte_codes_up_to_0xFA_are_data(byte raw, double expectedC)
        {
            J1939EngineState engine = new J1939EngineState(new ManualClock());
            engine.Observe(J1939EngineState.Et1Pgn, Et1WithCoolantRaw(raw));

            Assert.Equal(expectedC, engine.CoolantTemperatureC.Value, 9);
        }

        [Theory]
        [InlineData(0xFB)]
        [InlineData(0xFC)]
        [InlineData(0xFD)]
        [InlineData(0xFE)]
        [InlineData(0xFF)]
        public void One_byte_codes_above_0xFA_are_not_data(byte raw)
        {
            J1939EngineState engine = new J1939EngineState(new ManualClock());
            engine.Observe(J1939EngineState.Et1Pgn, Et1WithCoolantRaw(raw));

            Assert.Null(engine.CoolantTemperatureC);
        }

        [Theory]
        [InlineData(0x0000, 0.0)]
        [InlineData(0xFAFF, 8031.875)]
        public void Two_byte_codes_up_to_0xFAFF_are_data(int raw, double expectedRpm)
        {
            J1939EngineState engine = new J1939EngineState(new ManualClock());
            engine.Observe(J1939EngineState.Eec1Pgn, Eec1WithSpeedRaw(raw));

            Assert.Equal(expectedRpm, engine.EngineSpeedRpm.Value, 9);
        }

        [Theory]
        [InlineData(0xFB00)]
        [InlineData(0xFC80)]
        [InlineData(0xFDFF)]
        [InlineData(0xFE00)]
        [InlineData(0xFFFF)]
        public void Two_byte_codes_above_0xFAFF_are_not_data(int raw)
        {
            J1939EngineState engine = new J1939EngineState(new ManualClock());
            engine.Observe(J1939EngineState.Eec1Pgn, Eec1WithSpeedRaw(raw));

            Assert.Null(engine.EngineSpeedRpm);
        }

        // -----------------------------------------------------------------
        // Item 6: ageing on an injected monotonic clock
        // -----------------------------------------------------------------

        [Fact]
        public void A_value_goes_stale_after_five_seconds_on_the_injected_clock()
        {
            ManualClock clock = new ManualClock(1000.0);
            J1939EngineState engine = new J1939EngineState(clock);
            engine.Observe(J1939EngineState.Et1Pgn, Et1WithCoolantRaw(126));

            clock.Advance(J1939EngineState.StaleAfterMs);
            Assert.Equal(86.0, engine.CoolantTemperatureC.Value, 9);

            clock.Advance(1.0);
            Assert.Null(engine.CoolantTemperatureC);
            Assert.Null(engine.CoolantAtRegenTemperature);

            // A fresh broadcast brings it back.
            engine.Observe(J1939EngineState.Et1Pgn, Et1WithCoolantRaw(130));
            Assert.Equal(90.0, engine.CoolantTemperatureC.Value, 9);
        }

        [Fact]
        public void Speed_and_coolant_age_independently()
        {
            ManualClock clock = new ManualClock();
            J1939EngineState engine = new J1939EngineState(clock);
            engine.Observe(J1939EngineState.Eec1Pgn, Eec1WithSpeedRaw(6240));
            clock.Advance(3000.0);
            engine.Observe(J1939EngineState.Et1Pgn, Et1WithCoolantRaw(126));
            clock.Advance(2500.0);

            Assert.Null(engine.EngineSpeedRpm);
            Assert.Equal(86.0, engine.CoolantTemperatureC.Value, 9);
            Assert.StartsWith("Engine speed unknown", engine.DescribeRegenReadiness());
        }

        [Fact]
        public void A_clock_that_runs_backwards_makes_the_value_unknown_not_fresh()
        {
            SettableClock clock = new SettableClock();
            clock.Set(10000.0);
            J1939EngineState engine = new J1939EngineState(clock);
            engine.Observe(J1939EngineState.Eec1Pgn, Eec1WithSpeedRaw(6240));

            clock.Set(9000.0);
            Assert.Null(engine.EngineSpeedRpm);

            clock.Set(10001.0);
            Assert.Equal(780.0, engine.EngineSpeedRpm.Value, 9);
        }

        [Fact]
        public void The_default_constructor_uses_the_system_clock()
        {
            J1939EngineState engine = new J1939EngineState();
            engine.Observe(J1939EngineState.Et1Pgn, Et1WithCoolantRaw(126));

            Assert.Equal(86.0, engine.CoolantTemperatureC.Value, 9);
        }

        // -----------------------------------------------------------------
        // Item 6: optional source-address filter, default unchanged
        // -----------------------------------------------------------------

        [Fact]
        public void Without_a_filter_every_source_is_accepted_newest_wins()
        {
            J1939EngineState engine = new J1939EngineState(new ManualClock());
            Assert.Null(engine.SourceAddressFilter);

            engine.Observe(J1939EngineState.Et1Pgn, 0x00, Et1WithCoolantRaw(126));
            engine.Observe(J1939EngineState.Et1Pgn, 0x01, Et1WithCoolantRaw(100));
            Assert.Equal(60.0, engine.CoolantTemperatureC.Value, 9);

            engine.Observe(J1939EngineState.Et1Pgn, Et1WithCoolantRaw(130));
            Assert.Equal(90.0, engine.CoolantTemperatureC.Value, 9);
            Assert.Equal(0L, engine.RejectedBySourceFilterCount);
        }

        [Fact]
        public void With_a_filter_only_that_source_updates_and_rejections_are_counted()
        {
            J1939EngineState engine = new J1939EngineState(new ManualClock());
            engine.SourceAddressFilter = 0x00;

            engine.Observe(J1939EngineState.Et1Pgn, 0x01, Et1WithCoolantRaw(100));   // second engine
            Assert.Null(engine.CoolantTemperatureC);

            engine.Observe(J1939EngineState.Et1Pgn, 0x00, Et1WithCoolantRaw(126));
            engine.Observe(J1939EngineState.Et1Pgn, 0x01, Et1WithCoolantRaw(100));
            Assert.Equal(86.0, engine.CoolantTemperatureC.Value, 9);
            Assert.Equal(2L, engine.RejectedBySourceFilterCount);
        }

        [Fact]
        public void With_a_filter_a_message_of_unknown_source_is_rejected()
        {
            J1939EngineState engine = new J1939EngineState(new ManualClock());
            engine.SourceAddressFilter = 0x00;

            engine.Observe(J1939EngineState.Eec1Pgn, Eec1WithSpeedRaw(6240));

            Assert.Null(engine.EngineSpeedRpm);
            Assert.Equal(1L, engine.RejectedBySourceFilterCount);

            engine.SourceAddressFilter = null;
            engine.Observe(J1939EngineState.Eec1Pgn, Eec1WithSpeedRaw(6240));
            Assert.Equal(780.0, engine.EngineSpeedRpm.Value, 9);
        }

        [Fact]
        public void Groups_the_state_ignores_are_not_counted_as_filter_rejections()
        {
            J1939EngineState engine = new J1939EngineState(new ManualClock());
            engine.SourceAddressFilter = 0x00;

            engine.Observe(65263u, 0x01, Et1WithCoolantRaw(126));

            Assert.Equal(0L, engine.RejectedBySourceFilterCount);
        }
    }
}
