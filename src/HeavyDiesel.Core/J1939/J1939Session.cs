// =============================================================================
//  J1939Session.cs - the orchestrator that makes the J1939 stack live.
//
//  WHAT THIS IS
//  ------------
//  J1939AddressClaim, J1939TransportProtocol and J1939Diagnostics are all passive:
//  they create no threads and touch no hardware. Rp1210Provider owns the adapter but
//  knows nothing about network management or segmentation. Nothing joins them up.
//  This class is that join: it owns ONE pump thread, wires both state machines to the
//  provider, and turns received frames into application messages the UI can render.
//
//  THREADING
//  ---------
//  All bus I/O happens on one dedicated background thread. Not a WinForms timer and
//  not the UI dispatcher: J1939-21 runs a 50 ms inter-packet gap, a 200 ms Tr, a
//  500 ms Th and 750/1250 ms T1-T4. A message box, a paint storm or a modal drag loop
//  on the UI thread stalls the pump past T1 and a live multipacket transfer is torn
//  down mid-message. On a truck that shows up as a fault list that is short by three
//  codes, which is worse than no fault list at all.
//
//  Public events are raised on a SECOND worker thread, not on the pump. The transport
//  documents that a slow event handler delays it and breaks connection-mode timing,
//  and a UI handler is exactly the kind of handler that blocks. The pump enqueues; the
//  notifier raises. Consumers marshal to the UI themselves - see the repo convention,
//  BeginInvoke((Action)(() => ...)). The one exception is a notification produced while
//  the session is not running, which is raised inline: queueing it would hand it to a
//  thread that does not exist, and a refusal reason that is never delivered is the
//  silent drop this class exists to prevent.
//  Frames are WRITTEN on the pump, and also on the thread that calls RequestPgn,
//  SendClearRequest or SendApplicationMessage. Every frame that carries our source
//  address goes through TransmitFromHeldAddress, which asks the claim at that moment
//  whether the address is still ours.
//  No lock is held while a subscriber runs or while a thread is being joined, so a
//  handler may call back into the session, Stop() included.
//
//  ONE TRANSPORT PER SESSION (CORRECTED 2026-12-24, code review)
//  -------------------------------------------------------------
//  The transport used to be thrown away and rebuilt whenever the claimed address
//  changed, which includes the moment the first claim completes. Any broadcast that
//  was half-received went with it, and that is how a DM1 with more than one fault
//  arrives. There is now one transport for the life of the session. It starts on the
//  null address, where it can reassemble broadcasts and cannot send, and is rebound
//  as the claim moves.
//
//  THE CLOCK
//  ---------
//  One monotonic clock (Timing/IMonotonicClock.cs), shared by the session, the claim
//  and the transport. The address
//  claim's 1250 ms listen-before-claim window is a safety interlock (claiming an
//  address a real ECU already holds can make a non-arbitrary-address-capable module go
//  silent until power cycle), and a mixed timebase - one clock into one machine, an
//  adapter counter into the other - satisfies the comparison instantly and claims with
//  zero real listen time. Never DateTime.Now: an NTP step or a DST change would abort
//  every live transport session.
//
//  HONESTY
//  -------
//  Nothing is reported that was not received. Every refusal, every dropped frame and
//  every degraded condition carries a reason through the Log event. Silent drops are
//  the failure mode this whole layer exists to prevent.
// =============================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using HeavyDiesel.Rp1210;
using HeavyDiesel.Timing;
using HeavyDiesel.Transport;

namespace HeavyDiesel.J1939
{
    /// <summary>
    /// One complete application-layer message received from the bus, whether it
    /// arrived in a single CAN frame or was reassembled from a multipacket transfer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both arrival paths produce this same event, deliberately. A DM1 reporting one
    /// active fault fits in eight bytes and arrives as a plain frame; a DM1 reporting
    /// two or more faults does not fit and arrives only as a BAM through the transport.
    /// A handler that subscribes to one path and not the other sees single-fault
    /// machines and goes blind on exactly the machines that are in trouble.
    /// </para>
    /// <para>
    /// Raised on a worker thread. Marshal to the UI before touching a control.
    /// </para>
    /// </remarks>
    public sealed class J1939ApplicationMessageEventArgs : EventArgs
    {
        private readonly J1939Message _message;
        private readonly bool _wasMultiFrame;
        private readonly int _packetCount;
        private readonly long _sessionClockMs;
        private readonly string _notes;

        /// <summary>Creates the event payload.</summary>
        /// <param name="message">The complete message: identifier plus whole payload.</param>
        /// <param name="wasMultiFrame">True when the payload was reassembled by <see cref="J1939TransportProtocol"/>.</param>
        /// <param name="packetCount">Data-transfer frames the message occupied; 1 for a single-frame message.</param>
        /// <param name="sessionClockMs">Session monotonic clock reading when the message was ingested, for ageing.</param>
        /// <param name="notes">Tolerated anomalies observed while receiving. Empty when clean.</param>
        /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
        public J1939ApplicationMessageEventArgs(J1939Message message, bool wasMultiFrame,
            int packetCount, long sessionClockMs, string notes)
        {
            if (message == null)
            {
                throw new ArgumentNullException("message");
            }

            _message = message;
            _wasMultiFrame = wasMultiFrame;
            _packetCount = packetCount;
            _sessionClockMs = sessionClockMs;
            _notes = notes ?? string.Empty;
        }

        /// <summary>Parameter group number, with PDU1 normalisation applied.</summary>
        public uint Pgn
        {
            get { return _message.Pgn; }
        }

        /// <summary>Address of the node that sent the message.</summary>
        public byte SourceAddress
        {
            get { return _message.SourceAddress; }
        }

        /// <summary>Address the message was directed at, or 255 for a broadcast group.</summary>
        public byte DestinationAddress
        {
            get { return _message.DestinationAddress; }
        }

        /// <summary>
        /// The complete payload. Same array as <c>Message.Data</c>; treat as read-only,
        /// it is not copied per subscriber.
        /// </summary>
        public byte[] Payload
        {
            get { return _message.Data; }
        }

        /// <summary>Payload length in bytes.</summary>
        public int Length
        {
            get { return _message.Length; }
        }

        /// <summary>
        /// True when the payload was reassembled from a BAM, RTS/CTS or ETP transfer.
        /// A DM1 or DM2 with this set carries more than one trouble code.
        /// </summary>
        public bool WasMultiFrame
        {
            get { return _wasMultiFrame; }
        }

        /// <summary>Number of data-transfer frames the message occupied. 1 for a single-frame message.</summary>
        public int PacketCount
        {
            get { return _packetCount; }
        }

        /// <summary>The whole message, including its identifier and timestamp provenance.</summary>
        public J1939Message Message
        {
            get { return _message; }
        }

        /// <summary>
        /// Message timestamp in milliseconds. Check <see cref="TimestampSource"/> before
        /// treating this as wire-accurate.
        /// </summary>
        public double TimestampMs
        {
            get { return _message.TimestampMs; }
        }

        /// <summary>Which clock <see cref="TimestampMs"/> came from.</summary>
        public J1939TimestampSource TimestampSource
        {
            get { return _message.TimestampSource; }
        }

        /// <summary>
        /// Reading of the session's monotonic clock when this message was taken off the
        /// adapter. Age a displayed value as <c>J1939Session.ElapsedMs - SessionClockMs</c>.
        /// DM1 is broadcast at 1 Hz while faults are active, so anything older than a
        /// couple of seconds is stale and must not be shown as current.
        /// </summary>
        public long SessionClockMs
        {
            get { return _sessionClockMs; }
        }

        /// <summary>Wall-clock UTC for display and log correlation only, never for interval measurement.</summary>
        public DateTime ReceivedUtc
        {
            get { return _message.CapturedUtc; }
        }

        /// <summary>
        /// Anomalies tolerated while receiving a multipacket message: duplicate frames
        /// absorbed, a PDU1 PGN low byte masked, a peer slower than Tr. Empty for a
        /// single-frame message and for a clean transfer. Surface it - it is the
        /// difference between "the data is good" and "the data is good but the ECU is
        /// limping".
        /// </summary>
        public string Notes
        {
            get { return _notes; }
        }

        /// <summary>Single-line log form.</summary>
        /// <returns>The formatted summary.</returns>
        public override string ToString()
        {
            StringBuilder sb = new StringBuilder(140);
            sb.AppendFormat(CultureInfo.InvariantCulture,
                "{0} SA 0x{1:X2} DA 0x{2:X2} {3} bytes{4}",
                J1939Pgn.Describe(Pgn), SourceAddress, DestinationAddress, Length,
                _wasMultiFrame
                    ? string.Format(CultureInfo.InvariantCulture, " (multipacket, {0} frames)", _packetCount)
                    : " (single frame)");

            if (_message.TimestampSource != J1939TimestampSource.Adapter)
            {
                sb.Append(" [host clock - timing soft]");
            }

            if (_notes.Length != 0)
            {
                sb.Append(" [").Append(_notes).Append("]");
            }

            return sb.ToString();
        }
    }

    /// <summary>
    /// Drives a live SAE J1939 session over a connected <see cref="Rp1210Provider"/>:
    /// owns the pump thread, the J1939-81 address claim and the J1939-21 transport, and
    /// turns received frames into application messages.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The provider must already be connected. This class does not connect it, does not
    /// reconnect it and does not dispose it - the caller owns its lifetime and may share
    /// it with other consumers.
    /// </para>
    /// <para>
    /// A session is single-use: <see cref="Start"/> once, <see cref="Stop"/> once. The
    /// address claim state machine has no restart path that would honestly represent
    /// "we stopped defending our address and then came back", so a second attachment to
    /// the bus needs a new session object.
    /// </para>
    /// <para>
    /// Typical use:
    /// </para>
    /// <code>
    /// var name    = J1939Name.CreateServiceTool(0, 1, IndustryGroup.OnHighway, 0);
    /// var session = new J1939Session(provider, name);
    /// session.Log += (s, text) =&gt; BeginInvoke((Action)(() =&gt; AppendLog(text)));
    /// session.ApplicationMessageReceived += (s, e) =&gt; BeginInvoke((Action)(() =&gt; Render(e)));
    /// session.Start();
    /// </code>
    /// </remarks>
    public sealed class J1939Session : IDisposable
    {
        /// <summary>Frames taken off the adapter per drain. Bounded so one pass cannot be starved by a flooded bus.</summary>
        private const int DRAIN_BATCH_SIZE = 256;

        /// <summary>
        /// Pump idle interval. The transport requires Tick at least every 10 ms: it
        /// drives both the timeout watchdogs and the 50 ms inter-packet transmit pacing.
        /// </summary>
        private const int PUMP_INTERVAL_MS = 5;

        /// <summary>Events raised per notifier pass before the queue is re-checked.</summary>
        private const int NOTIFY_BATCH_SIZE = 128;

        /// <summary>Notifier wakeup interval when the queue is empty.</summary>
        private const int NOTIFY_WAIT_MS = 100;

        /// <summary>
        /// Notification backlog ceiling. Reached only when a subscriber is far slower
        /// than the bus; overflow is reported, never silently absorbed. Messages and log
        /// lines are shed first: see <see cref="Enqueue"/>.
        /// </summary>
        private const int MAX_QUEUED_NOTIFICATIONS = 4096;

        /// <summary>Bounded join for the pump thread on stop.</summary>
        private const int PUMP_JOIN_TIMEOUT_MS = 3000;

        /// <summary>Bounded join for the notifier thread on stop.</summary>
        private const int NOTIFIER_JOIN_TIMEOUT_MS = 2000;

        // Typed as the interface, not Rp1210Provider, since 2026-07-28: the session uses
        // exactly six members of its transport and binding those to one vendor API kept
        // J1939 off J2534 hardware for no protocol reason. See Transport/IJ1939Link.cs.
        private readonly IJ1939Link _provider;
        private readonly J1939Name _name;
        private readonly J1939AddressClaim _claim;

        // One monotonic clock for the whole session, shared with both state machines - see
        // the file header for why a mixed timebase defeats the listen-window interlock.
        private readonly IMonotonicClock _clock;

        private readonly object _lifecycleGate = new object();
        private readonly object _pumpSleepGate = new object();
        private readonly object _notifyGate = new object();
        private readonly LinkedList<Notification> _notifications = new LinkedList<Notification>();

        // Lives as long as the session and follows the claim from address to address. On the
        // null address it reassembles broadcasts and refuses to send.
        private readonly J1939TransportProtocol _transport;

        private struct Notification
        {
            public Action Raise;

            // Bus data and log lines: a gap in them is reported and survivable. A lost state
            // change, transport fault or send completion is not - the subscriber would go on
            // showing an address we have given up, or wait for ever on a finished send.
            public bool MayBeShed;
        }
        private Thread _pumpThread;
        private Thread _notifierThread;

        private volatile bool _stopPump;
        private volatile bool _stopNotifier;
        private bool _notifierAlive;   // guarded by _notifyGate
        private volatile bool _running;
        private volatile bool _stopped;
        private bool _stopFinished;   // guarded by _lifecycleGate

        /// <summary>
        /// Set when the pump thread could not be joined during Stop. The thread may still be
        /// executing inside the vendor driver, so the RP1210 module must not be unmapped.
        /// </summary>
        private volatile bool _pumpAbandoned;
        private volatile bool _disposed;

        // Set by the claim's StateChanged handler (pump thread) and consumed by the pump
        // between frames, so a relocation that happens part-way through a drained batch
        // does not leave the rest of the batch being handled under the old address.
        private volatile bool _addressDirty = true;

        private volatile bool _sawHostClockFrame;


        private long _framesReceived;
        private long _applicationMessagesDispatched;
        private long _multiFrameMessagesDispatched;

        private long _transmitFailures;
        private long _networkManagementTransmitFailures;
        private int _droppedNotifications;
        private string _lastDrainFault;
        private volatile bool _nackUnansweredRequests;

        /// <summary>
        /// Creates a session over an already-connected provider.
        /// </summary>
        /// <param name="provider">
        /// A connected <see cref="Rp1210Provider"/> open on a J1939 protocol string. Its
        /// lifetime belongs to the caller: this class never connects, reconnects or
        /// disposes it.
        /// </param>
        /// <param name="name">
        /// This tool's J1939-81 NAME. The claim takes a private copy, so later edits to
        /// the caller's instance do not change what has been announced on the bus.
        /// </param>
        /// <exception cref="ArgumentNullException">Either argument is null.</exception>
        public J1939Session(IJ1939Link provider, J1939Name name)
            : this(provider, name, null)
        {
        }

        /// <summary>
        /// Creates a session that runs every protocol timer off a specific clock.
        /// </summary>
        /// <param name="provider">A connected link. Its lifetime belongs to the caller.</param>
        /// <param name="name">This tool's J1939-81 NAME. A private copy is taken.</param>
        /// <param name="clock">
        /// Clock for the session, the claim and the transport. Null for a new system clock
        /// that starts now. Must run in real milliseconds on a real bus.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="provider"/> or <paramref name="name"/> is null.</exception>
        public J1939Session(IJ1939Link provider, J1939Name name, IMonotonicClock clock)
        {
            if (provider == null)
            {
                throw new ArgumentNullException("provider",
                    "J1939Session does not own an adapter; supply a connected IJ1939Link "
                  + "(Rp1210Provider, or J1939J2534Link for J1939 over a J2534 device).");
            }

            if (name == null)
            {
                throw new ArgumentNullException("name",
                    "A J1939 node must have a NAME before it can claim an address. Use J1939Name.CreateServiceTool.");
            }

            _provider = provider;
            _name = name.Clone();
            _clock = clock ?? MonotonicClock.StartNew();

            _claim = new J1939AddressClaim(_name, TransmitClaimFrame, _clock);
            _claim.Log = OnClaimLog;
            _claim.StateChanged += OnClaimStateChanged;

            _transport = new J1939TransportProtocol(J1939Pgn.NullAddress, TransmitFromHeldAddress, _clock);
            _transport.MessageReassembled += OnTransportMessageReassembled;
            _transport.SessionFailed += OnTransportSessionFailed;
            _transport.MessageSent += OnTransportMessageSent;
        }

        /// <summary>
        /// Raised for every complete application-layer message received, single frame or
        /// reassembled. Raised on a worker thread - marshal before touching a control.
        /// </summary>
        public event EventHandler<J1939ApplicationMessageEventArgs> ApplicationMessageReceived;

        /// <summary>
        /// Forwards every J1939-81 address claim state transition. Raised on a worker
        /// thread - marshal before touching a control.
        /// </summary>
        public event EventHandler<J1939AddressClaimEventArgs> AddressClaimStateChanged;

        /// <summary>
        /// Forwards every transport session that ended without delivering a complete
        /// message, in either direction, with the reason. Subscribe to this: an
        /// unsubscribed failure is an invisible short fault list. Raised on a worker
        /// thread - marshal before touching a control.
        /// </summary>
        public event EventHandler<J1939TransportFaultEventArgs> TransportFault;

        /// <summary>
        /// Raised when an outbound application message has finished transmitting - the
        /// completion half of <see cref="SendApplicationMessage"/>.
        /// </summary>
        /// <remarks>
        /// WHY THIS MATTERS. J1939 permits only ONE connection-mode transport session per
        /// (source, destination) pair at a time, and OEM service protocols exceed eight
        /// bytes routinely - a Cummins parameter read is twelve - so essentially every
        /// service request is a transport session. Without a completion signal a caller
        /// polling on a timer just queues behind itself: the transport's outbound queue
        /// (32 deep by default) fills, and then sends start being rejected for a reason
        /// that looks nothing like "you are asking too fast".
        ///
        /// Pair it with <see cref="TransportFault"/>: between them, every outbound message
        /// ends in exactly one of the two. A caller that waits on this alone will wedge on
        /// the first timeout.
        ///
        /// Raised on the notifier thread like every other event. CORRECTED 2026-12-24 (code
        /// review): it used to be raised on the pump, or on the sender's own thread, with the
        /// transport's flush lock held, so a handler that waited for anything stalled the bus
        /// and one that called Stop() could deadlock.
        /// </remarks>
        public event EventHandler<J1939TransportMessageEventArgs> ApplicationMessageSent;

        /// <summary>
        /// Technician-facing log line. Every refusal, drop and degraded condition in this
        /// class comes out here with a reason.
        /// </summary>
        /// <remarks>
        /// Raised on a worker thread while the session is running. A refusal reported by
        /// a call made while the session is NOT running - Start declined, a request with
        /// no address claimed, a clear that was not transmitted - is raised inline on the
        /// calling thread, because there is no worker to hand it to and dropping it would
        /// leave the caller with a failure and no reason. Marshal before touching a
        /// control either way.
        /// </remarks>
        public event EventHandler<string> Log;

        /// <summary>True between a successful <see cref="Start"/> and <see cref="Stop"/>.</summary>
        public bool IsRunning
        {
            get { return _running; }
        }

        /// <summary>Current state of the J1939-81 address claim sequence.</summary>
        public J1939AddressClaimState State
        {
            get { return _claim.State; }
        }

        /// <summary>
        /// Source address currently held or being claimed, or
        /// <see cref="J1939Pgn.NullAddress"/> (254) when there is none. Show it: the technician
        /// needs to see what the tool is doing on the bus. <see cref="HasClaimedAddress"/> says
        /// whether it may be used yet.
        /// </summary>
        public byte ClaimedAddress
        {
            get { return _claim.ClaimedAddress; }
        }

        /// <summary>True only once an address has been claimed and the contention window has passed.</summary>
        public bool HasClaimedAddress
        {
            get { return _claim.HasClaimedAddress; }
        }

        /// <summary>
        /// This tool's NAME, as announced on the bus. A copy: changing it has no effect on
        /// what has been, or will be, announced.
        /// </summary>
        public J1939Name Name
        {
            get { return _name.Clone(); }
        }

        /// <summary>
        /// True to answer a request sent specifically to this tool, for a parameter group other
        /// than AddressClaimed, with a negative acknowledgement (PGN 59392, control byte 1).
        /// Default false.
        /// </summary>
        /// <remarks>
        /// J1939-21 expects a node to answer a destination-specific request one way or the
        /// other; saying nothing leaves the requester to time out and usually to ask again.
        /// It is off by default because the session cannot know whether the application means
        /// to answer from its own <see cref="ApplicationMessageReceived"/> handler, and a NACK
        /// followed by the data is worse than either alone. Turn it on when the application
        /// serves no parameter groups. Global requests are never NACKed.
        /// </remarks>
        public bool NackUnansweredRequests
        {
            get { return _nackUnansweredRequests; }
            set { _nackUnansweredRequests = value; }
        }

        /// <summary>
        /// Reading of the session's monotonic clock, in milliseconds. Age every displayed
        /// reading against this: subtract <see cref="J1939ApplicationMessageEventArgs.SessionClockMs"/>
        /// to get the true age of the data on screen.
        /// </summary>
        public long ElapsedMs
        {
            get { return (long)_clock.ElapsedMilliseconds; }
        }
        /// <summary>
        /// True when Stop could not join the pump thread. The thread is a background thread so it
        /// cannot block shutdown, but it may still be inside a vendor RP1210 call - the provider has
        /// been told not to unmap its driver, and the adapter should not be reconnected until the
        /// application restarts.
        /// </summary>
        public bool PumpAbandoned
        {
            get { return _pumpAbandoned; }
        }

        /// <summary>
        /// True when protocol timing cannot be trusted to the millisecond: the adapter
        /// does not timestamp in hardware, at least one frame arrived without a usable
        /// adapter timestamp, or the transport has measured a session off the host clock.
        /// Never present timing measured under this condition as if it were wire-accurate.
        /// </summary>
        public bool TimingDegraded
        {
            get
            {
                if (_sawHostClockFrame)
                {
                    return true;
                }

                InterfaceCapabilities caps = _provider.Capabilities;
                if (caps == null || !caps.HardwareTimestamps)
                {
                    return true;
                }

                return _transport.TimingDegraded;
            }
        }

        /// <summary>
        /// Every source address observed transmitting, with the NAME of each node that
        /// announced one. Snapshot; safe to call from any thread.
        /// </summary>
        /// <returns>The observed nodes. Empty before anything has been heard; never null.</returns>
        public J1939SourceAddressEntry[] GetSourceAddressMap()
        {
            return _claim.GetSourceAddressMap();
        }

        /// <summary>
        /// Looks up the NAME announced by a source address.
        /// </summary>
        /// <param name="sourceAddress">Address to look up.</param>
        /// <param name="name">The NAME, or null when that address has been seen transmitting but has never claimed.</param>
        /// <returns>True when a NAME is known for the address.</returns>
        public bool TryGetNodeName(byte sourceAddress, out J1939Name name)
        {
            return _claim.TryGetName(sourceAddress, out name);
        }

        /// <summary>
        /// Starts the pump thread and begins the J1939-81 claim sequence. The claim
        /// listens for at least <see cref="J1939AddressClaim.MINIMUM_LISTEN_MS"/> before
        /// it transmits any claim, so no address is available for roughly the first
        /// 1.3 seconds.
        /// </summary>
        /// <exception cref="ObjectDisposedException">The session has been disposed.</exception>
        /// <exception cref="InvalidOperationException">
        /// The provider is not connected, or this session has already been stopped.
        /// </exception>
        public void Start()
        {
            string refusal = null;

            lock (_lifecycleGate)
            {
                ThrowIfDisposed();

                if (_stopped)
                {
                    refusal = "J1939 session start refused: this session has already been stopped. "
                        + "The address claim cannot honestly be restarted after the tool stopped defending its "
                        + "address - another node may have taken it while the pump was down. Create a new J1939Session.";
                }
                else if (_running)
                {
                    QueueLog("J1939 session start ignored: already running on " + DescribeStatus() + ".");
                    return;
                }
                else if (_pumpThread != null)
                {
                    refusal = "J1939 session start refused: the first start failed (see the log) and a session is "
                        + "single-use. Dispose this one and create a new J1939Session.";
                }
                else if (!_provider.IsConnected)
                {
                    refusal = "J1939 session start refused: the RP1210 provider is not connected. "
                        + "Connect the adapter on a J1939 protocol string first - this class does not own the "
                        + "adapter and will not connect it.";
                }
                else
                {
                    StartLocked();
                }
            }

            if (refusal != null)
            {
                // Outside the lock: with no notifier running this raises Log on this thread.
                QueueLog(refusal);
                throw new InvalidOperationException(refusal);
            }
        }

        private void StartLocked()
        {
            _stopPump = false;
            _stopNotifier = false;
            _addressDirty = true;

            // The notifier comes up FIRST, before anything is reported, so the
            // start-up notices below reach the subscriber on the worker thread rather
            // than re-entering it on the caller's - which for a WinForms caller is
            // the UI thread, in the middle of its own click handler.
            _notifierThread = new Thread(NotifierLoop) { IsBackground = true, Name = "J1939 notifier" };
            lock (_notifyGate)
            {
                _notifierAlive = true;
            }
            _notifierThread.Start();

            InterfaceCapabilities caps = _provider.Capabilities;
            if (caps != null)
            {
                if (!caps.HardwareTimestamps)
                {
                    QueueLog("J1939 timing DEGRADED: this adapter does not timestamp in hardware, so every "
                        + "interval is measured off the host clock and includes Windows scheduling and USB "
                        + "latency. J1939-21 connection-mode timers are 50 ms to 1250 ms; treat transport "
                        + "timing figures as indicative, not measured.");
                }

                if (!string.IsNullOrEmpty(caps.DegradationNotice))
                {
                    QueueLog("J1939 adapter limitation: " + caps.DegradationNotice);
                }

                if (caps.AssistsAddressClaim)
                {
                    QueueLog("J1939 note: this adapter reports that it assists address claiming. This session "
                        + "runs its own J1939-81 claim regardless, so the tool's NAME and address are the ones "
                        + "shown here. If the driver also claims an address, two addresses will appear for one "
                        + "physical tool.");
                }
            }

            // Queued before the pump exists, so it precedes everything the claim has to say.
            QueueLog(string.Format(CultureInfo.InvariantCulture,
                "J1939 session started on \"{0}\" with NAME 0x{1:X16}. Listening {2} ms before claiming an "
                + "address. Broadcast multipacket messages - including any DM1 reporting more than one active "
                + "fault - are reassembled from now on; nothing can be sent, and no peer-to-peer transfer can "
                + "complete, until the claim does.",
                _provider.ProtocolString, _name.Value, J1939AddressClaim.MINIMUM_LISTEN_MS));

            _pumpThread = new Thread(PumpLoop) { IsBackground = true, Name = "J1939 pump" };
            _running = true;
            _pumpThread.Start();
        }

        /// <summary>
        /// Stops the pump, abandons any in-flight transport sessions (each reported
        /// through <see cref="TransportFault"/>) and detaches from both state machines.
        /// Safe to call more than once, from any thread, from inside an event handler, and
        /// when never started. Does not disconnect or dispose the provider.
        /// </summary>
        /// <remarks>
        /// Events queued before the stop are still delivered, in order. When called from an
        /// event handler, the ones behind that handler follow after it returns.
        /// </remarks>
        public void Stop()
        {
            Thread pump;
            Thread notifier;

            lock (_lifecycleGate)
            {
                bool onWorker = ReferenceEquals(Thread.CurrentThread, _pumpThread)
                    || ReferenceEquals(Thread.CurrentThread, _notifierThread);

                if (_stopped)
                {
                    // Somebody else is stopping, or has stopped. "Stop has returned" must mean
                    // stopped for them too - unless this IS one of the threads being waited for.
                    if (!onWorker)
                    {
                        Stopwatch waited = Stopwatch.StartNew();
                        while (!_stopFinished
                            && waited.ElapsedMilliseconds < PUMP_JOIN_TIMEOUT_MS + NOTIFIER_JOIN_TIMEOUT_MS)
                        {
                            Monitor.Wait(_lifecycleGate, NOTIFY_WAIT_MS);
                        }
                    }

                    return;
                }

                _stopped = true;
                _running = false;
                _stopPump = true;
                pump = _pumpThread;
                notifier = _notifierThread;
            }

            // Everything from here runs WITHOUT _lifecycleGate. CORRECTED 2026-12-24 (code
            // review): the joins used to happen under it, so a handler that touched the
            // session's lifecycle blocked on the lock while Stop blocked on the handler.
            lock (_pumpSleepGate)
            {
                Monitor.PulseAll(_pumpSleepGate);
            }

            JoinPump(pump);

            // Reset BEFORE detaching, so every abandoned session is reported rather than
            // vanishing, and off the claimed address so nothing can be sent from it again.
            TeardownTransport();

            _claim.StateChanged -= OnClaimStateChanged;
            _claim.Log = null;

            if (pump != null)
            {
                QueueLog("J1939 session stopped. The tool is no longer defending its source address; another "
                    + "node may take it. Any address shown from here on is historical, not current.");
            }

            // The notifier empties its queue before it exits, so events stay in order and on
            // the thread subscribers expect them on.
            _stopNotifier = true;
            lock (_notifyGate)
            {
                Monitor.PulseAll(_notifyGate);
            }

            // A subscriber is allowed to call Stop() from inside its own handler - "shut down
            // when the transport faults" is a reasonable thing to write. That handler runs ON
            // the notifier, so joining it here would be the thread waiting on itself.
            if (notifier != null && !ReferenceEquals(notifier, Thread.CurrentThread)
                && !notifier.Join(NOTIFIER_JOIN_TIMEOUT_MS))
            {
                // Nothing else can be logged usefully here - the thread that would raise the
                // log event is the one that is stuck. It keeps its queue, and delivers the
                // rest if the subscriber ever lets go of it.
                Debug.WriteLine("J1939 notifier thread did not exit within "
                    + NOTIFIER_JOIN_TIMEOUT_MS + " ms; a subscriber is blocking.");
            }

            lock (_lifecycleGate)
            {
                _stopFinished = true;
                Monitor.PulseAll(_lifecycleGate);
            }
        }

        private void JoinPump(Thread pump)
        {
            // The link's own events can run on the pump, and one of their handlers can stop the
            // session. That thread is not wedged; it leaves at its next loop check.
            if (pump == null || ReferenceEquals(pump, Thread.CurrentThread) || pump.Join(PUMP_JOIN_TIMEOUT_MS))
            {
                return;
            }

            _pumpAbandoned = true;

            QueueLog(string.Format(CultureInfo.InvariantCulture,
                "J1939 pump thread did not exit within {0} ms and has been abandoned. It is a background "
                + "thread so it cannot block shutdown, but it may still be inside a vendor RP1210 call. "
                + "Do not reconnect this adapter until the application restarts.",
                PUMP_JOIN_TIMEOUT_MS));

            // Telling the provider directly, rather than reporting this and hoping the
            // caller acts on it. An abandoned pump can be *inside* a provider call right
            // now; if the provider is then disposed it calls FreeLibrary and unmaps code
            // that is still executing, which is an unrecoverable access violation no
            // managed handler can catch. The provider already knows how to leak the
            // module handle instead - it just has to be told this thread exists.
            // Knowledge and action in the same place beats caller discipline.
            try
            {
                _provider.MarkUnloadUnsafe(
                    "the J1939 pump thread could not be joined and may still be executing inside the driver");
            }
            catch (Exception ex)
            {
                QueueLog("Could not mark the RP1210 driver unsafe to unload: " + ex.Message
                         + " - disposing the provider may unmap code that is still running.");
            }
        }
        /// <summary>
        /// Stops the session and releases subscribers. Does NOT dispose the provider -
        /// the caller owns it. Safe to call more than once.
        /// </summary>
        public void Dispose()
        {
            lock (_lifecycleGate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
            }

            Stop();

            ApplicationMessageReceived = null;
            ApplicationMessageSent = null;
            AddressClaimStateChanged = null;
            TransportFault = null;
            Log = null;
        }

        // =====================================================================
        //  Requests
        // =====================================================================

        /// <summary>
        /// Sends a J1939 Request (PGN 59904) to one specific ECU.
        /// </summary>
        /// <param name="pgn">The parameter group being asked for, 0..0x3FFFF.</param>
        /// <param name="destinationAddress">Address of the ECU being asked.</param>
        /// <returns>True when the adapter accepted the frame. Any refusal is logged with its reason.</returns>
        /// <exception cref="ObjectDisposedException">The session has been disposed.</exception>
        public bool RequestPgn(uint pgn, byte destinationAddress)
        {
            string failureReason;
            return RequestPgn(pgn, destinationAddress, out failureReason);
        }

        /// <summary>
        /// Sends a J1939 Request (PGN 59904) to the global address, so every module that
        /// supports the parameter group answers.
        /// </summary>
        /// <param name="pgn">The parameter group being asked for, 0..0x3FFFF.</param>
        /// <returns>True when the adapter accepted the frame. Any refusal is logged with its reason.</returns>
        /// <exception cref="ObjectDisposedException">The session has been disposed.</exception>
        public bool RequestPgn(uint pgn)
        {
            string failureReason;
            return RequestPgn(pgn, J1939Pgn.GlobalAddress, out failureReason);
        }

        /// <summary>
        /// Sends a J1939 Request (PGN 59904) to the global address, reporting why if it
        /// could not be sent.
        /// </summary>
        /// <param name="pgn">The parameter group being asked for, 0..0x3FFFF.</param>
        /// <param name="failureReason">Empty on success; otherwise the reason the request was not sent.</param>
        /// <returns>True when the adapter accepted the frame.</returns>
        /// <exception cref="ObjectDisposedException">The session has been disposed.</exception>
        public bool RequestPgn(uint pgn, out string failureReason)
        {
            return RequestPgn(pgn, J1939Pgn.GlobalAddress, out failureReason);
        }

        /// <summary>
        /// Sends a J1939 Request (PGN 59904), reporting why if it could not be sent.
        /// </summary>
        /// <param name="pgn">The parameter group being asked for, 0..0x3FFFF.</param>
        /// <param name="destinationAddress">Address of the ECU being asked, or 255 to ask every module.</param>
        /// <param name="failureReason">Empty on success; otherwise the reason the request was not sent.</param>
        /// <returns>True when the adapter accepted the frame.</returns>
        /// <exception cref="ObjectDisposedException">The session has been disposed.</exception>
        public bool RequestPgn(uint pgn, byte destinationAddress, out string failureReason)
        {
            ThrowIfDisposed();

            if (pgn > J1939Id.MAX_PGN)
            {
                failureReason = string.Format(CultureInfo.InvariantCulture,
                    "J1939 request refused: PGN {0} does not fit the 18-bit PGN field (0..{1}).",
                    pgn, J1939Id.MAX_PGN);
                QueueLog(failureReason);
                return false;
            }

            if (destinationAddress == J1939Pgn.NullAddress)
            {
                failureReason = "J1939 request refused: the null address (254) means \"no node\" and cannot be a "
                    + "destination. Address the request to a specific ECU or to 255 for every module.";
                QueueLog(failureReason);
                return false;
            }

            if (!_running)
            {
                failureReason = "J1939 request refused: the session is not running, so nothing would be pumping the "
                    + "bus to receive the answer. Call Start() first.";
                QueueLog(failureReason);
                return false;
            }

            byte sourceAddress;
            if (!TryGetTransmitAddress("request for " + J1939Pgn.Describe(pgn), out sourceAddress, out failureReason))
            {
                return false;
            }

            J1939Message message = J1939Diagnostics.BuildRequestMessage(pgn, sourceAddress, destinationAddress);

            if (!TransmitFromHeldAddress(message))
            {
                failureReason = string.Format(CultureInfo.InvariantCulture,
                    "J1939 request for {0} to 0x{1:X2} was not accepted by the adapter. The request did NOT reach "
                    + "the bus; do not treat the absence of a reply as \"the module does not support it\".",
                    J1939Pgn.Describe(pgn), destinationAddress);
                QueueLog(failureReason);
                return false;
            }

            failureReason = string.Empty;

            QueueLog(string.Format(CultureInfo.InvariantCulture,
                "J1939 request sent: {0} from SA 0x{1:X2} to {2}.",
                J1939Pgn.Describe(pgn), sourceAddress,
                destinationAddress == J1939Pgn.GlobalAddress
                    ? "every module (global)"
                    : string.Format(CultureInfo.InvariantCulture, "0x{0:X2}", destinationAddress)));

            return true;
        }

        // =====================================================================
        //  Destructive operations
        // =====================================================================

        /// <summary>
        /// Transmits a prepared DM3 or DM11 clear request.
        /// </summary>
        /// <remarks>
        /// <para>
        /// DESTRUCTIVE AND IRREVERSIBLE. Clearing on a live machine erases the fault
        /// history the fitter may still be working from, and on an emissions-relevant
        /// engine it resets the readiness monitors - the machine will not pass an
        /// emissions check again until a full drive cycle has re-run them.
        /// </para>
        /// <para>
        /// <paramref name="operatorConfirmed"/> is passed straight through to
        /// <see cref="J1939ClearRequest.ToMessage"/> and the resulting exception is NOT
        /// caught. That interlock is the point: it must be impossible to erase a
        /// machine's fault history because a default argument was left in place. Pass
        /// the operator's actual answer, never a literal true from a code path that did
        /// not ask them.
        /// </para>
        /// </remarks>
        /// <param name="request">A request built by <see cref="J1939Diagnostics.BuildDm3ClearPreviouslyActiveDtcs"/> or <see cref="J1939Diagnostics.BuildDm11ClearActiveDtcs"/>.</param>
        /// <param name="operatorConfirmed">The operator's real answer to the confirmation prompt.</param>
        /// <returns>True when the adapter accepted the frame. Any refusal is logged with its reason.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
        /// <exception cref="ObjectDisposedException">The session has been disposed.</exception>
        /// <exception cref="InvalidOperationException"><paramref name="operatorConfirmed"/> is false. Deliberate and not swallowed.</exception>
        public bool SendClearRequest(J1939ClearRequest request, bool operatorConfirmed)
        {
            string failureReason;
            return SendClearRequest(request, operatorConfirmed, out failureReason);
        }

        /// <summary>
        /// Transmits a prepared DM3 or DM11 clear request, reporting why if it could not
        /// be sent. See <see cref="SendClearRequest(J1939ClearRequest,bool)"/> for the
        /// safety contract - it applies identically here.
        /// </summary>
        /// <param name="request">A prepared clear request.</param>
        /// <param name="operatorConfirmed">The operator's real answer to the confirmation prompt.</param>
        /// <param name="failureReason">Empty on success; otherwise the reason the clear was not sent.</param>
        /// <returns>True when the adapter accepted the frame.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
        /// <exception cref="ObjectDisposedException">The session has been disposed.</exception>
        /// <exception cref="InvalidOperationException"><paramref name="operatorConfirmed"/> is false.</exception>
        public bool SendClearRequest(J1939ClearRequest request, bool operatorConfirmed, out string failureReason)
        {
            if (request == null)
            {
                throw new ArgumentNullException("request");
            }

            ThrowIfDisposed();

            // Built FIRST, before any eligibility check, and deliberately not wrapped:
            // an unconfirmed call must throw whatever else is wrong with the session, so
            // the interlock can never be bypassed by happening to be offline at the time.
            J1939Message message = request.ToMessage(operatorConfirmed);

            if (!_running)
            {
                failureReason = string.Format(CultureInfo.InvariantCulture,
                    "{0} refused: the J1939 session is not running, so no acknowledgement could be received even if "
                    + "the frame went out. Nothing was transmitted.", request.OperationName);
                QueueLog(failureReason);
                return false;
            }

            byte sourceAddress;
            if (!TryGetTransmitAddress(request.OperationName, out sourceAddress, out failureReason))
            {
                return false;
            }

            if (request.SourceAddress != sourceAddress)
            {
                failureReason = string.Format(CultureInfo.InvariantCulture,
                    "{0} refused: the request was built for source address 0x{1:X2} but this tool currently holds "
                    + "0x{2:X2}. Transmitting from an address we do not hold corrupts another node's traffic. "
                    + "Rebuild the request using J1939Session.ClaimedAddress and confirm with the operator again.",
                    request.OperationName, request.SourceAddress, sourceAddress);
                QueueLog(failureReason);
                return false;
            }

            QueueLog(string.Format(CultureInfo.InvariantCulture,
                "J1939 DESTRUCTIVE OPERATION confirmed by operator - transmitting {0} to {1}. {2}",
                request.OperationName,
                request.IsGlobalBroadcast
                    ? "EVERY module on the segment (global address)"
                    : string.Format(CultureInfo.InvariantCulture, "0x{0:X2}", request.DestinationAddress),
                request.Warning));

            if (!request.AcknowledgementExpected)
            {
                QueueLog(string.Format(CultureInfo.InvariantCulture,
                    "{0} went to the global address. J1939-73 specifies no acknowledgement for a global clear, so "
                    + "there will be NO confirmation that any module heard it or acted on it. Re-read the fault "
                    + "list to establish what actually happened.", request.OperationName));
            }

            if (!TransmitFromHeldAddress(message))
            {
                failureReason = string.Format(CultureInfo.InvariantCulture,
                    "{0} was NOT accepted by the adapter and did not reach the bus. Nothing has been cleared.",
                    request.OperationName);
                QueueLog(failureReason);
                return false;
            }

            failureReason = string.Empty;
            return true;
        }

        // =====================================================================
        //  Status
        // =====================================================================

        /// <summary>
        /// One honest multi-clause status line for a status bar or a log header: what the
        /// claim is doing, whether multipacket reassembly is running, and every degraded
        /// condition currently in force.
        /// </summary>
        /// <returns>The formatted status.</returns>
        public string DescribeStatus()
        {
            StringBuilder sb = new StringBuilder(320);

            if (_disposed)
            {
                sb.Append("J1939: disposed");
            }
            else if (_running)
            {
                sb.Append("J1939: running");
            }
            else if (_stopped)
            {
                sb.Append("J1939: stopped (address shown below is historical)");
            }
            else
            {
                sb.Append("J1939: not started");
            }

            sb.Append(" | ").Append(_claim.DescribeStatus());

            long nmFailures = Interlocked.Read(ref _networkManagementTransmitFailures);
            if (nmFailures > 0)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    " | WARNING: {0} address-claim frames were rejected by the adapter and never reached the bus. A "
                    + "claim that was never announced is rolled back; other refusals are retried.",
                    nmFailures);
            }

            if (!_provider.IsConnected)
            {
                sb.Append(" | ADAPTER NOT CONNECTED - nothing is being received");
            }

            byte transportAddress = _transport.SourceAddress;
            if (transportAddress != J1939Pgn.NullAddress)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    " | transport SA 0x{0:X2}, {1} inbound / {2} outbound sessions",
                    transportAddress, _transport.ActiveInboundSessionCount, _transport.ActiveOutboundSessionCount);
            }
            else if (_running)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    " | transport LISTENING: broadcast multipacket messages are reassembled ({0} in progress), but no "
                    + "source address is held, so nothing can be sent and no peer-to-peer transfer can complete",
                    _transport.ActiveInboundSessionCount);
            }
            if (TimingDegraded)
            {
                sb.Append(" | TIMING DEGRADED (host clock - protocol intervals include scheduling latency)");
            }

            sb.AppendFormat(CultureInfo.InvariantCulture,
                " | rx {0} frames, {1} messages ({2} multipacket)",
                Interlocked.Read(ref _framesReceived),
                Interlocked.Read(ref _applicationMessagesDispatched),
                Interlocked.Read(ref _multiFrameMessagesDispatched));

            long txFailures = Interlocked.Read(ref _transmitFailures);
            if (txFailures > 0)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture, " | {0} transmit failures", txFailures);
            }

            int queued;
            lock (_notifyGate)
            {
                queued = _notifications.Count;
            }

            if (queued > MAX_QUEUED_NOTIFICATIONS / 4)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    " | {0} events queued - the display is behind the bus", queued);
            }

            return sb.ToString();
        }

        /// <summary>Status line.</summary>
        /// <returns>The result of <see cref="DescribeStatus"/>.</returns>
        public override string ToString()
        {
            return DescribeStatus();
        }

        // =====================================================================
        //  Pump thread
        // =====================================================================

        private void PumpLoop()
        {
            try
            {
                _claim.Start(ElapsedMs);
            }
            catch (Exception ex)
            {
                _running = false;
                QueueLog("J1939 address claim could not be started, so the session is not on the bus: " + ex.Message);
                return;
            }

            while (!_stopPump)
            {
                int drained = 0;

                try
                {
                    List<J1939Message> batch = _provider.DrainJ1939(DRAIN_BATCH_SIZE);

                    if (batch != null)
                    {
                        drained = batch.Count;

                        for (int i = 0; i < batch.Count; i++)
                        {
                            ProcessInboundFrame(batch[i]);
                        }
                    }

                    _lastDrainFault = null;
                }
                catch (Exception ex)
                {
                    // Once per distinct fault, not once per pass: at 5 ms a pass, a dead adapter
                    // would push everything else out of the log within seconds.
                    if (!string.Equals(ex.Message, _lastDrainFault, StringComparison.Ordinal))
                    {
                        _lastDrainFault = ex.Message;
                        QueueLog("J1939 pump could not drain the adapter receive queue: " + ex.Message
                            + " - frames are being lost while this persists. Repeats are not logged.");
                    }
                }

                // One clock reading, both state machines. Claim first: it may relocate,
                // and the transport must not tick against an address we have surrendered.
                long nowMs = ElapsedMs;

                try
                {
                    _claim.Tick(nowMs);
                }
                catch (Exception ex)
                {
                    QueueLog("J1939 address claim tick failed: " + ex.Message
                        + " - the claim is no longer being maintained and the tool may be arbitrated off the bus.");
                }

                if (_addressDirty)
                {
                    SyncTransportToClaimedAddress();
                }

                try
                {
                    _transport.Tick(nowMs);
                }
                catch (Exception ex)
                {
                    QueueLog("J1939 transport tick failed: " + ex.Message
                        + " - multipacket timeouts and transmit pacing are not being serviced.");
                }

                // A full batch means the adapter still has a backlog: go straight round
                // again rather than sleeping on a loaded bus. Otherwise wait out the tick
                // interval on a monitor so Stop() wakes us immediately instead of burning
                // a core on a spin.
                if (drained < DRAIN_BATCH_SIZE)
                {
                    lock (_pumpSleepGate)
                    {
                        if (!_stopPump)
                        {
                            Monitor.Wait(_pumpSleepGate, PUMP_INTERVAL_MS);
                        }
                    }
                }
            }
        }

        private void ProcessInboundFrame(J1939Message frame)
        {
            if (frame == null)
            {
                QueueLog("J1939 pump discarded a null frame handed back by the RP1210 provider.");
                return;
            }

            Interlocked.Increment(ref _framesReceived);

            if (frame.TimestampSource != J1939TimestampSource.Adapter)
            {
                _sawHostClockFrame = true;
            }

            try
            {
                _claim.OnMessageReceived(frame);
            }
            catch (Exception ex)
            {
                QueueLog(string.Format(CultureInfo.InvariantCulture,
                    "J1939 address claim rejected a received frame ({0} from SA 0x{1:X2}): {2} - network management "
                    + "state may now be stale.", J1939Pgn.Describe(frame.Pgn), frame.SourceAddress, ex.Message));
            }

            // The claim can relocate inside OnMessageReceived (collision detected on the
            // address we hold), so re-bind before the frame reaches the transport.
            if (_addressDirty)
            {
                SyncTransportToClaimedAddress();
            }

            bool consumed;

            try
            {
                consumed = _transport.OnMessageReceived(frame);
            }
            catch (Exception ex)
            {
                QueueLog(string.Format(CultureInfo.InvariantCulture,
                    "J1939 transport failed on a received {0} frame from SA 0x{1:X2}: {2} - the frame was "
                    + "discarded and any message it belonged to is incomplete.",
                    J1939Pgn.Describe(frame.Pgn), frame.SourceAddress, ex.Message));
                return;
            }

            if (consumed)
            {
                // A transport frame. The reassembled message arrives later through
                // MessageReassembled; handing the raw TP.DT bytes to the application
                // layer as well would present seven bytes of a partial message as if
                // it were a whole one.
                return;
            }

            if (_nackUnansweredRequests && frame.Pgn == J1939Pgn.Request)
            {
                NackRequest(frame);
            }

            DispatchApplicationMessage(frame, false, 1, string.Empty);
        }

        private void NackRequest(J1939Message request)
        {
            byte held;
            if (request.Length < 3
                || !_claim.TryGetHeldAddress(out held)
                || request.DestinationAddress != held)
            {
                return;
            }

            byte[] pgnBytes = request.Data;

            // PF 0xEE with a zero page byte is AddressClaimed (60928), whatever its low byte: the
            // claim answers that one.
            if (pgnBytes[1] == 0xEE && (pgnBytes[2] & 0x03) == 0)
            {
                return;
            }

            // Acknowledgement goes to the global address whoever asked, with the requester named
            // in byte 5, so that every node can tell which conversation it belongs to.
            byte[] data = new byte[]
            {
                0x01, 0xFF, 0xFF, 0xFF, request.SourceAddress, pgnBytes[0], pgnBytes[1], pgnBytes[2]
            };

            TransmitFromHeldAddress(J1939Message.FromHostClock(
                J1939Id.Create(6, J1939Pgn.Acknowledgement, held, J1939Pgn.GlobalAddress), data));
        }
        private void DispatchApplicationMessage(J1939Message message, bool wasMultiFrame, int packetCount, string notes)
        {
            Interlocked.Increment(ref _applicationMessagesDispatched);

            if (wasMultiFrame)
            {
                Interlocked.Increment(ref _multiFrameMessagesDispatched);
            }

            J1939ApplicationMessageEventArgs args = new J1939ApplicationMessageEventArgs(
                message, wasMultiFrame, packetCount, ElapsedMs, notes);

            Enqueue(true, delegate
            {
                EventHandler<J1939ApplicationMessageEventArgs> handler = ApplicationMessageReceived;
                if (handler != null)
                {
                    handler(this, args);
                }
            });
        }

        // =====================================================================
        //  Transport lifecycle
        // =====================================================================

        /// <summary>
        /// Send an application message to one node, segmenting over the J1939-21 transport
        /// protocol when it will not fit in a single frame.
        /// </summary>
        /// <param name="priority">J1939 priority, 0..7.</param>
        /// <param name="pgn">Parameter group number, 0..0x3FFFF.</param>
        /// <param name="destinationAddress">Target node, or 255 to broadcast.</param>
        /// <param name="payload">Message bytes. Copied; the caller keeps ownership.</param>
        /// <param name="failureReason">Empty on success; otherwise why nothing was sent.</param>
        /// <returns>True when the transport accepted the message for transmission.</returns>
        /// <remarks>
        /// ADDED for the OEM service layers (Cummins first). Those protocols ride
        /// proprietary PGNs with payloads that are routinely larger than eight bytes - a
        /// Cummins parameter read is twelve - so they need segmentation, and segmentation
        /// is the transport's job, not theirs. Without this the only outbound paths were
        /// RequestPgn and SendClearRequest, neither of which can carry a vendor payload.
        ///
        /// ACCEPTED IS NOT DELIVERED. A true return means the transport took ownership and
        /// will attempt it; completion or failure arrives later on the session's transport
        /// events. A caller that treats this as "the ECM has it" will misreport a machine
        /// that never answered.
        ///
        /// Requires a claimed address: J1939 has no way to send from nowhere, and a frame
        /// sourced from the null address is not a request, it is noise on someone's bus.
        /// </remarks>
        public bool SendApplicationMessage(byte priority, uint pgn, byte destinationAddress,
                                           byte[] payload, out string failureReason)
        {
            failureReason = string.Empty;

            if (payload == null)
            {
                failureReason = "no payload was supplied.";
                return false;
            }

            if (priority > J1939Id.MAX_PRIORITY)
            {
                failureReason = "priority " + priority + " is outside the 3-bit J1939 range (0..7).";
                return false;
            }

            if (pgn > J1939Id.MAX_PGN)
            {
                failureReason = "PGN 0x" + pgn.ToString("X") + " is outside the 18-bit J1939 range.";
                return false;
            }

            if (_disposed)
            {
                failureReason = "the session has been disposed.";
                return false;
            }

            if (!_running)
            {
                failureReason = "the J1939 session is not running.";
                return false;
            }

            byte sourceAddress;
            if (!TryGetTransmitAddress("application message on " + J1939Pgn.Describe(pgn),
                                       out sourceAddress, out failureReason))
            {
                return false;
            }

            if (_transport.SourceAddress != sourceAddress)
            {
                // The claim has just completed or moved and the pump has not caught up; it does so
                // within one pass. Sending now would use the old address, or none.
                failureReason = string.Format(CultureInfo.InvariantCulture,
                    "the transport is still moving to source address 0x{0:X2}. Nothing was sent; try again in a moment.",
                    sourceAddress);
                return false;
            }

            try
            {
                J1939SendTicket ticket = _transport.BeginSend(priority, pgn, destinationAddress, payload);
                if (ticket == null)
                {
                    failureReason = "the transport returned no ticket.";
                    return false;
                }

                if (!ticket.Accepted)
                {
                    failureReason = string.IsNullOrEmpty(ticket.RejectReason)
                        ? "the transport rejected the message."
                        : ticket.RejectReason;
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                failureReason = "the transport threw: " + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Points the transport at whatever address the claim holds now, or at none. Pump
        /// thread only.
        /// </summary>
        private void SyncTransportToClaimedAddress()
        {
            // Cleared first: a relocation that happens while we are here re-arms the flag
            // rather than being swallowed by it.
            _addressDirty = false;

            byte address;
            _claim.TryGetHeldAddress(out address);

            byte previous = _transport.SourceAddress;
            if (address == previous)
            {
                return;
            }

            // Whatever this abandons is reported through TransportFault, session by session.
            _transport.RebindSourceAddress(address);

            if (address == J1939Pgn.NullAddress)
            {
                QueueLog(string.Format(CultureInfo.InvariantCulture,
                    "J1939 transport is LISTEN-ONLY: source address 0x{0:X2} is no longer held. Broadcast (BAM) "
                    + "multipacket messages - including any DM1 reporting more than one active fault - still "
                    + "reassemble, but nothing can be transmitted and peer-to-peer transfers cannot complete.",
                    previous));
                return;
            }

            QueueLog(string.Format(CultureInfo.InvariantCulture,
                "J1939 transport active on source address 0x{0:X2} ({0}): messages of any length can now be sent, and "
                + "transfers addressed to this tool are answered.", address));
        }

        private void TeardownTransport()
        {
            int inbound = _transport.ActiveInboundSessionCount;
            int outbound = _transport.ActiveOutboundSessionCount;

            try
            {
                _transport.Reset();
                _transport.RebindSourceAddress(J1939Pgn.NullAddress);
            }
            catch (Exception ex)
            {
                QueueLog("J1939 transport reset failed while shutting down: " + ex.Message);
            }

            _transport.MessageReassembled -= OnTransportMessageReassembled;
            _transport.SessionFailed -= OnTransportSessionFailed;
            _transport.MessageSent -= OnTransportMessageSent;

            if (inbound + outbound > 0)
            {
                QueueLog(string.Format(CultureInfo.InvariantCulture,
                    "J1939 transport shut down with the session. {0} inbound and {1} outbound multipacket sessions "
                    + "were abandoned.", inbound, outbound));
            }
        }
        // =====================================================================
        //  Transmit
        // =====================================================================

        /// <summary>
        /// Writes a frame that carries our source address, if it is still ours. The
        /// <see cref="J1939FrameSink"/> handed to the transport, and the way out for every
        /// request, clear and acknowledgement. Returning the provider's own result matters:
        /// the transport reacts to a refused write by failing the session instead of waiting
        /// out a timeout for a frame that never left the adapter.
        /// </summary>
        /// <remarks>
        /// CORRECTED 2026-12-24 (code review): eligibility used to be checked when a send was
        /// ACCEPTED, on the caller's thread, and never again. An address lost between then and
        /// the write - and a multipacket send takes seconds - was still transmitted on.
        /// </remarks>
        private bool TransmitFromHeldAddress(J1939Message frame)
        {
            byte held;
            bool holding = _claim.TryGetHeldAddress(out held);

            if (_stopped || !holding || held != frame.SourceAddress)
            {
                Interlocked.Increment(ref _transmitFailures);
                QueueLog(string.Format(CultureInfo.InvariantCulture,
                    "J1939 transmit withheld: {0} carries source address 0x{1:X2}, which this tool {2}. The frame did "
                    + "NOT reach the bus.", frame, frame.SourceAddress,
                    _stopped ? "stopped defending when the session stopped" : "no longer holds"));
                return false;
            }

            _claim.NoteOwnTransmission(frame);
            return TransmitFrame(frame);
        }

        private bool TransmitFrame(J1939Message frame)
        {
            if (frame == null)
            {
                QueueLog("J1939 transmit refused: null frame.");
                return false;
            }

            if (_disposed)
            {
                QueueLog("J1939 transmit refused: the session has been disposed.");
                return false;
            }

            try
            {
                if (!_provider.IsConnected)
                {
                    Interlocked.Increment(ref _transmitFailures);
                    QueueLog(string.Format(CultureInfo.InvariantCulture,
                        "J1939 transmit refused: the RP1210 adapter is not connected. {0} did not reach the bus.",
                        frame));
                    return false;
                }

                if (_provider.SendJ1939(frame))
                {
                    return true;
                }

                Interlocked.Increment(ref _transmitFailures);

                QueueLog(string.Format(CultureInfo.InvariantCulture,
                    "J1939 transmit rejected by the adapter: {0}. The frame did NOT reach the bus - the driver's own "
                    + "error text is on the provider's Error event.", frame));

                return false;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _transmitFailures);
                QueueLog(string.Format(CultureInfo.InvariantCulture,
                    "J1939 transmit threw for {0}: {1}. The frame did NOT reach the bus.", frame, ex.Message));
                return false;
            }
        }

        /// <summary>
        /// Bus write for the address claim. Reports honestly whether the frame got out.
        /// </summary>
        /// <remarks>
        /// The claim decides what a refusal costs: a first claim that never got out is rolled
        /// back, so State and ClaimedAddress can be trusted, and anything else is retried. It
        /// logs which, so this only counts.
        ///
        /// Still does not rethrow: an exception would escape Tick / OnMessageReceived and kill the
        /// pump thread over a single refused write. A false return is ordinary control flow.
        /// </remarks>
        private bool TransmitClaimFrame(J1939Message frame)
        {
            if (TransmitFrame(frame))
            {
                return true;
            }

            Interlocked.Increment(ref _networkManagementTransmitFailures);
            return false;
        }

        private bool TryGetTransmitAddress(string operationName, out byte sourceAddress, out string failureReason)
        {
            if (_claim.TryGetHeldAddress(out sourceAddress))
            {
                failureReason = string.Empty;
                return true;
            }

            sourceAddress = J1939Pgn.NullAddress;

            J1939AddressClaimState state = _claim.State;

            switch (state)
            {
                case J1939AddressClaimState.NotStarted:
                    failureReason = operationName + " refused: the address claim has not started, so this tool has no "
                        + "source address. Nothing was transmitted.";
                    break;

                case J1939AddressClaimState.Listening:
                    failureReason = string.Format(CultureInfo.InvariantCulture,
                        "{0} refused: the tool is still listening out the mandatory {1} ms window before it may claim "
                        + "an address (SAE J1939-81). Transmitting now from the null address would be invalid and "
                        + "could collide with a real ECU. Nothing was transmitted; try again in about a second.",
                        operationName, J1939AddressClaim.MINIMUM_LISTEN_MS);
                    break;

                case J1939AddressClaimState.Claiming:
                    failureReason = operationName + " refused: an address claim has been transmitted but the "
                        + "contention window has not expired, so the address is not yet ours to use. Nothing was "
                        + "transmitted.";
                    break;

                case J1939AddressClaimState.LostArbitration:
                    failureReason = operationName + " refused: this tool LOST arbitration for its source address and "
                        + "currently holds none - it is not a participant on the bus. Nothing was transmitted. "
                        + "Nominate a source address you know is free and start a new session.";
                    break;

                case J1939AddressClaimState.Claimed:
                    // Claimed in the instant between the two reads above.
                    failureReason = operationName + " refused: the source address was only just claimed. Nothing was "
                        + "transmitted; try again.";
                    break;

                default:
                    failureReason = operationName + " refused: the tool FAILED to obtain a source address, or could "
                        + "not keep the one it had, and is not on the bus. Nothing was transmitted. The log gives the "
                        + "reason; start a new session once it is dealt with.";
                    break;
            }

            QueueLog(failureReason);
            return false;
        }

        // =====================================================================
        //  Sub-machine event forwarding (all invoked on the pump thread)
        // =====================================================================

        private void OnClaimStateChanged(object sender, J1939AddressClaimEventArgs e)
        {
            _addressDirty = true;

            if (e == null)
            {
                return;
            }

            Enqueue(false, delegate
            {
                EventHandler<J1939AddressClaimEventArgs> handler = AddressClaimStateChanged;
                if (handler != null)
                {
                    handler(this, e);
                }
            });
        }

        private void OnClaimLog(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            QueueLog(text);
        }

        /// <summary>
        /// An outbound application message finished transmitting. Forwarded so a caller can
        /// pace itself - see the remarks on <see cref="ApplicationMessageSent"/>.
        /// </summary>
        private void OnTransportMessageSent(object sender, J1939TransportMessageEventArgs e)
        {
            if (e == null) return;

            Enqueue(false, delegate
            {
                EventHandler<J1939TransportMessageEventArgs> handler = ApplicationMessageSent;
                if (handler != null)
                {
                    handler(this, e);
                }
            });
        }
        private void OnTransportMessageReassembled(object sender, J1939TransportMessageEventArgs e)
        {
            if (e == null)
            {
                QueueLog("J1939 transport reported a reassembled message with no payload description; it was discarded.");
                return;
            }

            // THE point of this class. A DM1 with one active fault fits in a single frame
            // and arrives through the pump; a DM1 with two or more does not fit and
            // arrives ONLY here, as a BAM. Both go to the same handler so the fault list
            // cannot silently truncate to the single-fault case.
            DispatchApplicationMessage(e.Message, true, e.PacketCount, e.Notes);
        }

        private void OnTransportSessionFailed(object sender, J1939TransportFaultEventArgs e)
        {
            if (e == null)
            {
                return;
            }

            Enqueue(false, delegate
            {
                EventHandler<J1939TransportFaultEventArgs> handler = TransportFault;
                if (handler != null)
                {
                    handler(this, e);
                }
            });

            QueueLog("J1939 transport session failed: " + e.Description);
        }

        // =====================================================================
        //  Notifier thread
        //
        //  Subscribers run here, never on the pump. A handler that blocks for 40 ms
        //  painting a grid is normal for WinForms and fatal for a 50 ms inter-packet
        //  gap, so the two are separated by a queue.
        // =====================================================================

        private void QueueLog(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            Enqueue(true, delegate
            {
                EventHandler<string> handler = Log;
                if (handler != null)
                {
                    handler(this, text);
                }
            });
        }

        /// <summary>
        /// Hands a notification to the notifier thread, or raises it here when there is none.
        /// </summary>
        /// <param name="mayBeShed">True when a slow subscriber may cost it: see <see cref="Notification.MayBeShed"/>.</param>
        /// <param name="raise">Raises the event.</param>
        private void Enqueue(bool mayBeShed, Action raise)
        {
            lock (_notifyGate)
            {
                if (_notifierAlive)
                {
                    if (_notifications.Count >= MAX_QUEUED_NOTIFICATIONS)
                    {
                        ShedOldestLocked();
                    }

                    Notification item = new Notification();
                    item.Raise = raise;
                    item.MayBeShed = mayBeShed;
                    _notifications.AddLast(item);
                    Monitor.Pulse(_notifyGate);
                    return;
                }
            }

            // No notifier thread to hand this to: either the session has not been started yet or
            // it has already stopped. Raise on the calling thread rather than queueing into a
            // queue nothing drains - a refusal reason that is never delivered is exactly the
            // silent drop this class forbids, and the refusals that matter most (Start refused,
            // no address claimed, clear not sent) all happen while the session is not running.
            Invoke(raise);
        }

        /// <summary>
        /// Drops the OLDEST notification that can be spared. A backlog this deep means the display
        /// is seconds behind the bus, and on a machine under diagnosis the current state is what
        /// the fitter acts on. The count is reported, so the gap is visible rather than silent.
        /// </summary>
        private void ShedOldestLocked()
        {
            LinkedListNode<Notification> node = _notifications.First;
            while (node != null && !node.Value.MayBeShed)
            {
                node = node.Next;
            }

            // Nothing but events that matter, thousands deep: the subscriber is not coming back,
            // and memory has to stay bounded.
            _notifications.Remove(node ?? _notifications.First);
            _droppedNotifications++;
        }
        private void NotifierLoop()
        {
            List<Action> batch = new List<Action>(NOTIFY_BATCH_SIZE);

            while (true)
            {
                int dropped;

                lock (_notifyGate)
                {
                    while (_notifications.Count == 0 && _droppedNotifications == 0 && !_stopNotifier)
                    {
                        Monitor.Wait(_notifyGate, NOTIFY_WAIT_MS);
                    }

                    while (_notifications.Count > 0 && batch.Count < NOTIFY_BATCH_SIZE)
                    {
                        batch.Add(_notifications.First.Value.Raise);
                        _notifications.RemoveFirst();
                    }

                    dropped = _droppedNotifications;
                    _droppedNotifications = 0;

                    if (batch.Count == 0 && dropped == 0 && _stopNotifier)
                    {
                        // Under the same lock that found the queue empty, so nothing can be queued
                        // for a thread that has already decided to leave.
                        _notifierAlive = false;
                        return;
                    }
                }

                if (dropped > 0)
                {
                    // Raised directly rather than queued: reporting a queue overflow by
                    // adding to the queue is how an overflow becomes a loop.
                    RaiseLogDirect(string.Format(CultureInfo.InvariantCulture,
                        "J1939 event backlog overflowed: {0} notifications were discarded because a subscriber could "
                        + "not keep up with the bus. Displayed data has gaps in it - re-read anything you are about "
                        + "to act on.", dropped));
                }

                for (int i = 0; i < batch.Count; i++)
                {
                    Invoke(batch[i]);
                }

                batch.Clear();
            }
        }

        private void Invoke(Action notification)
        {
            try
            {
                notification();
            }
            catch (Exception ex)
            {
                RaiseLogDirect("A J1939 event subscriber threw and its notification was lost: " + ex.Message);
            }
        }

        private void RaiseLogDirect(string text)
        {
            try
            {
                EventHandler<string> handler = Log;
                if (handler != null)
                {
                    handler(this, text);
                }
            }
            catch (Exception ex)
            {
                // The log sink itself is broken; there is nowhere left to report to that
                // is not also broken. Do not let it take down the notifier.
                Debug.WriteLine("J1939Session log handler threw: " + ex.Message);
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException("J1939Session");
            }
        }
    }
}
