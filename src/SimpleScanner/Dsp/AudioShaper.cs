// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

namespace SimpleScanner.Dsp;

/// <summary>
/// How a radio's calls are made easier to listen to: a leveller that brings each to the same loudness, and a
/// three-band tone control.
/// </summary>
/// <param name="Leveller">0 off, 1 light, 2 medium, 3 strong (see <see cref="AudioShaper"/>).</param>
/// <param name="LowDb">Below about 250 Hz: boom and hum. -12 to 12.</param>
/// <param name="MidDb">Around 2 kHz, where speech is understood. -12 to 12.</param>
/// <param name="HighDb">Above about 3.5 kHz: hiss and sibilance. -12 to 12.</param>
public sealed record AudioShaping(int Leveller = 0, double LowDb = 0, double MidDb = 0, double HighDb = 0)
{
    public const double MaxDb = 12;
    public const double LowHz = 250, MidHz = 2000, MidQ = 0.9, HighHz = 3500;

    public static readonly AudioShaping Off = new();

    public bool IsOff => Leveller == 0 && IsFlat;
    public bool IsFlat => LowDb == 0 && MidDb == 0 && HighDb == 0;

    /// <summary>The same, kept within what can be set.</summary>
    public AudioShaping Checked() => new(Math.Clamp(Leveller, 0, 3),
        Math.Clamp(LowDb, -MaxDb, MaxDb), Math.Clamp(MidDb, -MaxDb, MaxDb), Math.Clamp(HighDb, -MaxDb, MaxDb));
}

/// <summary>
/// One call's sound made even and clear (see <see cref="AudioShaping"/>), at <see cref="ChannelReceiver.AudioRate"/>:
/// the tone control, then the leveller. Its own filters and gain: one per slot, used on the DSP thread only.
///
/// The leveller follows the peaks of the speech and moves the gain towards what brings them to
/// <see cref="TargetDb"/>: down at once when they are louder (a few milliseconds), up slowly when they are quieter,
/// and not at all while the squelch is shut or the sound is below <see cref="FloorDb"/>, so that noise and the gaps
/// between words are not lifted. The stronger it is, the more of the difference it takes away and the more it may lift.
/// </summary>
public sealed class AudioShaper
{
    public const double TargetDb = -10, FloorDb = -50;
    private const double Rate = ChannelReceiver.AudioRate;

    // Per strength (light, medium, strong): share of the difference taken away; most lift; most cut; seconds to rise.
    private static readonly (double Share, double MaxUpDb, double MaxDownDb, double RiseSeconds)[] Strengths =
        [(0, 0, 0, 1), (0.5, 6, 6, 1.5), (0.75, 15, 12, 0.8), (1.0, 24, 18, 0.4)];

    private const double PeakAttack = 0.002, PeakRelease = 0.15, GainFall = 0.01;

    private AudioShaping _built = AudioShaping.Off;
    private Biquad[] _left = [], _right = [];
    private double _peak, _gainDb;

    /// <summary>The leveller's gain now, in dB.</summary>
    public double GainDb => _gainDb;

    /// <summary>Shape a block in place. <paramref name="open"/>: the squelch lets it be heard.</summary>
    public void Process(Span<float> left, Span<float> right, bool open, AudioShaping shaping)
    {
        int n = Math.Min(left.Length, right.Length);
        if (n == 0) return;
        if (!ReferenceEquals(shaping, _built) && shaping != _built) Build(shaping);
        foreach (var f in _left) f.Process(left[..n]);
        foreach (var f in _right) f.Process(right[..n]);
        if (_built.Leveller == 0)
        {
            _gainDb = 0;
            return;
        }
        var (share, maxUp, maxDown, rise) = Strengths[_built.Leveller];
        double peakUp = 1 - Math.Exp(-1 / (PeakAttack * Rate)), peakDown = 1 - Math.Exp(-1 / (PeakRelease * Rate));
        double fall = 1 - Math.Exp(-1 / (GainFall * Rate)), up = 1 - Math.Exp(-1 / (rise * Rate));
        double floor = Math.Pow(10, FloorDb / 20);
        double peak = _peak, gainDb = _gainDb;
        for (int i = 0; i < n; i++)
        {
            double x = Math.Max(Math.Abs(left[i]), Math.Abs(right[i]));
            peak += (x > peak ? peakUp : peakDown) * (x - peak);
            if (open && peak > floor)
            {
                double want = Math.Clamp(share * (TargetDb - 20 * Math.Log10(peak)), -maxDown, maxUp);
                gainDb += (want < gainDb ? fall : up) * (want - gainDb);
            }
            float g = (float)Math.Pow(10, gainDb / 20);
            left[i] *= g;
            right[i] *= g;
        }
        _peak = peak;
        _gainDb = gainDb;
    }

    private void Build(AudioShaping s)
    {
        _built = s;
        _left = Filters(s);
        _right = Filters(s);
        if (s.Leveller == 0) _gainDb = 0;
    }

    private static Biquad[] Filters(AudioShaping s)
    {
        var list = new List<Biquad>(3);
        if (s.LowDb != 0) list.Add(Biquad.LowShelf(Rate, AudioShaping.LowHz, s.LowDb));
        if (s.MidDb != 0) list.Add(Biquad.Peaking(Rate, AudioShaping.MidHz, AudioShaping.MidQ, s.MidDb));
        if (s.HighDb != 0) list.Add(Biquad.HighShelf(Rate, AudioShaping.HighHz, s.HighDb));
        return [.. list];
    }
}
