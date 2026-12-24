// ///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
//  J1939EngineState - engine speed and coolant temperature from standard broadcasts.
//
//  WHY THIS EXISTS: a forced DPF regeneration will refuse unless the engine is at idle and
//  warm. The competitor's own code checks exactly that before it will start one
//  ("DPF Regen Init Check - Engine is NOT IDLE", "DPF Init Check - Engine Coolant
//  Temperature is IN RANGE", threshold 80.0). Without that readout in front of the
//  operator, a refused regen looks like a broken tool rather than a cold engine.
//
//  This is ADVISORY ONLY. It reports; it does not gate. The decision to send belongs to
//  the technician, who can see the machine.
//
//  WHY NOT READ THESE THROUGH THE OEM CHANNEL: Cummins exposes both as proprietary
//  parameters, but their SCALING was never recovered - it lives in the competitor's
//  encrypted definition data. Engine speed and coolant temperature are also plain SAE
//  broadcasts with published scaling, so they are taken from there instead: real numbers
//  with a citable derivation, rather than a plausible number from an assumed scale.
//
//  SPN 190  Engine Speed              PGN 61444 (EEC1), start bit 24 -> bytes 3..4 LE,
//                                     16-bit, 0.125 rpm/bit, offset 0.
//  SPN 110  Engine Coolant Temperature PGN 65262 (ET1), start bit 0 -> byte 0,
//                                     8-bit, 1 degC/bit, offset -40 degC.
//                                     (The SAE Digital Annex states this as 1.8 degF/bit
//                                     with a -40 degF offset - the same physical quantity;
//                                     -40 is where the two scales cross. Rendered in degC.)
//
//  Both definitions were taken from the licence-cleared J1939 database, not from memory.
//
//  DATA RANGE (J1939-71, transmitted signal ranges). A one-byte parameter carries data in
//  0x00-0xFA and a two-byte parameter in 0x0000-0xFAFF. Everything above is NOT data:
//  0xFB-0xFD / 0xFB00-0xFDFF are reserved (parameter-specific indicators), 0xFE / 0xFExx is
//  error, 0xFF / 0xFFxx is not available. CORRECTED 2026-11-24: the decoders used to refuse
//  only 0xFE and above, so the reserved codes 0xFB-0xFD decoded as 211-213 degC and
//  0xFB00-0xFDFF as 8032-8128 rpm. Code review; pinned by J1939EngineStateTests.
//
//  CLOCK. Values are aged on an injected IMonotonicClock (default MonotonicClock.System).
//  CORRECTED 2026-11-24: ages used to be measured with DateTime.UtcNow, which an NTP step or
//  a manual clock change moves in either direction - a backwards step made a minutes-old
//  reading look current. A negative elapsed time (a clock that broke its contract) is
//  treated as stale, never as fresh.
//
//  SOURCE ADDRESS. EEC1 and ET1 are broadcast by every engine controller on the bus, and
//  some machines carry two engines or a gateway that re-broadcasts. Without a filter the
//  newest message from ANY source wins, which is the original behaviour and still the
//  default. Set SourceAddressFilter (normally 0x00, the primary engine) and feed messages
//  through Observe(pgn, sourceAddress, payload) to read one engine only.
//
//  ASCII only, explicit property bodies, invariant culture - matches the rest of the stack.
// ///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
using System;
using System.Globalization;
using System.Text;
using HeavyDiesel.Timing;

namespace HeavyDiesel.J1939
{
    /// <summary>
    /// Tracks the two engine values a regeneration depends on, decoded from standard J1939
    /// broadcasts. Passive: feed it received messages, read the properties.
    /// </summary>
    public sealed class J1939EngineState
    {
        /// <summary>EEC1 - carries SPN 190 engine speed.</summary>
        public const uint Eec1Pgn = 61444;

        /// <summary>ET1 - carries SPN 110 engine coolant temperature.</summary>
        public const uint Et1Pgn = 65262;

        /// <summary>
        /// The coolant temperature the regeneration procedure expects, in degrees Celsius.
        /// Recovered from the competitor's own pre-check, not invented.
        /// </summary>
        public const double RegenCoolantMinimumC = 80.0;

        /// <summary>A value older than this is reported as stale rather than as current.</summary>
        public const int StaleAfterMs = 5000;

        /// <summary>Highest one-byte raw code that is data (J1939-71): 0xFA.</summary>
        public const int MaxOneByteData = 0xFA;

        /// <summary>Highest two-byte raw code that is data (J1939-71): 0xFAFF.</summary>
        public const int MaxTwoByteData = 0xFAFF;

        private readonly object _gate = new object();
        private readonly IMonotonicClock _clock;

        private double? _rpm;
        private double? _coolantC;
        private double _rpmAtMs;
        private double _coolantAtMs;

        private bool _hasSourceFilter;
        private byte _sourceFilter;
        private long _rejectedBySourceCount;

        /// <summary>Creates an engine state aged on <see cref="MonotonicClock.System"/>.</summary>
        public J1939EngineState()
            : this(null)
        {
        }

        /// <summary>Creates an engine state aged on the supplied clock.</summary>
        /// <param name="clock">Clock to age values on. Null means <see cref="MonotonicClock.System"/>.</param>
        public J1939EngineState(IMonotonicClock clock)
        {
            _clock = MonotonicClock.OrSystem(clock);
        }

        /// <summary>Engine speed in rpm, or null when never seen / not available / stale.</summary>
        public double? EngineSpeedRpm
        {
            get
            {
                lock (_gate)
                {
                    return Fresh(_rpm, _rpmAtMs, _clock.ElapsedMilliseconds) ? _rpm : null;
                }
            }
        }

        /// <summary>Coolant temperature in degrees Celsius, or null when never seen / not available / stale.</summary>
        public double? CoolantTemperatureC
        {
            get
            {
                lock (_gate)
                {
                    return Fresh(_coolantC, _coolantAtMs, _clock.ElapsedMilliseconds) ? _coolantC : null;
                }
            }
        }

        /// <summary>True when the engine is turning. Null when speed is unknown.</summary>
        public bool? EngineRunning
        {
            get
            {
                double? r = EngineSpeedRpm;
                return r.HasValue ? (bool?)(r.Value > 0.0) : null;
            }
        }

        /// <summary>True when coolant is at or above the temperature a regen expects.</summary>
        public bool? CoolantAtRegenTemperature
        {
            get
            {
                double? c = CoolantTemperatureC;
                return c.HasValue ? (bool?)(c.Value >= RegenCoolantMinimumC) : null;
            }
        }

        /// <summary>
        /// When set, only messages from this source address update the values, and
        /// messages whose source is unknown (the two-argument <see cref="Observe(uint, byte[])"/>)
        /// are rejected too, because they cannot be shown to come from it. Null (the default)
        /// accepts every source, newest wins.
        /// </summary>
        public byte? SourceAddressFilter
        {
            get
            {
                lock (_gate)
                {
                    return _hasSourceFilter ? (byte?)_sourceFilter : null;
                }
            }

            set
            {
                lock (_gate)
                {
                    _hasSourceFilter = value.HasValue;
                    _sourceFilter = value.HasValue ? value.Value : (byte)0;
                }
            }
        }

        /// <summary>
        /// EEC1 / ET1 messages ignored because of <see cref="SourceAddressFilter"/>. Counted so
        /// a filter set to the wrong address shows up as a climbing number, not as a blank
        /// readout with no explanation.
        /// </summary>
        public long RejectedBySourceFilterCount
        {
            get
            {
                lock (_gate)
                {
                    return _rejectedBySourceCount;
                }
            }
        }

        /// <summary>
        /// Feed a received application message whose source address is not known. Ignores
        /// everything but EEC1 and ET1. With <see cref="SourceAddressFilter"/> set the message
        /// is rejected, because it cannot be attributed.
        /// </summary>
        /// <param name="pgn">Parameter group number.</param>
        /// <param name="payload">Message data. Ignored when null.</param>
        public void Observe(uint pgn, byte[] payload)
        {
            Observe(pgn, false, 0, payload);
        }

        /// <summary>
        /// Feed a received application message. Ignores everything but EEC1 and ET1, and,
        /// when <see cref="SourceAddressFilter"/> is set, anything not from that address.
        /// </summary>
        /// <param name="pgn">Parameter group number.</param>
        /// <param name="sourceAddress">Transmitting address.</param>
        /// <param name="payload">Message data. Ignored when null.</param>
        public void Observe(uint pgn, byte sourceAddress, byte[] payload)
        {
            Observe(pgn, true, sourceAddress, payload);
        }

        private void Observe(uint pgn, bool sourceKnown, byte sourceAddress, byte[] payload)
        {
            if (payload == null) return;

            bool isEec1 = pgn == Eec1Pgn && payload.Length >= 5;
            bool isEt1 = pgn == Et1Pgn && payload.Length >= 1;
            if (!isEec1 && !isEt1) return;

            lock (_gate)
            {
                // The clock is read INSIDE the lock, here and in the getters. Read outside,
                // a reader could sample "now" just before this thread sampled and stored a
                // later time, and compute a negative age for a value that is brand new.
                double now = _clock.ElapsedMilliseconds;

                if (_hasSourceFilter && (!sourceKnown || sourceAddress != _sourceFilter))
                {
                    _rejectedBySourceCount++;
                    return;
                }

                if (isEec1)
                {
                    // SPN 190: bytes 3..4, little-endian, 0.125 rpm/bit.
                    int raw = payload[3] | (payload[4] << 8);
                    double? rpm = DecodeTwoByte(raw, 0.125, 0.0);
                    if (rpm.HasValue) { _rpm = rpm; _rpmAtMs = now; }
                }
                else
                {
                    // SPN 110: byte 0, 1 degC/bit, offset -40 degC.
                    double? c = DecodeOneByte(payload[0], 1.0, -40.0);
                    if (c.HasValue) { _coolantC = c; _coolantAtMs = now; }
                }
            }
        }

        /// <summary>Caller holds <see cref="_gate"/>.</summary>
        private static bool Fresh(double? value, double atMs, double nowMs)
        {
            if (!value.HasValue)
            {
                return false;
            }

            double elapsed = nowMs - atMs;

            // Negative elapsed means the clock went backwards, which IMonotonicClock forbids.
            // The age is then unknown, and an unknown age is not a fresh one.
            return elapsed >= 0.0 && elapsed <= StaleAfterMs;
        }

        // J1939 reserves the top of every parameter's range for indicators, error and "not
        // available". Decoding those as data is how a tool reports 215 degC on an engine
        // that simply is not broadcasting - a confident wrong answer, which is worse here
        // than a blank. See the file header for the ranges and the 2026-11-24 correction.
        private static double? DecodeOneByte(byte raw, double resolution, double offset)
        {
            if (raw > MaxOneByteData) return null;      // 0xFB-0xFD reserved, 0xFE error, 0xFF not available
            return raw * resolution + offset;
        }

        private static double? DecodeTwoByte(int raw, double resolution, double offset)
        {
            if (raw > MaxTwoByteData) return null;      // 0xFB00-0xFDFF reserved, 0xFExx error, 0xFFxx not available
            return raw * resolution + offset;
        }

        /// <summary>
        /// One line describing regeneration readiness, for display above the routine list.
        /// Says what is known, what is not, and never converts silence into a number.
        /// </summary>
        public string DescribeRegenReadiness()
        {
            double? rpm = EngineSpeedRpm;
            double? c = CoolantTemperatureC;

            if (!rpm.HasValue && !c.HasValue)
            {
                return string.Format(CultureInfo.InvariantCulture,
                    "Engine state unknown - no EEC1 or ET1 broadcast seen in the last {0} s.",
                    StaleAfterMs / 1000);
            }

            StringBuilder sb = new StringBuilder();

            sb.Append("Engine ");
            if (rpm.HasValue)
            {
                sb.Append(rpm.Value <= 0.0
                    ? "STOPPED"
                    : rpm.Value.ToString("0", CultureInfo.InvariantCulture) + " rpm");
            }
            else
            {
                sb.Append("speed unknown");
            }

            sb.Append("   |   Coolant ");
            if (c.HasValue) sb.Append(c.Value.ToString("0", CultureInfo.InvariantCulture)).Append(' ').Append((char)0xB0).Append('C');
            else sb.Append("unknown");

            // The 80 degC figure is recovered from the competitor's own pre-check. The idle
            // requirement is recorded there too, but WITHOUT a numeric threshold - so the
            // rpm is reported and the judgement left to whoever is standing at the machine,
            // rather than inventing a limit.
            if (c.HasValue && c.Value < RegenCoolantMinimumC)
            {
                sb.Append("   |   BELOW the ").Append(RegenCoolantMinimumC.ToString("0", CultureInfo.InvariantCulture))
                  .Append((char)0xB0).Append("C a regeneration expects - it will probably refuse.");
            }
            else if (c.HasValue)
            {
                sb.Append("   |   at or above the ").Append(RegenCoolantMinimumC.ToString("0", CultureInfo.InvariantCulture))
                  .Append((char)0xB0).Append("C a regeneration expects.");
            }

            if (rpm.HasValue && rpm.Value > 0.0)
                sb.Append(" Regeneration also expects the engine at IDLE.");

            return sb.ToString();
        }
    }
}
