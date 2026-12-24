using System;
using System.Collections.Generic;
using System.Threading;
using HeavyDiesel.J1939;
using HeavyDiesel.Tests.TestSupport;
using HeavyDiesel.Transport;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>
    /// J1939Session - what the join between claim, transport and link has to get right:
    /// which thread events arrive on, what survives a change of address, and shutdown.
    /// The session's own threads are real; protocol time is a manual clock, so the waits
    /// here are for a thread to notice something, never for a timer to expire.
    /// </summary>
    public class J1939SessionTests
    {
        private const byte SA1 = J1939Pgn.ServiceTool1Address;
        private const uint PGN = 65259;

        private sealed class FakeLink : IJ1939Link
        {
            private readonly object _gate = new object();
            private readonly Queue<J1939Message> _rx = new Queue<J1939Message>();
            private readonly List<J1939Message> _sent = new List<J1939Message>();
            private int _emptyDrains;

            public bool IsConnected { get { return true; } }

            public string ProtocolString { get { return "J1939 (test)"; } }

            public InterfaceCapabilities Capabilities { get { return new InterfaceCapabilities { HardwareTimestamps = true }; } }

            public bool SendJ1939(J1939Message message)
            {
                lock (_gate) { _sent.Add(message); }
                return true;
            }

            public List<J1939Message> DrainJ1939(int max)
            {
                lock (_gate)
                {
                    List<J1939Message> batch = new List<J1939Message>();
                    while (_rx.Count > 0 && batch.Count < max) batch.Add(_rx.Dequeue());
                    if (batch.Count == 0) _emptyDrains++;
                    return batch;
                }
            }

            public void MarkUnloadUnsafe(string reason) { throw new InvalidOperationException("the pump was abandoned"); }

            public J1939Message[] Sent { get { lock (_gate) { return _sent.ToArray(); } } }

            public int EmptyDrains { get { lock (_gate) { return _emptyDrains; } } }

            public void Receive(uint pgn, byte from, byte to, params byte[] data)
            {
                lock (_gate)
                {
                    _rx.Enqueue(J1939Message.FromAdapter(J1939Id.Create(6, pgn, from, to), data, 1000,
                        J1939TimestampUnit.Milliseconds));
                }
            }
        }

        private sealed class Rig : IDisposable
        {
            public readonly ManualClock Clock = new ManualClock();
            public readonly FakeLink Link = new FakeLink();
            public readonly J1939Name Name = J1939Name.CreateServiceTool(1234, 500, IndustryGroup.OnHighway, 255);
            public readonly J1939Session Session;

            public Rig()
            {
                Session = new J1939Session(Link, Name, Clock);
            }

            public static void Until(Func<bool> condition, string what)
            {
                Assert.True(SpinWait.SpinUntil(condition, 5000), "timed out waiting for " + what);
            }

            /// <summary>Waits until the pump has drained everything queued and gone round again.</summary>
            public void Settle()
            {
                int seen = Link.EmptyDrains;
                Until(delegate { return Link.EmptyDrains >= seen + 3; }, "the pump");
            }

            public void Advance(double ms)
            {
                Settle();
                Clock.Advance(ms);
                Settle();
            }

            public Rig Claimed()
            {
                Session.Start();
                Advance(J1939AddressClaim.MINIMUM_LISTEN_MS);
                Advance(J1939AddressClaim.CONTENTION_WINDOW_MS);
                Assert.True(Session.HasClaimedAddress);
                Settle();
                return this;
            }

            public void Dispose() { Session.Dispose(); }
        }

        [Fact]
        public void A_broadcast_half_received_when_the_claim_completes_is_not_lost()
        {
            using (Rig r = new Rig())
            {
                List<J1939ApplicationMessageEventArgs> got = new List<J1939ApplicationMessageEventArgs>();
                r.Session.ApplicationMessageReceived += delegate(object s, J1939ApplicationMessageEventArgs e) { lock (got) got.Add(e); };
                r.Session.Start();
                r.Advance(J1939AddressClaim.MINIMUM_LISTEN_MS);
                r.Link.Receive(J1939Pgn.TransportProtocolConnectionManagement, 0, 255, 0x20, 10, 0, 2, 0xFF, 0xCA, 0xFE, 0x00);
                r.Link.Receive(J1939Pgn.TransportProtocolDataTransfer, 0, 255, 1, 0x04, 0xFF, 0x64, 0x00, 0x12, 0x03, 0x6E);
                r.Advance(J1939AddressClaim.CONTENTION_WINDOW_MS);
                Assert.True(r.Session.HasClaimedAddress);
                r.Link.Receive(J1939Pgn.TransportProtocolDataTransfer, 0, 255, 2, 0x00, 0x00, 0x01, 0xFF, 0xFF, 0xFF, 0xFF);
                Rig.Until(delegate { lock (got) return got.Count == 1; }, "the DM1");
                Assert.Equal(J1939Pgn.Dm1, got[0].Pgn);
                Assert.True(got[0].WasMultiFrame);
            }
        }

        [Fact]
        public void Send_completion_arrives_on_the_notifier_thread()
        {
            using (Rig r = new Rig().Claimed())
            {
                string thread = null;
                r.Session.ApplicationMessageSent += delegate { thread = Thread.CurrentThread.Name; };
                string reason;
                Assert.True(r.Session.SendApplicationMessage(6, PGN, 255, new byte[8], out reason), reason);
                Rig.Until(delegate { return Volatile.Read(ref thread) != null; }, "ApplicationMessageSent");
                Assert.Equal("J1939 notifier", thread);
            }
        }

        [Fact]
        public void Losing_the_address_stops_a_transfer_that_is_already_running()
        {
            using (Rig r = new Rig().Claimed())
            {
                int faults = 0;
                r.Session.TransportFault += delegate { Interlocked.Increment(ref faults); };
                string reason;
                Assert.True(r.Session.SendApplicationMessage(6, PGN, 255, new byte[30], out reason), reason);

                J1939Name winner = r.Name.Clone();
                winner.IdentityNumber = r.Name.IdentityNumber - 1;
                r.Link.Receive(J1939Pgn.AddressClaimed, SA1, 255, winner.ToBytes());
                Rig.Until(delegate { return Volatile.Read(ref faults) == 1; }, "the transport fault");
                r.Advance(60);
                Assert.DoesNotContain(r.Link.Sent, delegate(J1939Message m)
                {
                    return m.Pgn == J1939Pgn.TransportProtocolDataTransfer;
                });
                Assert.False(r.Session.SendApplicationMessage(6, PGN, 255, new byte[8], out reason));
                Assert.False(r.Session.RequestPgn(PGN));
            }
        }

        [Fact]
        public void Stop_may_be_called_from_an_event_handler()
        {
            Rig r = new Rig();
            ManualResetEvent stopped = new ManualResetEvent(false);
            List<string> log = new List<string>();
            r.Session.Log += delegate(object s, string text) { lock (log) log.Add(text); };
            r.Session.AddressClaimStateChanged += delegate { r.Session.Stop(); stopped.Set(); };
            r.Session.Start();
            Assert.True(stopped.WaitOne(5000));
            Rig.Until(delegate { lock (log) return log.Exists(delegate(string t) { return t.StartsWith("J1939 session stopped"); }); },
                "the events behind the handler");
            r.Dispose();
        }

        [Fact]
        public void Stop_does_not_deadlock_with_a_handler_that_also_stops()
        {
            Rig r = new Rig();
            ManualResetEvent inHandler = new ManualResetEvent(false);
            r.Session.AddressClaimStateChanged += delegate { inHandler.Set(); Thread.Sleep(50); r.Session.Stop(); };
            r.Session.Start();
            Assert.True(inHandler.WaitOne(5000));
            System.Diagnostics.Stopwatch w = System.Diagnostics.Stopwatch.StartNew();
            r.Session.Stop();
            Assert.True(w.ElapsedMilliseconds < 1500, "Stop waited out a join timeout: " + w.ElapsedMilliseconds + " ms");
            Assert.Throws<InvalidOperationException>(delegate { r.Session.Start(); });
            r.Dispose();
        }

        [Fact]
        public void A_subscriber_that_falls_behind_loses_bus_data_but_never_a_state_change()
        {
            using (Rig r = new Rig())
            {
                ManualResetEvent release = new ManualResetEvent(false);
                List<J1939AddressClaimState> states = new List<J1939AddressClaimState>();
                List<string> log = new List<string>();
                int messages = 0;
                r.Session.Log += delegate(object s, string text) { lock (log) log.Add(text); };
                r.Session.ApplicationMessageReceived += delegate { Interlocked.Increment(ref messages); release.WaitOne(10000); };
                r.Session.AddressClaimStateChanged += delegate(object s, J1939AddressClaimEventArgs e) { lock (states) states.Add(e.State); };
                r.Session.Start();
                r.Link.Receive(65262, 0, 255, new byte[8]);
                r.Advance(J1939AddressClaim.MINIMUM_LISTEN_MS);
                r.Advance(J1939AddressClaim.CONTENTION_WINDOW_MS);
                for (int i = 0; i < 6000; i++) r.Link.Receive(65262, 0, 255, new byte[8]);
                r.Settle();
                release.Set();
                Rig.Until(delegate { lock (states) return states.Contains(J1939AddressClaimState.Claimed); }, "the Claimed event");
                Rig.Until(delegate { lock (log) return log.Exists(delegate(string t) { return t.Contains("backlog overflowed"); }); }, "the overflow report");
                Assert.True(Volatile.Read(ref messages) < 6001);
            }
        }

        [Fact]
        public void The_NAME_handed_out_is_a_copy()
        {
            using (Rig r = new Rig())
            {
                ulong before = r.Session.Name.Value;
                r.Session.Name.IdentityNumber = 1;
                r.Name.IdentityNumber = 2;
                Assert.Equal(before, r.Session.Name.Value);
            }
        }

        [Theory]
        [InlineData(false, SA1, 0)]
        [InlineData(true, SA1, 1)]
        [InlineData(true, J1939Pgn.GlobalAddress, 0)]
        public void Only_a_request_to_this_tool_is_NACKed_and_only_when_asked(bool enabled, byte destination, int expected)
        {
            using (Rig r = new Rig().Claimed())
            {
                r.Session.NackUnansweredRequests = enabled;
                r.Link.Receive(J1939Pgn.Request, 0x21, destination, 0xEB, 0xFE, 0x00);
                r.Settle();
                J1939Message[] acks = Array.FindAll(r.Link.Sent, delegate(J1939Message m) { return m.Pgn == J1939Pgn.Acknowledgement; });
                Assert.Equal(expected, acks.Length);
                if (expected == 1)
                {
                    Assert.Equal(new byte[] { 0x01, 0xFF, 0xFF, 0xFF, 0x21, 0xEB, 0xFE, 0x00 }, acks[0].Data);
                }
            }
        }
    }
}
