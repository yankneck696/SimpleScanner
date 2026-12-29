// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

namespace SimpleScanner.Radio;

/// <summary>The kind of radio: whose software drives it. Each family runs in helpers of its own kind.</summary>
public enum RadioFamily
{
    /// <summary>An SDRplay RSP, through SDRplay's API service. The default: every radio before 0.8 was one.</summary>
    SdrPlay = 0,
    /// <summary>An RTL-SDR dongle, through librtlsdr.</summary>
    Rtl = 1,
    /// <summary>A PlutoSDR, through libiio, on USB or the network. Its serial number starts "pluto:" or "ip:".</summary>
    Pluto = 2,
    /// <summary>A LimeSDR, through LimeSuite. Its serial number starts "lime:".</summary>
    Lime = 3,
}

/// <summary>What differs from one family of radio to the next, outside the radio's own code.</summary>
public static class RadioFamilies
{
    /// <summary>An RTL-SDR's default rate: 28.8 MHz / 12, a multiple of 240 kHz as the channel receivers need.</summary>
    public const double RtlDefaultSampleRate = 2_400_000;

    /// <summary>The rates an RTL-SDR may be run at, each a multiple of 240 kHz. The last may lose samples on some computers.</summary>
    public static readonly IReadOnlyList<double> RtlSampleRates = [960_000, 1_200_000, 1_920_000, 2_400_000, 2_880_000];

    /// <summary>The rate a radio of this family runs at unless another is chosen.</summary>
    public static double DefaultSampleRate(RadioFamily family) => family switch
    {
        RadioFamily.Rtl => RtlDefaultSampleRate,
        RadioFamily.Pluto => Pluto.PlutoSource.DefaultSampleRate,
        RadioFamily.Lime => LimeSdr.LimeSdrSource.DefaultSampleRate,
        _ => Receiver.DefaultSampleRate,
    };

    /// <summary>The rates that may be chosen for this family; empty: it always runs at its default.</summary>
    public static IReadOnlyList<double> SampleRates(RadioFamily family) =>
        family == RadioFamily.Rtl ? RtlSampleRates : [];

    /// <summary>The rate to run at: the one wanted if this family offers it, otherwise the family's default.</summary>
    public static double RateFor(RadioFamily family, double? wanted) =>
        wanted is { } rate && SampleRates(family).Contains(rate) ? rate : DefaultSampleRate(family);

    /// <summary>The family's name for people: "SDRplay", "RTL-SDR".</summary>
    public static string Name(RadioFamily family) => family switch
    {
        RadioFamily.Rtl => "RTL-SDR",
        RadioFamily.Pluto => "PlutoSDR",
        RadioFamily.Lime => "LimeSDR",
        _ => "SDRplay",
    };

    /// <summary>The family as the helper's command line gives it (--family).</summary>
    public static string ArgName(RadioFamily family) => family switch
    {
        RadioFamily.Rtl => "rtl",
        RadioFamily.Pluto => "pluto",
        RadioFamily.Lime => "lime",
        _ => "sdrplay",
    };

    /// <summary>A --family argument read back; anything unknown is SDRplay, as a helper without the argument is.</summary>
    public static RadioFamily Parse(string? arg) => arg?.ToLowerInvariant() switch
    {
        "rtl" => RadioFamily.Rtl,
        "pluto" => RadioFamily.Pluto,
        "lime" => RadioFamily.Lime,
        _ => RadioFamily.SdrPlay,
    };

    /// <summary>The family a serial number says it is of, for those whose numbers say so (a PlutoSDR's, a LimeSDR's).</summary>
    public static RadioFamily? FromSerial(string? serial) =>
        Pluto.PlutoSource.IsPlutoSerial(serial) ? RadioFamily.Pluto
        : LimeSdr.LimeSdrSource.IsLimeSerial(serial) ? RadioFamily.Lime : null;
}
