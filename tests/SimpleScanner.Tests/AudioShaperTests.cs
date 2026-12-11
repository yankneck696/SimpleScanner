// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Text.Json;
using SimpleScanner.Dsp;

namespace SimpleScanner.Tests;

/// <summary>The leveller brings calls to one loudness without lifting noise; the tone control shapes them.</summary>
public class AudioShaperTests
{
    private const int Rate = ChannelReceiver.AudioRate;

    // A tone at a level (dBFS peak), for some seconds, through a shaper in 10 ms blocks; the peak of its last half second.
    private static double PeakOut(AudioShaper shaper, AudioShaping shaping, double hz, double db, double seconds, bool open = true)
    {
        int n = (int)(seconds * Rate), block = Rate / 100;
        double amp = Math.Pow(10, db / 20), peak = 0;
        var l = new float[block];
        var r = new float[block];
        for (int start = 0; start < n; start += block)
        {
            for (int k = 0; k < block; k++)
                l[k] = r[k] = (float)(amp * Math.Sin(2 * Math.PI * hz * (start + k) / Rate));
            shaper.Process(l, r, open, shaping);
            if (start >= n - Rate / 2)
                for (int k = 0; k < block; k++) peak = Math.Max(peak, Math.Abs(l[k]));
        }
        return 20 * Math.Log10(peak);
    }

    [Fact]
    public void OffLeavesTheSoundAsItIs()
    {
        Assert.Equal(-20, PeakOut(new AudioShaper(), AudioShaping.Off, 1000, -20, 1), 1);
    }

    [Fact]
    public void StrongBringsQuietAndLoudCallsToOneLevel()
    {
        var strong = new AudioShaping(3);
        double quiet = PeakOut(new AudioShaper(), strong, 1000, -30, 3);
        double loud = PeakOut(new AudioShaper(), strong, 1000, -4, 3);
        Assert.InRange(quiet, AudioShaper.TargetDb - 2, AudioShaper.TargetDb + 2);
        Assert.InRange(loud, AudioShaper.TargetDb - 2, AudioShaper.TargetDb + 2);
    }

    [Fact]
    public void LighterSettingsEvenOutLess()
    {
        double Spread(int level) =>
            PeakOut(new AudioShaper(), new AudioShaping(level), 1000, -4, 4) - PeakOut(new AudioShaper(), new AudioShaping(level), 1000, -30, 4);
        double light = Spread(1), medium = Spread(2), strong = Spread(3);
        Assert.True(light > medium && medium > strong, $"spreads {light:F1} {medium:F1} {strong:F1} dB");
        Assert.InRange(light, 16, 18.5);    // -4 dB down by 3 (half of 6); -30 up by only 6 (its most): 26 dB becomes 17
    }

    [Fact]
    public void NoiseAndShutSquelchAreNotLifted()
    {
        var strong = new AudioShaping(3);
        Assert.Equal(-60, PeakOut(new AudioShaper(), strong, 1000, -60, 2), 1);              // below the floor
        Assert.Equal(-30, PeakOut(new AudioShaper(), strong, 1000, -30, 2, open: false), 1); // squelch shut
    }

    [Fact]
    public void TheToneControlLiftsAndCutsItsBands()
    {
        var voice = new AudioShaping(0, -6, 4, 0);
        Assert.InRange(PeakOut(new AudioShaper(), voice, 80, -20, 1), -26.5, -24.5);     // low cut
        Assert.InRange(PeakOut(new AudioShaper(), voice, 2000, -20, 1), -16.5, -15.3);   // mid lift
        var hiss = new AudioShaping(0, 0, 0, -8);
        Assert.InRange(PeakOut(new AudioShaper(), hiss, 9000, -20, 1), -28.5, -27);       // high cut
        Assert.InRange(PeakOut(new AudioShaper(), hiss, 300, -20, 1), -20.5, -19.5);      // the rest left
    }

    [Fact]
    public void ItCrossesToTheRadioHelper()
    {
        var s = new AudioShaping(2, -6, 4, -3);
        var back = JsonSerializer.Deserialize<AudioShaping>(JsonSerializer.Serialize(s, Remote.WireMessage.Json), Remote.WireMessage.Json);
        Assert.Equal(s, back);
        Assert.Equal(new AudioShaping(3, -12, 12, 0), new AudioShaping(9, -40, 40, 0).Checked());
    }
}
