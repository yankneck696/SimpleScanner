// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using SimpleScanner.Radio;
using SimpleScanner.Radio.Pluto;

namespace SimpleScanner.Tests;

/// <summary>The PlutoSDR source's own arithmetic, and which source opens which radio. No hardware in here.</summary>
public class PlutoTests
{
    [Fact]
    public void UsbDescriptionsGiveModelAndSerial()
    {
        Assert.Equal(new RadioInfo("PlutoSDR", "pluto:104473dc599300131b000b00e0b0ae5bc7", RadioFamily.Pluto),
            PlutoSource.FromUsb("usb:1.4.5", "0456:b673 (Analog Devices Inc. PlutoSDR (ADALM-PLUTO)), serial=104473dc599300131b000b00e0b0ae5bc7"));
        Assert.Equal(new RadioInfo("OpenSourceSDRLab PlutoSky R2", "pluto:abc123", RadioFamily.Pluto),
            PlutoSource.FromUsb("usb:3.2.1", "0456:b673 (OpenSourceSDRLab PlutoSky R2), serial=abc123"));
        // An ADALM2000 is an oscilloscope, not a radio.
        Assert.Null(PlutoSource.FromUsb("usb:1.2.3", "0456:b672 (Analog Devices Inc. M2k (ADALM-2000)), serial=x"));
        // No serial number: the USB address stands in.
        Assert.Equal("pluto:usb:1.9.9", PlutoSource.FromUsb("usb:1.9.9", "0456:b673 (Analog Devices Inc. PlutoSDR (ADALM-PLUTO))")!.Serial);
    }

    [Fact]
    public void SerialNumbersSayTheKind()
    {
        Assert.True(PlutoSource.IsPlutoSerial("pluto:abc"));
        Assert.True(PlutoSource.IsPlutoSerial("ip:192.168.1.10"));
        Assert.False(PlutoSource.IsPlutoSerial("2305012345"));
        Assert.False(PlutoSource.IsPlutoSerial(null));
        Assert.Equal("192.168.1.10", PlutoSource.HostOf(" ip:192.168.1.10 "));
    }

    [Fact]
    public void TuningRangeIsRead()
    {
        Assert.Equal((70e6, 6e9), PlutoSource.ParseRange("[70000000 1 6000000000]"));
        Assert.Equal((325e6, 3.8e9), PlutoSource.ParseRange("[325000000 1 3800000000]"));
        Assert.Null(PlutoSource.ParseRange(null));
        Assert.Null(PlutoSource.ParseRange("nonsense"));
    }

    [Fact]
    public void GainStepsAreThreeDecibelsDownFromTheTop()
    {
        Assert.Equal(71, PlutoSource.GainOfStep(460e6, 0));
        Assert.Equal(23, PlutoSource.MaxStepAt(460e6));
        Assert.Equal(2, PlutoSource.GainOfStep(460e6, 23));
        Assert.Equal(2, PlutoSource.GainOfStep(460e6, 99));     // clamped
        Assert.Equal(20, PlutoSource.MaxStepAt(5.8e9));
        Assert.Equal(23, new PlutoSource().MostGainSteps);
        Assert.Equal(0, PlutoSource.DefaultSampleRate % 240_000);   // the channel filters' need
    }

    [Theory]
    [InlineData(5, -30, false, 0, 5)]       // on the set point
    [InlineData(5, -15, false, 0, 10)]      // too strong: down to the set point at once
    [InlineData(5, -50, false, 0, 4)]       // weak: one step more gain
    [InlineData(5, -50, false, 5, 5)]       // never more gain than the step set
    [InlineData(22, -30, true, 0, 23)]      // overload: two steps less gain, within the range
    [InlineData(0, -60, false, 0, 0)]       // already the most gain
    public void AutomaticGain(int step, double dbfs, bool overloaded, int floor, int expected) =>
        Assert.Equal(expected, PlutoSource.NextStep(step, dbfs, overloaded, floor, 23));

    private static readonly IReadOnlyList<RadioInfo> Rsp = [new("RSPdx", "2305012345")],
        Pluto = [new("PlutoSDR", "pluto:abc", RadioFamily.Pluto)];

    [Fact]
    public void APlutoSerialSaysItsFamily()
    {
        Assert.Equal(RadioFamily.Pluto, RadioFamilies.FromSerial("pluto:abc"));
        Assert.Equal(RadioFamily.Pluto, RadioFamilies.FromSerial("ip:10.0.0.2"));
        Assert.Null(RadioFamilies.FromSerial("2305012345"));
        // Restarted in a new helper and not listed as free yet: still a PlutoSDR.
        Assert.Equal(RadioFamily.Pluto, RadioCatalog.FamilyOf("ip:10.0.0.2", Rsp));
        Assert.Equal(RadioFamily.SdrPlay, RadioCatalog.FamilyOf("2305012345", Rsp));
        Assert.Equal(RadioFamily.Pluto, RadioFamilies.Parse("pluto"));
        Assert.Equal("PlutoSDR", RadioFamilies.Name(RadioFamily.Pluto));
        Assert.Equal(RadioFamily.Pluto, new PlutoSource().Family);
    }

    [Fact]
    public void PlutosAreListedBesideTheOthers()
    {
        Assert.Equal([.. Rsp, .. Pluto], RadioCatalog.List(() => Rsp, () => Pluto));
        Assert.Equal(Pluto, RadioCatalog.List(() => throw new InvalidOperationException("SDRplay missing"), () => Pluto));
    }
}
