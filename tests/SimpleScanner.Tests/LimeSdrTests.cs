// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Runtime.InteropServices;
using SimpleScanner.Radio;
using SimpleScanner.Radio.LimeSdr;

namespace SimpleScanner.Tests;

/// <summary>The LimeSDR, without one: LimeSuite's device lines, the inputs, the gain steps, the PPM, and its kind.</summary>
public class LimeSdrTests
{
    [Theory]
    [InlineData("LimeSDR-USB, media=USB 3.0, module=FX3, addr=1d50:6108, serial=0009060B00471B24", "LimeSDR-USB", "lime:9060B00471B24")]
    [InlineData("USB 3.0 (LimeSDR-USB), media=USB, module=STREAM, serial=0009062000C43919, index=0", "LimeSDR-USB", "lime:9062000C43919")]
    [InlineData("LimeSDR Mini, media=USB 3.0, module=FT601, addr=24607:1027, serial=1D90EE13DEF75D", "LimeSDR Mini", "lime:1D90EE13DEF75D")]
    [InlineData("LimeSDR-USB, media=USB 2.0, module=FX3, addr=1d50:6108", "LimeSDR-USB", "lime:1d50:6108")]
    public void DeviceLinesGiveModelAndSerial(string entry, string model, string serial)
    {
        var radio = LimeSdrSource.FromEntry(entry);
        Assert.NotNull(radio);
        Assert.Equal(model, radio.Model);
        Assert.Equal(serial, radio.Serial);
        Assert.Null(LimeSdrSource.FromEntry("  "));
    }

    [Fact]
    public void EveryReceiveSocketOfBothChannelsIsOfferedByItsName()
    {
        // LimeSuite's lists for a LimeSDR-USB's two receive channels.
        IReadOnlyList<string> usb = ["NONE", "LNAH", "LNAL", "LNAW", "LB1", "LB2"];
        var ports = LimeSdrSource.PortsOf([usb, usb]);
        Assert.Equal(new[] { "RX1_H", "RX1_L", "RX1_W", "RX2_H", "RX2_L", "RX2_W" }, ports.Select(p => p.Name));
        // Each knows its channel and LimeSuite's index for it (the loopbacks and NONE left out).
        var rx2l = ports.Single(p => p.Name == "RX2_L");
        Assert.Equal(1, rx2l.Channel);
        Assert.Equal(2, rx2l.Index);
        Assert.Equal("LNAL", rx2l.Lna);
        Assert.Equal("RX1_L", LimeSdrSource.DefaultAntenna([.. ports.Select(p => p.Name)]));
        // A LimeSDR Mini: one channel, its own inputs.
        IReadOnlyList<string> mini = ["NONE", "LNAH", "LNAW"];
        var miniPorts = LimeSdrSource.PortsOf([mini]);
        Assert.Equal(new[] { "RX1_H", "RX1_W" }, miniPorts.Select(p => p.Name));
        Assert.Equal("RX1_H", LimeSdrSource.DefaultAntenna(new[] { "RX1_H", "RX1_W" }));
        Assert.Equal("RX1 Auto", LimeSdrSource.PortName(0, "Auto"));
    }

    [Fact]
    public void GainStepsAreThreeDecibelsDownFromSeventyThree()
    {
        Assert.Equal(73, LimeSdrSource.GainOfStep(0));
        Assert.Equal(70, LimeSdrSource.GainOfStep(1));
        Assert.Equal(24, LimeSdrSource.MaxStep);
        Assert.Equal(1, LimeSdrSource.GainOfStep(LimeSdrSource.MaxStep));
        Assert.Equal(1, LimeSdrSource.GainOfStep(99));
    }

    [Fact]
    public void ThePpmIsTakenOutOfTheLo()
    {
        Assert.Equal(155_000_000, LimeSdrSource.LoFor(155e6, 0));
        // A reference 2 ppm fast tunes 2 ppm high: ask 2 ppm low.
        Assert.Equal(155e6 / 1.000002, LimeSdrSource.LoFor(155e6, 2), 3);
    }

    [Fact]
    public void ALimeSerialSaysItsKind()
    {
        Assert.True(LimeSdrSource.IsLimeSerial("lime:9060B00471B24"));
        Assert.False(LimeSdrSource.IsLimeSerial("rtl:00000001"));
        Assert.Equal(RadioFamily.Lime, RadioFamilies.FromSerial("lime:9060B00471B24"));
        Assert.Null(RadioFamilies.FromSerial("00000001"));
        Assert.Equal(RadioFamily.Lime, RadioCatalog.FamilyOf("lime:X", []));
        Assert.Equal(RadioFamily.Lime, RadioFamilies.Parse(RadioFamilies.ArgName(RadioFamily.Lime)));
        Assert.Equal(LimeSdrSource.DefaultSampleRate, RadioFamilies.DefaultSampleRate(RadioFamily.Lime));
        Assert.Equal(RadioFamily.Lime, new LimeSdrSource().Family);
    }

    [Fact]
    public void TheStreamStructIsLaidOutAsLimeSuites()
    {
        // lms_stream_t on 64-bit: size_t, bool (padded), uint32 x2, float, two enums: 32 bytes. lms_stream_status_t: 48.
        Assert.Equal(32, Marshal.SizeOf<LimeNative.Stream>());
        Assert.Equal(12, (int)Marshal.OffsetOf<LimeNative.Stream>(nameof(LimeNative.Stream.Channel)));
        Assert.Equal(24, (int)Marshal.OffsetOf<LimeNative.Stream>(nameof(LimeNative.Stream.DataFmt)));
        Assert.Equal(48, Marshal.SizeOf<LimeNative.StreamStatus>());
        Assert.Equal(40, (int)Marshal.OffsetOf<LimeNative.StreamStatus>(nameof(LimeNative.StreamStatus.Timestamp)));
    }
}
