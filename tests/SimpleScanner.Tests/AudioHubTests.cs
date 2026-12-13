// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using SimpleScanner.Remote;

namespace SimpleScanner.Tests;

/// <summary>The radios' sound gathered in the window for TCI (AudioStreamHub): its 16-bit form at 24 kHz.</summary>
public class AudioHubTests
{
    // A tone at 48 kHz, stereo, on the left only (or the right).
    private static float[] Tone(int frames, bool left, double hz = 1000, double level = 0.5)
    {
        var x = new float[2 * frames];
        for (int k = 0; k < frames; k++)
        {
            float v = (float)(level * Math.Sin(2 * Math.PI * hz * k / 48000));
            x[2 * k + (left ? 0 : 1)] = v;
        }
        return x;
    }

    private static (double Left, double Right) Rms(byte[] pcm, int count)
    {
        double l = 0, r = 0;
        int frames = count / 4;
        for (int k = 0; k < frames; k++)
        {
            short a = (short)(pcm[4 * k] | pcm[4 * k + 1] << 8), b = (short)(pcm[4 * k + 2] | pcm[4 * k + 3] << 8);
            l += a * (double)a;
            r += b * (double)b;
        }
        return (Math.Sqrt(l / Math.Max(1, frames)) / 32768, Math.Sqrt(r / Math.Max(1, frames)) / 32768);
    }

    [Fact]
    public void TheSoundIsHalvedInRateAndKeepsItsSides()
    {
        (float, float)? held = null;
        var bytes = AudioStream.ToPcm(Tone(4801, left: true), ref held);
        Assert.Equal(2400 * 4, bytes.Length);       // 4801 frames: 2400 out, one held over
        Assert.NotNull(held);
        var more = AudioStream.ToPcm(Tone(1, left: true), ref held);
        Assert.Equal(4, more.Length);
        Assert.Null(held);
        var (l, r) = Rms(bytes, bytes.Length);
        Assert.InRange(l, 0.3, 0.4);                // 0.5 peak, a little less after averaging pairs
        Assert.Equal(0, r);
        Assert.Equal(short.MaxValue, AudioStream.ToShort(2f));
    }
}
