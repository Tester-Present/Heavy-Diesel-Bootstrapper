using System;
using System.Collections.Generic;
using System.Threading;
using HeavyDiesel.J1939;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>
    /// J1939SpnCatalog and J1939SlotDefinition - loading, the transfer function, the J1939-71
    /// indicator ranges, comma handling, the range cross-check, the atomic snapshot, and the
    /// fault text renderer. Fixtures are hand-written known answers, not SAE data.
    /// </summary>
    public class J1939SpnCatalogTests
    {
        private const uint TestSpn = 4001u;

        private static J1939SpnCatalog CatalogWith(J1939SlotDefinition slot)
        {
            J1939SpnCatalog catalog = new J1939SpnCatalog();
            catalog.Load(
                new[] { new J1939SpnDefinition(TestSpn, "Test Parameter", 65262, "1", slot.SlotId, slot.WidthBits) },
                new[] { slot },
                null, null);
            return catalog;
        }

        private static J1939SlotDefinition Numeric(string scale, string minimum, string maximum, string width)
        {
            return J1939SlotDefinition.CreateFromText(7, "TESTslot", "Quantity", scale, "unit", minimum, maximum, width, "NUM");
        }

        // -----------------------------------------------------------------
        // The shipped self-test and the basics
        // -----------------------------------------------------------------

        [Fact]
        public void The_shipped_known_answer_self_test_passes()
        {
            string report;
            bool passed = J1939SpnCatalogSelfTest.Run(out report);

            Assert.True(passed, report);
            Assert.DoesNotContain("FAIL", report);
        }

        [Fact]
        public void An_empty_catalogue_resolves_nothing_and_refuses_to_scale()
        {
            J1939SpnCatalog catalog = new J1939SpnCatalog();
            double value;
            string unit;
            string why;

            Assert.False(catalog.IsLoaded);
            Assert.False(catalog.TryScale(110u, 100.0, out value, out unit, out why));
            Assert.Contains("no definition", why);
            Assert.Equal("J1939 catalogue: empty - no definition source loaded", catalog.ToString());

            string pgnName;
            Assert.True(catalog.TryGetPgnName(J1939Pgn.AddressClaimed, out pgnName));
        }

        [Fact]
        public void Load_counts_names_definitions_and_usable_slots_separately()
        {
            J1939SpnCatalog catalog = new J1939SpnCatalog();
            Dictionary<uint, string> superset = new Dictionary<uint, string>();
            superset[8249u] = "Hydraulic Pump 1 Case Drain Flow Rate";

            catalog.Load(
                new[]
                {
                    new J1939SpnDefinition(110u, "Engine Coolant Temperature", 65262, "1", 67, 8),
                    new J1939SpnDefinition(190u, "Engine Speed", 61444, "4-5", 68, 16)
                },
                new[]
                {
                    new J1939SlotDefinition(67, "SAEtp01", "Temperature", 1.0, "degC", -40.0, 210.0, 8, J1939SlotKind.Numeric),
                    J1939SlotDefinition.CreateFromText(68, "TESTcomma", "Speed", "0,125", "rpm", "0", "8031.875", "2 bytes", "NUM")
                },
                superset, null);

            Assert.True(catalog.IsLoaded);
            Assert.Equal(3, catalog.SpnCount);
            Assert.Equal(2, catalog.SpnDefinitionCount);
            Assert.Equal(2, catalog.SlotCount);
            Assert.Equal(1, catalog.UsableSlotCount);
            Assert.Equal("Engine Coolant Temperature", catalog.SpnNameLookup(110u));
            Assert.Null(catalog.SpnNameLookup(999u));
        }

        [Fact]
        public void TryScale_applies_raw_times_scale_plus_offset()
        {
            J1939SpnCatalog catalog = CatalogWith(
                new J1939SlotDefinition(67, "SAEtp01", "Temperature", 1.0, "degC", -40.0, 210.0, 8, J1939SlotKind.Numeric));
            double value;
            string unit;
            string why;

            Assert.True(catalog.TryScale(TestSpn, 0.0, out value, out unit, out why));
            Assert.Equal(-40.0, value, 9);
            Assert.Equal("degC", unit);
            Assert.Null(why);

            Assert.True(catalog.TryScale(TestSpn, 126.0, out value, out unit, out why));
            Assert.Equal(86.0, value, 9);
        }

        // -----------------------------------------------------------------
        // Items 3 and 7: the J1939-71 indicator ranges, whatever Maximum says
        // -----------------------------------------------------------------

        [Theory]
        [InlineData(8, 250.0)]
        [InlineData(16, 64255.0)]
        [InlineData(24, 16449535.0)]      // 0xFAFFFF - was 16448250 (0xFAFAFA)
        [InlineData(32, 4211081215.0)]
        public void The_data_ceiling_per_width_is_the_j1939_71_one(int widthBits, double lastDataCode)
        {
            J1939SlotDefinition slot = new J1939SlotDefinition(7, "TESTslot", "Count", 1.0, "count", 0.0,
                lastDataCode, widthBits, J1939SlotKind.Numeric);

            Assert.True(slot.IsUsable, slot.UnusableReason);
            Assert.True(slot.IsRangeCrossChecked);
            Assert.Equal(lastDataCode, slot.MaximumRawCode, 6);
        }

        [Theory]
        [InlineData(8, 250.0, 251.0)]
        [InlineData(16, 64255.0, 64256.0)]
        [InlineData(24, 16449535.0, 16449536.0)]
        [InlineData(32, 4211081215.0, 4211081216.0)]
        public void Codes_in_the_indicator_range_are_refused_even_when_maximum_declares_the_full_width(
            int widthBits, double lastDataCode, double firstIndicatorCode)
        {
            double encodableTop = Math.Pow(2.0, widthBits) - 1.0;

            // A SLOT that declares every encodable code as data: the old widening rule
            // accepted raw 0xFF / 0xFFFF / ... here and scaled "not available" into a reading.
            J1939SlotDefinition slot = new J1939SlotDefinition(7, "TESTslot", "Count", 1.0, "count", 0.0,
                encodableTop, widthBits, J1939SlotKind.Numeric);
            Assert.True(slot.IsUsable, slot.UnusableReason);
            Assert.Equal(lastDataCode, slot.MaximumRawCode, 6);

            J1939SpnCatalog catalog = CatalogWith(slot);
            double value;
            string unit;
            string why;

            Assert.True(catalog.TryScale(TestSpn, lastDataCode, out value, out unit, out why));
            Assert.Equal(lastDataCode, value, 6);

            Assert.False(catalog.TryScale(TestSpn, firstIndicatorCode, out value, out unit, out why));
            Assert.Equal(0.0, value, 9);
            Assert.Equal(string.Empty, unit);
            Assert.Contains("not-available", why);

            Assert.False(catalog.TryScale(TestSpn, encodableTop, out value, out unit, out why));
            Assert.Contains("not-available", why);
        }

        [Fact]
        public void Two_byte_not_available_never_scales_into_a_reading()
        {
            // 0.125 rpm/bit over two bytes, Maximum declared as the full 0..65535 range.
            J1939SpnCatalog catalog = CatalogWith(Numeric("0.125", "0", "8191.875", "2 bytes"));
            double value;
            string unit;
            string why;

            Assert.False(catalog.TryScale(TestSpn, 0xFFFF, out value, out unit, out why));
            Assert.False(catalog.TryScale(TestSpn, 0xFE00, out value, out unit, out why));
            Assert.False(catalog.TryScale(TestSpn, 0xFB00, out value, out unit, out why));
            Assert.True(catalog.TryScale(TestSpn, 0xFAFF, out value, out unit, out why));
            Assert.Equal(8031.875, value, 9);
        }

        [Fact]
        public void Sub_byte_widths_use_the_whole_encodable_range()
        {
            J1939SlotDefinition slot = new J1939SlotDefinition(7, "TESTslot", "Count", 1.0, "count", 0.0, 15.0, 4,
                J1939SlotKind.Numeric);

            Assert.True(slot.IsUsable, slot.UnusableReason);
            Assert.Equal(15.0, slot.MaximumRawCode, 6);
        }

        [Fact]
        public void Negative_and_non_finite_raw_codes_are_refused_with_a_reason()
        {
            J1939SpnCatalog catalog = CatalogWith(Numeric("1", "-40", "210", "1 byte"));
            double value;
            string unit;
            string why;

            Assert.False(catalog.TryScale(TestSpn, -1.0, out value, out unit, out why));
            Assert.Contains("unsigned", why);
            Assert.False(catalog.TryScale(TestSpn, double.NaN, out value, out unit, out why));
            Assert.Contains("finite", why);
        }

        // -----------------------------------------------------------------
        // Item 2: commas are never stripped blindly
        // -----------------------------------------------------------------

        [Fact]
        public void A_decimal_comma_scale_is_refused_not_read_1000_times_too_large()
        {
            J1939SlotDefinition slot = Numeric("0,125", "0", "8031.875", "2 bytes");

            Assert.False(slot.IsUsable);
            Assert.Contains("scale factor '0,125'", slot.UnusableReason);
            Assert.Contains("decimal comma", slot.UnusableReason);
            Assert.True(double.IsNaN(slot.Scale));

            double value;
            string unit;
            string why;
            Assert.False(CatalogWith(slot).TryScale(TestSpn, 8.0, out value, out unit, out why));
            Assert.Contains("0,125", why);
        }

        [Theory]
        [InlineData("0,125")]
        [InlineData("1,5")]
        [InlineData(",5")]
        [InlineData("1,00")]
        [InlineData("1,0000")]
        [InlineData("1,000,5")]
        [InlineData("1.5,000")]
        public void A_malformed_comma_in_the_scale_makes_the_slot_unusable(string scaleText)
        {
            J1939SlotDefinition slot = Numeric(scaleText, "0", null, "1 byte");

            Assert.False(slot.IsUsable);
            Assert.Contains(scaleText, slot.UnusableReason);
            Assert.Contains("scale", slot.UnusableReason);
        }

        [Theory]
        [InlineData("1,000")]
        [InlineData("2,500")]
        [InlineData("-1,250")]
        public void A_single_group_comma_in_the_scale_is_ambiguous_and_refused(string scaleText)
        {
            J1939SlotDefinition slot = Numeric(scaleText, "0", null, "2 bytes");

            Assert.False(slot.IsUsable);
            Assert.Contains("ambiguous", slot.UnusableReason);
            Assert.Contains(scaleText, slot.UnusableReason);
        }

        [Theory]
        [InlineData("-40,0")]
        [InlineData("-1,000")]
        [InlineData("0,5")]
        public void A_comma_in_the_minimum_that_is_not_unambiguous_grouping_is_refused(string minimumText)
        {
            J1939SlotDefinition slot = Numeric("1", minimumText, null, "2 bytes");

            Assert.False(slot.IsUsable);
            Assert.Contains("minimum (the offset)", slot.UnusableReason);
            Assert.Contains(minimumText, slot.UnusableReason);
        }

        [Fact]
        public void Unambiguous_thousands_grouping_is_accepted()
        {
            J1939SlotDefinition withPoint = Numeric("1", "-1,000.5", "63,254.5", "2 bytes");
            Assert.True(withPoint.IsUsable, withPoint.UnusableReason);
            Assert.Equal(-1000.5, withPoint.Offset, 9);
            Assert.Equal(63254.5, withPoint.Maximum, 9);
            Assert.True(withPoint.IsRangeCrossChecked);

            J1939SlotDefinition twoGroups = Numeric("1", "-1,234,567", "4,209,846,648", "4 bytes");
            Assert.True(twoGroups.IsUsable, twoGroups.UnusableReason);
            Assert.Equal(-1234567.0, twoGroups.Offset, 9);
            Assert.Equal(4209846648.0, twoGroups.Maximum, 3);
        }

        [Fact]
        public void An_ambiguous_maximum_takes_the_reading_the_range_corroborates()
        {
            J1939SlotDefinition thousands = Numeric("1", "0", "64,255", "2 bytes");
            Assert.True(thousands.IsUsable, thousands.UnusableReason);
            Assert.Equal(64255.0, thousands.Maximum, 9);
            Assert.True(thousands.IsRangeCrossChecked);

            J1939SlotDefinition decimalComma = Numeric("0.004", "0", "1,000", "1 byte");
            Assert.True(decimalComma.IsUsable, decimalComma.UnusableReason);
            Assert.Equal(1.0, decimalComma.Maximum, 9);

            J1939SlotDefinition neither = Numeric("1", "0", "5,000", "1 byte");
            Assert.False(neither.IsUsable);
            Assert.Contains("ambiguous", neither.UnusableReason);
            Assert.True(double.IsNaN(neither.Maximum));
        }

        [Theory]
        [InlineData("0,5 bytes")]
        [InlineData("1,728 bytes")]
        [InlineData("1,5 bits")]
        public void A_width_with_a_comma_is_not_guessed(string widthText)
        {
            int bits;
            Assert.False(J1939SlotDefinition.TryParseWidthBits(widthText, out bits));
            Assert.Equal(0, bits);
        }

        [Fact]
        public void A_blank_field_is_a_failure_not_a_zero()
        {
            Assert.Contains("scale factor could not be parsed", Numeric(" ", "0", "250", "1 byte").UnusableReason);
            Assert.Contains("minimum could not be parsed", Numeric("1", "", "250", "1 byte").UnusableReason);
        }

        // -----------------------------------------------------------------
        // Item 2: the range cross-check the file header describes
        // -----------------------------------------------------------------

        [Fact]
        public void A_maximum_that_contradicts_scale_and_offset_makes_the_slot_unusable()
        {
            // The old failure mode arriving already typed: a comma-stripped scale of 125
            // beside the declared range of the real 0.125 rpm/bit SLOT.
            J1939SlotDefinition slot = new J1939SlotDefinition(7, "TESTslot", "Speed", 125.0, "rpm", 0.0, 8031.875, 16,
                J1939SlotKind.Numeric);

            Assert.False(slot.IsUsable);
            Assert.False(slot.IsRangeCrossChecked);
            Assert.Contains("declared maximum 8031.875 does not equal", slot.UnusableReason);
        }

        [Fact]
        public void A_deliberately_narrower_declared_range_is_refused_too()
        {
            // -125 offset, 1 %/bit encodes -125..125; a source that publishes -100..100 cannot
            // be told apart from one whose offset or scale was damaged, so it is refused.
            J1939SlotDefinition slot = Numeric("1", "-125", "100", "1 byte");

            Assert.False(slot.IsUsable);
            Assert.Contains("does not equal", slot.UnusableReason);
        }

        [Fact]
        public void Published_rounding_of_the_maximum_is_tolerated()
        {
            J1939SlotDefinition fine = Numeric("0.0078125", "-251", "250.99", "2 bytes");
            Assert.True(fine.IsUsable, fine.UnusableReason);
            Assert.True(fine.IsRangeCrossChecked);

            J1939SlotDefinition veryFine = Numeric("0.000030517578125", "0", "1.96", "2 bytes");
            Assert.True(veryFine.IsUsable, veryFine.UnusableReason);
        }

        [Fact]
        public void A_slot_without_a_maximum_scales_but_says_it_was_not_cross_checked()
        {
            J1939SlotDefinition blank = Numeric("1", "-40", "", "1 byte");
            J1939SlotDefinition unreadable = Numeric("1", "-40", "n/a", "1 byte");
            J1939SlotDefinition typed = new J1939SlotDefinition(7, "T", "Temperature", 1.0, "degC", -40.0, double.NaN, 8,
                J1939SlotKind.Numeric);

            Assert.True(blank.IsUsable);
            Assert.False(blank.IsRangeCrossChecked);
            Assert.True(double.IsNaN(blank.Maximum));
            Assert.True(unreadable.IsUsable);
            Assert.False(unreadable.IsRangeCrossChecked);
            Assert.True(typed.IsUsable);
            Assert.False(typed.IsRangeCrossChecked);
        }

        [Fact]
        public void Non_numeric_kinds_are_never_scaled_whatever_their_range()
        {
            J1939SlotDefinition bits = J1939SlotDefinition.CreateFromText(87, "SAEbs02", "Bit Field", "4", "states", "0", "3", "2 bits", "BIN");

            Assert.False(bits.IsUsable);
            Assert.Contains("bit field", bits.UnusableReason);
        }

        // -----------------------------------------------------------------
        // Threading: one immutable snapshot, swapped atomically
        // -----------------------------------------------------------------

        [Fact]
        public void A_concurrent_reload_never_pairs_one_loads_spn_with_the_others_slot()
        {
            // Load A maps the SPN to SLOT 10 (x1) and also holds SLOT 20 (x3).
            // Load B maps the SPN to SLOT 20 (x2) and also holds SLOT 10 (x5).
            // A whole-snapshot read of raw 10 gives 10 (A) or 20 (B). A torn read - an SPN
            // record from one load with the SLOT table of the other - gives 50 or 30.
            J1939SpnDefinition[] spnsA = { new J1939SpnDefinition(TestSpn, "Torn Read Probe", 65262, "1", 10, 8) };
            J1939SlotDefinition[] slotsA =
            {
                new J1939SlotDefinition(10, "A10", "Count", 1.0, "count", 0.0, 250.0, 8, J1939SlotKind.Numeric),
                new J1939SlotDefinition(20, "A20", "Count", 3.0, "count", 0.0, 750.0, 8, J1939SlotKind.Numeric)
            };
            J1939SpnDefinition[] spnsB = { new J1939SpnDefinition(TestSpn, "Torn Read Probe", 65262, "1", 20, 8) };
            J1939SlotDefinition[] slotsB =
            {
                new J1939SlotDefinition(10, "B10", "Count", 5.0, "count", 0.0, 1250.0, 8, J1939SlotKind.Numeric),
                new J1939SlotDefinition(20, "B20", "Count", 2.0, "count", 0.0, 500.0, 8, J1939SlotKind.Numeric)
            };

            J1939SpnCatalog catalog = new J1939SpnCatalog();
            catalog.Load(spnsA, slotsA, null, null);

            int stop = 0;
            Thread writer = new Thread(delegate()
            {
                for (int i = 0; i < 20000; i++)
                {
                    if ((i & 1) == 0)
                    {
                        catalog.Load(spnsB, slotsB, null, null);
                    }
                    else
                    {
                        catalog.Load(spnsA, slotsA, null, null);
                    }
                }

                Interlocked.Exchange(ref stop, 1);
            });

            writer.IsBackground = true;
            writer.Start();

            int reads = 0;
            int bad = 0;
            string firstBad = null;
            while (Interlocked.CompareExchange(ref stop, 0, 0) == 0 || reads < 1000)
            {
                double value;
                string unit;
                string why;
                bool ok = catalog.TryScale(TestSpn, 10.0, out value, out unit, out why);
                if (!ok || (value != 10.0 && value != 20.0))
                {
                    bad++;
                    if (firstBad == null)
                    {
                        firstBad = ok ? value.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : why;
                    }
                }

                reads++;
            }

            Assert.True(writer.Join(TimeSpan.FromSeconds(30)));
            Assert.Null(firstBad);
            Assert.Equal(0, bad);
        }

        // -----------------------------------------------------------------
        // Item 11: the documented render matches what DecodeDtc actually produces
        // -----------------------------------------------------------------

        [Fact]
        public void The_documented_legacy_render_is_what_the_decoder_produces()
        {
            // J1939-73 5.7.1.11 worked example, version 3 bytes: SPN 1208, FMI 3, OC 10, CM 1.
            J1939Dtc dtc = J1939Diagnostics.DecodeDtc(new byte[] { 0xB8, 0x04, 0x03, 0x8A });

            Assert.Equal(
                "UNCERTAIN SPN 1208 (no definition loaded) - FMI 3: voltage above normal or shorted to high source "
                + "[occurrences 10] [SPN conversion method bit set - legacy encoding, byte order could not be established; "
                + "read as version 3; readings v1=376864, v2=9664, v3=1208]",
                J1939FaultText.DescribeFault(dtc, new J1939SpnCatalog()));
        }

        [Fact]
        public void A_usable_slot_annotates_the_fault_and_an_unusable_one_stays_silent()
        {
            J1939SpnCatalog usable = CatalogWith(
                new J1939SlotDefinition(67, "SAEtp01", "Temperature", 1.0, "degC", -40.0, 210.0, 8, J1939SlotKind.Numeric));
            J1939SpnCatalog unusable = CatalogWith(Numeric("0,125", "0", "8031.875", "2 bytes"));
            J1939Dtc dtc = J1939Diagnostics.DecodeDtc(new byte[] { 0xA1, 0x0F, 0x00, 0x03 });   // SPN 4001 FMI 0 OC 3

            Assert.StartsWith("SPN 4001 Test Parameter [Temperature, degC] - FMI 0", J1939FaultText.DescribeFault(dtc, usable));
            Assert.StartsWith("SPN 4001 Test Parameter - FMI 0", J1939FaultText.DescribeFault(dtc, unusable));
            Assert.DoesNotContain("[Quantity", J1939FaultText.DescribeFault(dtc, unusable));
        }
    }
}
