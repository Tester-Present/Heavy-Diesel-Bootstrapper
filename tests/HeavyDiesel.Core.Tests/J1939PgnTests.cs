using HeavyDiesel.J1939;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>
    /// Pins every protocol constant the stack depends on to its published value, so a
    /// future "correction" that moves one has to change a test that names the source.
    /// </summary>
    public class J1939PgnTests
    {
        [Theory]
        [InlineData(J1939Pgn.TransportProtocolConnectionManagement, 0xEC00u)]        // J1939-21
        [InlineData(J1939Pgn.TransportProtocolDataTransfer, 0xEB00u)]                // J1939-21
        [InlineData(J1939Pgn.ExtendedTransportProtocolConnectionManagement, 0xC800u)] // J1939-21 ETP
        [InlineData(J1939Pgn.ExtendedTransportProtocolDataTransfer, 0xC700u)]        // J1939-21 ETP
        [InlineData(J1939Pgn.AddressClaimed, 0xEE00u)]                                // J1939-81
        [InlineData(J1939Pgn.Request, 0xEA00u)]                                       // J1939-21
        [InlineData(J1939Pgn.Acknowledgement, 0xE800u)]                               // J1939-21
        [InlineData(J1939Pgn.Dm1, 0xFECAu)]                                           // J1939-73
        [InlineData(J1939Pgn.Dm2, 0xFECBu)]
        [InlineData(J1939Pgn.Dm3, 0xFECCu)]
        [InlineData(J1939Pgn.Dm4, 0xFECDu)]
        [InlineData(J1939Pgn.Dm5, 0xFECEu)]
        [InlineData(J1939Pgn.Dm11, 0xFED3u)]
        [InlineData(J1939Pgn.Dm13, 0xDF00u)]
        [InlineData(J1939Pgn.Dm19, 0xD300u)]
        public void Protocol_pgn_has_its_published_value(uint constant, uint expected)
        {
            Assert.Equal(expected, constant);
        }

        [Fact]
        public void Diagnostics_and_pgn_tables_agree_on_dm19()
        {
            Assert.Equal(J1939Pgn.Dm19, J1939Diagnostics.Dm19CalibrationInformation);
        }

        [Fact]
        public void Transport_control_bytes_match_j1939_21()
        {
            Assert.Equal(16, J1939Pgn.TpCmRts);
            Assert.Equal(17, J1939Pgn.TpCmCts);
            Assert.Equal(19, J1939Pgn.TpCmEndOfMsgAck);
            Assert.Equal(32, J1939Pgn.TpCmBam);
            Assert.Equal(255, J1939Pgn.TpCmAbort);
        }

        [Fact]
        public void Transport_timers_match_j1939_21()
        {
            Assert.Equal(200, J1939Pgn.ResponseTimeTrMs);
            Assert.Equal(500, J1939Pgn.HoldTimeThMs);
            Assert.Equal(750, J1939Pgn.ConnectionTimeoutT1Ms);
            Assert.Equal(1250, J1939Pgn.ConnectionTimeoutT2Ms);
            Assert.Equal(1250, J1939Pgn.ConnectionTimeoutT3Ms);
            Assert.Equal(1050, J1939Pgn.ConnectionTimeoutT4Ms);
            Assert.InRange(J1939Pgn.InterPacketDelayMs, 50, 200);   // BAM spacing window
        }

        [Fact]
        public void Transport_size_limits_are_consistent()
        {
            Assert.Equal(J1939Pgn.MaxTransportProtocolPackets * J1939Pgn.TransportProtocolBytesPerPacket,
                J1939Pgn.MaxTransportProtocolPayloadBytes);
            Assert.Equal(16777215L * 7L, (long)J1939Pgn.MaxExtendedTransportProtocolPayloadBytes);
        }

        [Fact]
        public void Reserved_addresses_match_j1939_81()
        {
            Assert.Equal(249, J1939Pgn.ServiceTool1Address);
            Assert.Equal(250, J1939Pgn.ServiceTool2Address);
            Assert.Equal(254, J1939Pgn.NullAddress);
            Assert.Equal(255, J1939Pgn.GlobalAddress);
            Assert.True(J1939Pgn.IsServiceToolAddress(249));
            Assert.True(J1939Pgn.IsServiceToolAddress(250));
            Assert.False(J1939Pgn.IsServiceToolAddress(251));
        }

        [Fact]
        public void Unknown_pgn_is_reported_as_unknown_not_guessed()
        {
            string name;
            Assert.False(J1939Pgn.TryDescribe(65262, out name));
            Assert.Null(name);
            Assert.Equal("PGN 65262 (0xFEEE) (unknown - no definition loaded)", J1939Pgn.Describe(65262));
            Assert.StartsWith("PGN 65226 (0xFECA) DM1", J1939Pgn.Describe(J1939Pgn.Dm1));
        }
    }
}
