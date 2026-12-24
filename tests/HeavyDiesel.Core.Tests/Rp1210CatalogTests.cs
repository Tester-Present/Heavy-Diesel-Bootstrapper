using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using HeavyDiesel.Rp1210;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>
    /// RP1210 registration INI parsing (docs/rp1210-field-guide.md section 2). Each test writes
    /// its own RP121032.INI and vendor INIs into a private temporary directory and reads them
    /// back through Rp1210Catalog's directory overload; %WINDIR% is never touched.
    /// </summary>
    public sealed class Rp1210CatalogTests : IDisposable
    {
        private readonly string _dir;

        public Rp1210CatalogTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "HeavyDiesel.Rp1210CatalogTests." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private void WriteText(string fileName, string text)
        {
            File.WriteAllText(Path.Combine(_dir, fileName), text, new UTF8Encoding(false));
        }

        private void WriteBytes(string fileName, byte[] bytes)
        {
            File.WriteAllBytes(Path.Combine(_dir, fileName), bytes);
        }

        private void WriteRoot(string apis)
        {
            WriteText("RP121032.INI", "[RP1210Support]\r\nAPIImplementations=" + apis + "\r\n");
        }

        private List<Rp1210VendorInfo> Enumerate(List<string> diagnostics)
        {
            return Rp1210Catalog.EnumerateVendors(_dir, diagnostics);
        }

        private const string DpaStyleVendor =
            "[VendorInformation]\r\n" +
            "Name=Test Adapter Multi Application\r\n" +
            "RP1210=C\r\n" +
            "AutoDetectCapable=Yes\r\n" +
            "TimestampWeight=1000\r\n" +
            "Devices=1,2\r\n" +
            "Protocols=1,2\r\n" +
            "\r\n" +
            "[DeviceInformation1]\r\n" +
            "DeviceID=7\r\n" +
            "DeviceDescription=Test USB\r\n" +
            "DeviceName=TESTUSB\r\n" +
            "\r\n" +
            "[DeviceInformation2]\r\n" +
            "DeviceID=9\r\n" +
            "DeviceDescription=Test Bluetooth\r\n" +
            "\r\n" +
            "[ProtocolInformation1]\r\n" +
            "ProtocolString=J1939\r\n" +
            "ProtocolDescription=SAE J1939\r\n" +
            "ProtocolSpeed=250,500\r\n" +
            "Devices=7\r\n" +
            "\r\n" +
            "[ProtocolInformation2]\r\n" +
            "ProtocolString=J1708\r\n" +
            "ProtocolSpeed=9600\r\n";

        // ------------------------------------------------------------------
        //  Device IDs
        // ------------------------------------------------------------------

        [Fact]
        public void Device_id_is_the_DeviceID_key_not_the_section_number()
        {
            WriteRoot("TESTAPI");
            WriteText("TESTAPI.INI", DpaStyleVendor);
            var diagnostics = new List<string>();

            Rp1210VendorInfo v = Assert.Single(Enumerate(diagnostics));

            Assert.Equal(2, v.Devices.Count);
            Assert.Equal(7, v.Devices[0].DeviceId);
            Assert.Equal(9, v.Devices[1].DeviceId);
            Assert.False(v.Devices[0].DeviceIdFromSectionNumber);
            Assert.False(v.Devices[1].DeviceIdFromSectionNumber);
            Assert.Equal("Test USB", v.Devices[0].Description);
            Assert.Equal("TESTUSB", v.Devices[0].Name);
            Assert.Empty(v.CatalogNotes);
            Assert.Empty(diagnostics);
        }

        [Fact]
        public void Protocol_device_list_is_matched_against_DeviceID()
        {
            WriteRoot("TESTAPI");
            WriteText("TESTAPI.INI", DpaStyleVendor);

            Rp1210VendorInfo v = Assert.Single(Enumerate(new List<string>()));
            Rp1210ProtocolInfo j1939 = v.Protocols[0];
            Rp1210ProtocolInfo j1708 = v.Protocols[1];

            Assert.Equal("J1939", j1939.ProtocolString);
            Assert.True(j1939.SupportsDevice(v.Devices[0].DeviceId));    // DeviceID 7
            Assert.False(j1939.SupportsDevice(v.Devices[1].DeviceId));   // DeviceID 9
            Assert.True(j1708.SupportsDevice(v.Devices[1].DeviceId));    // no Devices= on the protocol: all
            Assert.Equal(new[] { "250", "500" }, j1939.Speeds.ToArray());
        }

        [Fact]
        public void Missing_DeviceID_falls_back_to_the_section_number_and_says_so()
        {
            WriteRoot("TESTAPI");
            WriteText("TESTAPI.INI",
                "[VendorInformation]\r\nName=Old Adapter\r\nDevices=3\r\nProtocols=\r\n" +
                "[DeviceInformation3]\r\nDeviceDescription=Old USB\r\n");
            var diagnostics = new List<string>();

            Rp1210VendorInfo v = Assert.Single(Enumerate(diagnostics));
            Rp1210DeviceInfo d = Assert.Single(v.Devices);

            Assert.Equal(3, d.DeviceId);
            Assert.True(d.DeviceIdFromSectionNumber);
            string note = Assert.Single(v.CatalogNotes);
            Assert.Contains("DeviceID", note);
            string line = Assert.Single(diagnostics);
            Assert.StartsWith("TESTAPI: ", line);
        }

        [Fact]
        public void Unparseable_DeviceID_falls_back_to_the_section_number_and_says_so()
        {
            WriteRoot("TESTAPI");
            WriteText("TESTAPI.INI",
                "[VendorInformation]\r\nDevices=4\r\n" +
                "[DeviceInformation4]\r\nDeviceID=four\r\n");

            Rp1210VendorInfo v = Assert.Single(Enumerate(new List<string>()));
            Rp1210DeviceInfo d = Assert.Single(v.Devices);

            Assert.Equal(4, d.DeviceId);
            Assert.True(d.DeviceIdFromSectionNumber);
            Assert.Contains("four", Assert.Single(v.CatalogNotes));
        }

        [Fact]
        public void Non_numeric_device_entry_is_usable_when_its_section_states_a_DeviceID()
        {
            WriteRoot("TESTAPI");
            WriteText("TESTAPI.INI",
                "[VendorInformation]\r\nDevices=A,B\r\n" +
                "[DeviceInformationA]\r\nDeviceID=5\r\n" +
                "[DeviceInformationB]\r\nDeviceDescription=no id anywhere\r\n");

            Rp1210VendorInfo v = Assert.Single(Enumerate(new List<string>()));
            Rp1210DeviceInfo d = Assert.Single(v.Devices);

            Assert.Equal(5, d.DeviceId);
            Assert.False(d.DeviceIdFromSectionNumber);
            Assert.Contains("skipped", Assert.Single(v.CatalogNotes));
        }

        [Fact]
        public void Device_listed_without_a_section_is_kept_and_noted()
        {
            WriteRoot("TESTAPI");
            WriteText("TESTAPI.INI", "[VendorInformation]\r\nDevices=2\r\n");

            Rp1210VendorInfo v = Assert.Single(Enumerate(new List<string>()));
            Rp1210DeviceInfo d = Assert.Single(v.Devices);

            Assert.Equal(2, d.DeviceId);
            Assert.True(d.DeviceIdFromSectionNumber);
            Assert.Contains("[DeviceInformation2]", Assert.Single(v.CatalogNotes));
        }

        // ------------------------------------------------------------------
        //  Files that are missing, stale or unreadable
        // ------------------------------------------------------------------

        [Fact]
        public void No_root_ini_means_no_adapters_and_is_not_a_problem()
        {
            var diagnostics = new List<string>();

            Assert.Empty(Enumerate(diagnostics));
            Assert.Empty(diagnostics);
        }

        [Fact]
        public void Stale_registration_without_a_vendor_ini_is_skipped_and_reported()
        {
            WriteRoot("GHOST,TESTAPI");
            WriteText("TESTAPI.INI", DpaStyleVendor);
            var diagnostics = new List<string>();

            Rp1210VendorInfo v = Assert.Single(Enumerate(diagnostics));

            Assert.Equal("TESTAPI", v.ApiName);
            Assert.Contains("GHOST", Assert.Single(diagnostics));
        }

        [Fact]
        public void Root_ini_without_an_api_list_is_reported()
        {
            WriteText("RP121032.INI", "[RP1210Support]\r\n");
            var diagnostics = new List<string>();

            Assert.Empty(Enumerate(diagnostics));
            Assert.Contains("APIImplementations", Assert.Single(diagnostics));
        }

        [Fact]
        public void Unreadable_root_ini_is_reported_instead_of_thrown()
        {
            WriteRoot("TESTAPI");
            WriteText("TESTAPI.INI", DpaStyleVendor);
            var diagnostics = new List<string>();

            List<Rp1210VendorInfo> vendors;
            // An exclusive handle is what an installer rewriting the file looks like to us: a
            // sharing violation on open. It used to escape EnumerateVendors and the bench's
            // MainForm constructor with it.
            using (new FileStream(Path.Combine(_dir, "RP121032.INI"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                vendors = Enumerate(diagnostics);
            }

            Assert.Empty(vendors);
            string line = Assert.Single(diagnostics);
            Assert.Contains("RP121032.INI", line);
            Assert.Contains("could not be read", line);
        }

        [Fact]
        public void Unreadable_vendor_ini_is_skipped_and_reported_without_losing_the_others()
        {
            WriteRoot("LOCKED,TESTAPI");
            WriteText("LOCKED.INI", DpaStyleVendor);
            WriteText("TESTAPI.INI", DpaStyleVendor);
            var diagnostics = new List<string>();

            List<Rp1210VendorInfo> vendors;
            using (new FileStream(Path.Combine(_dir, "LOCKED.INI"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                vendors = Enumerate(diagnostics);
            }

            Assert.Equal("TESTAPI", Assert.Single(vendors).ApiName);
            Assert.Contains("LOCKED", Assert.Single(diagnostics));
        }

        // ------------------------------------------------------------------
        //  Parsing details
        // ------------------------------------------------------------------

        [Fact]
        public void Sections_and_keys_are_case_insensitive_and_separated_comments_are_stripped()
        {
            WriteRoot("TESTAPI");
            WriteText("TESTAPI.INI",
                "; vendor INI written by hand\r\n" +
                "[vendorinformation]\r\n" +
                "NAME=Hand Written ; trailing comment\r\n" +
                "rp1210=B\r\n" +
                "devices=1\r\n" +
                "[DEVICEINFORMATION1]\r\n" +
                "deviceid=1\r\n" +
                "DeviceDescription=Semi;colon kept\r\n");

            Rp1210VendorInfo v = Assert.Single(Enumerate(new List<string>()));

            Assert.Equal("Hand Written", v.Name);
            Assert.Equal("B", v.Version);
            Assert.Equal("Semi;colon kept", Assert.Single(v.Devices).Description);
        }

        [Fact]
        public void Lf_only_line_endings_parse_the_same_as_crlf()
        {
            WriteRoot("TESTAPI");
            WriteText("TESTAPI.INI", DpaStyleVendor.Replace("\r\n", "\n"));

            Rp1210VendorInfo v = Assert.Single(Enumerate(new List<string>()));

            Assert.Equal(2, v.Devices.Count);
            Assert.Equal(7, v.Devices[0].DeviceId);
        }

        // ------------------------------------------------------------------
        //  Text encoding
        // ------------------------------------------------------------------

        private static byte[] Ascii(string s)
        {
            return Encoding.ASCII.GetBytes(s);
        }

        private static byte[] Concat(params byte[][] parts)
        {
            var all = new List<byte>();
            foreach (byte[] p in parts) all.AddRange(p);
            return all.ToArray();
        }

        [Fact]
        public void Ansi_vendor_ini_is_decoded_as_windows_1252()
        {
            // "Acme(R) Link(TM)" as an ANSI installer writes it: 0xAE and 0x99 are single bytes,
            // neither of which is valid UTF-8 on its own.
            WriteRoot("TESTAPI");
            WriteBytes("TESTAPI.INI", Concat(
                Ascii("[VendorInformation]\r\nName=Acme"), new byte[] { 0xAE }, Ascii(" Link"), new byte[] { 0x99 },
                Ascii("\r\nDevices=1\r\n[DeviceInformation1]\r\nDeviceID=1\r\n")));

            Rp1210VendorInfo v = Assert.Single(Enumerate(new List<string>()));

            string expected = "Acme" + (char)0x00AE + " Link" + (char)0x2122;
            Assert.Equal(expected, v.Name);
            Assert.Equal(1, Assert.Single(v.Devices).DeviceId);
        }

        [Fact]
        public void Bom_wins_utf8_and_utf16_are_both_read()
        {
            string name = "Caf" + (char)0x00E9 + " Adapter";
            string ini = "[VendorInformation]\r\nName=" + name + "\r\n";

            Assert.Equal(ini, Rp1210Catalog.DecodeIniBytes(Concat(new byte[] { 0xEF, 0xBB, 0xBF }, Encoding.UTF8.GetBytes(ini))));
            Assert.Equal(ini, Rp1210Catalog.DecodeIniBytes(Concat(new byte[] { 0xFF, 0xFE }, Encoding.Unicode.GetBytes(ini))));
            Assert.Equal(ini, Rp1210Catalog.DecodeIniBytes(Concat(new byte[] { 0xFE, 0xFF }, Encoding.BigEndianUnicode.GetBytes(ini))));
        }

        [Fact]
        public void Bomless_valid_utf8_is_read_as_utf8()
        {
            string name = "Caf" + (char)0x00E9;

            Assert.Equal(name, Rp1210Catalog.DecodeIniBytes(new UTF8Encoding(false).GetBytes(name)));
        }

        [Fact]
        public void Windows_1252_table_covers_the_range_where_it_differs_from_latin1()
        {
            Assert.Equal(((char)0x20AC).ToString(), Rp1210Catalog.DecodeWindows1252(new byte[] { 0x80 }));
            Assert.Equal(((char)0x2013).ToString(), Rp1210Catalog.DecodeWindows1252(new byte[] { 0x96 }));
            Assert.Equal(((char)0x0178).ToString(), Rp1210Catalog.DecodeWindows1252(new byte[] { 0x9F }));
            Assert.Equal(((char)0x0081).ToString(), Rp1210Catalog.DecodeWindows1252(new byte[] { 0x81 }));   // undefined in 1252
            Assert.Equal(((char)0x00A0).ToString(), Rp1210Catalog.DecodeWindows1252(new byte[] { 0xA0 }));
            Assert.Equal(((char)0x00FF).ToString(), Rp1210Catalog.DecodeWindows1252(new byte[] { 0xFF }));
            Assert.Equal("A", Rp1210Catalog.DecodeWindows1252(new byte[] { 0x41 }));
        }

#if NETFRAMEWORK
        [Fact]
        public void Windows_1252_table_matches_the_framework_code_page_byte_for_byte()
        {
            // net481 ships code page 1252 in the box; net8.0 does not (it needs the CodePages
            // package), which is why the catalog decodes by table. Check the table against it here.
            byte[] all = new byte[256];
            for (int i = 0; i < all.Length; i++) all[i] = (byte)i;

            Assert.Equal(Encoding.GetEncoding(1252).GetString(all), Rp1210Catalog.DecodeWindows1252(all));
        }
#endif
    }
}
