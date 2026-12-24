// =============================================================================
//  J1939NetworkMap.cs - who is on the bus, what they are saying, and how often.
//
//  WHAT THIS IS
//  ------------
//  The per-node / per-PGN bookkeeping behind a "J1939 network" screen: every
//  source address heard, the NAME it claimed (if a claim was seen), when it was
//  first and last heard, its frame rate, and the parameter groups it transmits
//  with their last payload and observed period.
//
//  It is a passive aggregator. Feed it application messages (single frames from
//  Rp1210Provider.FrameReceived in a listen-only setup, or reassembled messages
//  from J1939Session.ApplicationMessageReceived in an active one) and ask it for
//  a snapshot on a UI timer. It never transmits and never touches hardware.
//
//  CLOCK OWNERSHIP
//  ---------------
//  Same rule as J1939FaultTracker: no clock of its own. The caller supplies the
//  arrival time of every message and the "now" of every snapshot from ONE
//  monotonic clock: in an active session J1939ApplicationMessageEventArgs.
//  SessionClockMs in and J1939Session.ElapsedMs out; listen-only, one host
//  Stopwatch read at frame arrival and on the UI timer. Rates and ages are only
//  as good as that discipline.
//
//  CORRECTED 2026-11-24: this paragraph used to call J1939Message.TimestampMs
//  "the natural choice, with the session or host Stopwatch for Evaluate" - which
//  is two clocks. TimestampMs is the adapter's counter when it has one, on an
//  epoch unrelated to any host Stopwatch, and on a microsecond adapter it wraps
//  every 71.6 minutes. Observe(J1939Message) still uses it (it has no other time
//  to use) and says so; Observe(J1939Message, receivedAtMs) takes the time from
//  the caller's clock and is the one to use beside a host-clock Evaluate.
//
//  CLOCK EPOCHS (CORRECTED 2026-11-24). A time value more than
//  CLOCK_REGRESSION_TOLERANCE_MS earlier than the newest one on its stream used
//  to set a one-shot note while every high-water mark stayed put: after an
//  adapter counter wrap node ages froze, rate windows never rolled again and
//  PGN intervals went negative. It is now an EPOCH CHANGE: both streams are
//  re-based, every node and PGN heard only in the old epoch reads SILENT with
//  an unknown age until it is heard again (then its timing restarts from that
//  message), the note latch is reset, and the change is counted and described
//  on every later snapshot. No interval or rate is ever computed across an
//  epoch boundary, and none is ever negative.
//
//  THREADING
//  ---------
//  Observe is called from the pump / notifier thread; Evaluate and GetSnapshot
//  from the UI thread. One lock; every snapshot is a fresh copy, so the UI can
//  never enumerate a collection the pump is mutating. Caller-supplied resolvers
//  (NAME lookup, PGN name lookup) run AFTER the lock is released.
//
//  Nothing here opens a file, touches the registry or reaches the network.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

namespace HeavyDiesel.J1939
{
    /// <summary>One parameter group as transmitted by one source address, snapshotted.</summary>
    public sealed class J1939PgnObservation
    {
        private readonly uint _pgn;
        private readonly string _pgnName;
        private readonly long _count;
        private readonly double _lastSeenMs;
        private readonly double _ageMs;
        private readonly double _lastIntervalMs;
        private readonly double _averageIntervalMs;
        private readonly byte _lastDestination;
        private readonly byte[] _lastPayload;
        private readonly bool _lastWasMultiFrame;

        internal J1939PgnObservation(uint pgn, string pgnName, long count, double lastSeenMs, double ageMs,
            double lastIntervalMs, double averageIntervalMs, byte lastDestination, byte[] lastPayload,
            bool lastWasMultiFrame)
        {
            _pgn = pgn;
            _pgnName = pgnName;
            _count = count;
            _lastSeenMs = lastSeenMs;
            _ageMs = ageMs;
            _lastIntervalMs = lastIntervalMs;
            _averageIntervalMs = averageIntervalMs;
            _lastDestination = lastDestination;
            _lastPayload = lastPayload;
            _lastWasMultiFrame = lastWasMultiFrame;
        }

        /// <summary>Parameter group number.</summary>
        public uint Pgn { get { return _pgn; } }

        /// <summary>Resolved group name, or null when no definition is loaded. Never guessed.</summary>
        public string PgnName { get { return _pgnName; } }

        /// <summary>True when <see cref="PgnName"/> is available.</summary>
        public bool PgnNameKnown { get { return !string.IsNullOrEmpty(_pgnName); } }

        /// <summary>Messages of this group seen from this source since the last clear.</summary>
        public long Count { get { return _count; } }

        /// <summary>Arrival time of the newest message, on the caller's clock (in the epoch it was heard in).</summary>
        public double LastSeenMs { get { return _lastSeenMs; } }

        /// <summary>
        /// Milliseconds between the newest message and the snapshot reference time,
        /// or NaN when the newest message arrived before a clock epoch change and
        /// cannot be aged on the current clock.
        /// </summary>
        public double AgeMs { get { return _ageMs; } }

        /// <summary>
        /// Interval between the two newest messages, or NaN when fewer than two have
        /// been seen since the last epoch change, or when the newest message was
        /// stamped earlier than its predecessor (out of order - no negative interval
        /// is ever reported).
        /// </summary>
        public double LastIntervalMs { get { return _lastIntervalMs; } }

        /// <summary>
        /// Mean interval over every message seen in the current run of this group
        /// (restarted at a clock epoch change), or NaN when fewer than two have been seen.
        /// </summary>
        public double AverageIntervalMs { get { return _averageIntervalMs; } }

        /// <summary>Destination address of the newest message; 255 for broadcast groups.</summary>
        public byte LastDestination { get { return _lastDestination; } }

        /// <summary>Payload of the newest message. A private copy; safe to keep.</summary>
        public byte[] LastPayload { get { return _lastPayload; } }

        /// <summary>True when the newest message was reassembled from a multi-packet transfer.</summary>
        public bool LastWasMultiFrame { get { return _lastWasMultiFrame; } }

        /// <summary>Hex rendering of <see cref="LastPayload"/>, space separated.</summary>
        public string LastPayloadHex
        {
            get { return J1939Diagnostics.ToHex(_lastPayload); }
        }

        /// <summary>One line: "PGN 65262 (0xFEEE) ET1 x 41, 1000 ms, 8 bytes".</summary>
        /// <returns>The formatted observation.</returns>
        public override string ToString()
        {
            return string.Format(CultureInfo.InvariantCulture,
                "PGN {0} (0x{1:X4}){2} x {3}, period {4}, {5} bytes",
                _pgn, _pgn,
                string.IsNullOrEmpty(_pgnName) ? string.Empty : " " + _pgnName,
                _count,
                double.IsNaN(_averageIntervalMs) ? "n/a" : _averageIntervalMs.ToString("F0", CultureInfo.InvariantCulture) + " ms",
                _lastPayload == null ? 0 : _lastPayload.Length);
        }
    }

    /// <summary>One node (source address) on the bus, snapshotted.</summary>
    public sealed class J1939NodeObservation
    {
        private readonly byte _sourceAddress;
        private readonly J1939Name _name;
        private readonly double _firstSeenMs;
        private readonly double _lastSeenMs;
        private readonly double _ageMs;
        private readonly long _messageCount;
        private readonly double _messagesPerSecond;
        private readonly bool _isSilent;
        private readonly ReadOnlyCollection<J1939PgnObservation> _pgns;

        internal J1939NodeObservation(byte sourceAddress, J1939Name name, double firstSeenMs, double lastSeenMs,
            double ageMs, long messageCount, double messagesPerSecond, bool isSilent, IList<J1939PgnObservation> pgns)
        {
            _sourceAddress = sourceAddress;
            _name = name;
            _firstSeenMs = firstSeenMs;
            _lastSeenMs = lastSeenMs;
            _ageMs = ageMs;
            _messageCount = messageCount;
            _messagesPerSecond = messagesPerSecond;
            _isSilent = isSilent;
            _pgns = new ReadOnlyCollection<J1939PgnObservation>(pgns);
        }

        /// <summary>Source address, 0..253.</summary>
        public byte SourceAddress { get { return _sourceAddress; } }

        /// <summary>NAME this address announced in an Address Claimed frame, or null when no claim was observed. A clone.</summary>
        public J1939Name Name { get { return _name; } }

        /// <summary>True when an Address Claimed frame supplied a NAME for this address.</summary>
        public bool NameKnown { get { return _name != null; } }

        /// <summary>True when this is one of the J1939-81 off-board service tool addresses (249, 250).</summary>
        public bool IsServiceToolAddress { get { return J1939Pgn.IsServiceToolAddress(_sourceAddress); } }

        /// <summary>
        /// Arrival time of the first message heard, on the caller's clock. After a
        /// clock epoch change this restarts at the first message heard in the new
        /// epoch, so <see cref="LastSeenMs"/> minus this is never negative.
        /// </summary>
        public double FirstSeenMs { get { return _firstSeenMs; } }

        /// <summary>Arrival time of the newest message heard, on the caller's clock (in the epoch it was heard in).</summary>
        public double LastSeenMs { get { return _lastSeenMs; } }

        /// <summary>
        /// Milliseconds between the newest message and the snapshot reference time,
        /// or NaN when nothing has been heard from this node since a clock epoch change.
        /// </summary>
        public double AgeMs { get { return _ageMs; } }

        /// <summary>Messages heard from this address since the last clear.</summary>
        public long MessageCount { get { return _messageCount; } }

        /// <summary>
        /// Messages per second over the most recently completed one-second window. 0 before
        /// the first window completes, after the node goes quiet, and until a window
        /// completes after a clock epoch change.
        /// </summary>
        public double MessagesPerSecond { get { return _messagesPerSecond; } }

        /// <summary>
        /// True when nothing has been heard from this address for longer than
        /// <see cref="J1939NetworkMap.SilentAfterMs"/>, or nothing since a clock epoch change
        /// (age unknown). A silent node is UNKNOWN, not gone: it may have nothing to say,
        /// may have been silenced by DM13, or may have lost power.
        /// </summary>
        public bool IsSilent { get { return _isSilent; } }

        /// <summary>Parameter groups heard from this address, ordered by PGN. A private copy.</summary>
        public ReadOnlyCollection<J1939PgnObservation> Pgns { get { return _pgns; } }

        /// <summary>Short label for a node list: the NAME's function/manufacturer when known, else the bare address.</summary>
        public string Label
        {
            get
            {
                if (_name == null)
                {
                    return string.Format(CultureInfo.InvariantCulture, "SA 0x{0:X2} ({0})", _sourceAddress);
                }

                return string.Format(CultureInfo.InvariantCulture,
                    "SA 0x{0:X2} ({0}) Func={1} Mfg={2} Inst={3}",
                    _sourceAddress, _name.Function, _name.ManufacturerCode, _name.EcuInstance);
            }
        }

        /// <summary>One line per node for a bus overview.</summary>
        /// <returns>The formatted node.</returns>
        public override string ToString()
        {
            StringBuilder sb = new StringBuilder(160);
            sb.Append(Label);
            sb.AppendFormat(CultureInfo.InvariantCulture, ": {0} msg, {1:F1}/s, {2} PGN(s)",
                _messageCount, _messagesPerSecond, _pgns.Count);

            if (_isSilent)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture, " - SILENT for {0}", J1939EcuFaultEntry.FormatAge(_ageMs));
            }

            if (_name != null)
            {
                sb.Append(" ").Append(_name.ToString());
            }

            return sb.ToString();
        }
    }

    /// <summary>Immutable snapshot of the whole bus as seen by a <see cref="J1939NetworkMap"/>.</summary>
    public sealed class J1939NetworkSnapshot
    {
        private readonly ReadOnlyCollection<J1939NodeObservation> _nodes;
        private readonly double _referenceMs;
        private readonly long _totalMessages;
        private readonly int _uniquePgnCount;
        private readonly int _silentNodeCount;
        private readonly long _untimedMessageCount;
        private readonly int _epochChangeCount;
        private readonly string _timebaseNote;

        internal J1939NetworkSnapshot(IList<J1939NodeObservation> nodes, double referenceMs, long totalMessages,
            int uniquePgnCount, long untimedMessageCount, int epochChangeCount, string timebaseNote)
        {
            _nodes = new ReadOnlyCollection<J1939NodeObservation>(nodes);
            _referenceMs = referenceMs;
            _totalMessages = totalMessages;
            _uniquePgnCount = uniquePgnCount;
            _untimedMessageCount = untimedMessageCount;
            _epochChangeCount = epochChangeCount;
            _timebaseNote = timebaseNote;

            for (int i = 0; i < nodes.Count; i++)
            {
                if (nodes[i].IsSilent)
                {
                    _silentNodeCount++;
                }
            }
        }

        /// <summary>Every node heard, ordered by source address. A private copy.</summary>
        public ReadOnlyCollection<J1939NodeObservation> Nodes { get { return _nodes; } }

        /// <summary>Number of source addresses heard.</summary>
        public int NodeCount { get { return _nodes.Count; } }

        /// <summary>Number of nodes currently silent (see <see cref="J1939NodeObservation.IsSilent"/>).</summary>
        public int SilentNodeCount { get { return _silentNodeCount; } }

        /// <summary>Messages recorded against a node since the last clear. Excludes <see cref="UntimedMessageCount"/>.</summary>
        public long TotalMessages { get { return _totalMessages; } }

        /// <summary>Distinct parameter groups observed across all nodes.</summary>
        public int UniquePgnCount { get { return _uniquePgnCount; } }

        /// <summary>
        /// Messages discarded because their arrival time was NaN or infinite. They are
        /// not recorded against any node: a node row that cannot be aged cannot say
        /// whether it is silent.
        /// </summary>
        public long UntimedMessageCount { get { return _untimedMessageCount; } }

        /// <summary>
        /// How many times either clock stream ran backwards by more than the regression
        /// tolerance and was re-based as a new epoch since the last clear.
        /// </summary>
        public int EpochChangeCount { get { return _epochChangeCount; } }

        /// <summary>The clock value every age in this snapshot was measured against.</summary>
        public double ReferenceMs { get { return _referenceMs; } }

        /// <summary>
        /// Description of detected clock problems - epoch changes with their count and
        /// latest cause, discarded untimed messages, and the first other inconsistency
        /// seen since the last epoch change - or null when the timebase looked consistent.
        /// </summary>
        public string TimebaseNote { get { return _timebaseNote; } }

        /// <summary>Finds a node by address.</summary>
        /// <param name="sourceAddress">Address to look up.</param>
        /// <param name="node">The node, or null.</param>
        /// <returns>True when the address has been heard.</returns>
        public bool TryGetNode(byte sourceAddress, out J1939NodeObservation node)
        {
            for (int i = 0; i < _nodes.Count; i++)
            {
                if (_nodes[i].SourceAddress == sourceAddress)
                {
                    node = _nodes[i];
                    return true;
                }
            }

            node = null;
            return false;
        }

        /// <summary>Headline for the top of a network screen.</summary>
        public string Headline
        {
            get
            {
                if (_nodes.Count == 0)
                {
                    return "No J1939 traffic observed";
                }

                return string.Format(CultureInfo.InvariantCulture,
                    "{0} node(s) heard, {1} distinct PGN(s), {2} message(s){3}",
                    _nodes.Count, _uniquePgnCount, _totalMessages,
                    _silentNodeCount > 0
                        ? string.Format(CultureInfo.InvariantCulture, "; {0} node(s) silent", _silentNodeCount)
                        : string.Empty);
            }
        }

        /// <summary>Headline followed by one line per node.</summary>
        /// <returns>The formatted snapshot.</returns>
        public override string ToString()
        {
            StringBuilder sb = new StringBuilder(256);
            sb.Append(Headline);

            if (!string.IsNullOrEmpty(_timebaseNote))
            {
                sb.Append(Environment.NewLine).Append("DEGRADED: ").Append(_timebaseNote);
            }

            for (int i = 0; i < _nodes.Count; i++)
            {
                sb.Append(Environment.NewLine).Append(_nodes[i].ToString());
            }

            return sb.ToString();
        }
    }

    /// <summary>
    /// Aggregates application-layer J1939 traffic into a per-node, per-PGN picture of
    /// the bus for display. Passive; thread-safe; snapshots are copies.
    /// </summary>
    public sealed class J1939NetworkMap
    {
        /// <summary>
        /// Default age after which a node is reported silent, in milliseconds. Most
        /// J1939 broadcasts repeat at 10 ms to 1 s; a node that has said nothing for
        /// five seconds is either idle by design or gone, and either way its last
        /// values must not be presented as current.
        /// </summary>
        public const double DEFAULT_SILENT_AFTER_MS = 5000.0;

        /// <summary>Rate window length, in milliseconds. One second: rates read as messages per second.</summary>
        private const double RATE_WINDOW_MS = 1000.0;

        /// <summary>
        /// Tolerated backwards step, in milliseconds, before a time value is treated as a
        /// new clock epoch. Frames are not reordered by a second, so a larger step is a
        /// wrapped adapter counter, a restarted clock or two clocks mixed. The smaller
        /// steps below it are ordinary reordering and are absorbed without a note.
        /// </summary>
        private const double CLOCK_REGRESSION_TOLERANCE_MS = 1000.0;

        private readonly object _sync = new object();
        private readonly Dictionary<byte, NodeRecord> _nodes = new Dictionary<byte, NodeRecord>();

        private double _silentAfterMs = DEFAULT_SILENT_AFTER_MS;
        private long _totalMessages;
        private bool _hasObservation;
        private double _newestObservationMs;
        private bool _hasEvaluated;
        private double _evaluatedNowMs;
        private string _timebaseNote;

        private long _untimedMessageCount;
        private int _epoch;
        private int _epochChangeCount;
        private string _epochNote;

        private Func<byte, J1939Name> _nameResolver;
        private Func<uint, string> _pgnNameResolver;

        /// <summary>Creates an empty map.</summary>
        public J1939NetworkMap()
        {
        }

        /// <summary>
        /// Optional NAME lookup, normally wired to <see cref="J1939AddressClaim.TryGetName"/>
        /// through <see cref="J1939Session.TryGetNodeName"/>. Null means NAMEs are not shown;
        /// a NAME is never guessed from an address. Invoked outside the internal lock.
        /// </summary>
        public Func<byte, J1939Name> NameResolver
        {
            get { lock (_sync) { return _nameResolver; } }
            set { lock (_sync) { _nameResolver = value; } }
        }

        /// <summary>
        /// Optional PGN name lookup (a loaded <see cref="J1939SpnCatalog"/>, or
        /// <see cref="J1939Pgn.TryDescribe"/> for protocol groups only). Null means PGNs
        /// are shown by number. Invoked outside the internal lock.
        /// </summary>
        public Func<uint, string> PgnNameResolver
        {
            get { lock (_sync) { return _pgnNameResolver; } }
            set { lock (_sync) { _pgnNameResolver = value; } }
        }

        /// <summary>Age at which a node is reported silent, in milliseconds. Must be positive.</summary>
        /// <exception cref="ArgumentOutOfRangeException">Value is not a finite positive number.</exception>
        public double SilentAfterMs
        {
            get { lock (_sync) { return _silentAfterMs; } }
            set
            {
                if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0.0)
                {
                    throw new ArgumentOutOfRangeException("value", "SilentAfterMs must be a finite value greater than zero.");
                }

                lock (_sync) { _silentAfterMs = value; }
            }
        }

        /// <summary>Number of source addresses heard since the last clear.</summary>
        public int NodeCount
        {
            get { lock (_sync) { return _nodes.Count; } }
        }

        /// <summary>Messages recorded against a node since the last clear (untimed messages excluded).</summary>
        public long TotalMessages
        {
            get { lock (_sync) { return _totalMessages; } }
        }

        /// <summary>
        /// Records one application-layer message. Call for single frames and for
        /// reassembled transport messages alike; the transport's own TP.CM / TP.DT
        /// frames should NOT be fed here, because they are plumbing rather than
        /// something a node is "saying".
        /// </summary>
        /// <param name="pgn">Parameter group number.</param>
        /// <param name="sourceAddress">Transmitting address.</param>
        /// <param name="destinationAddress">Destination, or 255 for broadcast.</param>
        /// <param name="payload">Message data. Copied; may be empty but not null.</param>
        /// <param name="receivedAtMs">Arrival time on the caller's clock - the same clock later passed to <see cref="Evaluate"/>.</param>
        /// <param name="wasMultiFrame">True when the message was reassembled from a transport session.</param>
        /// <exception cref="ArgumentNullException"><paramref name="payload"/> is null.</exception>
        /// <remarks>
        /// A message whose arrival time is NaN or infinite is NOT recorded against its
        /// node: it cannot be aged or rated, and a node created by it would have no time
        /// at which it was heard. It is counted in
        /// <see cref="J1939NetworkSnapshot.UntimedMessageCount"/> and named in the
        /// snapshot's TimebaseNote. (CORRECTED 2026-11-24: the comment here used to say
        /// such a message was "counted on the node", while the code silently returned.)
        /// An arrival time more than a second earlier than the newest one seen starts a
        /// new clock epoch (see the file header).
        /// </remarks>
        public void Observe(uint pgn, byte sourceAddress, byte destinationAddress, byte[] payload,
            double receivedAtMs, bool wasMultiFrame)
        {
            if (payload == null)
            {
                throw new ArgumentNullException("payload");
            }

            if (double.IsNaN(receivedAtMs) || double.IsInfinity(receivedAtMs))
            {
                lock (_sync)
                {
                    _untimedMessageCount++;
                }

                return;
            }

            byte[] copy = new byte[payload.Length];
            Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);

            lock (_sync)
            {
                if (_hasObservation && receivedAtMs < _newestObservationMs - CLOCK_REGRESSION_TOLERANCE_MS)
                {
                    BeginNewEpoch(string.Format(CultureInfo.InvariantCulture,
                        "message timestamps went back {0:F0} ms (from {1:F0} to {2:F0} - adapter counter wrap or a restarted clock)",
                        _newestObservationMs - receivedAtMs, _newestObservationMs, receivedAtMs));
                }
                else if (_hasEvaluated && receivedAtMs < _evaluatedNowMs - CLOCK_REGRESSION_TOLERANCE_MS)
                {
                    // Not a regression of this stream, so not an epoch change - but a
                    // message stamped seconds before the last "now" means the two streams
                    // are on different clocks, or the receive path is lagging.
                    NoteTimebaseProblem(string.Format(CultureInfo.InvariantCulture,
                        "a message arrived stamped {0:F0} ms before the evaluation clock's last reading - two clocks mixed (pass the same clock to Observe and Evaluate) or the receive path is lagging",
                        _evaluatedNowMs - receivedAtMs));
                }

                if (!_hasObservation || receivedAtMs > _newestObservationMs)
                {
                    _newestObservationMs = receivedAtMs;
                    _hasObservation = true;
                }

                _totalMessages++;

                NodeRecord node;
                if (!_nodes.TryGetValue(sourceAddress, out node))
                {
                    node = new NodeRecord(sourceAddress, receivedAtMs, _epoch);
                    _nodes.Add(sourceAddress, node);
                }

                node.Observe(receivedAtMs, _epoch);

                PgnRecord group;
                if (!node.Pgns.TryGetValue(pgn, out group))
                {
                    group = new PgnRecord(pgn);
                    node.Pgns.Add(pgn, group);
                }

                group.Observe(receivedAtMs, _epoch, destinationAddress, copy, wasMultiFrame);
            }
        }

        /// <summary>
        /// Convenience overload for a single received frame, timed by the message's own
        /// <see cref="J1939Message.TimestampMs"/>.
        /// </summary>
        /// <param name="message">The message. Ignored when null.</param>
        /// <remarks>
        /// <see cref="J1939Message.TimestampMs"/> is the ADAPTER clock when the adapter
        /// stamps frames in a known unit and the host Stopwatch in J1939Message otherwise
        /// (<see cref="J1939Message.TimestampSource"/> says which). Pair this overload only
        /// with an <see cref="Evaluate"/> driven from that same clock - in practice, when
        /// replaying a capture - and expect an epoch change at every adapter counter wrap.
        /// Beside a UI timer reading a host or session clock, use
        /// <see cref="Observe(J1939Message, double)"/> instead.
        /// </remarks>
        public void Observe(J1939Message message)
        {
            if (message == null)
            {
                return;
            }

            Observe(message.Pgn, message.SourceAddress, message.DestinationAddress, message.Data,
                message.TimestampMs, message.Length > 8);
        }

        /// <summary>
        /// Convenience overload for a single received frame, timed by the caller's clock.
        /// </summary>
        /// <param name="message">The message. Ignored when null.</param>
        /// <param name="receivedAtMs">
        /// Arrival time on the clock later passed to <see cref="Evaluate"/> - for example
        /// the host Stopwatch read when the frame was handed over. The message's own
        /// timestamps are not used.
        /// </param>
        public void Observe(J1939Message message, double receivedAtMs)
        {
            if (message == null)
            {
                return;
            }

            Observe(message.Pgn, message.SourceAddress, message.DestinationAddress, message.Data,
                receivedAtMs, message.Length > 8);
        }

        /// <summary>
        /// Advances "now" and returns the aged snapshot. Call on a UI timer even when
        /// nothing has arrived - silence is a result, and nothing can go silent until
        /// the clock moves.
        /// </summary>
        /// <param name="nowMs">
        /// Current time on the same clock the observations used. A value more than a
        /// second earlier than the previous one starts a new clock epoch.
        /// </param>
        /// <returns>The snapshot.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="nowMs"/> is not finite.</exception>
        public J1939NetworkSnapshot Evaluate(double nowMs)
        {
            if (double.IsNaN(nowMs) || double.IsInfinity(nowMs))
            {
                throw new ArgumentOutOfRangeException("nowMs", "nowMs must be a finite millisecond value from the observation clock.");
            }

            lock (_sync)
            {
                if (_hasEvaluated && nowMs < _evaluatedNowMs - CLOCK_REGRESSION_TOLERANCE_MS)
                {
                    BeginNewEpoch(string.Format(CultureInfo.InvariantCulture,
                        "the evaluation clock went back {0:F0} ms (from {1:F0} to {2:F0} - clock wrap or a restarted clock)",
                        _evaluatedNowMs - nowMs, _evaluatedNowMs, nowMs));
                }

                if (_hasObservation && nowMs < _newestObservationMs - CLOCK_REGRESSION_TOLERANCE_MS)
                {
                    NoteTimebaseProblem(string.Format(CultureInfo.InvariantCulture,
                        "the evaluation clock is {0:F0} ms behind the newest message - pass the same clock to Observe and Evaluate",
                        _newestObservationMs - nowMs));
                }

                if (!_hasEvaluated || nowMs > _evaluatedNowMs)
                {
                    _evaluatedNowMs = nowMs;
                    _hasEvaluated = true;
                }

                // Close out rate windows that have run past their length even though no
                // new message arrived to close them - otherwise a node that stops
                // transmitting keeps reporting its last busy second forever. Only nodes
                // heard in the current epoch: an old-epoch window start is on another
                // clock, and the node is re-based when it is next heard.
                foreach (KeyValuePair<byte, NodeRecord> pair in _nodes)
                {
                    if (pair.Value.Epoch == _epoch)
                    {
                        pair.Value.RollWindowIfDue(nowMs);
                    }
                }
            }

            return BuildSnapshot();
        }

        /// <summary>Returns the snapshot without advancing the clock.</summary>
        /// <returns>The snapshot.</returns>
        public J1939NetworkSnapshot GetSnapshot()
        {
            return BuildSnapshot();
        }

        /// <summary>Drops every node, every count, the clock and the epoch history. Call on disconnect.</summary>
        public void Clear()
        {
            lock (_sync)
            {
                _nodes.Clear();
                _totalMessages = 0;
                _hasObservation = false;
                _newestObservationMs = 0.0;
                _hasEvaluated = false;
                _evaluatedNowMs = 0.0;
                _timebaseNote = null;
                _untimedMessageCount = 0;
                _epoch = 0;
                _epochChangeCount = 0;
                _epochNote = null;
            }
        }

        // -----------------------------------------------------------------
        // Internals
        // -----------------------------------------------------------------

        private J1939NetworkSnapshot BuildSnapshot()
        {
            List<NodeRecord> captures;
            double referenceMs;
            double silentAfterMs;
            long total;
            long untimed;
            int epochChanges;
            int epoch;
            string timebaseNote;
            Func<byte, J1939Name> nameResolver;
            Func<uint, string> pgnResolver;

            lock (_sync)
            {
                captures = new List<NodeRecord>(_nodes.Count);
                foreach (KeyValuePair<byte, NodeRecord> pair in _nodes)
                {
                    captures.Add(pair.Value.Capture());
                }

                referenceMs = _hasEvaluated && (!_hasObservation || _evaluatedNowMs >= _newestObservationMs)
                    ? _evaluatedNowMs
                    : (_hasObservation ? _newestObservationMs : 0.0);
                silentAfterMs = _silentAfterMs;
                total = _totalMessages;
                untimed = _untimedMessageCount;
                epochChanges = _epochChangeCount;
                epoch = _epoch;
                timebaseNote = ComposeTimebaseNote();
                nameResolver = _nameResolver;
                pgnResolver = _pgnNameResolver;
            }

            captures.Sort(CompareByAddress);

            HashSet<uint> uniquePgns = new HashSet<uint>();
            List<J1939NodeObservation> nodes = new List<J1939NodeObservation>(captures.Count);

            for (int i = 0; i < captures.Count; i++)
            {
                NodeRecord record = captures[i];

                J1939Name name = null;
                if (nameResolver != null)
                {
                    try
                    {
                        J1939Name resolved = nameResolver(record.SourceAddress);
                        if (resolved != null)
                        {
                            name = resolved.Clone();
                        }
                    }
                    catch (Exception)
                    {
                        name = null;   // a throwing resolver degrades to "no NAME known"
                    }
                }

                List<PgnRecord> groups = new List<PgnRecord>(record.Pgns.Values);
                groups.Sort(CompareByPgn);

                List<J1939PgnObservation> pgns = new List<J1939PgnObservation>(groups.Count);
                for (int g = 0; g < groups.Count; g++)
                {
                    PgnRecord group = groups[g];
                    uniquePgns.Add(group.Pgn);

                    string pgnName = null;
                    if (pgnResolver != null)
                    {
                        try { pgnName = pgnResolver(group.Pgn); }
                        catch (Exception) { pgnName = null; }
                    }

                    // Intervals were measured inside one epoch and stay valid; the AGE of
                    // an old-epoch message cannot be measured on the current clock.
                    double groupAge = group.Epoch == epoch ? AgeOf(referenceMs, group.LastSeenMs) : double.NaN;

                    pgns.Add(new J1939PgnObservation(group.Pgn, pgnName, group.Count, group.LastSeenMs,
                        groupAge, group.LastIntervalMs, group.AverageIntervalMs(),
                        group.LastDestination, group.LastPayload, group.LastWasMultiFrame));
                }

                // A node not heard since an epoch change has an unknown age, which is
                // reported as silent (unknown) with no rate - never as active.
                bool currentEpoch = record.Epoch == epoch;
                double age = currentEpoch ? AgeOf(referenceMs, record.LastSeenMs) : double.NaN;
                bool silent = !currentEpoch || age > silentAfterMs;
                nodes.Add(new J1939NodeObservation(record.SourceAddress, name, record.FirstSeenMs, record.LastSeenMs,
                    age, record.Count, currentEpoch ? record.LastRate : 0.0, silent, pgns));
            }

            return new J1939NetworkSnapshot(nodes, referenceMs, total, uniquePgns.Count, untimed, epochChanges,
                timebaseNote);
        }

        private static double AgeOf(double referenceMs, double atMs)
        {
            double age = referenceMs - atMs;
            return age < 0.0 ? 0.0 : age;
        }

        private static int CompareByAddress(NodeRecord left, NodeRecord right)
        {
            return left.SourceAddress.CompareTo(right.SourceAddress);
        }

        private static int CompareByPgn(PgnRecord left, PgnRecord right)
        {
            return left.Pgn.CompareTo(right.Pgn);
        }

        /// <summary>Caller must hold <see cref="_sync"/>. Keeps the first problem seen in the current epoch.</summary>
        private void NoteTimebaseProblem(string note)
        {
            if (string.IsNullOrEmpty(_timebaseNote))
            {
                _timebaseNote = note;
            }
        }

        /// <summary>
        /// Caller must hold <see cref="_sync"/>. Re-bases both streams after a regression
        /// beyond the tolerance. Records keep the epoch they were last heard in, so bumping
        /// <see cref="_epoch"/> is what makes them read silent-with-unknown-age; each one
        /// restarts its timing when it is next heard. Both high-water marks are dropped
        /// because on one clock the other stream is about to regress too.
        /// </summary>
        private void BeginNewEpoch(string cause)
        {
            _epoch++;
            _epochChangeCount++;
            _epochNote = cause;
            _timebaseNote = null;
            _hasObservation = false;
            _newestObservationMs = 0.0;
            _hasEvaluated = false;
            _evaluatedNowMs = 0.0;
        }

        /// <summary>Caller must hold <see cref="_sync"/>. Epoch history, untimed discards, then the first other problem.</summary>
        private string ComposeTimebaseNote()
        {
            List<string> parts = new List<string>(3);

            if (_epochChangeCount > 0)
            {
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "clock epoch changed {0} time(s), latest because {1}; nodes not heard since are shown SILENT (age unknown)",
                    _epochChangeCount, _epochNote));
            }

            if (_untimedMessageCount > 0)
            {
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "{0} message(s) discarded - non-finite arrival timestamp, could not be aged",
                    _untimedMessageCount));
            }

            if (!string.IsNullOrEmpty(_timebaseNote))
            {
                parts.Add(_timebaseNote);
            }

            return parts.Count == 0 ? null : string.Join("; ", parts.ToArray());
        }

        /// <summary>Mutable per-node state. Touched only under <see cref="_sync"/>.</summary>
        private sealed class NodeRecord
        {
            internal readonly byte SourceAddress;
            internal readonly Dictionary<uint, PgnRecord> Pgns = new Dictionary<uint, PgnRecord>();
            internal double FirstSeenMs;
            internal double LastSeenMs;
            internal long Count;
            internal int Epoch;

            // One-second rate window.
            internal double WindowStartMs;
            internal long WindowCount;
            internal double LastRate;

            internal NodeRecord(byte sourceAddress, double firstSeenMs, int epoch)
            {
                SourceAddress = sourceAddress;
                FirstSeenMs = firstSeenMs;
                LastSeenMs = firstSeenMs;
                WindowStartMs = firstSeenMs;
                Epoch = epoch;
            }

            internal void Observe(double atMs, int epoch)
            {
                Count++;

                if (epoch != Epoch)
                {
                    // First message since a clock epoch change: every stored time is on
                    // the old clock, so timing restarts here rather than being measured
                    // across the boundary. The message count is history and is kept.
                    Epoch = epoch;
                    FirstSeenMs = atMs;
                    LastSeenMs = atMs;
                    WindowStartMs = atMs;
                    WindowCount = 0;
                    LastRate = 0.0;
                }
                else if (atMs > LastSeenMs)
                {
                    LastSeenMs = atMs;
                }

                RollWindowIfDue(atMs);
                WindowCount++;
            }

            internal void RollWindowIfDue(double nowMs)
            {
                // A small backwards step (inside the tolerance) gives a negative elapsed
                // time and simply does not roll; a window never closes on a negative or
                // sub-second span, so a rate is never negative.
                double elapsed = nowMs - WindowStartMs;
                if (elapsed >= RATE_WINDOW_MS)
                {
                    LastRate = WindowCount * 1000.0 / elapsed;
                    WindowStartMs = nowMs;
                    WindowCount = 0;
                }
            }

            internal NodeRecord Capture()
            {
                NodeRecord copy = new NodeRecord(SourceAddress, FirstSeenMs, Epoch);
                copy.LastSeenMs = LastSeenMs;
                copy.Count = Count;
                copy.WindowStartMs = WindowStartMs;
                copy.WindowCount = WindowCount;
                copy.LastRate = LastRate;
                foreach (KeyValuePair<uint, PgnRecord> pair in Pgns)
                {
                    copy.Pgns.Add(pair.Key, pair.Value.Capture());
                }

                return copy;
            }
        }

        /// <summary>Mutable per-PGN state. Touched only under <see cref="_sync"/>.</summary>
        private sealed class PgnRecord
        {
            internal readonly uint Pgn;
            internal long Count;
            internal int Epoch;
            internal long SpanCount;          // messages since timing last (re)started
            internal double FirstSeenMs;
            internal double LastSeenMs;
            internal double LastIntervalMs = double.NaN;
            internal byte LastDestination;
            internal byte[] LastPayload = new byte[0];
            internal bool LastWasMultiFrame;

            internal PgnRecord(uint pgn)
            {
                Pgn = pgn;
            }

            internal void Observe(double atMs, int epoch, byte destination, byte[] payloadCopy, bool wasMultiFrame)
            {
                if (SpanCount == 0 || epoch != Epoch)
                {
                    // First message ever, or first since a clock epoch change: no
                    // interval can be measured against a time on another clock.
                    Epoch = epoch;
                    SpanCount = 0;
                    FirstSeenMs = atMs;
                    LastSeenMs = atMs;
                    LastIntervalMs = double.NaN;
                }
                else if (atMs >= LastSeenMs)
                {
                    LastIntervalMs = atMs - LastSeenMs;
                    LastSeenMs = atMs;
                }
                else
                {
                    // Stamped earlier than its predecessor (reordering inside the
                    // tolerance). The interval is not measurable and is never reported
                    // negative; the newest time stays the newest.
                    LastIntervalMs = double.NaN;
                    if (atMs < FirstSeenMs)
                    {
                        FirstSeenMs = atMs;
                    }
                }

                Count++;
                SpanCount++;
                LastDestination = destination;
                LastPayload = payloadCopy;
                LastWasMultiFrame = wasMultiFrame;
            }

            internal double AverageIntervalMs()
            {
                if (SpanCount < 2)
                {
                    return double.NaN;
                }

                return (LastSeenMs - FirstSeenMs) / (SpanCount - 1);
            }

            internal PgnRecord Capture()
            {
                PgnRecord copy = new PgnRecord(Pgn);
                copy.Count = Count;
                copy.Epoch = Epoch;
                copy.SpanCount = SpanCount;
                copy.FirstSeenMs = FirstSeenMs;
                copy.LastSeenMs = LastSeenMs;
                copy.LastIntervalMs = LastIntervalMs;
                copy.LastDestination = LastDestination;
                copy.LastPayload = LastPayload;   // payloads are replaced, never mutated, so sharing is safe
                copy.LastWasMultiFrame = LastWasMultiFrame;
                return copy;
            }
        }
    }
}
