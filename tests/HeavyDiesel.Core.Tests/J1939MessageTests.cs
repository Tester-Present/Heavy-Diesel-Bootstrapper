using System;
using HeavyDiesel.J1939;
using Xunit;

namespace HeavyDiesel.Tests
{
    public class J1939MessageTests
    {
        private static readonly J1939Id AnyId = J1939Id.Create(6, J1939Pgn.Dm1, 0x00);

        [Fact]
        public void Data_is_copied_on_construction()
        {
            byte[] buffer = { 1, 2, 3 };
            J1939Message m = J1939Message.FromHostClock(AnyId, buffer);
            buffer[0] = 99;

            Assert.Equal((byte)1, m.Data[0]);
            Assert.Equal(3, m.Length);
        }

        [Fact]
        public void Null_data_is_refused()
        {
            Assert.Throws<ArgumentNullException>(delegate { J1939Message.FromHostClock(AnyId, null); });
        }

        [Fact]
        public void Adapter_timestamp_with_known_unit_is_the_timing_source()
        {
            J1939Message us = J1939Message.FromAdapter(AnyId, new byte[8], 1500000u, J1939TimestampUnit.Microseconds);
            J1939Message ms = J1939Message.FromAdapter(AnyId, new byte[8], 1500u, J1939TimestampUnit.Milliseconds);

            Assert.Equal(J1939TimestampSource.Adapter, us.TimestampSource);
            Assert.Equal(1500.0, us.TimestampMs, 6);
            Assert.Equal(1500.0, ms.TimestampMs, 6);
        }

        [Fact]
        public void Unknown_unit_falls_back_to_host_clock_and_says_so()
        {
            J1939Message m = J1939Message.FromAdapter(AnyId, new byte[8], 1234u, J1939TimestampUnit.Unknown);

            Assert.Equal(J1939TimestampSource.HostClock, m.TimestampSource);
            Assert.Equal(m.HostTimestampMs, m.TimestampMs);
            Assert.Contains("host clock", m.ToString());
        }

        [Fact]
        public void Elapsed_handles_adapter_counter_wrap()
        {
            J1939Message before = J1939Message.FromAdapter(AnyId, new byte[8], 0xFFFFFF00u, J1939TimestampUnit.Microseconds);
            J1939Message after = J1939Message.FromAdapter(AnyId, new byte[8], 0x00000100u, J1939TimestampUnit.Microseconds);

            Assert.Equal(0x200 / 1000.0, J1939Message.ElapsedMsBetween(before, after), 9);
        }

        [Fact]
        public void Elapsed_with_mixed_units_uses_host_clock()
        {
            J1939Message a = J1939Message.FromAdapter(AnyId, new byte[8], 10u, J1939TimestampUnit.Milliseconds);
            J1939Message b = J1939Message.FromAdapter(AnyId, new byte[8], 10u, J1939TimestampUnit.Microseconds);

            Assert.Equal(b.HostTimestampMs - a.HostTimestampMs, J1939Message.ElapsedMsBetween(a, b), 9);
        }

        [Fact]
        public void ToString_renders_payload_hex()
        {
            J1939Message m = J1939Message.FromAdapter(AnyId, new byte[] { 0x00, 0xAB, 0xFF }, 5u, J1939TimestampUnit.Milliseconds);
            Assert.Contains("[3] 00 AB FF", m.ToString());
        }
    }
}
