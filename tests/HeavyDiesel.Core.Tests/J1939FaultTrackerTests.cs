using System;
using HeavyDiesel.J1939;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>
    /// J1939FaultTracker - the Unheard / NoActiveFaults / ActiveFaults / Stale / Undecodable
    /// state machine, DM1 ageing, the bus headline, discard accounting and clock epochs.
    /// Every time value is passed in, so nothing here sleeps.
    /// </summary>
    public class J1939FaultTrackerTests
    {
        // Lamps all 00, flash all 11, then the J1939-73 "no active DTC" form (SPN 0 / FMI 0 / OC 0).
        private static readonly byte[] ClearDm1 = { 0x00, 0xFF, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF };

        // Amber warning (bits 4-3 = 01), SPN 100 FMI 18 OC 3.
        private static readonly byte[] AmberDm1 = { 0x04, 0xFF, 0x64, 0x00, 0x12, 0x03, 0xFF, 0xFF };

        // Red stop (bits 6-5 = 01), SPN 110 FMI 0 OC 1.
        private static readonly byte[] RedStopDm1 = { 0x10, 0xFF, 0x6E, 0x00, 0x00, 0x01, 0xFF, 0xFF };

        // Amber lamp commanded with no code listed.
        private static readonly byte[] LampOnlyDm1 = { 0x04, 0xFF, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF };

        // MIL 01 + flash 10: "off, class C DTC active"; the other lamps 00 / 11.
        private static readonly byte[] ClassCDm1 = { 0x40, 0xBF, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF };

        // Too short to carry lamp bytes: nothing can be decoded.
        private static readonly byte[] UndecodableDm1 = { 0x00 };

        private static J1939DtcReport Dm1(byte[] payload, byte sourceAddress)
        {
            return J1939Diagnostics.ParseDm1(payload, sourceAddress);
        }

        private static J1939EcuFaultEntry EntryFor(J1939BusFaultSnapshot snapshot, byte sourceAddress)
        {
            J1939EcuFaultEntry entry;
            Assert.True(snapshot.TryGetEntry(sourceAddress, out entry));
            return entry;
        }

        // -----------------------------------------------------------------
        // States
        // -----------------------------------------------------------------

        [Fact]
        public void Nothing_received_is_unknown_not_clear()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            J1939BusFaultSnapshot snapshot = tracker.Evaluate(1000.0);

            Assert.False(snapshot.AnythingReceived);
            Assert.Empty(snapshot.Entries);
            Assert.Equal("No DM1 or DM2 received - fault state UNKNOWN (this is not the same as no faults)", snapshot.Headline);
        }

        [Fact]
        public void An_address_never_heard_from_is_an_explicit_unheard_entry()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            J1939EcuFaultEntry entry = tracker.GetEntry(0x17);

            Assert.Equal(J1939EcuFaultState.Unheard, entry.ActiveState);
            Assert.False(entry.HasBeenHeard);
            Assert.True(double.IsNaN(entry.Dm1AgeMs));
            Assert.Null(entry.Dm1Lamps);
            Assert.Contains("no DM1 received - active fault state UNKNOWN", entry.Headline);
            Assert.Equal("No DM1 received - lamp state unknown", entry.LampHeadline);

            J1939EcuFaultEntry missing;
            Assert.False(tracker.TryGetEntry(0x17, out missing));
            Assert.Null(missing);
        }

        [Fact]
        public void A_current_no_active_dtc_dm1_is_the_only_all_clear()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(ClearDm1, 0x03), 1000.0);

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(1250.0);
            J1939EcuFaultEntry entry = EntryFor(snapshot, 0x03);

            Assert.Equal(J1939EcuFaultState.NoActiveFaults, entry.ActiveState);
            Assert.Equal(250.0, entry.Dm1AgeMs, 6);
            Assert.False(entry.Dm1Stale);
            Assert.Equal(1, snapshot.ReportingEcuCount);
            Assert.Equal("No faults reported - 0 active code(s) across 0 of 1 reporting ECU(s)", snapshot.Headline);
            Assert.Equal("SA 0x03: no active faults reported (DM1 250 ms old)", entry.Headline);
            Assert.Null(snapshot.DegradedNotice);
        }

        [Fact]
        public void A_dm1_with_a_code_and_a_lamp_is_active_faults()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 0.0);

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(400.0);
            J1939EcuFaultEntry entry = EntryFor(snapshot, 0x00);

            Assert.Equal(J1939EcuFaultState.ActiveFaults, entry.ActiveState);
            Assert.Single(entry.ActiveDtcs);
            Assert.Equal(100u, entry.ActiveDtcs[0].Spn);
            Assert.Equal(J1939LampSeverity.Warning, entry.EffectiveLampSeverity);
            Assert.Equal(J1939LampSeverity.Warning, snapshot.WorstLampSeverity);
            Assert.Equal(1, snapshot.FaultedEcuCount);
            Assert.Equal("AMBER WARNING lamp on - 1 active code(s) across 1 of 1 reporting ECU(s)", snapshot.Headline);
            Assert.Equal(
                "SA 0x00: 1 active code(s) - AMBER WARNING lamp on - fault present, immediate stop not required (DM1 400 ms old)",
                entry.Headline);
            Assert.Contains("SPN 100 (no definition loaded) - FMI 18", entry.ActiveDtcDescriptions[0]);
        }

        [Fact]
        public void Red_stop_leads_the_bus_headline()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 0.0);
            tracker.OnDtcReport(Dm1(RedStopDm1, 0x0B), 10.0);

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(100.0);

            Assert.Equal(J1939LampSeverity.StopNow, snapshot.WorstLampSeverity);
            Assert.Equal(2, snapshot.TotalActiveDtcCount);
            Assert.Equal("RED STOP lamp on - stop the machine - 2 active code(s) across 2 of 2 reporting ECU(s)", snapshot.Headline);
        }

        [Fact]
        public void A_lamp_with_no_code_is_active_and_flagged()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(LampOnlyDm1, 0x00), 0.0);

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(100.0);
            J1939EcuFaultEntry entry = EntryFor(snapshot, 0x00);

            Assert.Equal(J1939EcuFaultState.ActiveFaults, entry.ActiveState);
            Assert.True(entry.LampOnWithoutCodes);
            Assert.True(snapshot.AnyLampOnWithoutCodes);
            Assert.Contains("[lamp commanded on with no code listed]", entry.Headline);
            Assert.Contains("commands a lamp on without listing a code", snapshot.DegradedNotice);
        }

        [Fact]
        public void A_class_c_indication_is_active_faults_without_a_lit_lamp()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(ClassCDm1, 0x00), 0.0);

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(100.0);
            J1939EcuFaultEntry entry = EntryFor(snapshot, 0x00);

            Assert.Equal(J1939EcuFaultState.ActiveFaults, entry.ActiveState);
            Assert.Equal(J1939LampSeverity.None, entry.EffectiveLampSeverity);
            Assert.False(entry.LampOnWithoutCodes);
            Assert.DoesNotContain("No faults", snapshot.Headline);
            Assert.StartsWith("No lamp commanded - 0 active code(s) across 1 of 1 reporting ECU(s)", snapshot.Headline);
        }

        [Fact]
        public void A_dm1_that_yields_nothing_is_undecodable_not_clear()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(UndecodableDm1, 0x00), 0.0);

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(100.0);
            J1939EcuFaultEntry entry = EntryFor(snapshot, 0x00);

            Assert.Equal(J1939EcuFaultState.Undecodable, entry.ActiveState);
            Assert.True(entry.IsMalformed);
            Assert.Contains("DM1 received but not decodable", entry.Headline);
            Assert.Equal(1, snapshot.UndecodableEcuCount);
            Assert.Contains("could not be decoded", snapshot.DegradedNotice);
        }

        // -----------------------------------------------------------------
        // Item 4: an undecodable ECU must never let the headline say "No faults"
        // -----------------------------------------------------------------

        [Fact]
        public void Bus_headline_with_only_an_undecodable_dm1_says_unknown_not_no_faults()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(UndecodableDm1, 0x00), 0.0);

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(100.0);

            Assert.Equal(0, snapshot.ReportingEcuCount);
            Assert.DoesNotContain("No faults", snapshot.Headline);
            Assert.Equal(
                "1 ECU(s) undecodable - fault state UNKNOWN; no decodable current DM1 from any of 1 known ECU(s)",
                snapshot.Headline);
        }

        [Fact]
        public void Bus_headline_with_a_clear_ecu_and_an_undecodable_one_still_says_unknown()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(ClearDm1, 0x03), 0.0);
            tracker.OnDtcReport(Dm1(UndecodableDm1, 0x0B), 0.0);

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(100.0);

            Assert.Equal(1, snapshot.ReportingEcuCount);
            Assert.Equal(1, snapshot.UndecodableEcuCount);
            Assert.DoesNotContain("No faults", snapshot.Headline);
            Assert.Equal(
                "1 ECU(s) undecodable - fault state UNKNOWN - 0 active code(s) across 0 of 1 reporting ECU(s)",
                snapshot.Headline);
        }

        [Fact]
        public void Bus_headline_with_a_lamp_and_an_undecodable_ecu_names_both()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 0.0);
            tracker.OnDtcReport(Dm1(UndecodableDm1, 0x0B), 0.0);

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(100.0);

            Assert.Equal(
                "AMBER WARNING lamp on - 1 active code(s) across 1 of 1 reporting ECU(s); 1 ECU(s) undecodable - fault state UNKNOWN",
                snapshot.Headline);
        }

        // -----------------------------------------------------------------
        // Staleness
        // -----------------------------------------------------------------

        [Fact]
        public void Dm1_goes_stale_only_after_three_missed_periods()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            Assert.Equal(3000.0, tracker.StaleAfterMs, 6);

            // 1 Hz, then silence.
            tracker.OnDtcReport(Dm1(RedStopDm1, 0x00), 0.0);
            tracker.OnDtcReport(Dm1(RedStopDm1, 0x00), 1000.0);
            tracker.OnDtcReport(Dm1(RedStopDm1, 0x00), 2000.0);

            J1939BusFaultSnapshot atLimit = tracker.Evaluate(5000.0);
            Assert.Equal(J1939EcuFaultState.ActiveFaults, EntryFor(atLimit, 0x00).ActiveState);
            Assert.Equal(J1939LampSeverity.StopNow, atLimit.WorstLampSeverity);

            J1939BusFaultSnapshot past = tracker.Evaluate(5001.0);
            J1939EcuFaultEntry entry = EntryFor(past, 0x00);
            Assert.Equal(J1939EcuFaultState.Stale, entry.ActiveState);
            Assert.True(entry.Dm1Stale);
            Assert.Equal(3, entry.Dm1ReportCount);

            // A lamp that stopped being re-asserted cannot be claimed as lit.
            Assert.Equal(J1939LampSeverity.StopNow, entry.ReportedLampSeverity);
            Assert.Equal(J1939LampSeverity.None, entry.EffectiveLampSeverity);
            Assert.Equal(J1939LampSeverity.None, past.WorstLampSeverity);
            Assert.Equal(
                "No current DM1 from any of 1 known ECU(s) - fault state UNKNOWN (nothing newer than 3000 ms)",
                past.Headline);
            Assert.Contains("DM1 STALE (3.0 s since last broadcast) - active fault state UNKNOWN", entry.Headline);
            Assert.StartsWith("DM1 stale (3.0 s) - lamp state unknown; last reported: RED STOP", entry.LampHeadline);
        }

        [Fact]
        public void A_stale_ecu_is_counted_apart_and_never_drives_the_lamp()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(RedStopDm1, 0x00), 0.0);
            tracker.OnDtcReport(Dm1(ClearDm1, 0x03), 3500.0);

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(4000.0);

            Assert.Equal(1, snapshot.StaleEcuCount);
            Assert.Equal(1, snapshot.ReportingEcuCount);
            Assert.Equal(0, snapshot.TotalActiveDtcCount);
            Assert.Equal(J1939LampSeverity.None, snapshot.WorstLampSeverity);
            Assert.Equal(
                "No faults reported - 0 active code(s) across 0 of 1 reporting ECU(s); 1 ECU(s) stale - their state is UNKNOWN",
                snapshot.Headline);
            Assert.Contains("fault state is unknown, not clear", snapshot.DegradedNotice);
        }

        [Fact]
        public void A_new_dm1_brings_a_stale_ecu_back()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 0.0);
            Assert.Equal(J1939EcuFaultState.Stale, EntryFor(tracker.Evaluate(10000.0), 0x00).ActiveState);

            tracker.OnDtcReport(Dm1(ClearDm1, 0x00), 10100.0);
            Assert.Equal(J1939EcuFaultState.NoActiveFaults, EntryFor(tracker.Evaluate(10200.0), 0x00).ActiveState);
        }

        [Fact]
        public void Stale_threshold_is_configurable_but_cannot_be_disabled()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.StaleAfterMs = 1500.0;
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 0.0);

            Assert.Equal(J1939EcuFaultState.Stale, EntryFor(tracker.Evaluate(1501.0), 0x00).ActiveState);
            Assert.Throws<ArgumentOutOfRangeException>(delegate { tracker.StaleAfterMs = 0.0; });
            Assert.Throws<ArgumentOutOfRangeException>(delegate { tracker.StaleAfterMs = double.NaN; });
            Assert.Throws<ArgumentOutOfRangeException>(delegate { tracker.StaleAfterMs = double.PositiveInfinity; });
        }

        [Fact]
        public void Dm2_uses_its_own_ask_again_threshold()
        {
            byte[] dm2 = { 0x00, 0xFF, 0x66, 0x00, 0x04, 0x02, 0xFF, 0xFF };   // SPN 102 FMI 4
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(J1939Diagnostics.ParseDm2(dm2, 0x00), 0.0);

            J1939EcuFaultEntry fresh = EntryFor(tracker.Evaluate(29000.0), 0x00);
            Assert.True(fresh.HasDm2);
            Assert.False(fresh.Dm2Stale);
            Assert.Equal(1, fresh.PreviouslyActiveDtcCount);

            // DM2 alone says nothing about ACTIVE faults.
            Assert.Equal(J1939EcuFaultState.Unheard, fresh.ActiveState);

            Assert.True(EntryFor(tracker.Evaluate(30001.0), 0x00).Dm2Stale);

            tracker.Dm2StaleAfterMs = 0.0;
            Assert.False(EntryFor(tracker.Evaluate(90000.0), 0x00).Dm2Stale);
        }

        [Fact]
        public void Without_evaluate_ages_are_measured_to_the_last_report_and_say_so()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 0.0);
            tracker.OnDtcReport(Dm1(ClearDm1, 0x03), 60000.0);

            J1939BusFaultSnapshot snapshot = tracker.GetSnapshot();

            Assert.True(snapshot.AgeReferenceIsLastReport);
            Assert.Equal(60000.0, snapshot.ReferenceTimeMs, 6);
            Assert.Contains("nothing can expire until Evaluate is called", snapshot.DegradedNotice);
        }

        // -----------------------------------------------------------------
        // Item 10: discard accounting with correct labels
        // -----------------------------------------------------------------

        [Fact]
        public void A_report_without_a_source_address_is_counted_as_unattributed()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(J1939Diagnostics.ParseDm1(AmberDm1), 0.0);

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(10.0);

            Assert.False(tracker.AnythingReceived);
            Assert.Equal(1, snapshot.UnattributedReportCount);
            Assert.Equal(0, snapshot.UntimedReportCount);
            Assert.Contains("1 report(s) discarded - no source address", snapshot.DegradedNotice);
        }

        [Fact]
        public void A_report_with_a_non_finite_timestamp_is_counted_as_untimed_not_unattributed()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), double.NaN);
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), double.PositiveInfinity);

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(10.0);

            Assert.Equal(0, tracker.TrackedEcuCount);
            Assert.Equal(2, snapshot.UntimedReportCount);
            Assert.Equal(0, snapshot.UnattributedReportCount);
            Assert.Contains("2 report(s) discarded - non-finite arrival timestamp, could not be aged", snapshot.DegradedNotice);
            Assert.DoesNotContain("no source address", snapshot.DegradedNotice);
        }

        [Fact]
        public void Evaluate_refuses_a_non_finite_now_and_onreport_refuses_null()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            Assert.Throws<ArgumentOutOfRangeException>(delegate { tracker.Evaluate(double.NaN); });
            Assert.Throws<ArgumentNullException>(delegate { tracker.OnDtcReport(null, 0.0); });
        }

        // -----------------------------------------------------------------
        // Item 1: clock regression is an epoch change, and recovers
        // -----------------------------------------------------------------

        [Fact]
        public void A_fresh_dm1_after_an_adapter_counter_wrap_is_current_not_stale()
        {
            // A microsecond adapter's 32-bit counter, divided by 1000, wraps at 4294967.296 ms.
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(RedStopDm1, 0x00), 4294000.0);
            Assert.Equal(J1939LampSeverity.StopNow, tracker.Evaluate(4294500.0).WorstLampSeverity);

            tracker.OnDtcReport(Dm1(RedStopDm1, 0x00), 10.0);
            J1939BusFaultSnapshot after = tracker.Evaluate(20.0);
            J1939EcuFaultEntry entry = EntryFor(after, 0x00);

            Assert.Equal(J1939EcuFaultState.ActiveFaults, entry.ActiveState);
            Assert.False(entry.Dm1Stale);
            Assert.Equal(10.0, entry.Dm1AgeMs, 6);
            Assert.Equal(J1939LampSeverity.StopNow, after.WorstLampSeverity);
            Assert.StartsWith("RED STOP lamp on", after.Headline);

            // Loud about it, and only once.
            Assert.Equal(1, after.EpochChangeCount);
            Assert.True(after.TimebaseSuspect);
            Assert.Contains("clock epoch changed 1 time(s)", after.TimebaseNote);
            Assert.Contains("message timestamps went back", after.TimebaseNote);

            tracker.OnDtcReport(Dm1(RedStopDm1, 0x00), 1010.0);
            J1939BusFaultSnapshot later = tracker.Evaluate(1100.0);
            Assert.Equal(1, later.EpochChangeCount);
            Assert.Equal(J1939EcuFaultState.ActiveFaults, EntryFor(later, 0x00).ActiveState);
        }

        [Fact]
        public void Reports_from_before_an_epoch_change_are_stale_with_unknown_age_until_heard_again()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 4294000.0);
            tracker.OnDtcReport(Dm1(ClearDm1, 0x03), 4294100.0);
            tracker.Evaluate(4294200.0);

            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 10.0);
            J1939BusFaultSnapshot snapshot = tracker.Evaluate(20.0);
            J1939EcuFaultEntry quiet = EntryFor(snapshot, 0x03);

            Assert.Equal(J1939EcuFaultState.Stale, quiet.ActiveState);
            Assert.True(double.IsNaN(quiet.Dm1AgeMs));
            Assert.Contains("received before a clock change, age unknown", quiet.Headline);
            Assert.Contains("received before a clock change, age unknown", quiet.LampHeadline);
            Assert.Equal(1, snapshot.StaleEcuCount);

            tracker.OnDtcReport(Dm1(ClearDm1, 0x03), 30.0);
            Assert.Equal(J1939EcuFaultState.NoActiveFaults, EntryFor(tracker.Evaluate(40.0), 0x03).ActiveState);
        }

        [Fact]
        public void A_restarted_evaluation_clock_is_an_epoch_change_too()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 5000.0);
            Assert.Equal(J1939EcuFaultState.ActiveFaults, EntryFor(tracker.Evaluate(5100.0), 0x00).ActiveState);

            J1939BusFaultSnapshot restarted = tracker.Evaluate(5.0);
            J1939EcuFaultEntry entry = EntryFor(restarted, 0x00);

            Assert.Equal(1, restarted.EpochChangeCount);
            Assert.Contains("the evaluation clock went back", restarted.TimebaseNote);
            Assert.Equal(J1939EcuFaultState.Stale, entry.ActiveState);
            Assert.True(double.IsNaN(entry.Dm1AgeMs));

            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 10.0);
            J1939BusFaultSnapshot recovered = tracker.Evaluate(15.0);
            Assert.Equal(J1939EcuFaultState.ActiveFaults, EntryFor(recovered, 0x00).ActiveState);
            Assert.Equal(1, recovered.EpochChangeCount);
        }

        [Fact]
        public void A_small_backwards_step_is_reordering_not_an_epoch_change()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 2000.0);
            tracker.OnDtcReport(Dm1(AmberDm1, 0x03), 1100.0);     // 900 ms back: inside the tolerance

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(2100.0);

            Assert.Equal(0, snapshot.EpochChangeCount);
            Assert.Null(snapshot.TimebaseNote);
            Assert.False(snapshot.TimebaseSuspect);
            Assert.Equal(J1939EcuFaultState.ActiveFaults, EntryFor(snapshot, 0x03).ActiveState);
        }

        [Fact]
        public void Ages_are_never_negative()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 1000.0);

            // The UI tick lags the frame by 400 ms: inside the tolerance, so no complaint,
            // and the age is "just arrived", never -400.
            J1939BusFaultSnapshot snapshot = tracker.Evaluate(600.0);
            J1939EcuFaultEntry entry = EntryFor(snapshot, 0x00);

            Assert.True(entry.Dm1AgeMs >= 0.0);
            Assert.Equal(0.0, entry.Dm1AgeMs, 6);
            Assert.Null(snapshot.TimebaseNote);
        }

        [Fact]
        public void An_evaluation_clock_behind_the_reports_is_reported_as_two_clocks()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 100000.0);    // adapter ticks in ...

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(50.0);   // ... host Stopwatch out

            Assert.Equal(0, snapshot.EpochChangeCount);
            Assert.True(snapshot.AgeReferenceIsLastReport);
            Assert.Contains("behind the newest message timestamp", snapshot.TimebaseNote);
        }

        [Fact]
        public void Reports_stamped_long_before_the_evaluation_clock_are_reported_as_two_clocks()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.Evaluate(100000.0);                              // session clock ...
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 50.0);          // ... adapter ticks behind it

            J1939BusFaultSnapshot snapshot = tracker.Evaluate(100010.0);

            Assert.Equal(0, snapshot.EpochChangeCount);
            Assert.Contains("before the evaluation clock's last reading - two clocks mixed", snapshot.TimebaseNote);
        }

        [Fact]
        public void An_epoch_change_resets_the_note_latch_but_keeps_reporting_the_change()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 100000.0);
            Assert.Contains("behind the newest message timestamp", tracker.Evaluate(50.0).TimebaseNote);

            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 10.0);           // 100 s back: new epoch
            J1939BusFaultSnapshot snapshot = tracker.Evaluate(20.0);

            Assert.Equal(1, snapshot.EpochChangeCount);
            Assert.StartsWith("clock epoch changed 1 time(s)", snapshot.TimebaseNote);
            Assert.DoesNotContain("behind the newest message timestamp", snapshot.TimebaseNote);
            Assert.Contains(snapshot.TimebaseNote, snapshot.DegradedNotice);
        }

        [Fact]
        public void Every_wrap_is_counted()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            for (int wrap = 0; wrap < 3; wrap++)
            {
                tracker.OnDtcReport(Dm1(ClearDm1, 0x00), 4294000.0);
                tracker.Evaluate(4294100.0);
                tracker.OnDtcReport(Dm1(ClearDm1, 0x00), 10.0);
                tracker.Evaluate(20.0);
            }

            // Three steps back, three epochs. The jumps forward between them are not
            // regressions and change nothing.
            J1939BusFaultSnapshot snapshot = tracker.Evaluate(30.0);
            Assert.Equal(J1939EcuFaultState.NoActiveFaults, EntryFor(snapshot, 0x00).ActiveState);
            Assert.Equal(3, snapshot.EpochChangeCount);
            Assert.Contains("clock epoch changed 3 time(s)", snapshot.TimebaseNote);
        }

        [Fact]
        public void Clear_drops_reports_counters_and_epoch_history()
        {
            J1939FaultTracker tracker = new J1939FaultTracker();
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 4294000.0);
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 10.0);
            tracker.OnDtcReport(J1939Diagnostics.ParseDm1(AmberDm1), 10.0);
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), double.NaN);

            tracker.Clear();
            J1939BusFaultSnapshot snapshot = tracker.Evaluate(0.0);

            Assert.False(snapshot.AnythingReceived);
            Assert.Equal(0, snapshot.EpochChangeCount);
            Assert.Equal(0, snapshot.UnattributedReportCount);
            Assert.Equal(0, snapshot.UntimedReportCount);
            Assert.Null(snapshot.TimebaseNote);
        }

        // -----------------------------------------------------------------
        // Resolvers
        // -----------------------------------------------------------------

        [Fact]
        public void A_throwing_spn_resolver_degrades_to_no_definition_loaded()
        {
            J1939FaultTracker tracker = new J1939FaultTracker(delegate(uint spn) { throw new InvalidOperationException("database offline"); });
            tracker.NameResolver = delegate(byte sa) { throw new InvalidOperationException("claim map offline"); };
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 0.0);

            J1939EcuFaultEntry entry = EntryFor(tracker.Evaluate(10.0), 0x00);

            Assert.False(entry.NameKnown);
            Assert.Contains("SPN 100 (no definition loaded)", entry.ActiveDtcDescriptions[0]);
        }

        [Fact]
        public void A_resolved_name_is_shown_and_cloned()
        {
            J1939Name claimed = new J1939Name(0x800000FF00000001UL);
            J1939FaultTracker tracker = new J1939FaultTracker(delegate(uint spn) { return spn == 100u ? "Engine Oil Pressure" : null; });
            tracker.NameResolver = delegate(byte sa) { return sa == 0x00 ? claimed : null; };
            tracker.OnDtcReport(Dm1(AmberDm1, 0x00), 0.0);

            J1939EcuFaultEntry entry = EntryFor(tracker.Evaluate(10.0), 0x00);

            Assert.True(entry.NameKnown);
            Assert.NotSame(claimed, entry.Name);
            Assert.StartsWith("SA 0x00 NAME 0x800000FF00000001: ", entry.Headline);
            Assert.StartsWith("SPN 100 (Engine Oil Pressure) - FMI 18", entry.ActiveDtcDescriptions[0]);
        }
    }
}
