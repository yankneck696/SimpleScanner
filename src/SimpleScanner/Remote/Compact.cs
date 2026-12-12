// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Buffers.Binary;

namespace SimpleScanner.Remote;

/// <summary>
/// The stream made small for a phone on mobile data: the hub's 16-bit stereo at 24 kHz (768 kbit/s) as one channel at
/// 8 or 12 kHz, 4-bit IMA ADPCM (32 or 48 kbit/s), and nothing but a keep-alive while it is silent (a shut squelch),
/// which is most of the time on a scanner. What is sent is a run of packets:
/// <list type="bullet">
/// <item>'V', samples (uint16), the decoder's predictor (int16) and step index (byte) at the first sample, then the
/// samples, two to a byte, the first in the low four bits (little-endian throughout);</item>
/// <item>'Q', milliseconds of silence (uint16): sent every <see cref="KeepAliveMs"/> while there is nothing to hear.</item>
/// </list>
/// Each voice packet carries its own decoder state, so one lost or joined midway costs only itself.
/// </summary>
public sealed class CompactEncoder
{
    public const byte Voice = (byte)'V', Quiet = (byte)'Q';
    public const int VoiceHeaderBytes = 6, QuietBytes = 3;

    /// <summary>Sound gathered into packets this long: fewer packets, less overhead on a mobile network.</summary>
    public const int PacketMs = 100;

    /// <summary>A packet while silent, so the connection and the page know all is well.</summary>
    public const int KeepAliveMs = 2000;

    /// <summary>Quieter than this (16-bit) is silence: about -60 dB below full scale.</summary>
    public const int SilenceLevel = 33;

    /// <summary>Sound goes on being sent this long after it falls silent, so the ends of words are not cut.</summary>
    public const int HangMs = 300;

    /// <summary>The rates it can send.</summary>
    public static readonly int[] Rates = [8000, 12000];

    private readonly int _every;
    private readonly float[] _taps;
    private readonly float[] _history;
    private int _pos, _phase;
    private readonly short[] _gathered;
    private int _count;
    private int _sinceLoud = int.MaxValue / 2;    // samples (at Rate) since the last loud one
    private Adpcm _state;

    /// <param name="rate">8000 or 12000.</param>
    public CompactEncoder(int rate)
    {
        if (!Rates.Contains(rate)) throw new ArgumentOutOfRangeException(nameof(rate));
        Rate = rate;
        _every = AudioStream.Rate / rate;
        // Low-pass before keeping one sample in two or three: speech up to 3.6 kHz at 8 kHz, 5 kHz at 12 kHz.
        double cutoff = (rate == 8000 ? 3600 : 5000) / (double)AudioStream.Rate;
        _taps = LowPass(47, cutoff);
        _history = new float[_taps.Length];
        _gathered = new short[rate * PacketMs / 1000];
    }

    public int Rate { get; }

    /// <summary>Bits a second while there is sound, the packets' headers included.</summary>
    public int BitsPerSecond => (Rate * 4) + 8 * VoiceHeaderBytes * 1000 / PacketMs;

    /// <summary>
    /// The hub's 16-bit stereo at 24 kHz in; the packets ready (none, one or more, run together) out.
    /// </summary>
    public byte[] Encode(ReadOnlySpan<byte> pcm)
    {
        var output = new MemoryStream();
        int frames = pcm.Length / AudioStream.BytesPerFrame;
        int hang = Rate * HangMs / 1000;
        for (int f = 0; f < frames; f++)
        {
            float l = BinaryPrimitives.ReadInt16LittleEndian(pcm[(4 * f)..]);
            float r = BinaryPrimitives.ReadInt16LittleEndian(pcm[(4 * f + 2)..]);
            _history[_pos] = (l + r) / 2;
            _pos = (_pos + 1) % _history.Length;
            if (++_phase < _every) continue;
            _phase = 0;
            short s = Filter();
            if (Math.Abs((int)s) >= SilenceLevel) _sinceLoud = 0;
            else if (_sinceLoud < int.MaxValue / 2) _sinceLoud++;
            if (_sinceLoud <= hang)
            {
                _quietSamples = 0;
                _gathered[_count++] = s;
                if (_count == _gathered.Length) Flush(output);
            }
            else
            {
                if (_count > 0) Flush(output);      // the last of the sound, now
                // A keep-alive at the start of the silence and every KeepAliveMs of it.
                if (_quietSamples % (Rate / 1000 * KeepAliveMs) == 0)
                    WriteQuiet(output, (int)Math.Min((long)_quietSamples * 1000 / Rate, ushort.MaxValue));
                if (_quietSamples < int.MaxValue / 2) _quietSamples++;
            }
        }
        return output.ToArray();
    }

    private int _quietSamples;      // samples (at Rate) of silence so far

    private short Filter()
    {
        double acc = 0;
        int n = _taps.Length;
        for (int k = 0; k < n; k++) acc += _taps[k] * _history[(_pos + k) % n];
        return (short)Math.Clamp(Math.Round(acc), short.MinValue, short.MaxValue);
    }

    private void Flush(Stream output)
    {
        var packet = new byte[VoiceHeaderBytes + (_count + 1) / 2];
        packet[0] = Voice;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(1), (ushort)_count);
        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(3), (short)_state.Predictor);
        packet[5] = (byte)_state.Index;
        for (int k = 0; k < _count; k++)
        {
            int nibble = _state.Encode(_gathered[k]);
            packet[VoiceHeaderBytes + k / 2] |= (byte)(k % 2 == 0 ? nibble : nibble << 4);
        }
        output.Write(packet);
        _count = 0;
    }

    private static void WriteQuiet(Stream output, int ms)
    {
        Span<byte> q = stackalloc byte[QuietBytes];
        q[0] = Quiet;
        BinaryPrimitives.WriteUInt16LittleEndian(q[1..], (ushort)ms);
        output.Write(q);
    }

    // A windowed-sinc low-pass; cutoff as a fraction of the sample rate. Unity gain at DC.
    internal static float[] LowPass(int n, double cutoff)
    {
        var taps = new double[n];
        double sum = 0, mid = (n - 1) / 2.0;
        for (int k = 0; k < n; k++)
        {
            double x = k - mid;
            double sinc = x == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * x) / (Math.PI * x);
            double window = 0.54 - 0.46 * Math.Cos(2 * Math.PI * k / (n - 1));
            taps[k] = sinc * window;
            sum += taps[k];
        }
        return [.. taps.Select(t => (float)(t / sum))];
    }

    /// <summary>The packets back into sound (for tests; the page has its own): samples at the packets' rate, and the silences seen.</summary>
    public static (List<short> Samples, int QuietPackets) Decode(ReadOnlySpan<byte> packets)
    {
        var samples = new List<short>();
        int quiet = 0, at = 0;
        while (at < packets.Length)
        {
            if (packets[at] == Quiet)
            {
                quiet++;
                at += QuietBytes;
                continue;
            }
            if (packets[at] != Voice) throw new InvalidDataException($"Not a packet at {at}.");
            int n = BinaryPrimitives.ReadUInt16LittleEndian(packets[(at + 1)..]);
            var state = new Adpcm { Predictor = BinaryPrimitives.ReadInt16LittleEndian(packets[(at + 3)..]), Index = packets[at + 5] };
            for (int k = 0; k < n; k++)
            {
                int b = packets[at + VoiceHeaderBytes + k / 2];
                samples.Add(state.Decode(k % 2 == 0 ? b & 0xF : b >> 4));
            }
            at += VoiceHeaderBytes + (n + 1) / 2;
        }
        return (samples, quiet);
    }

    /// <summary>IMA ADPCM: 4 bits a sample.</summary>
    internal struct Adpcm
    {
        public int Predictor;
        public int Index;

        internal static readonly int[] IndexTable = [-1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8];

        internal static readonly int[] StepTable =
        [
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107,
            118, 130, 143, 157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876,
            963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871,
            5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385,
            24623, 27086, 29794, 32767,
        ];

        public int Encode(short sample)
        {
            int step = StepTable[Index];
            int diff = sample - Predictor;
            int nibble = 0;
            if (diff < 0)
            {
                nibble = 8;
                diff = -diff;
            }
            if (diff >= step) { nibble |= 4; diff -= step; }
            if (diff >= step >> 1) { nibble |= 2; diff -= step >> 1; }
            if (diff >= step >> 2) nibble |= 1;
            Decode(nibble);     // move as the decoder will
            return nibble;
        }

        public short Decode(int nibble)
        {
            int step = StepTable[Index];
            int diff = step >> 3;
            if ((nibble & 4) != 0) diff += step;
            if ((nibble & 2) != 0) diff += step >> 1;
            if ((nibble & 1) != 0) diff += step >> 2;
            Predictor = Math.Clamp((nibble & 8) != 0 ? Predictor - diff : Predictor + diff, short.MinValue, short.MaxValue);
            Index = Math.Clamp(Index + IndexTable[nibble], 0, StepTable.Length - 1);
            return (short)Predictor;
        }
    }
}
