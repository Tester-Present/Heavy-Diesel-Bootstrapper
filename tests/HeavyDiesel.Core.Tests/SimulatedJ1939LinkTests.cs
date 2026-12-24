using System.Collections.Generic;
using System.Threading;
using HeavyDiesel.J1939;
using HeavyDiesel.Transport.Simulation;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>
    /// SimulatedJ1939Link - the simulator has to obey the rules the stack is tested against.
    /// It runs on real time, so this one test takes a couple of seconds.
    /// </summary>
    public class SimulatedJ1939LinkTests
    {
        [Fact]
        public void No_source_interleaves_two_broadcasts_and_every_one_is_finished()
        {
            Dictionary<byte, int> outstanding = new Dictionary<byte, int>();
            Dictionary<byte, int> next = new Dictionary<byte, int>();
            List<string> problems = new List<string>();
            int finished = 0;

            using (SimulatedJ1939Link link = new SimulatedJ1939Link())
            {
                link.MessageReceived += delegate(J1939Message m)
                {
                    byte sa = m.SourceAddress;
                    lock (problems)
                    {
                        if (m.Pgn == J1939Pgn.TransportProtocolConnectionManagement && m.Data[0] == J1939Pgn.TpCmBam)
                        {
                            if (outstanding.ContainsKey(sa)) problems.Add("announced over an open broadcast from " + sa);
                            outstanding[sa] = m.Data[3];
                            next[sa] = 1;
                        }
                        else if (m.Pgn == J1939Pgn.TransportProtocolDataTransfer)
                        {
                            if (!outstanding.ContainsKey(sa) || m.Data[0] != next[sa]) { problems.Add("stray packet from " + sa); return; }
                            next[sa]++;
                            if (next[sa] > outstanding[sa]) { outstanding.Remove(sa); finished++; }
                        }
                    }
                };

                link.Connect();
                uint[] multipacket = { 65260, 65259, 65242, 64965 };
                foreach (uint pgn in multipacket) link.SendJ1939(J1939Diagnostics.BuildRequestMessage(pgn, 249));
                Assert.True(SpinWait.SpinUntil(delegate { lock (problems) return finished >= 6; }, 8000), "broadcasts finished: " + finished);
            }

            Assert.Empty(problems);
        }
    }
}
