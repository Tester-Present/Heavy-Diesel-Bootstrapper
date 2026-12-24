// ///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
//  Rp1210Catalog - enumerate the RP1210 adapters installed on this machine.
//
//  RP1210 adapters self-register in %WINDIR%\RP121032.INI, which lists the installed
//  vendor APIs.  Each API named there has its own %WINDIR%\<API>.INI describing the
//  devices and protocols it supports.  Enumerating adapters is therefore a matter of
//  parsing INI files rather than probing hardware - no device needs to be plugged in,
//  and nothing here touches the network.
//
//  This is the single highest-value feature for adoption: a heavy workshop already
//  owns a Nexiq USB-Link, DG DPA5, DrewLinQ or Jaltest Data-Link because their OEM
//  software requires one.  If a tool built on this lists the adapter they already have, the
//  evaluation cost is a download.
//
//  NEVER THROWS, NEVER SILENT.  Enumeration runs in UI constructors, so an unreadable or
//  malformed INI must not escape as an exception - but it must not vanish either.  Every
//  file that could not be read, every stale registration and every value that had to be
//  assumed is reported: through the diagnostics list of EnumerateVendors(List<string>), on
//  the vendor itself (Rp1210VendorInfo.CatalogNotes), and through Trace for callers of the
//  parameterless overload, which has no other channel.
//  CORRECTED 2026-11-24 (code review): the root RP121032.INI parse was outside any try, so
//  an access or sharing violation on that one file escaped EnumerateVendors and took the
//  bench down in its MainForm constructor; and a malformed vendor INI was swallowed by a
//  bare catch with no report.
//
//  DEVICE IDS.  The nDeviceID handed to RP1210_ClientConnect is the DeviceID= key inside
//  [DeviceInformationN] (RP1210C vendor INI format), not the section number N.  Most
//  vendors number both the same way, which is how reading N went unnoticed.
//  CORRECTED 2026-11-24 (code review): N used to be taken as the device ID unconditionally.
//  DeviceID= is now read; N is used only when the key is absent or unparseable, and that
//  fallback is recorded on the device (DeviceIdFromSectionNumber) and in the notes.
//
//  TEXT ENCODING.  Vendor INIs are written by installers as ANSI text, not UTF-8, so
//  File.ReadAllLines (which assumes UTF-8) turned a vendor's "(R)" or "TM" into U+FFFD.
//  Decoding is now (see DecodeIniBytes): a byte-order mark wins (UTF-8, UTF-16 LE/BE);
//  without one, text that is valid UTF-8 is read as UTF-8 (pure ASCII always is, and an
//  ANSI file whose high bytes happen to form valid UTF-8 sequences is vanishingly rare);
//  anything else is decoded as Windows-1252 BY TABLE, in this file.  Why a table rather
//  than Encoding.GetEncoding(1252): on net8.0 code page 1252 needs the
//  System.Text.Encoding.CodePages package and its provider registered, and this library
//  takes no dependencies; Latin-1 (28591) would be available but differs from 1252 in
//  exactly the 0x80-0x9F range where the trademark, dash and quote characters vendors use
//  live; and Encoding.Default means 1252 on net481 but UTF-8 on net8.0.  The table gives
//  the same answer on both frameworks.  Every key and value the provider acts on is ASCII,
//  so the decoding only ever affects display text.
//
//  Ported from the TU-RP1210 reference implementation (RP1210Select.py):
//      Copyright (c) 2017-2018 Jeremy Daily, The University of Tulsa
//      Used under the MIT License terms of that project's dual licence.
//
//  Deliberately dependency-free and fully offline - see the Heavy offline mandate.
// ///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace HeavyDiesel.Rp1210
{
    /// <summary>One protocol a device can speak, as declared in the vendor INI.</summary>
    public sealed class Rp1210ProtocolInfo
    {
        /// <summary>The string handed to RP1210_ClientConnect, e.g. "J1939" or "J1708".</summary>
        public string ProtocolString { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        /// <summary>Declared speeds, e.g. 250 / 500 for J1939. May be empty.</summary>
        public List<string> Speeds { get; } = new List<string>();

        /// <summary>
        /// Device IDs that speak this protocol, from the section's <c>Devices=</c> key.
        /// Empty means the INI did not restrict it.
        /// </summary>
        public List<int> DeviceIds { get; } = new List<int>();

        /// <summary>
        /// True when <paramref name="deviceId"/> is declared as speaking this protocol.
        /// </summary>
        /// <remarks>
        /// An EMPTY DeviceIds list means the vendor INI stated no restriction, which is
        /// read as "all devices" - the permissive reading, because the alternative would
        /// hide working adapters whose INI simply omits the optional key. A NON-empty list
        /// is honoured strictly: Caterpillar's CCARP32 declares "CAT" on devices
        /// 1,3,4,5,6,7,8 but not 2, and offering device 2 on CAT would produce a
        /// ClientConnect failure with nothing to explain it.
        /// </remarks>
        public bool SupportsDevice(int deviceId)
        {
            if (DeviceIds.Count == 0) return true;

            for (int i = 0; i < DeviceIds.Count; i++)
                if (DeviceIds[i] == deviceId) return true;

            return false;
        }

        public override string ToString()
        {
            return string.IsNullOrEmpty(Description) ? ProtocolString : ProtocolString + " - " + Description;
        }
    }

    /// <summary>A physical adapter exposed by a vendor API.</summary>
    public sealed class Rp1210DeviceInfo
    {
        private bool _deviceIdFromSectionNumber;

        /// <summary>The nDeviceID for RP1210_ClientConnect: the section's DeviceID= value, or the
        /// section number when the INI states none (see <see cref="DeviceIdFromSectionNumber"/>).</summary>
        public int DeviceId { get; set; }
        public string Description { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;

        /// <summary>
        /// True when the vendor INI's <c>[DeviceInformationN]</c> section gave no usable
        /// <c>DeviceID=</c>, so the section number N was taken as the device ID. Usually right -
        /// most vendors number both alike - but it is an assumption, and if ClientConnect reports
        /// an invalid device this is the first thing to check.
        /// </summary>
        public bool DeviceIdFromSectionNumber
        {
            get { return _deviceIdFromSectionNumber; }
            set { _deviceIdFromSectionNumber = value; }
        }

        public override string ToString()
        {
            string label = !string.IsNullOrEmpty(Description) ? Description
                         : !string.IsNullOrEmpty(Name) ? Name
                         : "Device " + DeviceId.ToString(CultureInfo.InvariantCulture);
            return label + " (ID " + DeviceId.ToString(CultureInfo.InvariantCulture) + ")";
        }
    }

    /// <summary>A vendor RP1210 API - one DLL, with its devices and protocols.</summary>
    public sealed class Rp1210VendorInfo
    {
        private readonly List<string> _catalogNotes = new List<string>();

        /// <summary>API name from RP121032.INI - this is the DLL base name, so the DLL
        /// to load is &lt;ApiName&gt;.dll.</summary>
        public string ApiName { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        /// <summary>"A", "B" or "C". RP1210C adds multi-client, better J1939 address
        /// claim handling and automatic CAN baud detection.</summary>
        public string Version { get; set; } = string.Empty;
        public bool AutoDetectCapable { get; set; }
        public List<Rp1210DeviceInfo> Devices { get; } = new List<Rp1210DeviceInfo>();
        public List<Rp1210ProtocolInfo> Protocols { get; } = new List<Rp1210ProtocolInfo>();

        /// <summary>
        /// What <see cref="Rp1210Catalog"/> had to skip or assume while reading this vendor's INI
        /// (a device ID taken from a section number, a device list entry that names no section,
        /// ...). Empty when the INI was read as written. Travels with the vendor so a UI that only
        /// has the vendor object can still show it.
        /// </summary>
        public List<string> CatalogNotes
        {
            get { return _catalogNotes; }
        }

        public override string ToString()
        {
            return (string.IsNullOrEmpty(Name) ? ApiName : Name) +
                   (string.IsNullOrEmpty(Version) ? "" : " [RP1210" + Version + "]");
        }
    }

    /// <summary>
    /// Reads the machine's RP1210 registration files.  Pure file I/O - safe to call on
    /// a machine with no adapters installed, in which case the vendor list is empty.
    /// Never throws for a missing, unreadable or malformed INI; see the file header.
    /// </summary>
    public static class Rp1210Catalog
    {
        /// <summary>The root registration file, in the Windows directory.</summary>
        internal const string RootIniFileName = "RP121032.INI";

        /// <summary>Enumerate every registered RP1210 vendor API on this machine.
        /// Returns an empty list (never null) when RP121032.INI is absent, which simply
        /// means no RP1210-compliant adapter driver is installed.</summary>
        /// <remarks>Problems found while reading are written to <see cref="Trace"/>, the only
        /// channel this overload has, and per-vendor ones are also on
        /// <see cref="Rp1210VendorInfo.CatalogNotes"/>. A UI should prefer
        /// <see cref="EnumerateVendors(List{string})"/> and show what it returns.</remarks>
        public static List<Rp1210VendorInfo> EnumerateVendors()
        {
            var diagnostics = new List<string>();
            List<Rp1210VendorInfo> vendors = EnumerateVendors(diagnostics);
            for (int i = 0; i < diagnostics.Count; i++)
                Trace.TraceWarning("Rp1210Catalog: " + diagnostics[i]);
            return vendors;
        }

        /// <summary>
        /// Enumerate every registered RP1210 vendor API on this machine, appending a
        /// technician-readable line to <paramref name="diagnostics"/> for everything that could
        /// not be read as written: an unreadable RP121032.INI, a registered API whose INI is
        /// missing or unreadable, and every assumption recorded in a vendor's
        /// <see cref="Rp1210VendorInfo.CatalogNotes"/>.
        /// </summary>
        /// <param name="diagnostics">Receives the problems. May be null to discard them.</param>
        /// <returns>The vendors that could be read; never null.</returns>
        public static List<Rp1210VendorInfo> EnumerateVendors(List<string> diagnostics)
        {
            string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrEmpty(windir))
            {
                Note(diagnostics, "the Windows directory could not be determined, so %WINDIR%\\" + RootIniFileName +
                                  " cannot be looked for (RP1210 is a Windows-only API)");
                return new List<Rp1210VendorInfo>();
            }
            return EnumerateVendors(windir, diagnostics);
        }

        /// <summary>
        /// As <see cref="EnumerateVendors(List{string})"/>, reading RP121032.INI and the vendor
        /// INIs from <paramref name="iniDirectory"/> instead of %WINDIR%. Exists for the tests.
        /// </summary>
        internal static List<Rp1210VendorInfo> EnumerateVendors(string iniDirectory, List<string> diagnostics)
        {
            var result = new List<Rp1210VendorInfo>();

            string rootIni = Path.Combine(iniDirectory, RootIniFileName);

            // Absent is the normal state of a machine with no RP1210 driver installed: not a fault.
            if (!File.Exists(rootIni)) return result;

            // [RP1210Support] APIImplementations=NULN2R32,DGDPA5MA,DrewLinQ,...
            IniFile root;
            string problem;
            if (!IniFile.TryParse(rootIni, out root, out problem))
            {
                Note(diagnostics, rootIni + " exists but could not be read (" + problem + "), so NO RP1210 adapter " +
                                  "can be listed. Check that this account can read the file and that no installer is " +
                                  "holding it open, then refresh.");
                return result;
            }

            string apis = root.Get("RP1210Support", "APIImplementations");
            if (string.IsNullOrWhiteSpace(apis))
            {
                Note(diagnostics, rootIni + " has no [RP1210Support] APIImplementations= list, so no vendor API is registered.");
                return result;
            }

            foreach (string rawApi in apis.Split(','))
            {
                string api = rawApi.Trim();
                if (api.Length == 0) continue;

                var vendor = ReadVendor(iniDirectory, api, diagnostics);
                if (vendor == null) continue;

                for (int i = 0; i < vendor.CatalogNotes.Count; i++)
                    Note(diagnostics, api + ": " + vendor.CatalogNotes[i]);
                result.Add(vendor);
            }
            return result;
        }

        /// <summary>Read one vendor INI (&lt;directory&gt;\&lt;api&gt;.INI). Returns null if absent or
        /// unreadable - a stale entry in RP121032.INI for an uninstalled driver is common - and
        /// says which in <paramref name="diagnostics"/>.</summary>
        private static Rp1210VendorInfo ReadVendor(string directory, string apiName, List<string> diagnostics)
        {
            string path;
            try
            {
                path = Path.Combine(directory, apiName + ".INI");
            }
            catch (ArgumentException)
            {
                // net481 Path.Combine rejects invalid path characters; the name came from a text file.
                Note(diagnostics, "RP121032.INI registers API \"" + apiName + "\", which is not a valid file name - skipped.");
                return null;
            }

            if (!File.Exists(path))
            {
                Note(diagnostics, "RP121032.INI registers API \"" + apiName + "\" but " + path + " does not exist - " +
                                  "skipped (usually a driver that was uninstalled without unregistering).");
                return null;
            }

            IniFile ini;
            string problem;
            if (!IniFile.TryParse(path, out ini, out problem))
            {
                // A malformed vendor INI must not break enumeration of the others - nor be skipped unseen.
                Note(diagnostics, path + " could not be read (" + problem + ") - API \"" + apiName + "\" skipped.");
                return null;
            }

            var vendor = new Rp1210VendorInfo
            {
                ApiName = apiName,
                Name = ini.Get("VendorInformation", "Name"),
                Version = ini.Get("VendorInformation", "RP1210"),
                AutoDetectCapable = ParseBoolish(ini.Get("VendorInformation", "AutoDetectCapable")),
            };

            // [VendorInformation] Devices=1,2,3 -> each names a [DeviceInformationN] section, and
            // that section's DeviceID= is the nDeviceID for ClientConnect (see the file header).
            foreach (string entry in SplitList(ini.Get("VendorInformation", "Devices")))
            {
                Rp1210DeviceInfo device = ReadDevice(ini, entry, vendor.CatalogNotes);
                if (device != null) vendor.Devices.Add(device);
            }

            // Protocols=1,2,3 -> each has a [ProtocolInformationN] section.
            foreach (string idText in SplitList(ini.Get("VendorInformation", "Protocols")))
            {
                string section = "ProtocolInformation" + idText;
                string protoString = ini.Get(section, "ProtocolString");
                if (string.IsNullOrWhiteSpace(protoString))
                {
                    vendor.CatalogNotes.Add("Protocols= lists " + idText + " but [" + section + "] has no ProtocolString= - " +
                                            "that protocol is not offered.");
                    continue;
                }

                var proto = new Rp1210ProtocolInfo
                {
                    ProtocolString = protoString.Trim(),
                    Description = ini.Get(section, "ProtocolDescription"),
                };
                foreach (string s in SplitList(ini.Get(section, "ProtocolSpeed")))
                    proto.Speeds.Add(s);

                // [ProtocolInformationN] Devices=1,3,4 - WHICH devices speak this protocol, by
                // DeviceID. Not every device of a vendor speaks every protocol the vendor declares:
                // Caterpillar's CCARP32 puts "CAT" on devices 1,3,4,5,6,7,8 but NOT 2, and
                // "J1939" on 3-8 but NOT 1 or 2. Without this key a (device x protocol)
                // listing offers combinations the vendor says do not exist, and the only
                // symptom is a ClientConnect failure the technician cannot account for.
                foreach (string s in SplitList(ini.Get(section, "Devices")))
                {
                    int devId;
                    if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out devId))
                        proto.DeviceIds.Add(devId);
                    else
                        vendor.CatalogNotes.Add("[" + section + "] Devices= entry \"" + s + "\" is not a number and was ignored.");
                }

                vendor.Protocols.Add(proto);
            }

            return vendor;
        }

        /// <summary>
        /// One <c>[DeviceInformationN]</c> section, where <paramref name="entry"/> is N as written in
        /// the vendor's Devices= list. Returns null (with a note) when no device ID can be found.
        /// </summary>
        private static Rp1210DeviceInfo ReadDevice(IniFile ini, string entry, List<string> notes)
        {
            string section = "DeviceInformation" + entry;

            int sectionNumber;
            bool haveSectionNumber = int.TryParse(entry, NumberStyles.Integer, CultureInfo.InvariantCulture, out sectionNumber);

            if (!ini.HasSection(section))
            {
                if (!haveSectionNumber)
                {
                    notes.Add("Devices= lists \"" + entry + "\" but there is no [" + section + "] section and \"" + entry +
                              "\" is not a number - device skipped.");
                    return null;
                }
                notes.Add("Devices= lists " + entry + " but there is no [" + section + "] section; listed as device ID " +
                          entry + " with no description (assumed from the list entry).");
                return new Rp1210DeviceInfo { DeviceId = sectionNumber, DeviceIdFromSectionNumber = true };
            }

            var device = new Rp1210DeviceInfo
            {
                Description = ini.Get(section, "DeviceDescription"),
                Name = ini.Get(section, "DeviceName"),
            };

            string idText = ini.Get(section, "DeviceID").Trim();
            int deviceId;
            if (idText.Length > 0 &&
                int.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out deviceId))
            {
                device.DeviceId = deviceId;
                return device;
            }

            if (!haveSectionNumber)
            {
                notes.Add("[" + section + "] has no usable DeviceID= (" +
                          (idText.Length == 0 ? "key absent" : "\"" + idText + "\" is not a number") +
                          ") and its section name is not a number either - device skipped.");
                return null;
            }

            device.DeviceId = sectionNumber;
            device.DeviceIdFromSectionNumber = true;
            notes.Add("[" + section + "] " +
                      (idText.Length == 0 ? "has no DeviceID= key" : "DeviceID=" + idText + " is not a number") +
                      ", so its section number " + entry + " is used as the RP1210_ClientConnect device ID. RP1210C makes " +
                      "DeviceID= the authority; if ClientConnect reports an invalid device, this assumption is why.");
            return device;
        }

        private static void Note(List<string> diagnostics, string text)
        {
            if (diagnostics != null) diagnostics.Add(text);
        }

        private static IEnumerable<string> SplitList(string csv)
        {
            if (string.IsNullOrWhiteSpace(csv)) yield break;
            foreach (string part in csv.Split(','))
            {
                string t = part.Trim();
                if (t.Length > 0) yield return t;
            }
        }

        private static bool ParseBoolish(string v)
        {
            if (string.IsNullOrWhiteSpace(v)) return false;
            v = v.Trim();
            return v.Equals("1", StringComparison.Ordinal)
                || v.Equals("true", StringComparison.OrdinalIgnoreCase)
                || v.Equals("yes", StringComparison.OrdinalIgnoreCase);
        }

        // ==================================================================
        //  Text decoding (see the file header for why it is done this way)
        // ==================================================================

        /// <summary>
        /// Windows-1252 code points for bytes 0x80..0x9F, the only range in which 1252 differs from
        /// ISO-8859-1. The five bytes 1252 leaves undefined (0x81, 0x8D, 0x8F, 0x90, 0x9D) map to
        /// the C1 control of the same value, which is what Windows' own conversion does.
        /// Source: the Unicode Consortium's CP1252 mapping table (MAPPINGS/VENDORS/MICSFT/WINDOWS).
        /// </summary>
        private static readonly char[] Windows1252HighControls =
        {
            (char)0x20AC, (char)0x0081, (char)0x201A, (char)0x0192, (char)0x201E, (char)0x2026, (char)0x2020, (char)0x2021,   // 0x80-0x87
            (char)0x02C6, (char)0x2030, (char)0x0160, (char)0x2039, (char)0x0152, (char)0x008D, (char)0x017D, (char)0x008F,   // 0x88-0x8F
            (char)0x0090, (char)0x2018, (char)0x2019, (char)0x201C, (char)0x201D, (char)0x2022, (char)0x2013, (char)0x2014,   // 0x90-0x97
            (char)0x02DC, (char)0x2122, (char)0x0161, (char)0x203A, (char)0x0153, (char)0x009D, (char)0x017E, (char)0x0178,   // 0x98-0x9F
        };

        /// <summary>
        /// Decode an INI file's bytes: byte-order mark if present (UTF-8, UTF-16 LE, UTF-16 BE);
        /// otherwise UTF-8 when the bytes are valid UTF-8; otherwise Windows-1252.
        /// </summary>
        internal static string DecodeIniBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return string.Empty;

            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return new UTF8Encoding(false, false).GetString(bytes, 3, bytes.Length - 3);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

            try
            {
                // throwOnInvalidBytes: true - an ANSI high byte is not valid UTF-8 and must not be
                // turned into U+FFFD, which is what the old File.ReadAllLines did.
                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return DecodeWindows1252(bytes);
            }
        }

        /// <summary>Windows-1252 decoder by table, identical on net481 and net8.0.</summary>
        internal static string DecodeWindows1252(byte[] bytes)
        {
            var chars = new char[bytes.Length];
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                chars[i] = (b >= 0x80 && b <= 0x9F) ? Windows1252HighControls[b - 0x80] : (char)b;
            }
            return new string(chars);
        }

        /// <summary>
        /// Minimal INI reader.  Deliberately hand-rolled rather than P/Invoking
        /// GetPrivateProfileString: the Win32 API silently truncates long values
        /// (vendor Devices= lists can be long) and applies %WINDIR% path quirks.
        /// Case-insensitive on both section and key, as INI convention expects.
        /// </summary>
        private sealed class IniFile
        {
            private readonly Dictionary<string, Dictionary<string, string>> _sections =
                new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

            /// <summary>Read and parse <paramref name="path"/>. Never throws: any failure to read
            /// the file comes back as false with the reason in <paramref name="problem"/>.</summary>
            public static bool TryParse(string path, out IniFile ini, out string problem)
            {
                ini = null;
                problem = string.Empty;
                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(path);
                }
                catch (Exception ex)
                {
                    // IOException (sharing violation, device error), UnauthorizedAccessException,
                    // SecurityException, NotSupportedException, PathTooLongException ... all mean
                    // the same thing to the operator: this file could not be read, and here is why.
                    problem = ex.GetType().Name + ": " + ex.Message;
                    return false;
                }

                ini = ParseText(DecodeIniBytes(bytes));
                return true;
            }

            public static IniFile ParseText(string text)
            {
                var ini = new IniFile();
                Dictionary<string, string> current = null;

                using (var reader = new StringReader(text ?? string.Empty))
                {
                    string rawLine;
                    while ((rawLine = reader.ReadLine()) != null)
                    {
                        string line = rawLine.Trim();
                        if (line.Length == 0) continue;
                        if (line[0] == ';' || line[0] == '#') continue;

                        if (line[0] == '[')
                        {
                            int close = line.IndexOf(']');
                            if (close <= 1) continue;
                            string name = line.Substring(1, close - 1).Trim();
                            if (!ini._sections.TryGetValue(name, out current))
                            {
                                current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                                ini._sections[name] = current;
                            }
                            continue;
                        }

                        if (current == null) continue;      // key before any section header

                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;

                        string key = line.Substring(0, eq).Trim();
                        string value = line.Substring(eq + 1).Trim();

                        // Strip inline comments only when clearly separated, so values
                        // containing ';' survive.
                        int sc = value.IndexOf(" ;", StringComparison.Ordinal);
                        if (sc >= 0) value = value.Substring(0, sc).Trim();

                        if (key.Length > 0) current[key] = value;
                    }
                }
                return ini;
            }

            public bool HasSection(string section)
            {
                return _sections.ContainsKey(section);
            }

            public string Get(string section, string key)
            {
                Dictionary<string, string> s;
                if (!_sections.TryGetValue(section, out s)) return string.Empty;
                string v;
                return s.TryGetValue(key, out v) ? v : string.Empty;
            }
        }
    }
}
