using System;
using HeavyDiesel.J1939;
using HeavyDiesel.Rp1210;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>
    /// RP1210 read and write buffer layouts (docs/rp1210-field-guide.md section 4), driven through
    /// the pure helpers extracted from Rp1210Provider. No DLL, no thread, no adapter.
    /// </summary>
    public class Rp1210WireFormatTests
    {
        private static readonly byte[] Timestamp256 = { 0x00, 0x00, 0x01, 0x00 };   // big-endian 256

        private static byte[] Concat(params byte[][] parts)
        {
            int n = 0;
            foreach (byte[] p in parts) n += p.Length;
            byte[] all = new byte[n];
            int at = 0;
            foreach (byte[] p in parts)
            {
                Buffer.BlockCopy(p, 0, all, at, p.Length);
                at += p.Length;
            }
            return all;
        }

        private static Rp1210Frame ParseJ1939(byte[] raw, bool echo, J1939TimestampUnit unit, out int reassembled, out string psCollision)
        {
            Rp1210Frame frame = new Rp1210Frame { Family = Rp1210ProtocolFamily.J1939, Raw = raw };
            frame.AdapterTimestamp = Rp1210Provider.ScaleTimestamp(Rp1210Provider.ReadTimestampTicks(raw), 1000);
            Rp1210Provider.ParseJ1939Buffer(frame, raw, echo, unit, out reassembled, out psCollision);
            return frame;
        }

        private static Rp1210Frame ParseJ1939(byte[] raw, bool echo)
        {
            int reassembled;
            string psCollision;
            return ParseJ1939(raw, echo, J1939TimestampUnit.Milliseconds, out reassembled, out psCollision);
        }

        private static Rp1210Frame ParseCan(byte[] raw, bool echo)
        {
            Rp1210Frame frame = new Rp1210Frame { Family = Rp1210ProtocolFamily.Can, Raw = raw };
            frame.AdapterTimestamp = Rp1210Provider.ReadTimestampTicks(raw);
            Rp1210Provider.ParseCanBuffer(frame, raw, echo, J1939TimestampUnit.Milliseconds);
            return frame;
        }

        // DM1 from the engine: PGN 0xFECA LSB first, priority 6, SA 0x00, DA 0xFF, 8 data bytes.
        private static readonly byte[] Dm1Header = { 0xCA, 0xFE, 0x00, 0x06, 0x00, 0xFF };
        private static readonly byte[] Dm1Data = { 0x00, 0xFF, 0x64, 0x00, 0x05, 0x01, 0xFF, 0xFF };

        // ------------------------------------------------------------------
        //  J1939 read
        // ------------------------------------------------------------------

        [Fact]
        public void J1939_read_with_echo_off_has_the_header_straight_after_the_timestamp()
        {
            int reassembled;
            string psCollision;
            Rp1210Frame f = ParseJ1939(Concat(Timestamp256, Dm1Header, Dm1Data), false, J1939TimestampUnit.Milliseconds,
                                       out reassembled, out psCollision);

            Assert.Null(f.ParseError);
            Assert.NotNull(f.J1939);
            Assert.False(f.IsTxEcho);
            Assert.Equal(J1939Pgn.Dm1, f.J1939.Pgn);
            Assert.Equal((byte)0x00, f.J1939.SourceAddress);
            Assert.Equal((byte)6, f.J1939.Id.Priority);
            Assert.Equal(Dm1Data, f.J1939.Data);
            Assert.Equal(0, reassembled);
            Assert.Null(psCollision);
        }

        [Fact]
        public void J1939_read_with_echo_on_skips_the_echo_byte_and_reports_the_echo()
        {
            Rp1210Frame echoed = ParseJ1939(Concat(Timestamp256, new byte[] { 0x01 }, Dm1Header, Dm1Data), true);
            Rp1210Frame vehicle = ParseJ1939(Concat(Timestamp256, new byte[] { 0x00 }, Dm1Header, Dm1Data), true);

            Assert.True(echoed.IsTxEcho);
            Assert.False(vehicle.IsTxEcho);
            Assert.Equal(J1939Pgn.Dm1, echoed.J1939.Pgn);
            Assert.Equal(J1939Pgn.Dm1, vehicle.J1939.Pgn);
            Assert.Equal(Dm1Data, echoed.J1939.Data);
        }

        [Fact]
        public void J1939_read_with_echo_off_never_reads_the_first_header_byte_as_an_echo_flag()
        {
            // PGN low byte 0xCA sits where the echo byte would be; with echo off it is PGN, not "echo".
            Rp1210Frame f = ParseJ1939(Concat(Timestamp256, Dm1Header, Dm1Data), false);

            Assert.False(f.IsTxEcho);
        }

        [Fact]
        public void Adapter_timestamp_is_big_endian_and_carried_with_its_unit()
        {
            Rp1210Frame f = ParseJ1939(Concat(Timestamp256, Dm1Header, Dm1Data), false);

            Assert.Equal(256u, f.AdapterTimestamp);
            Assert.Equal(256u, f.J1939.AdapterTimestamp);
            Assert.Equal(J1939TimestampUnit.Milliseconds, f.J1939.AdapterTimestampUnit);
            Assert.Equal(J1939TimestampSource.Adapter, f.J1939.TimestampSource);
        }

        [Fact]
        public void Unknown_timestamp_unit_stamps_from_the_host_clock()
        {
            int reassembled;
            string psCollision;
            Rp1210Frame f = ParseJ1939(Concat(Timestamp256, Dm1Header, Dm1Data), false, J1939TimestampUnit.Unknown,
                                       out reassembled, out psCollision);

            Assert.Equal(J1939TimestampSource.HostClock, f.J1939.TimestampSource);
        }

        [Fact]
        public void Pdu1_destination_comes_from_the_destination_byte()
        {
            // Request (PGN 0xEA00) from the tool 0xF9 to the engine 0x00, asking for DM1.
            byte[] header = { 0x00, 0xEA, 0x00, 0x06, 0xF9, 0x00 };
            int reassembled;
            string psCollision;
            Rp1210Frame f = ParseJ1939(Concat(Timestamp256, header, new byte[] { 0xCA, 0xFE, 0x00 }), false,
                                       J1939TimestampUnit.Milliseconds, out reassembled, out psCollision);

            Assert.Equal(J1939Pgn.Request, f.J1939.Pgn);
            Assert.Equal((byte)0xF9, f.J1939.SourceAddress);
            Assert.Equal((byte)0x00, f.J1939.DestinationAddress);
            Assert.Null(psCollision);
        }

        [Fact]
        public void Pdu1_pgn_with_a_stray_ps_byte_uses_the_destination_byte_and_says_so()
        {
            byte[] header = { 0x17, 0xEA, 0x00, 0x06, 0xF9, 0x00 };   // PS 0x17 disagrees with DA 0x00
            int reassembled;
            string psCollision;
            Rp1210Frame f = ParseJ1939(Concat(Timestamp256, header, new byte[] { 0xCA, 0xFE, 0x00 }), false,
                                       J1939TimestampUnit.Milliseconds, out reassembled, out psCollision);

            Assert.Null(f.ParseError);
            Assert.Equal(J1939Pgn.Request, f.J1939.Pgn);
            Assert.Equal((byte)0x00, f.J1939.DestinationAddress);
            Assert.NotNull(psCollision);
            Assert.Contains("0x17", psCollision);
        }

        [Fact]
        public void Pdu2_ignores_the_destination_byte()
        {
            byte[] header = { 0xCA, 0xFE, 0x00, 0x06, 0x00, 0x05 };   // DA 0x05 is meaningless on a PDU2 group
            Rp1210Frame f = ParseJ1939(Concat(Timestamp256, header, Dm1Data), false);

            Assert.Equal(J1939Pgn.Dm1, f.J1939.Pgn);
            Assert.Equal(J1939Pgn.GlobalAddress, f.J1939.DestinationAddress);
            Assert.True(f.J1939.IsBroadcast);
        }

        [Fact]
        public void Priority_byte_keeps_only_its_low_three_bits()
        {
            byte[] header = { 0xCA, 0xFE, 0x00, 0xFB, 0x00, 0xFF };   // 0xFB: reserved bits set, priority 3
            Rp1210Frame f = ParseJ1939(Concat(Timestamp256, header, Dm1Data), false);

            Assert.Equal((byte)3, f.J1939.Id.Priority);
        }

        [Fact]
        public void Short_j1939_buffer_is_a_parse_error_not_a_message()
        {
            Rp1210Frame f = ParseJ1939(Concat(Timestamp256, new byte[] { 0xCA, 0xFE, 0x00, 0x06, 0x00 }), false);

            Assert.False(string.IsNullOrEmpty(f.ParseError));
            Assert.Null(f.J1939);
        }

        [Fact]
        public void Echo_byte_counts_towards_the_minimum_length()
        {
            // 4 + 6 bytes is a valid empty-payload frame with echo off, one byte short with echo on.
            byte[] raw = Concat(Timestamp256, Dm1Header);

            Assert.Null(ParseJ1939(raw, false).ParseError);
            Assert.False(string.IsNullOrEmpty(ParseJ1939(raw, true).ParseError));
        }

        [Fact]
        public void Pgn_wider_than_18_bits_is_a_parse_error_and_keeps_the_payload()
        {
            byte[] header = { 0xCA, 0xFE, 0x04, 0x06, 0x00, 0xFF };   // high PGN byte 0x04 sets bit 18
            Rp1210Frame f = ParseJ1939(Concat(Timestamp256, header, Dm1Data), false);

            Assert.Null(f.J1939);
            Assert.Contains("18-bit", f.ParseError);
            Assert.Equal(Dm1Data, f.Payload);
        }

        [Fact]
        public void More_than_eight_data_bytes_is_flagged_as_driver_reassembly_but_still_delivered()
        {
            byte[] data = new byte[20];
            for (int i = 0; i < data.Length; i++) data[i] = (byte)i;
            int reassembled;
            string psCollision;
            Rp1210Frame f = ParseJ1939(Concat(Timestamp256, Dm1Header, data), false, J1939TimestampUnit.Milliseconds,
                                       out reassembled, out psCollision);

            Assert.Equal(20, reassembled);
            Assert.NotNull(f.J1939);
            Assert.Equal(20, f.J1939.Length);
        }

        // ------------------------------------------------------------------
        //  CAN read
        // ------------------------------------------------------------------

        [Fact]
        public void Can_extended_identifier_is_big_endian_and_surfaces_as_j1939()
        {
            byte[] raw = Concat(Timestamp256, new byte[] { 0x01, 0x18, 0xFE, 0xCA, 0x00 }, Dm1Data);
            Rp1210Frame f = ParseCan(raw, false);

            Assert.Null(f.ParseError);
            Assert.True(f.Can.IsExtended);
            Assert.Equal(0x18FECA00u, f.Can.CanId);
            Assert.Equal(Dm1Data, f.Can.Data);
            Assert.NotNull(f.J1939);
            Assert.Equal(J1939Pgn.Dm1, f.J1939.Pgn);
        }

        [Fact]
        public void Can_standard_identifier_is_not_turned_into_j1939()
        {
            byte[] raw = Concat(Timestamp256, new byte[] { 0x00, 0x07, 0xDF }, new byte[] { 0x02, 0x01, 0x00 });
            Rp1210Frame f = ParseCan(raw, false);

            Assert.False(f.Can.IsExtended);
            Assert.Equal(0x7DFu, f.Can.CanId);
            Assert.Null(f.J1939);
        }

        [Fact]
        public void Can_echo_byte_is_honoured_only_when_echo_is_on()
        {
            byte[] raw = Concat(Timestamp256, new byte[] { 0x01, 0x01, 0x18, 0xFE, 0xCA, 0x00 }, Dm1Data);
            Rp1210Frame f = ParseCan(raw, true);

            Assert.True(f.IsTxEcho);
            Assert.True(f.Can.IsTxEcho);
            Assert.Equal(0x18FECA00u, f.Can.CanId);
        }

        [Fact]
        public void Can_identifier_truncated_by_the_buffer_is_a_parse_error()
        {
            Rp1210Frame f = ParseCan(Concat(Timestamp256, new byte[] { 0x01, 0x18, 0xFE }), false);

            Assert.False(string.IsNullOrEmpty(f.ParseError));
            Assert.Null(f.Can);
        }

        // ------------------------------------------------------------------
        //  Write buffers
        // ------------------------------------------------------------------

        [Fact]
        public void J1939_write_buffer_has_no_timestamp_and_no_echo_byte()
        {
            byte[] buf = Rp1210Provider.BuildJ1939WriteBuffer(6, J1939Pgn.Request, 0xF9, 0x00, new byte[] { 0xCA, 0xFE, 0x00 });

            Assert.Equal(new byte[] { 0x00, 0xEA, 0x00, 0x06, 0xF9, 0x00, 0xCA, 0xFE, 0x00 }, buf);
        }

        [Fact]
        public void J1939_write_buffer_masks_priority_to_three_bits()
        {
            byte[] buf = Rp1210Provider.BuildJ1939WriteBuffer(0xFF, J1939Pgn.Dm1, 0x00, 0xFF, null);

            Assert.Equal(6, buf.Length);
            Assert.Equal((byte)0x07, buf[3]);
        }

        [Fact]
        public void J1939_write_buffer_round_trips_through_the_read_parser()
        {
            byte[] written = Rp1210Provider.BuildJ1939WriteBuffer(3, 0xF004u, 0x00, 0xFF, Dm1Data);
            Rp1210Frame f = ParseJ1939(Concat(Timestamp256, written), false);

            Assert.Equal(0xF004u, f.J1939.Pgn);
            Assert.Equal((byte)3, f.J1939.Id.Priority);
            Assert.Equal((byte)0x00, f.J1939.SourceAddress);
            Assert.Equal(Dm1Data, f.J1939.Data);
        }

        [Fact]
        public void Can_write_buffer_puts_the_identifier_msb_first_and_masks_it()
        {
            byte[] ext = Rp1210Provider.BuildCanWriteBuffer(0xF8FECA00u, true, new byte[] { 0xAA });
            byte[] std = Rp1210Provider.BuildCanWriteBuffer(0xF7DFu, false, null);

            Assert.Equal(new byte[] { 0x01, 0x18, 0xFE, 0xCA, 0x00, 0xAA }, ext);
            Assert.Equal(new byte[] { 0x00, 0x07, 0xDF }, std);
        }

        // ------------------------------------------------------------------
        //  Timestamp scaling
        // ------------------------------------------------------------------

        [Theory]
        [InlineData(1, 123456u, 123456u)]          // microsecond ticks pass through
        [InlineData(1000, 123456u, 123456u)]       // millisecond ticks pass through
        [InlineData(100, 50u, 5u)]                 // 100 us per tick: rescaled to ms
        [InlineData(10000, 7u, 70u)]               // 10 ms per tick
        public void Timestamp_weight_scaling(int weightUs, uint raw, uint expected)
        {
            Assert.Equal(expected, Rp1210Provider.ScaleTimestamp(raw, weightUs));
        }
    }
}
