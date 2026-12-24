using System;
using HeavyDiesel.J1939;
using Xunit;

namespace HeavyDiesel.Tests
{
    /// <summary>SAE J1939-81 section 4.1 - the 64-bit NAME and its contention ordering.</summary>
    public class J1939NameTests
    {
        [Fact]
        public void Every_field_lands_in_its_j1939_81_bit_position()
        {
            J1939Name name = new J1939Name();
            name.ArbitraryAddressCapable = true;          // bit 63
            name.IndustryGroupValue = 0x5;                // bits 62..60
            name.VehicleSystemInstance = 0xA;             // bits 59..56
            name.VehicleSystem = 0x55;                    // bits 55..49
            name.Function = 0xC3;                         // bits 47..40
            name.FunctionInstance = 0x15;                 // bits 39..35
            name.EcuInstance = 0x6;                       // bits 34..32
            name.ManufacturerCode = 0x5A5;                // bits 31..21
            name.IdentityNumber = 0x12345;                // bits 20..0

            ulong expected = (1UL << 63)
                           | (0x5UL << 60)
                           | (0xAUL << 56)
                           | (0x55UL << 49)
                           | (0xC3UL << 40)
                           | (0x15UL << 35)
                           | (0x6UL << 32)
                           | (0x5A5UL << 21)
                           | 0x12345UL;

            Assert.Equal(expected, name.Value);
        }

        [Fact]
        public void Wire_form_is_eight_bytes_least_significant_first()
        {
            J1939Name name = new J1939Name(0x8123456789ABCDEFUL);
            byte[] wire = name.ToBytes();

            Assert.Equal(new byte[] { 0xEF, 0xCD, 0xAB, 0x89, 0x67, 0x45, 0x23, 0x81 }, wire);
            Assert.Equal(name, J1939Name.FromBytes(wire, 0));
        }

        [Fact]
        public void Value_round_trips_for_all_field_extremes()
        {
            ulong[] samples = { 0UL, ulong.MaxValue, 0x8000000000000000UL, 0x7FFFFFFFFFFFFFFFUL, 0x0001000000000000UL };
            foreach (ulong v in samples)
            {
                Assert.Equal(v, new J1939Name(v).Value);
                Assert.Equal(v, J1939Name.FromBytes(new J1939Name(v).ToBytes(), 0).Value);
            }
        }

        [Fact]
        public void Lower_name_value_wins_contention()
        {
            J1939Name low = new J1939Name(0x0000000000000001UL);
            J1939Name high = new J1939Name(0x8000000000000000UL);   // AAC bit set -> numerically larger

            Assert.True(low.WinsContentionAgainst(high));
            Assert.False(high.WinsContentionAgainst(low));
            Assert.False(low.WinsContentionAgainst(new J1939Name(low.Value)));
            Assert.True(low.CompareTo(high) < 0);
        }

        [Fact]
        public void Service_tool_name_is_arbitrary_address_capable()
        {
            J1939Name tool = J1939Name.CreateServiceTool(1234, 777777, IndustryGroup.OnHighway, 255);

            Assert.True(tool.ArbitraryAddressCapable);
            Assert.Equal((ushort)1234, tool.ManufacturerCode);
            Assert.Equal(777777u, tool.IdentityNumber);
            Assert.Equal((byte)255, tool.Function);
            Assert.Equal(0x80, tool.ToBytes()[7] & 0x80);
        }

        [Fact]
        public void Out_of_range_fields_are_refused()
        {
            J1939Name name = new J1939Name();
            Assert.Throws<ArgumentOutOfRangeException>(delegate { name.ManufacturerCode = J1939Name.MAX_MANUFACTURER_CODE + 1; });
            Assert.Throws<ArgumentOutOfRangeException>(delegate { name.IdentityNumber = J1939Name.MAX_IDENTITY_NUMBER + 1; });
            Assert.Throws<ArgumentOutOfRangeException>(delegate { name.EcuInstance = J1939Name.MAX_ECU_INSTANCE + 1; });
            Assert.Throws<ArgumentOutOfRangeException>(delegate { name.FunctionInstance = J1939Name.MAX_FUNCTION_INSTANCE + 1; });
            Assert.Throws<ArgumentOutOfRangeException>(delegate { name.VehicleSystem = J1939Name.MAX_VEHICLE_SYSTEM + 1; });
            Assert.Throws<ArgumentOutOfRangeException>(delegate { name.VehicleSystemInstance = J1939Name.MAX_VEHICLE_SYSTEM_INSTANCE + 1; });
        }

        [Fact]
        public void Short_buffer_is_refused_not_zero_filled()
        {
            J1939Name name;
            Assert.False(J1939Name.TryFromBytes(new byte[7], 0, out name));
            Assert.False(J1939Name.TryFromBytes(new byte[8], 1, out name));
            Assert.False(J1939Name.TryFromBytes(null, 0, out name));
            Assert.Throws<ArgumentException>(delegate { J1939Name.FromBytes(new byte[4], 0); });
        }
    }
}
