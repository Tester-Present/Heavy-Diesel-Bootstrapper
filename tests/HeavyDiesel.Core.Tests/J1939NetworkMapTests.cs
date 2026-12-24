using System;
using HeavyDiesel.J1939;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>
    /// J1939NetworkMap - per-node and per-PGN bookkeeping, rate windows, silence, discard
    /// accounting and clock epochs. Every time value is passed in, so nothing here sleeps.
    /// </summary>
    public class J1939NetworkMapTests
    {
        private const uint Eec1 = 61444;
        private const uint Et1 = 65262;

        private static void Frame(J1939NetworkMap map, uint pgn, byte sourceAddress, double atMs)
        {
            map.Observe(pgn, sourceAddress, 255, new byte[8], atMs, false);
        }

        private static J1939NodeObservation NodeFor(J1939NetworkSnapshot snapshot, byte sourceAddress)
        {
            J1939NodeObservation node;
            Assert.True(snapshot.TryGetNode(sourceAddress, out node));
            return node;
        }

        // -----------------------------------------------------------------
        // Bookkeeping, rates and silence
        // -----------------------------------------------------------------

        [Fact]
        public void Nothing_observed_has_its_own_headline()
        {
            J1939NetworkSnapshot snapshot = new J1939NetworkMap().Evaluate(0.0);

            Assert.Equal(0, snapshot.NodeCount);
            Assert.Equal("No J1939 traffic observed", snapshot.Headline);
            Assert.Null(snapshot.TimebaseNote);
        }

        [Fact]
        public void Nodes_and_groups_are_counted_and_ordered()
        {
            J1939NetworkMap map = new J1939NetworkMap();
            Frame(map, Et1, 0x21, 0.0);
            Frame(map, Et1, 0x00, 0.0);
            Frame(map, Eec1, 0x00, 10.0);
            Frame(map, J1939Pgn.Dm1, 0x00, 20.0);

            J1939NetworkSnapshot snapshot = map.Evaluate(100.0);

            Assert.Equal(2, snapshot.NodeCount);
            Assert.Equal(3, snapshot.UniquePgnCount);
            Assert.Equal(4L, snapshot.TotalMessages);
            Assert.Equal((byte)0x00, snapshot.Nodes[0].SourceAddress);
            Assert.Equal((byte)0x21, snapshot.Nodes[1].SourceAddress);
            Assert.Equal(Eec1, snapshot.Nodes[0].Pgns[0].Pgn);
            Assert.Equal(J1939Pgn.Dm1, snapshot.Nodes[0].Pgns[1].Pgn);
            Assert.Equal(Et1, snapshot.Nodes[0].Pgns[2].Pgn);
            Assert.Equal("2 node(s) heard, 3 distinct PGN(s), 4 message(s)", snapshot.Headline);
        }

        [Fact]
        public void Payload_is_copied_on_observe()
        {
            J1939NetworkMap map = new J1939NetworkMap();
            byte[] payload = { 1, 2, 3 };
            map.Observe(Et1, 0x00, 255, payload, 0.0, false);
            payload[0] = 99;

            J1939PgnObservation group = NodeFor(map.Evaluate(1.0), 0x00).Pgns[0];
            Assert.Equal((byte)1, group.LastPayload[0]);
            Assert.Equal("01 02 03", group.LastPayloadHex);
        }

        [Fact]
        public void Period_and_rate_come_from_the_arrival_times()
        {
            J1939NetworkMap map = new J1939NetworkMap();
            for (int i = 0; i < 10; i++)
            {
                Frame(map, Eec1, 0x00, 100.0 * i);    // every 100 ms, 0..900
            }

            J1939NodeObservation before = NodeFor(map.Evaluate(500.0), 0x00);
            Assert.Equal(0.0, before.MessagesPerSecond, 6);      // no window has completed

            J1939NetworkSnapshot snapshot = map.Evaluate(1200.0);
            J1939NodeObservation node = NodeFor(snapshot, 0x00);
            J1939PgnObservation eec1 = node.Pgns[0];

            Assert.Equal(10L, eec1.Count);
            Assert.Equal(100.0, eec1.AverageIntervalMs, 6);
            Assert.Equal(100.0, eec1.LastIntervalMs, 6);
            Assert.Equal(300.0, eec1.AgeMs, 6);
            Assert.InRange(node.MessagesPerSecond, 8.3, 8.4);    // 10 messages over the 1200 ms window

            // A node that stops transmitting does not keep reporting its last busy second.
            Assert.Equal(0.0, NodeFor(map.Evaluate(2300.0), 0x00).MessagesPerSecond, 6);
        }

        [Fact]
        public void A_single_message_has_no_interval()
        {
            J1939NetworkMap map = new J1939NetworkMap();
            Frame(map, Eec1, 0x00, 0.0);

            J1939PgnObservation group = NodeFor(map.Evaluate(10.0), 0x00).Pgns[0];
            Assert.True(double.IsNaN(group.LastIntervalMs));
            Assert.True(double.IsNaN(group.AverageIntervalMs));
        }

        [Fact]
        public void A_node_goes_silent_after_the_threshold_and_back_when_heard()
        {
            J1939NetworkMap map = new J1939NetworkMap();
            Assert.Equal(5000.0, map.SilentAfterMs, 6);
            Frame(map, Et1, 0x21, 900.0);

            Assert.False(NodeFor(map.Evaluate(5900.0), 0x21).IsSilent);

            J1939NetworkSnapshot silent = map.Evaluate(5901.0);
            Assert.True(NodeFor(silent, 0x21).IsSilent);
            Assert.Equal(1, silent.SilentNodeCount);
            Assert.EndsWith("; 1 node(s) silent", silent.Headline);
            Assert.Contains("SILENT for 5.0 s", NodeFor(silent, 0x21).ToString());

            Frame(map, Et1, 0x21, 6000.0);
            Assert.False(NodeFor(map.Evaluate(6100.0), 0x21).IsSilent);
        }

        [Fact]
        public void Silent_threshold_must_be_positive_and_finite()
        {
            J1939NetworkMap map = new J1939NetworkMap();
            Assert.Throws<ArgumentOutOfRangeException>(delegate { map.SilentAfterMs = 0.0; });
            Assert.Throws<ArgumentOutOfRangeException>(delegate { map.SilentAfterMs = double.NaN; });
            Assert.Throws<ArgumentOutOfRangeException>(delegate { map.Evaluate(double.PositiveInfinity); });
            Assert.Throws<ArgumentNullException>(delegate { map.Observe(Et1, 0x00, 255, null, 0.0, false); });
        }

        [Fact]
        public void Resolvers_are_used_and_a_throwing_one_degrades()
        {
            J1939NetworkMap map = new J1939NetworkMap();
            map.PgnNameResolver = delegate(uint pgn) { if (pgn == Eec1) throw new InvalidOperationException(); return "Engine Temperature 1"; };
            map.NameResolver = delegate(byte sa) { return sa == 0x00 ? new J1939Name(0x800000FF00000001UL) : null; };
            Frame(map, Eec1, 0x00, 0.0);
            Frame(map, Et1, 0x00, 0.0);
            Frame(map, Et1, 0x21, 0.0);

            J1939NetworkSnapshot snapshot = map.Evaluate(10.0);
            J1939NodeObservation engine = NodeFor(snapshot, 0x00);

            Assert.True(engine.NameKnown);
            Assert.False(NodeFor(snapshot, 0x21).NameKnown);
            Assert.False(engine.Pgns[0].PgnNameKnown);
            Assert.Equal("Engine Temperature 1", engine.Pgns[1].PgnName);
        }

        // -----------------------------------------------------------------
        // Item 10: untimed messages are counted, under their own label
        // -----------------------------------------------------------------

        [Fact]
        public void A_message_with_a_non_finite_timestamp_is_counted_but_not_put_on_a_node()
        {
            J1939NetworkMap map = new J1939NetworkMap();
            Frame(map, Eec1, 0x00, double.NaN);
            Frame(map, Eec1, 0x00, double.NegativeInfinity);

            J1939NetworkSnapshot snapshot = map.Evaluate(10.0);

            Assert.Equal(0, snapshot.NodeCount);
            Assert.Equal(0L, snapshot.TotalMessages);
            Assert.Equal(2L, snapshot.UntimedMessageCount);
            Assert.Contains("2 message(s) discarded - non-finite arrival timestamp", snapshot.TimebaseNote);

            map.Clear();
            Assert.Equal(0L, map.Evaluate(0.0).UntimedMessageCount);
        }

        // -----------------------------------------------------------------
        // Item 1: a clock regression is an epoch change, and recovers
        // -----------------------------------------------------------------

        [Fact]
        public void After_an_adapter_counter_wrap_ages_rates_and_periods_recover()
        {
            J1939NetworkMap map = new J1939NetworkMap();
            for (int i = 0; i < 10; i++)
            {
                Frame(map, Eec1, 0x00, 4294000.0 + (100.0 * i));
            }

            map.Evaluate(4295000.0);

            // The microsecond counter wraps; frames keep coming every 100 ms.
            for (int i = 0; i < 12; i++)
            {
                Frame(map, Eec1, 0x00, 10.0 + (100.0 * i));      // 10 .. 1110
            }

            J1939NetworkSnapshot snapshot = map.Evaluate(1200.0);
            J1939NodeObservation node = NodeFor(snapshot, 0x00);
            J1939PgnObservation eec1 = node.Pgns[0];

            Assert.Equal(1, snapshot.EpochChangeCount);
            Assert.Contains("clock epoch changed 1 time(s)", snapshot.TimebaseNote);

            Assert.False(node.IsSilent);
            Assert.Equal(90.0, node.AgeMs, 6);
            Assert.Equal(1110.0, node.LastSeenMs, 6);
            Assert.Equal(10.0, node.FirstSeenMs, 6);
            Assert.Equal(22L, node.MessageCount);
            Assert.InRange(node.MessagesPerSecond, 9.9, 10.1);   // window rolled at 1010

            Assert.Equal(100.0, eec1.LastIntervalMs, 6);
            Assert.Equal(100.0, eec1.AverageIntervalMs, 6);
            Assert.Equal(22L, eec1.Count);
        }

        [Fact]
        public void Nodes_not_heard_since_an_epoch_change_read_silent_with_unknown_age()
        {
            J1939NetworkMap map = new J1939NetworkMap();
            Frame(map, Eec1, 0x00, 4294000.0);
            Frame(map, Et1, 0x21, 4294100.0);
            Frame(map, Et1, 0x00, 4294100.0);
            map.Evaluate(4294200.0);

            Frame(map, Eec1, 0x00, 10.0);
            J1939NetworkSnapshot snapshot = map.Evaluate(20.0);
            J1939NodeObservation engine = NodeFor(snapshot, 0x00);
            J1939NodeObservation body = NodeFor(snapshot, 0x21);

            Assert.True(body.IsSilent);
            Assert.True(double.IsNaN(body.AgeMs));
            Assert.Equal(0.0, body.MessagesPerSecond, 6);
            Assert.True(double.IsNaN(body.Pgns[0].AgeMs));
            Assert.Equal(1, snapshot.SilentNodeCount);

            // The engine was re-heard on EEC1 but not yet on ET1.
            Assert.False(engine.IsSilent);
            Assert.Equal(10.0, engine.AgeMs, 6);
            Assert.Equal(10.0, engine.Pgns[0].AgeMs, 6);
            Assert.True(double.IsNaN(engine.Pgns[1].AgeMs));
            Assert.True(double.IsNaN(engine.Pgns[0].LastIntervalMs));     // never measured across the boundary
        }

        [Fact]
        public void A_restarted_evaluation_clock_is_an_epoch_change_too()
        {
            J1939NetworkMap map = new J1939NetworkMap();
            Frame(map, Eec1, 0x00, 10000.0);
            map.Evaluate(10500.0);

            J1939NetworkSnapshot restarted = map.Evaluate(100.0);
            J1939NodeObservation node = NodeFor(restarted, 0x00);

            Assert.Equal(1, restarted.EpochChangeCount);
            Assert.Contains("the evaluation clock went back", restarted.TimebaseNote);
            Assert.True(node.IsSilent);
            Assert.True(double.IsNaN(node.AgeMs));

            Frame(map, Eec1, 0x00, 150.0);
            J1939NodeObservation back = NodeFor(map.Evaluate(200.0), 0x00);
            Assert.False(back.IsSilent);
            Assert.Equal(50.0, back.AgeMs, 6);
        }

        [Fact]
        public void Reordering_inside_the_tolerance_never_gives_a_negative_interval()
        {
            J1939NetworkMap map = new J1939NetworkMap();
            Frame(map, Eec1, 0x00, 1000.0);
            Frame(map, Eec1, 0x00, 900.0);                         // stamped 100 ms earlier

            J1939NetworkSnapshot snapshot = map.Evaluate(1000.0);
            J1939PgnObservation group = NodeFor(snapshot, 0x00).Pgns[0];

            Assert.Equal(0, snapshot.EpochChangeCount);
            Assert.Null(snapshot.TimebaseNote);
            Assert.True(double.IsNaN(group.LastIntervalMs));
            Assert.Equal(100.0, group.AverageIntervalMs, 6);
            Assert.Equal(1000.0, group.LastSeenMs, 6);

            Frame(map, Eec1, 0x00, 1100.0);
            Assert.Equal(100.0, NodeFor(map.Evaluate(1100.0), 0x00).Pgns[0].LastIntervalMs, 6);
        }

        [Fact]
        public void An_evaluation_clock_on_another_epoch_is_reported_as_two_clocks()
        {
            J1939NetworkMap map = new J1939NetworkMap();
            map.Evaluate(100000.0);
            Frame(map, Eec1, 0x00, 50.0);

            J1939NetworkSnapshot snapshot = map.Evaluate(100010.0);

            Assert.Equal(0, snapshot.EpochChangeCount);
            Assert.Contains("two clocks mixed", snapshot.TimebaseNote);
            Assert.Contains("DEGRADED: ", snapshot.ToString());
        }

        [Fact]
        public void Clear_drops_the_epoch_history()
        {
            J1939NetworkMap map = new J1939NetworkMap();
            Frame(map, Eec1, 0x00, 4294000.0);
            Frame(map, Eec1, 0x00, 10.0);
            Assert.Equal(1, map.GetSnapshot().EpochChangeCount);

            map.Clear();
            J1939NetworkSnapshot snapshot = map.Evaluate(0.0);
            Assert.Equal(0, snapshot.EpochChangeCount);
            Assert.Null(snapshot.TimebaseNote);
            Assert.Equal(0, map.NodeCount);
        }

        // -----------------------------------------------------------------
        // Item 9: which clock Observe(J1939Message) uses, and the explicit overload
        // -----------------------------------------------------------------

        [Fact]
        public void Observe_message_uses_the_message_timestamp()
        {
            J1939Message adapterStamped = J1939Message.FromAdapter(
                J1939Id.Create(3, Eec1, 0x00), new byte[8], 4000000000u, J1939TimestampUnit.Microseconds);

            J1939NetworkMap map = new J1939NetworkMap();
            map.Observe(adapterStamped);

            Assert.Equal(4000000.0, NodeFor(map.GetSnapshot(), 0x00).LastSeenMs, 6);
        }

        [Fact]
        public void Observe_message_with_an_explicit_time_ignores_the_adapter_clock()
        {
            J1939Message adapterStamped = J1939Message.FromAdapter(
                J1939Id.Create(3, Eec1, 0x00), new byte[8], 4000000000u, J1939TimestampUnit.Microseconds);

            J1939NetworkMap map = new J1939NetworkMap();
            map.Observe(adapterStamped, 50.0);
            map.Observe((J1939Message)null, 60.0);                 // ignored, like the one-argument form

            J1939NetworkSnapshot snapshot = map.Evaluate(60.0);
            J1939NodeObservation node = NodeFor(snapshot, 0x00);

            Assert.Equal(50.0, node.LastSeenMs, 6);
            Assert.Equal(10.0, node.AgeMs, 6);
            Assert.Equal(1L, snapshot.TotalMessages);
            Assert.Null(snapshot.TimebaseNote);
            Assert.False(node.Pgns[0].LastWasMultiFrame);
        }
    }
}
