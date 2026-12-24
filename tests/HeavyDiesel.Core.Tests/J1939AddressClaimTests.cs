using System;
using System.Collections.Generic;
using HeavyDiesel.J1939;
using HeavyDiesel.Tests.TestSupport;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>
    /// J1939AddressClaim - the J1939-81 state machine: the two safety windows, arbitration on
    /// the NAME, yielding to a squatter, echo handling, and what a refused write costs.
    /// </summary>
    public class J1939AddressClaimTests
    {
        private const byte SA1 = J1939Pgn.ServiceTool1Address;
        private const byte SA2 = J1939Pgn.ServiceTool2Address;

        private sealed class Rig
        {
            public readonly ManualClock Clock = new ManualClock(1000);
            public readonly List<J1939Message> Sent = new List<J1939Message>();
            public readonly List<string> Log = new List<string>();
            public readonly List<J1939AddressClaimState> States = new List<J1939AddressClaimState>();
            public readonly J1939Name Name;
            public readonly J1939AddressClaim Claim;
            public Func<J1939Message, bool> Accept = delegate { return true; };

            public Rig(bool arbitraryCapable = true)
            {
                Name = J1939Name.CreateServiceTool(1234, 500, IndustryGroup.OnHighway, 255);
                Name.ArbitraryAddressCapable = arbitraryCapable;
                Claim = new J1939AddressClaim(Name, delegate(J1939Message m)
                {
                    bool ok = Accept(m);
                    if (ok) Sent.Add(m);
                    return ok;
                }, Clock);
                Claim.Log = Log.Add;
                Claim.StateChanged += delegate(object s, J1939AddressClaimEventArgs e) { States.Add(e.State); };
            }

            public void Step(double ms)
            {
                Clock.Advance(ms);
                Claim.Tick(Clock.NowMs);
            }

            public void Run(int ms)
            {
                for (int t = 0; t < ms; t += 10) Step(10);
            }

            public Rig ToClaimed()
            {
                Claim.Start(Clock.NowMs);
                Run(J1939AddressClaim.MINIMUM_LISTEN_MS + J1939AddressClaim.CONTENTION_WINDOW_MS + 20);
                Assert.Equal(J1939AddressClaimState.Claimed, Claim.State);
                Sent.Clear();
                States.Clear();
                return this;
            }

            public int ClaimsFor(byte sa)
            {
                int n = 0;
                foreach (J1939Message m in Sent)
                {
                    if (m.Pgn == J1939Pgn.AddressClaimed && m.SourceAddress == sa) n++;
                }

                return n;
            }

            /// <summary>A NAME that loses (or wins) against ours by one identity number.</summary>
            public J1939Name Rival(bool rivalWins)
            {
                J1939Name n = Name.Clone();
                n.IdentityNumber = rivalWins ? Name.IdentityNumber - 1 : Name.IdentityNumber + 1;
                return n;
            }
        }

        private static J1939Message ClaimFrame(byte sa, J1939Name name)
        {
            return J1939Message.FromHostClock(
                J1939Id.Create(6, J1939Pgn.AddressClaimed, sa, J1939Pgn.GlobalAddress), name.ToBytes());
        }

        private static J1939Message Data(byte sa, uint pgn = 65262)
        {
            return J1939Message.FromHostClock(J1939Id.Create(6, pgn, sa, 255), new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        }

        private static J1939Message RequestForClaim(byte from)
        {
            return J1939Message.FromHostClock(
                J1939Id.Create(6, J1939Pgn.Request, from, 255), new byte[] { 0x00, 0xEE, 0x00 });
        }

        [Fact]
        public void Listens_for_the_whole_window_then_claims_then_waits_out_contention()
        {
            Rig r = new Rig();
            r.Claim.Start(r.Clock.NowMs);
            r.Step(J1939AddressClaim.MINIMUM_LISTEN_MS - 1);
            Assert.Equal(J1939AddressClaimState.Listening, r.Claim.State);
            Assert.Equal(0, r.ClaimsFor(SA1));

            r.Step(1);
            Assert.Equal(J1939AddressClaimState.Claiming, r.Claim.State);
            Assert.Equal(1, r.ClaimsFor(SA1));

            r.Step(J1939AddressClaim.CONTENTION_WINDOW_MS - 1);
            Assert.Equal(J1939AddressClaimState.Claiming, r.Claim.State);
            r.Step(1);
            Assert.Equal(J1939AddressClaimState.Claimed, r.Claim.State);
        }

        [Fact]
        public void Tick_values_from_another_clock_cannot_skip_the_listen_window()
        {
            Rig r = new Rig();
            r.Claim.Start(0);
            r.Claim.Tick(5000000);
            Assert.Equal(J1939AddressClaimState.Listening, r.Claim.State);
            Assert.Contains(r.Log, delegate(string s) { return s.Contains("different clocks"); });
        }

        [Fact]
        public void TryGetHeldAddress_is_true_only_once_the_contention_window_has_passed()
        {
            Rig r = new Rig();
            byte held;
            r.Claim.Start(r.Clock.NowMs);
            r.Step(J1939AddressClaim.MINIMUM_LISTEN_MS);
            Assert.Equal(SA1, r.Claim.ClaimedAddress);
            Assert.False(r.Claim.TryGetHeldAddress(out held));
            Assert.Equal(J1939Pgn.NullAddress, held);

            r.Step(J1939AddressClaim.CONTENTION_WINDOW_MS);
            Assert.True(r.Claim.TryGetHeldAddress(out held));
            Assert.Equal(SA1, held);
        }

        [Fact]
        public void Does_not_claim_an_address_it_heard_in_use()
        {
            Rig r = new Rig();
            r.Claim.Start(r.Clock.NowMs);
            r.Claim.OnMessageReceived(Data(SA1));
            r.Step(J1939AddressClaim.MINIMUM_LISTEN_MS);
            Assert.Equal(SA2, r.Claim.ClaimedAddress);
        }

        [Fact]
        public void Defends_a_held_address_against_a_higher_NAME()
        {
            Rig r = new Rig().ToClaimed();
            r.Claim.OnMessageReceived(ClaimFrame(SA1, r.Rival(false)));
            Assert.Equal(J1939AddressClaimState.Claimed, r.Claim.State);
            Assert.Equal(SA1, r.Claim.ClaimedAddress);
            Assert.Equal(1, r.ClaimsFor(SA1));
        }

        [Fact]
        public void Yields_a_held_address_to_a_lower_NAME_and_relocates()
        {
            Rig r = new Rig().ToClaimed();
            r.Claim.OnMessageReceived(ClaimFrame(SA1, r.Rival(true)));
            Assert.Equal(new[] { J1939AddressClaimState.LostArbitration, J1939AddressClaimState.Claiming }, r.States);
            Assert.Equal(SA2, r.Claim.ClaimedAddress);
            Assert.Equal(0, r.ClaimsFor(SA1));
        }

        [Fact]
        public void A_NAME_that_cannot_move_announces_that_it_cannot_claim()
        {
            Rig r = new Rig(false).ToClaimed();
            r.Claim.OnMessageReceived(ClaimFrame(SA1, r.Rival(true)));
            Assert.Equal(J1939AddressClaimState.LostArbitration, r.Claim.State);
            r.Run(200);
            Assert.Equal(1, r.ClaimsFor(J1939Pgn.NullAddress));
        }

        [Fact]
        public void Yields_to_a_node_that_uses_the_address_without_claiming_it()
        {
            Rig r = new Rig().ToClaimed();
            r.Claim.OnMessageReceived(Data(SA1));
            Assert.Equal(SA2, r.Claim.ClaimedAddress);
            Assert.Contains(r.Log, delegate(string s) { return s.Contains("ADDRESS COLLISION"); });
        }

        [Fact]
        public void Its_own_frames_looped_back_are_not_a_collision()
        {
            Rig r = new Rig().ToClaimed();
            J1939Message own = Data(SA1);
            r.Claim.NoteOwnTransmission(own);
            r.Claim.OnMessageReceived(own);
            Assert.Equal(J1939AddressClaimState.Claimed, r.Claim.State);

            // One write, one echo. A second copy is somebody else.
            r.Claim.OnMessageReceived(own);
            Assert.Equal(SA2, r.Claim.ClaimedAddress);
        }

        [Fact]
        public void An_echo_that_arrives_before_the_write_returns_is_still_recognised()
        {
            Rig r = new Rig();
            r.Accept = delegate(J1939Message m) { r.Claim.OnMessageReceived(m); return true; };
            r.ToClaimed();
            Assert.Equal(SA1, r.Claim.ClaimedAddress);
            Assert.DoesNotContain(r.Log, delegate(string s) { return s.Contains("COLLISION") || s.Contains("THIS TOOL'S NAME"); });
        }

        [Fact]
        public void A_pump_stall_does_not_eat_the_contention_window()
        {
            Rig r = new Rig().ToClaimed();

            // 400 ms with no Tick, then the rival's claim is drained and we relocate. The last
            // tick value is 400 ms old, so by it alone the new window would already be over.
            r.Clock.Advance(400);
            r.Claim.OnMessageReceived(ClaimFrame(SA1, r.Rival(true)));
            r.Claim.Tick(r.Clock.NowMs);
            Assert.Equal(J1939AddressClaimState.Claiming, r.Claim.State);

            r.Step(J1939AddressClaim.CONTENTION_WINDOW_MS);
            Assert.Equal(J1939AddressClaimState.Claimed, r.Claim.State);
        }

        [Fact]
        public void A_first_claim_the_adapter_refuses_is_rolled_back_and_both_events_are_raised()
        {
            Rig r = new Rig();
            r.Accept = delegate(J1939Message m) { return m.Pgn != J1939Pgn.AddressClaimed; };
            r.Claim.Start(r.Clock.NowMs);
            r.Step(J1939AddressClaim.MINIMUM_LISTEN_MS);
            Assert.Equal(J1939AddressClaimState.Failed, r.Claim.State);
            Assert.Equal(J1939Pgn.NullAddress, r.Claim.ClaimedAddress);
            Assert.Equal(new[]
            {
                J1939AddressClaimState.Listening, J1939AddressClaimState.Claiming, J1939AddressClaimState.Failed
            }, r.States);
        }

        [Fact]
        public void One_refused_reannouncement_is_retried_and_costs_nothing()
        {
            Rig r = new Rig().ToClaimed();
            r.Accept = delegate { return false; };
            r.Claim.OnMessageReceived(RequestForClaim(0x00));
            Assert.Equal(J1939AddressClaimState.Claimed, r.Claim.State);

            r.Accept = delegate { return true; };
            r.Run(60);
            Assert.Equal(1, r.ClaimsFor(SA1));
            Assert.Empty(r.States);
        }

        [Fact]
        public void An_uncontested_address_survives_a_reannouncement_that_never_gets_out()
        {
            Rig r = new Rig().ToClaimed();
            r.Accept = delegate { return false; };
            r.Claim.OnMessageReceived(RequestForClaim(0x00));
            r.Run(1000);
            Assert.Equal(J1939AddressClaimState.Claimed, r.Claim.State);
        }

        [Fact]
        public void A_contested_address_that_cannot_be_reasserted_is_surrendered()
        {
            Rig r = new Rig().ToClaimed();
            r.Accept = delegate { return false; };
            r.Claim.OnMessageReceived(ClaimFrame(SA1, r.Rival(false)));
            Assert.Equal(J1939AddressClaimState.Claimed, r.Claim.State);
            r.Run(1000);
            Assert.Equal(J1939AddressClaimState.Failed, r.Claim.State);
            Assert.Equal(J1939Pgn.NullAddress, r.Claim.ClaimedAddress);
        }

        [Fact]
        public void A_transmit_that_throws_reaches_the_caller_after_the_events_have()
        {
            Rig r = new Rig();
            r.Accept = delegate(J1939Message m)
            {
                if (m.Pgn == J1939Pgn.AddressClaimed) throw new InvalidOperationException("driver");
                return true;
            };
            r.Claim.Start(r.Clock.NowMs);
            r.Clock.Advance(J1939AddressClaim.MINIMUM_LISTEN_MS);
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(
                delegate { r.Claim.Tick(r.Clock.NowMs); });
            Assert.Equal("driver", ex.Message);
            Assert.Equal(J1939AddressClaimState.Failed, r.States[r.States.Count - 1]);
        }

        [Fact]
        public void A_refused_discovery_request_is_retried_during_the_listen_window()
        {
            Rig r = new Rig();
            r.Accept = delegate { return false; };
            r.Claim.Start(r.Clock.NowMs);
            r.Accept = delegate { return true; };
            r.Run(60);
            Assert.Single(r.Sent);
            Assert.Equal(J1939Pgn.Request, r.Sent[0].Pgn);
        }
    }
}
