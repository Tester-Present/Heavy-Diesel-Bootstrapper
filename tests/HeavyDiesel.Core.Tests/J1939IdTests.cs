using System;
using HeavyDiesel.J1939;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>SAE J1939-21 section 5.1 - 29-bit identifier layout and PDU1/PDU2 rules.</summary>
    public class J1939IdTests
    {
        [Fact]
        public void Pdu2_broadcast_encodes_group_extension_into_pgn()
        {
            J1939Id id = J1939Id.Create(6, J1939Pgn.Dm1, 0x00);

            Assert.Equal(0x18FECA00u, id.Raw);
            Assert.True(id.IsPdu2);
            Assert.False(id.IsPdu1);
            Assert.Equal(J1939Pgn.Dm1, id.Pgn);
            Assert.Equal(J1939Pgn.GlobalAddress, id.DestinationAddress);
            Assert.True(id.IsBroadcast);
            Assert.False(id.IsPeerToPeer);
            Assert.Equal((byte)6, id.Priority);
        }

        [Fact]
        public void Pdu1_destination_lives_in_ps_and_is_masked_out_of_pgn()
        {
            J1939Id id = J1939Id.Create(6, J1939Pgn.Request, 0xF9, 0x00);

            Assert.Equal(0x18EA00F9u, id.Raw);
            Assert.True(id.IsPdu1);
            Assert.Equal(J1939Pgn.Request, id.Pgn);
            Assert.Equal((byte)0x00, id.DestinationAddress);
            Assert.Equal((byte)0xF9, id.SourceAddress);
            Assert.True(id.IsPeerToPeer);
        }

        [Fact]
        public void Pdu1_to_global_is_broadcast_not_peer_to_peer()
        {
            J1939Id id = J1939Id.Create(6, J1939Pgn.Request, 0xF9, J1939Pgn.GlobalAddress);

            Assert.True(id.IsPdu1);
            Assert.True(id.IsBroadcast);
            Assert.False(id.IsPeerToPeer);
        }

        [Theory]
        [InlineData(0x18EAFFF9u, 59904u, 0xFF)]   // Request to global
        [InlineData(0x1CECFF00u, 60416u, 0xFF)]   // TP.CM BAM from engine
        [InlineData(0x1CEB0300u, 60160u, 0x03)]   // TP.DT engine -> transmission
        [InlineData(0x18C80BF9u, 51200u, 0x0B)]   // ETP.CM tool -> brakes
        [InlineData(0x0CF00400u, 61444u, 0xFF)]   // EEC1 (PDU2, priority 3)
        public void Decoding_applies_the_pdu_format_rule(uint raw, uint expectedPgn, byte expectedDa)
        {
            J1939Id id = J1939Id.FromRaw(raw);

            Assert.Equal(expectedPgn, id.Pgn);
            Assert.Equal(expectedDa, id.DestinationAddress);
            Assert.Equal(raw, id.Raw);
        }

        [Fact]
        public void Data_page_and_extended_data_page_are_pgn_bits_16_and_17()
        {
            // EDP=1, DP=0, PF=0xF0, PS=0x01 -> PGN 0x2F001.
            J1939Id id = J1939Id.FromRaw((3u << 26) | (1u << 25) | (0xF0u << 16) | (0x01u << 8) | 0x21u);

            Assert.Equal((byte)1, id.Edp);
            Assert.Equal((byte)0, id.Dp);
            Assert.Equal(0x2F001u, id.Pgn);
            Assert.Equal(id.Raw, J1939Id.Create(3, 0x2F001u, 0x21).Raw);
        }

        [Fact]
        public void Every_pgn_round_trips_through_create()
        {
            for (uint pgn = 0; pgn <= J1939Id.MAX_PGN; pgn++)
            {
                bool pdu1 = ((pgn >> 8) & 0xFF) <= J1939Id.PDU1_PF_MAXIMUM;
                if (pdu1 && (pgn & 0xFF) != 0)
                {
                    continue;
                }

                J1939Id id = pdu1 ? J1939Id.Create(7, pgn, 0x80, 0x42) : J1939Id.Create(7, pgn, 0x80);
                Assert.Equal(pgn, id.Pgn);
                Assert.Equal((byte)0x80, id.SourceAddress);
                Assert.Equal(pdu1 ? (byte)0x42 : J1939Pgn.GlobalAddress, id.DestinationAddress);
            }
        }

        [Fact]
        public void Raw_value_wider_than_29_bits_is_refused()
        {
            J1939Id id;
            Assert.False(J1939Id.TryFromRaw(0x20000000u, out id));
            Assert.False(J1939Id.TryFromRaw(0x80000000u | 0x18FECA00u, out id));
            Assert.Throws<ArgumentOutOfRangeException>(delegate { J1939Id.FromRaw(0xFFFFFFFFu); });
            Assert.True(J1939Id.TryFromRaw(J1939Id.IDENTIFIER_MASK, out id));
        }

        [Fact]
        public void Pdu1_pgn_with_nonzero_low_byte_is_refused()
        {
            Assert.Throws<ArgumentException>(delegate { J1939Id.Create(6, J1939Pgn.Request | 0x12u, 0xF9, 0x00); });
        }

        [Fact]
        public void Pdu2_with_specific_destination_is_refused()
        {
            Assert.Throws<ArgumentException>(delegate { J1939Id.Create(6, J1939Pgn.Dm1, 0xF9, 0x00); });
        }

        [Fact]
        public void Out_of_range_priority_and_pgn_are_refused()
        {
            Assert.Throws<ArgumentOutOfRangeException>(delegate { J1939Id.Create(8, J1939Pgn.Dm1, 0x00); });
            Assert.Throws<ArgumentOutOfRangeException>(delegate { J1939Id.Create(6, J1939Id.MAX_PGN + 1, 0x00); });
        }

        [Fact]
        public void Equality_is_over_the_raw_identifier()
        {
            J1939Id a = J1939Id.FromRaw(0x18FECA00u);
            J1939Id b = J1939Id.Create(6, J1939Pgn.Dm1, 0x00);
            J1939Id c = J1939Id.Create(6, J1939Pgn.Dm1, 0x01);

            Assert.True(a == b);
            Assert.True(a.Equals((object)b));
            Assert.Equal(a.GetHashCode(), b.GetHashCode());
            Assert.True(a != c);
        }

        [Fact]
        public void ToString_is_culture_invariant_and_shows_destination_only_for_pdu1()
        {
            Assert.Equal("PGN 65226 (0xFECA) SA 0x00 prio 6", J1939Id.Create(6, J1939Pgn.Dm1, 0x00).ToString());
            Assert.Equal("PGN 60416 (0xEC00) SA 0xF9 DA 0x00 prio 7",
                J1939Id.Create(7, J1939Pgn.TransportProtocolConnectionManagement, 0xF9, 0x00).ToString());
        }
    }
}
