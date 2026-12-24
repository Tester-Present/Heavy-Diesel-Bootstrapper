using System;
using System.Collections.Generic;
using HeavyDiesel.J1939;
using HeavyDiesel.Tests.TestSupport;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>
    /// J1939TransportProtocol - J1939-21 BAM, RTS/CTS and ETP in both directions, driven one
    /// frame at a time. Every timer runs off a manual clock.
    /// </summary>
    public class J1939TransportProtocolTests
    {
        private const byte US = 0xF9;
        private const byte ECU = 0x00;
        private const byte OTHER = 0x03;
        private const uint PGN = 65259;

        private sealed class Rig
        {
            public readonly ManualClock Clock;
            public readonly J1939TransportProtocol Tp;
            public readonly List<J1939Message> Sent = new List<J1939Message>();
            public readonly List<J1939TransportMessageEventArgs> Received = new List<J1939TransportMessageEventArgs>();
            public readonly List<J1939TransportMessageEventArgs> Completed = new List<J1939TransportMessageEventArgs>();
            public readonly List<J1939TransportFaultEventArgs> Faults = new List<J1939TransportFaultEventArgs>();
            public Func<J1939Message, bool> Accept = delegate { return true; };

            public Rig(byte address = US, ManualClock clock = null)
            {
                Clock = clock ?? new ManualClock(5000);
                Tp = new J1939TransportProtocol(address, delegate(J1939Message m)
                {
                    bool ok = Accept(m);
                    if (ok) Sent.Add(m);
                    return ok;
                }, Clock);
                Tp.MessageReassembled += delegate(object s, J1939TransportMessageEventArgs e) { Received.Add(e); };
                Tp.MessageSent += delegate(object s, J1939TransportMessageEventArgs e) { Completed.Add(e); };
                Tp.SessionFailed += delegate(object s, J1939TransportFaultEventArgs e) { Faults.Add(e); };
            }

            public void Feed(uint pgn, byte from, byte to, params byte[] data)
            {
                Tp.OnMessageReceived(J1939Message.FromAdapter(J1939Id.Create(7, pgn, from, to), data,
                    (uint)Clock.NowMs, J1939TimestampUnit.Milliseconds));
            }

            public void Cm(byte from, byte to, params byte[] data) { Feed(J1939Pgn.TransportProtocolConnectionManagement, from, to, data); }

            public void Ecm(byte from, byte to, params byte[] data) { Feed(J1939Pgn.ExtendedTransportProtocolConnectionManagement, from, to, data); }

            public void Dt(byte from, byte to, int seq, byte[] payload, int packet)
            {
                Feed(J1939Pgn.TransportProtocolDataTransfer, from, to, Segment(seq, payload, packet));
            }

            public void Edt(byte from, byte to, int seq, byte[] payload, int packet)
            {
                Feed(J1939Pgn.ExtendedTransportProtocolDataTransfer, from, to, Segment(seq, payload, packet));
            }

            public void Run(int ms)
            {
                for (int t = 0; t < ms; t += 5)
                {
                    Clock.Advance(5);
                    Tp.Tick(Clock.NowMs);
                }
            }

            public List<J1939Message> SentControl(byte control)
            {
                return Sent.FindAll(delegate(J1939Message m)
                {
                    return (m.Pgn == J1939Pgn.TransportProtocolConnectionManagement
                            || m.Pgn == J1939Pgn.ExtendedTransportProtocolConnectionManagement)
                        && m.Data[0] == control;
                });
            }

            public int SentData()
            {
                return Sent.FindAll(delegate(J1939Message m)
                {
                    return m.Pgn == J1939Pgn.TransportProtocolDataTransfer
                        || m.Pgn == J1939Pgn.ExtendedTransportProtocolDataTransfer;
                }).Count;
            }
        }

        private static byte[] Payload(int length)
        {
            byte[] p = new byte[length];
            for (int i = 0; i < length; i++) p[i] = (byte)(i * 31 + 7);
            return p;
        }

        private static byte[] Segment(int seq, byte[] payload, int packet)
        {
            byte[] d = { (byte)seq, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
            for (int i = 0; i < 7; i++)
            {
                int at = (packet - 1) * 7 + i;
                if (at < payload.Length) d[i + 1] = payload[at];
            }

            return d;
        }

        private static byte[] Announce(byte control, int size, byte byte4, uint pgn = PGN)
        {
            return new byte[]
            {
                control, (byte)size, (byte)(size >> 8), (byte)((size + 6) / 7), byte4,
                (byte)pgn, (byte)(pgn >> 8), (byte)(pgn >> 16)
            };
        }

        private static byte[] Cts(int count, int next)
        {
            return new byte[] { 0x11, (byte)count, (byte)next, 0xFF, 0xFF, 0xEB, 0xFE, 0x00 };
        }

        private static byte[] Etp(byte control, int a, int b)
        {
            return new byte[] { control, (byte)a, (byte)b, (byte)(b >> 8), (byte)(b >> 16), 0xEB, 0xFE, 0x00 };
        }

        private static byte[] EtpRts(int size)
        {
            return new byte[] { 0x14, (byte)size, (byte)(size >> 8), (byte)(size >> 16), 0, 0xEB, 0xFE, 0x00 };
        }

        // ------------------------------------------------------------------ BAM in

        [Fact]
        public void Bam_reassembles()
        {
            Rig r = new Rig();
            byte[] p = Payload(20);
            r.Cm(ECU, 255, Announce(0x20, 20, 0xFF));
            for (int i = 1; i <= 3; i++) { r.Run(50); r.Dt(ECU, 255, i, p, i); }
            Assert.Equal(p, Assert.Single(r.Received).Payload);
            Assert.Empty(r.Sent);
            Assert.Empty(r.Faults);
        }

        [Fact]
        public void Bam_times_out_on_T1_and_never_transmits_an_abort()
        {
            Rig r = new Rig();
            r.Cm(ECU, 255, Announce(0x20, 20, 0xFF));
            r.Run(J1939Pgn.ConnectionTimeoutT1Ms);
            Assert.Empty(r.Faults);
            r.Run(10);
            Assert.Equal(J1939TransportFault.TimeoutT1, Assert.Single(r.Faults).Fault);
            Assert.Empty(r.Sent);
        }

        [Fact]
        public void Bam_sent_to_one_address_instead_of_everyone_still_completes()
        {
            Rig r = new Rig();
            byte[] p = Payload(20);
            r.Cm(ECU, US, Announce(0x20, 20, 0xFF));
            for (int i = 1; i <= 3; i++) r.Dt(ECU, US, i, p, i);
            Assert.Single(r.Received);
            Assert.Empty(r.Sent);
        }

        [Fact]
        public void A_bus_full_of_broadcasts_does_not_refuse_a_connection()
        {
            Rig r = new Rig();
            r.Tp.MaxConcurrentInboundSessions = 1;
            for (byte sa = 10; sa < 40; sa++) r.Cm(sa, 255, Announce(0x20, 20, 0xFF));
            r.Cm(ECU, US, Announce(0x10, 20, 0xFF));
            Assert.Single(r.SentControl(0x11));
            Assert.Empty(r.Faults);

            r.Cm(OTHER, US, Announce(0x10, 20, 0xFF));
            Assert.Equal(J1939TransportFault.TooManyConcurrentSessions, Assert.Single(r.Faults).Fault);
        }

        // ------------------------------------------------------------------ RTS/CTS in

        [Fact]
        public void Connection_mode_grants_reassembles_and_acknowledges()
        {
            Rig r = new Rig();
            byte[] p = Payload(20);
            r.Cm(ECU, US, Announce(0x10, 20, 0xFF));
            Assert.Equal(new byte[] { 0x11, 3, 1, 0xFF, 0xFF, 0xEB, 0xFE, 0x00 }, Assert.Single(r.Sent).Data);
            for (int i = 1; i <= 3; i++) r.Dt(ECU, US, i, p, i);
            Assert.Equal(p, Assert.Single(r.Received).Payload);
            Assert.Equal(new byte[] { 0x13, 20, 0, 3, 0xFF, 0xEB, 0xFE, 0x00 }, r.Sent[1].Data);
        }

        [Fact]
        public void A_lost_packet_is_not_asked_for_until_the_burst_is_over()
        {
            Rig r = new Rig();
            byte[] p = Payload(35);
            r.Cm(ECU, US, Announce(0x10, 35, 0xFF));
            r.Dt(ECU, US, 1, p, 1);
            r.Dt(ECU, US, 3, p, 3);     // 2 lost
            r.Dt(ECU, US, 4, p, 4);
            Assert.Single(r.SentControl(0x11));

            r.Dt(ECU, US, 5, p, 5);     // last of the burst
            List<J1939Message> cts = r.SentControl(0x11);
            Assert.Equal(2, cts.Count);
            Assert.Equal(4, cts[1].Data[1]);
            Assert.Equal(2, cts[1].Data[2]);

            for (int i = 2; i <= 5; i++) r.Dt(ECU, US, i, p, i);
            Assert.Equal(p, Assert.Single(r.Received).Payload);
            Assert.Empty(r.Faults);
        }

        [Fact]
        public void When_the_tail_is_lost_too_the_regrant_follows_Tr_of_silence()
        {
            Rig r = new Rig();
            byte[] p = Payload(35);
            r.Cm(ECU, US, Announce(0x10, 35, 0xFF));
            r.Dt(ECU, US, 1, p, 1);
            r.Dt(ECU, US, 3, p, 3);
            r.Run(J1939Pgn.ResponseTimeTrMs);
            Assert.Single(r.SentControl(0x11));
            r.Run(10);
            Assert.Equal(2, r.SentControl(0x11).Count);

            for (int i = 2; i <= 5; i++) r.Dt(ECU, US, i, p, i);
            Assert.Single(r.Received);
        }

        [Fact]
        public void Losing_only_the_last_packet_is_a_T1_timeout_with_an_abort()
        {
            Rig r = new Rig();
            byte[] p = Payload(21);
            r.Cm(ECU, US, Announce(0x10, 21, 0xFF));
            r.Dt(ECU, US, 1, p, 1);
            r.Dt(ECU, US, 2, p, 2);
            r.Run(J1939Pgn.ConnectionTimeoutT1Ms);
            Assert.Empty(r.Faults);
            r.Run(10);
            Assert.Equal(J1939TransportFault.TimeoutT1, Assert.Single(r.Faults).Fault);
            Assert.Equal(3, Assert.Single(r.SentControl(0xFF)).Data[1]);
        }

        [Fact]
        public void A_packet_that_is_lost_every_time_ends_the_session_with_reason_5()
        {
            Rig r = new Rig();
            byte[] p = Payload(21);
            r.Cm(ECU, US, Announce(0x10, 21, 0xFF));
            r.Dt(ECU, US, 1, p, 1);
            for (int attempt = 0; attempt < 4; attempt++) r.Dt(ECU, US, 3, p, 3);
            J1939TransportFaultEventArgs f = Assert.Single(r.Faults);
            Assert.Equal(J1939TransportFault.SequenceGap, f.Fault);
            Assert.Equal(5, Assert.Single(r.SentControl(0xFF)).Data[1]);
            Assert.Equal(4, r.SentControl(0x11).Count);
        }

        [Fact]
        public void Abort_for_an_orphan_packet_does_not_name_a_real_PGN()
        {
            Rig r = new Rig();
            r.Dt(ECU, US, 4, Payload(35), 4);
            J1939Message abort = Assert.Single(r.SentControl(0xFF));
            Assert.Equal(new byte[] { 0xFF, 6, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF }, abort.Data);
        }

        [Fact]
        public void Orphan_packets_counted_since_the_last_report_are_reported_when_the_stream_stops()
        {
            Rig r = new Rig();
            byte[] p = Payload(35);
            r.Dt(ECU, 255, 2, p, 2);
            r.Dt(ECU, 255, 3, p, 3);
            r.Dt(ECU, 255, 4, p, 4);
            Assert.Single(r.Faults);
            r.Run(12000);
            Assert.Equal(2, r.Faults.Count);
            Assert.StartsWith("2 further orphan", r.Faults[1].Description);
        }

        // ------------------------------------------------------------------ monitoring

        [Fact]
        public void Other_nodes_conversations_are_ignored_unless_asked_for()
        {
            Rig r = new Rig();
            r.Cm(ECU, OTHER, Announce(0x10, 20, 0xFF));
            r.Dt(ECU, OTHER, 1, Payload(20), 1);
            r.Cm(OTHER, ECU, 0xFF, 1, 0xFF, 0xFF, 0xFF, 0xEB, 0xFE, 0x00);
            r.Cm(ECU, OTHER, 0x77, 0, 0, 0, 0, 0, 0, 0);
            Assert.Empty(r.Faults);
            Assert.Empty(r.Sent);
        }

        [Fact]
        public void A_monitored_transfer_ends_when_its_receiver_aborts_and_we_stay_silent()
        {
            Rig r = new Rig();
            r.Tp.ReassembleForeignSessions = true;
            r.Cm(ECU, OTHER, Announce(0x10, 20, 0xFF));
            Assert.Equal(1, r.Tp.ActiveInboundSessionCount);
            r.Cm(OTHER, ECU, 0xFF, 2, 0xFF, 0xFF, 0xFF, 0xEB, 0xFE, 0x00);
            Assert.Equal(0, r.Tp.ActiveInboundSessionCount);
            Assert.Equal(J1939TransportFault.AbortReceived, Assert.Single(r.Faults).Fault);

            // An extended data packet inside a standard session: ours to abort, theirs not to.
            r.Cm(ECU, OTHER, Announce(0x10, 20, 0xFF));
            r.Edt(ECU, OTHER, 1, Payload(20), 1);
            Assert.Equal(J1939ConnectionAbortReason.None, r.Faults[1].AbortReason);
            Assert.Empty(r.Sent);
        }

        [Fact]
        public void A_receiver_holding_a_monitored_connection_open_keeps_it_alive()
        {
            Rig r = new Rig();
            r.Tp.ReassembleForeignSessions = true;
            byte[] p = Payload(20);
            r.Cm(ECU, OTHER, Announce(0x10, 20, 0xFF));
            for (int i = 0; i < 4; i++) { r.Run(500); r.Cm(OTHER, ECU, Cts(0, 0xFF)); }
            for (int i = 1; i <= 3; i++) r.Dt(ECU, OTHER, i, p, i);
            Assert.Single(r.Received);
            Assert.Empty(r.Faults);
        }

        // ------------------------------------------------------------------ ETP in

        [Fact]
        public void Etp_absorbs_a_repeated_offset_and_replayed_packets()
        {
            Rig r = new Rig();
            r.Tp.ReceiveWindowPackets = 2;
            byte[] p = Payload(28);
            r.Ecm(ECU, US, EtpRts(28));
            r.Ecm(ECU, US, Etp(0x16, 2, 0));
            r.Ecm(ECU, US, Etp(0x16, 2, 0));
            r.Edt(ECU, US, 1, p, 1);
            r.Edt(ECU, US, 1, p, 1);
            r.Edt(ECU, US, 2, p, 2);
            r.Edt(ECU, US, 2, p, 2);     // replayed after the burst, before the next offset
            r.Ecm(ECU, US, Etp(0x16, 2, 2));
            r.Edt(ECU, US, 1, p, 3);
            r.Edt(ECU, US, 2, p, 4);
            Assert.Equal(p, Assert.Single(r.Received).Payload);
            Assert.Empty(r.Faults);
            Assert.Equal(2, r.SentControl(0x15).Count);
        }

        [Fact]
        public void Etp_waits_for_the_end_of_a_broken_burst_too()
        {
            Rig r = new Rig();
            byte[] p = Payload(35);
            r.Ecm(ECU, US, EtpRts(35));
            r.Ecm(ECU, US, Etp(0x16, 5, 0));
            r.Edt(ECU, US, 1, p, 1);
            r.Edt(ECU, US, 3, p, 3);
            r.Edt(ECU, US, 4, p, 4);
            Assert.Single(r.SentControl(0x15));
            r.Edt(ECU, US, 5, p, 5);
            J1939Message cts = r.SentControl(0x15)[1];
            Assert.Equal(4, cts.Data[1]);
            Assert.Equal(2, cts.Data[2]);
            r.Ecm(ECU, US, Etp(0x16, 4, 1));
            for (int i = 1; i <= 4; i++) r.Edt(ECU, US, i, p, i + 1);
            Assert.Equal(p, Assert.Single(r.Received).Payload);
        }

        [Fact]
        public void Etp_offset_in_the_middle_of_a_burst_is_not_reported_as_an_unexpected_CTS()
        {
            Rig r = new Rig();
            r.Ecm(ECU, US, EtpRts(35));
            r.Ecm(ECU, US, Etp(0x16, 5, 0));
            r.Edt(ECU, US, 1, Payload(35), 1);
            r.Ecm(ECU, US, Etp(0x16, 5, 0));
            Assert.Equal(250, Assert.Single(r.SentControl(0xFF)).Data[1]);
        }

        // ------------------------------------------------------------------ sending

        [Fact]
        public void Bam_is_reported_sent_only_when_the_adapter_has_taken_the_last_packet()
        {
            Rig r = new Rig();
            r.Tp.BeginSend(6, PGN, 255, Payload(20));
            r.Run(145);
            Assert.Empty(r.Completed);
            r.Run(10);
            Assert.Single(r.Completed);
            Assert.Equal(3, r.SentData());
            Assert.Empty(r.Faults);
        }

        [Fact]
        public void Bam_whose_last_packet_is_refused_is_a_failure_and_only_a_failure()
        {
            Rig r = new Rig();
            r.Accept = delegate(J1939Message m) { return m.Pgn != J1939Pgn.TransportProtocolDataTransfer || m.Data[0] != 3; };
            r.Tp.BeginSend(6, PGN, 255, Payload(20));
            r.Run(400);
            Assert.Empty(r.Completed);
            J1939TransportFaultEventArgs f = Assert.Single(r.Faults);
            Assert.Equal(J1939TransportFault.TransmitFailed, f.Fault);
            Assert.Equal(J1939TransportKind.Bam, f.Kind);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Single_frame_ends_in_exactly_one_event(bool accepted)
        {
            Rig r = new Rig();
            r.Accept = delegate { return accepted; };
            Assert.True(r.Tp.BeginSend(6, PGN, 255, Payload(8)).Accepted);
            Assert.Equal(accepted ? 1 : 0, r.Completed.Count);
            Assert.Equal(accepted ? 0 : 1, r.Faults.Count);
            if (!accepted) Assert.Equal(J1939TransportKind.SingleFrame, r.Faults[0].Kind);
        }

        [Fact]
        public void A_grant_for_more_than_remains_is_trimmed_not_aborted()
        {
            Rig r = new Rig();
            r.Tp.BeginSend(6, PGN, ECU, Payload(35));
            r.Cm(ECU, US, Cts(3, 1));
            r.Run(200);
            r.Cm(ECU, US, Cts(16, 4));
            r.Run(200);
            Assert.Equal(5, r.SentData());
            r.Cm(ECU, US, 0x13, 35, 0, 5, 0xFF, 0xEB, 0xFE, 0x00);
            Assert.Single(r.Completed);
            Assert.Empty(r.Faults);
        }

        [Fact]
        public void A_grant_that_skips_unsent_packets_is_refused()
        {
            Rig r = new Rig();
            r.Tp.BeginSend(6, PGN, ECU, Payload(35));
            r.Cm(ECU, US, Cts(2, 3));
            Assert.Equal(J1939TransportFault.InvalidFlowControl, Assert.Single(r.Faults).Fault);
            Assert.Single(r.SentControl(0xFF));
        }

        [Fact]
        public void Retransmissions_do_not_count_towards_a_complete_message()
        {
            Rig r = new Rig();
            r.Tp.BeginSend(6, PGN, ECU, Payload(20));
            r.Cm(ECU, US, Cts(2, 1));
            r.Run(200);
            r.Cm(ECU, US, Cts(1, 2));
            r.Run(200);
            Assert.Equal(3, r.SentData());      // three frames, but packet 3 has never been sent
            r.Cm(ECU, US, 0x13, 20, 0, 3, 0xFF, 0xEB, 0xFE, 0x00);
            Assert.Empty(r.Completed);
            Assert.Equal(J1939TransportFault.InvalidFlowControl, Assert.Single(r.Faults).Fault);
        }

        [Fact]
        public void T3_runs_from_the_send_not_from_the_last_tick()
        {
            Rig r = new Rig();
            r.Tp.Tick(0);
            r.Clock.Advance(1200);              // the pump is away
            r.Tp.BeginSend(6, PGN, ECU, Payload(20));
            r.Run(100);
            Assert.Empty(r.Faults);
            r.Run(1200);
            Assert.Equal(J1939TransportFault.TimeoutT3, Assert.Single(r.Faults).Fault);
        }

        [Theory]
        [InlineData(280)]
        [InlineData(2000)]
        public void Two_transports_recover_from_packets_lost_between_them(int length)
        {
            ManualClock clock = new ManualClock();
            Queue<J1939Message> wire = new Queue<J1939Message>();
            Rig a = new Rig(US, clock);
            Rig b = new Rig(ECU, clock);
            int offset = 0;
            HashSet<int> lost = new HashSet<int>();
            a.Accept = delegate(J1939Message m)
            {
                bool isData = m.Pgn == J1939Pgn.TransportProtocolDataTransfer
                    || m.Pgn == J1939Pgn.ExtendedTransportProtocolDataTransfer;

                if (m.Pgn == J1939Pgn.ExtendedTransportProtocolConnectionManagement && m.Data[0] == 0x16)
                {
                    offset = m.Data[2] | (m.Data[3] << 8) | (m.Data[4] << 16);
                }

                // Every eighth packet of the message is lost the first time it is sent, never the
                // last of a burst: that is silence, and a T1 timeout by the book.
                int packet = offset + m.Data[0];
                if (!isData || packet % 8 != 3 || !lost.Add(packet)) wire.Enqueue(m);
                return true;
            };
            b.Accept = delegate(J1939Message m) { wire.Enqueue(m); return true; };

            byte[] p = Payload(length);
            Assert.True(a.Tp.BeginSend(6, PGN, ECU, p).Accepted);
            for (int i = 0; i < 20000 && a.Completed.Count + a.Faults.Count + b.Faults.Count == 0; i++)
            {
                clock.Advance(5);
                while (wire.Count > 0)
                {
                    J1939Message m = wire.Dequeue();
                    (m.DestinationAddress == ECU ? b : a).Tp.OnMessageReceived(m);
                }

                a.Tp.Tick(0);
                b.Tp.Tick(0);
            }

            // More losses than the recovery budget of three, which is per lost packet and not per
            // transfer.
            Assert.True(lost.Count > 3, "packets lost: " + lost.Count);
            Assert.Empty(a.Faults);
            Assert.Empty(b.Faults);
            Assert.Equal(p, Assert.Single(b.Received).Payload);
            Assert.Single(a.Completed);
        }

        // ------------------------------------------------------------------ rebind, reset

        [Fact]
        public void A_change_of_address_keeps_broadcasts_and_ends_everything_else()
        {
            Rig r = new Rig(J1939Pgn.NullAddress);
            byte[] p = Payload(20);
            r.Cm(OTHER, 255, Announce(0x20, 20, 0xFF));
            r.Dt(OTHER, 255, 1, p, 1);
            r.Tp.RebindSourceAddress(US);
            r.Dt(OTHER, 255, 2, p, 2);
            Assert.True(r.Tp.BeginSend(6, PGN, ECU, Payload(20)).Accepted);
            Assert.True(r.Tp.BeginSend(6, PGN, ECU, Payload(30)).Accepted);   // queued behind the first
            r.Sent.Clear();

            r.Tp.RebindSourceAddress(0xFA);
            r.Run(100);
            Assert.Equal(2, r.Faults.Count);
            Assert.All(r.Faults, delegate(J1939TransportFaultEventArgs f) { Assert.Equal(J1939TransportFault.StackReset, f.Fault); });
            Assert.Empty(r.Sent);

            r.Dt(OTHER, 255, 3, p, 3);
            Assert.Equal(p, Assert.Single(r.Received).Payload);
        }

        [Fact]
        public void On_the_null_address_it_sends_nothing_and_answers_nobody()
        {
            Rig r = new Rig(J1939Pgn.NullAddress);
            Assert.False(r.Tp.BeginSend(6, PGN, 255, Payload(8)).Accepted);
            Assert.False(r.Tp.BeginSend(6, PGN, 255, Payload(20)).Accepted);
            r.Cm(ECU, J1939Pgn.NullAddress, Announce(0x10, 20, 0xFF));
            r.Dt(ECU, J1939Pgn.NullAddress, 1, Payload(20), 1);
            r.Run(100);
            Assert.Empty(r.Sent);
        }
    }
}
