using System;
using HeavyDiesel.J1939;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>SAE J1939-73 - DTC packing, lamp status, DM1/DM2 parsing and requests.</summary>
    public class J1939DiagnosticsTests
    {
        // SPN 100 (0x64) FMI 18, OC 3, CM 0  ->  64 00 12 03
        private static readonly byte[] Spn100Fmi18 = { 0x64, 0x00, 0x12, 0x03 };

        [Fact]
        public void Version4_dtc_decodes_spn_fmi_oc()
        {
            J1939Dtc dtc = J1939Diagnostics.DecodeDtc(Spn100Fmi18);

            Assert.Equal(100u, dtc.Spn);
            Assert.Equal((byte)18, dtc.Fmi);
            Assert.Equal((byte)3, dtc.OccurrenceCount);
            Assert.Equal((byte)0, dtc.ConversionMethod);
            Assert.False(dtc.ConversionUncertain);
            Assert.Equal(J1939SpnConversionVersion.Version4, dtc.SelectedConversionVersion);
        }

        [Fact]
        public void Version4_dtc_carries_the_three_high_spn_bits_in_byte_3()
        {
            // SPN 0x7FFFF (max), FMI 31, OC 0x7F: FF FF FF 7F
            J1939Dtc max = J1939Diagnostics.DecodeDtc(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F });
            Assert.Equal(J1939Dtc.MAX_SPN, max.Spn);
            Assert.Equal((byte)31, max.Fmi);
            Assert.False(max.OccurrenceCountAvailable);

            // SPN 520192 (first proprietary, 0x7F000): 00 F0 E0 01 -> high bits 0b111 in byte 3 bits 8..6
            J1939Dtc prop = J1939Diagnostics.DecodeDtc(new byte[] { 0x00, 0xF0, 0xE0, 0x01 });
            Assert.Equal(520192u, prop.Spn);
            Assert.True(prop.IsProprietarySpn);
            Assert.Equal((byte)0, prop.Fmi);
        }

        [Fact]
        public void Legacy_conversion_method_is_flagged_not_silently_decoded()
        {
            // CM bit set: versions 1-3 are ambiguous without knowing the sender.
            J1939Dtc dtc = J1939Diagnostics.DecodeDtc(new byte[] { 0x64, 0x00, 0x12, 0x83 });

            Assert.Equal((byte)1, dtc.ConversionMethod);
            Assert.True(dtc.ConversionUncertain);
            Assert.Equal(3, dtc.SpnCandidates.Length);
            Assert.Equal((byte)3, dtc.OccurrenceCount);
        }

        [Fact]
        public void Dtc_decode_refuses_short_input()
        {
            Assert.Throws<ArgumentException>(delegate { J1939Diagnostics.DecodeDtc(new byte[3]); });
            Assert.Throws<ArgumentOutOfRangeException>(delegate { J1939Diagnostics.DecodeDtc(new byte[6], 3); });
            Assert.Throws<ArgumentNullException>(delegate { J1939Diagnostics.DecodeDtc(null); });
        }

        [Theory]
        [InlineData(0, "most severe")]
        [InlineData(5, "open circuit")]
        [InlineData(11, "root cause not known")]
        [InlineData(19, "received network data in error")]
        [InlineData(21, "data drifted low")]
        [InlineData(25, "reserved")]
        [InlineData(31, "condition exists")]
        public void Fmi_text_is_from_the_j1939_73_table(byte fmi, string fragment)
        {
            Assert.Contains(fragment, J1939Diagnostics.FmiDescription(fmi));
        }

        [Fact]
        public void Every_valid_fmi_has_a_description_and_32_is_invalid()
        {
            for (int fmi = 0; fmi <= J1939Dtc.MAX_FMI; fmi++)
            {
                Assert.False(string.IsNullOrEmpty(J1939Diagnostics.FmiDescription((byte)fmi)));
                Assert.DoesNotContain("invalid", J1939Diagnostics.FmiDescription((byte)fmi));
            }

            Assert.Contains("invalid", J1939Diagnostics.FmiDescription(32));
        }

        [Fact]
        public void Lamp_bits_decode_mil_rsl_awl_pl_from_msb()
        {
            // MIL off (00), RSL on (01), AWL not available (11), PL off (00) = 0b00_01_11_00 = 0x1C
            // flash: MIL dnf (11), RSL fast (01), AWL slow (00), PL dnf (11)    = 0b11_01_00_11 = 0xD3
            J1939LampStatus lamps = J1939Diagnostics.DecodeLampStatus(0x1C, 0xD3);

            Assert.Equal(J1939LampCommand.Off, lamps.MalfunctionIndicator.Command);
            Assert.Equal(J1939LampCommand.On, lamps.RedStop.Command);
            Assert.Equal(J1939LampCommand.NotAvailable, lamps.AmberWarning.Command);
            Assert.Equal(J1939LampCommand.Off, lamps.Protect.Command);
            Assert.Equal(J1939LampFlash.DoNotFlash, lamps.MalfunctionIndicator.Flash);
            Assert.Equal(J1939LampFlash.FastFlash, lamps.RedStop.Flash);
            Assert.Equal(J1939LampFlash.SlowFlash, lamps.AmberWarning.Flash);
            Assert.True(lamps.IsStopNow);
            Assert.Equal(J1939LampSeverity.StopNow, lamps.Severity);
        }

        [Fact]
        public void Mil_on_with_flash_10_is_off_class_c_and_every_view_agrees()
        {
            // MIL 01 (bits 8-7), others 00: 0x40. Flash: MIL 10, others 11: 0xBF.
            J1939LampStatus lamps = J1939Diagnostics.DecodeLampStatus(0x40, 0xBF);
            J1939Lamp mil = lamps.MalfunctionIndicator;

            Assert.Equal(J1939LampCommand.On, mil.Command);
            Assert.Equal("off, class C DTC active", mil.Description);
            Assert.False(mil.IsOn);
            Assert.True(mil.IndicatesClassCDtc);
            Assert.False(mil.IsFlashing);
            Assert.False(lamps.AnyLampOn);
            Assert.True(lamps.ClassCDtcIndicated);
            Assert.Equal(J1939LampSeverity.None, lamps.Severity);
            Assert.Equal("No lamp on - Malfunction Indicator: off, class C DTC active", lamps.Headline);
            Assert.DoesNotContain("MALFUNCTION INDICATOR lamp on", lamps.Headline);
        }

        [Fact]
        public void Flash_10_on_a_non_mil_lamp_is_reserved_and_the_lamp_is_still_on()
        {
            // Amber 01 (bits 4-3): 0x04. Flash: amber 10, others 11: 0xFB.
            J1939LampStatus lamps = J1939Diagnostics.DecodeLampStatus(0x04, 0xFB);

            Assert.True(lamps.AmberWarning.IsOn);
            Assert.False(lamps.AmberWarning.IndicatesClassCDtc);
            Assert.Equal("on (SAE reserved flash command)", lamps.AmberWarning.Description);
            Assert.False(lamps.ClassCDtcIndicated);
            Assert.Equal(J1939LampSeverity.Warning, lamps.Severity);
        }

        [Fact]
        public void Mil_on_steady_is_on()
        {
            J1939LampStatus lamps = J1939Diagnostics.DecodeLampStatus(0x40, 0xFF);

            Assert.True(lamps.MalfunctionIndicator.IsOn);
            Assert.Equal(J1939LampSeverity.Emissions, lamps.Severity);
            Assert.Equal("MALFUNCTION INDICATOR lamp on - emissions-related fault", lamps.Headline);
        }

        [Fact]
        public void All_lamps_off_needs_all_four_commands_to_be_00()
        {
            J1939LampStatus off = J1939Diagnostics.DecodeLampStatus(0x00, 0xFF);
            Assert.True(off.AllLampsOff);
            Assert.Equal("All lamps off", off.Headline);

            // 0xFC: MIL, red stop and amber 11 (not available), protect 00.
            J1939LampStatus mostlyNotAvailable = J1939Diagnostics.DecodeLampStatus(0xFC, 0xFF);
            Assert.False(mostlyNotAvailable.AllLampsOff);
            Assert.False(mostlyNotAvailable.AnyLampOn);
            Assert.Equal("No lamp on - not available: Malfunction Indicator, Red Stop, Amber Warning", mostlyNotAvailable.Headline);
            Assert.DoesNotContain("All lamps off", mostlyNotAvailable.Headline);

            J1939LampStatus none = J1939Diagnostics.DecodeLampStatus(0xFF, 0xFF);
            Assert.Equal("No lamp commanded - this ECU reports all four lamps as not available", none.Headline);
        }

        [Fact]
        public void A_reserved_lamp_command_is_named_not_called_off()
        {
            // Red stop 10 (bits 6-5): 0x20.
            J1939LampStatus lamps = J1939Diagnostics.DecodeLampStatus(0x20, 0xFF);

            Assert.False(lamps.AllLampsOff);
            Assert.Equal("No lamp on - Red Stop: SAE reserved lamp command", lamps.Headline);
        }

        [Fact]
        public void A_payload_too_short_for_lamps_is_unknown_not_off()
        {
            J1939LampStatus absent = J1939Diagnostics.ParseDm1(new byte[] { 0x00 }).Lamps;

            Assert.False(absent.IsPresent);
            Assert.False(absent.AllLampsOff);
            Assert.Equal("Lamp status unknown - message too short to carry lamp bytes", absent.Headline);
        }

        [Fact]
        public void Legacy_conversion_always_selects_version_3_and_lists_every_reading()
        {
            // J1939-73 5.7.1.11 worked example (SPN 1208 FMI 3 OC 10), version 3 bytes.
            J1939Dtc v3 = J1939Diagnostics.DecodeDtc(new byte[] { 0xB8, 0x04, 0x03, 0x8A });
            Assert.Equal(J1939SpnConversionVersion.Version3, v3.SelectedConversionVersion);
            Assert.Equal(1208u, v3.Spn);
            Assert.Equal(new J1939SpnCandidate(J1939SpnConversionVersion.Version1, 376864u), v3.SpnCandidates[0]);
            Assert.Equal(new J1939SpnCandidate(J1939SpnConversionVersion.Version2, 9664u), v3.SpnCandidates[1]);
            Assert.Equal(new J1939SpnCandidate(J1939SpnConversionVersion.Version3, 1208u), v3.SpnCandidates[2]);

            // The same SPN in version 1 bytes: v1 now reads 1208, but nothing weighs the
            // candidates - the selection is still version 3, and flagged uncertain.
            J1939Dtc v1Bytes = J1939Diagnostics.DecodeDtc(new byte[] { 0x00, 0x97, 0x03, 0x8A });
            Assert.Equal(J1939SpnConversionVersion.Version3, v1Bytes.SelectedConversionVersion);
            Assert.Equal(1208u, v1Bytes.SpnCandidates[0].Spn);
            Assert.Equal(38656u, v1Bytes.Spn);
            Assert.True(v1Bytes.ConversionUncertain);
        }

        [Fact]
        public void Dm19_alias_is_the_shared_constant()
        {
            Assert.Equal(54016u, J1939Diagnostics.Dm19CalibrationInformation);
            Assert.Equal(J1939Pgn.Dm19, J1939Diagnostics.Dm19CalibrationInformation);
        }

        [Fact]
        public void Dm1_with_two_codes_parses_both()
        {
            // lamps: AWL on (0x04), flash 0xFF; two DTCs; no padding (10 bytes, sent by BAM)
            byte[] payload = { 0x04, 0xFF, 0x64, 0x00, 0x12, 0x03, 0x6E, 0x00, 0x00, 0x01 };
            J1939DtcReport report = J1939Diagnostics.ParseDm1(payload, 0x00);

            Assert.False(report.IsMalformed);
            Assert.True(report.HasFaults);
            Assert.Equal(2, report.Dtcs.Count);
            Assert.Equal(100u, report.Dtcs[0].Spn);
            Assert.Equal(110u, report.Dtcs[1].Spn);
            Assert.Equal((byte)0, report.Dtcs[1].Fmi);
            Assert.Equal(J1939LampSeverity.Warning, report.Lamps.Severity);
            Assert.Equal(J1939Pgn.Dm1, report.Pgn);
            Assert.True(report.SourceAddressKnown);
        }

        [Fact]
        public void Dm1_no_fault_placeholders_are_not_faults()
        {
            // J1939-73: "no active DTCs" is SPN 0 / FMI 0 / OC 0 (recommended) or all ones (legacy), padded with FF.
            J1939DtcReport zeros = J1939Diagnostics.ParseDm1(new byte[] { 0x00, 0xFF, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF });
            J1939DtcReport ones = J1939Diagnostics.ParseDm1(new byte[] { 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF });

            Assert.False(zeros.HasFaults);
            Assert.False(zeros.IsMalformed);
            Assert.False(ones.HasFaults);
            Assert.False(ones.IsMalformed);
        }

        [Fact]
        public void Dm1_partial_trailing_code_is_reported_malformed()
        {
            byte[] payload = { 0x04, 0xFF, 0x64, 0x00, 0x12, 0x03, 0x6E, 0x00, 0x00 };
            J1939DtcReport report = J1939Diagnostics.ParseDm1(payload);

            Assert.True(report.IsMalformed);
            Assert.Single(report.Dtcs);
            Assert.Equal(3, report.TrailingBytesIgnored);
        }

        [Fact]
        public void Dm1_too_short_for_lamps_is_malformed_not_all_clear()
        {
            J1939DtcReport report = J1939Diagnostics.ParseDm1(new byte[] { 0x00 });

            Assert.True(report.IsMalformed);
            Assert.False(report.Lamps.IsPresent);
        }

        [Fact]
        public void Request_payload_is_three_bytes_lsb_first()
        {
            Assert.Equal(new byte[] { 0xEC, 0xFE, 0x00 }, J1939Diagnostics.BuildRequest(65260));
            Assert.Equal(new byte[] { 0x00, 0xD3, 0x00 }, J1939Diagnostics.BuildRequest(J1939Pgn.Dm19));
        }

        [Fact]
        public void Request_message_is_pgn_59904_to_the_destination()
        {
            J1939Message m = J1939Diagnostics.BuildRequestMessage(J1939Pgn.Dm2, 0xF9, 0x00);

            Assert.Equal(J1939Pgn.Request, m.Pgn);
            Assert.Equal((byte)0xF9, m.SourceAddress);
            Assert.Equal((byte)0x00, m.DestinationAddress);
            Assert.Equal(new byte[] { 0xCB, 0xFE, 0x00 }, m.Data);
        }

        [Fact]
        public void Clear_requests_refuse_to_build_a_frame_without_operator_confirmation()
        {
            J1939ClearRequest dm11 = J1939Diagnostics.BuildDm11ClearActiveDtcs(0xF9, 0x00);

            Assert.True(dm11.RequiresOperatorConfirmation);
            Assert.Equal(J1939Pgn.Dm11, dm11.ClearPgn);
            Assert.ThrowsAny<InvalidOperationException>(delegate { dm11.ToMessage(false); });

            J1939Message frame = dm11.ToMessage(true);
            Assert.Equal(J1939Pgn.Request, frame.Pgn);
            Assert.Equal(J1939Diagnostics.BuildRequest(J1939Pgn.Dm11), frame.Data);
        }
    }
}
