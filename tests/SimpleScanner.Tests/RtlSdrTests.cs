// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using SimpleScanner.Radio;
using SimpleScanner.Radio.Rtl;

namespace SimpleScanner.Tests;

/// <summary>The RTL-SDR serial number editor's reading and writing of a dongle's EEPROM, and old settings. No dongle in here.</summary>
public class RtlSdrTests
{
    [Fact]
    public void OldRtlSerialsAreTakenOverAsTheDevelopersAre()
    {
        var s = new Settings { RadioSerial = "rtl:00000004" };
        s.Radios["rtl:00000004"] = new RadioSettings { TrunkPartner = "rtl:00000001", Ppm = 3 };
        s.Radios["rtl:00000001"] = new RadioSettings();
        s.Radios["lime:9060B00472A22"] = new RadioSettings { TrunkPartner = "rtl:00000004" };
        s.Radios["pluto:abc"] = new RadioSettings();
        s.Radios["2305012345"] = new RadioSettings();
        s.FromOldSerials();
        Assert.Equal("00000004", s.RadioSerial);
        Assert.Equal(RadioFamily.Rtl, s.Radios["00000004"].Family);
        Assert.Equal("00000001", s.Radios["00000004"].TrunkPartner);
        Assert.Equal(3, s.Radios["00000004"].Ppm);
        Assert.Equal(RadioFamily.Rtl, s.Radios["00000001"].Family);
        Assert.Equal(RadioFamily.Lime, s.Radios["lime:9060B00472A22"].Family);
        Assert.Equal("00000004", s.Radios["lime:9060B00472A22"].TrunkPartner);
        Assert.Equal(RadioFamily.Pluto, s.Radios["pluto:abc"].Family);
        Assert.Equal(RadioFamily.SdrPlay, s.Radios["2305012345"].Family);
        Assert.DoesNotContain(s.Radios.Keys, k => k.StartsWith("rtl:", StringComparison.Ordinal));
    }

    // An EEPROM as a stock dongle has it: Realtek, RTL2838UHIDIR, serial 00000001 (rtl_eeprom's "realtek_oem").
    private static byte[] StockEeprom()
    {
        var d = new byte[RtlEeprom.Size];
        Array.Fill(d, (byte)0xFF);
        byte[] head = [0x28, 0x32, 0xDA, 0x0B, 0x38, 0x28, 0xA5, 0x16, 0x02];
        head.CopyTo(d, 0);
        int pos = 9;
        foreach (string s in new[] { "Realtek", "RTL2838UHIDIR", "00000001" })
        {
            d[pos] = (byte)(2 + 2 * s.Length);
            d[pos + 1] = 0x03;
            for (int k = 0; k < s.Length; k++) { d[pos + 2 + 2 * k] = (byte)s[k]; d[pos + 3 + 2 * k] = 0; }
            pos += 2 + 2 * s.Length;
        }
        return d;
    }

    [Fact]
    public void TheEepromIsReadAsRtlEepromReadsIt()
    {
        var c = RtlEeprom.Parse(StockEeprom());
        Assert.Equal(new RtlEeprom.Contents(0x0BDA, 0x2838, true, "Realtek", "RTL2838UHIDIR", "00000001"), c);
    }

    [Fact]
    public void ANewSerialChangesOnlyItsDescriptorAndFlag()
    {
        var before = StockEeprom();
        before[6] = 0x00;       // serial number not used yet
        var after = RtlEeprom.WithSerial(before, "TRUNK2");
        var c = RtlEeprom.Parse(after);
        Assert.Equal("TRUNK2", c.Serial);
        Assert.True(c.HasSerial);
        Assert.Equal("RTL2838UHIDIR", c.Product);
        Assert.Equal("Realtek", c.Manufacturer);
        // Every byte outside the serial's descriptor and the flag is as it was.
        int serialAt = 9 + (2 + 2 * 7) + (2 + 2 * 13);
        for (int k = 0; k < RtlEeprom.Size; k++)
            if (k != 6 && (k < serialAt || k >= serialAt + 2 + 2 * 6)) Assert.Equal(before[k], after[k]);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("SCAN1", true)]
    [InlineData("trunk_ctl-2", true)]
    [InlineData("has space", false)]
    [InlineData("ÄÖ", false)]
    [InlineData("12345678901234567", false)]
    public void SerialNumbersThatCanBeWritten(string serial, bool ok) => Assert.Equal(ok, RtlEeprom.Problem(serial) is null);

    [Fact]
    public void AnEepromNotLaidOutAsExpectedIsNotWritten()
    {
        var bad = StockEeprom();
        bad[0] = 0xFF;
        Assert.Throws<InvalidDataException>(() => RtlEeprom.WithSerial(bad, "X1"));
        var broken = StockEeprom();
        broken[10] = 0x07;      // not a string descriptor
        Assert.Throws<InvalidDataException>(() => RtlEeprom.Parse(broken));
        // The serial must end before byte 78: after a stock dongle's strings there is room for 11 characters.
        Assert.Equal("ABCDEFGHIJK", RtlEeprom.Parse(RtlEeprom.WithSerial(StockEeprom(), "ABCDEFGHIJK")).Serial);
        var e = Assert.Throws<ArgumentException>(() => RtlEeprom.WithSerial(StockEeprom(), "ABCDEFGHIJKL"));
        Assert.Contains("11 characters", e.Message);
    }
}
