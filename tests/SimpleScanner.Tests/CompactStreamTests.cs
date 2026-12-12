// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Net.Http;
using SimpleScanner.Remote;

namespace SimpleScanner.Tests;

/// <summary>The small stream for mobile data (CompactEncoder) and the radios' displays for the phone (/status).</summary>
public class CompactStreamTests
{
    // The hub's 16-bit stereo at 24 kHz: two tones for a second, a second of silence, the tones again.
    private static byte[] SoundGapSound(out int frames)
    {
        int fs = AudioStream.Rate;
        frames = 3 * fs;
        var pcm = new byte[frames * 4];
        for (int k = 0; k < frames; k++)
        {
            bool loud = k < fs || k >= 2 * fs;
            short v = loud ? (short)(8000 * Math.Sin(2 * Math.PI * 700 * k / fs) + 4000 * Math.Sin(2 * Math.PI * 1900 * k / fs)) : (short)0;
            BitConverter.GetBytes(v).CopyTo(pcm, 4 * k);
            BitConverter.GetBytes(v).CopyTo(pcm, 4 * k + 2);
        }
        return pcm;
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(12000)]
    public void SpeechComesBackCloseAndSilenceCostsAlmostNothing(int rate)
    {
        var encoder = new CompactEncoder(rate);
        var pcm = SoundGapSound(out _);
        var sent = new MemoryStream();
        for (int at = 0; at < pcm.Length; at += 480 * 4)       // 20 ms at a time, as the hub gives it
            sent.Write(encoder.Encode(pcm.AsSpan(at, Math.Min(480 * 4, pcm.Length - at))));
        var bytes = sent.ToArray();

        // Under a twentieth of the full stream (16-bit stereo at 24 kHz).
        Assert.True(bytes.Length < pcm.Length / 20, $"{bytes.Length} bytes of {pcm.Length}");
        var (samples, quiet) = CompactEncoder.Decode(bytes);
        Assert.True(quiet >= 1, "no keep-alive in the silence");
        // Two seconds of sound and the hang after the first, less what is still gathering at the end.
        Assert.InRange(samples.Count, 2 * rate, 2 * rate + rate * CompactEncoder.HangMs / 1000);

        // The first second against the tones at the output rate: within a few samples of the filter's delay.
        int every = AudioStream.Rate / rate;
        double best = double.MinValue;
        for (int lag = 0; lag < 40; lag++)
        {
            double s = 0, e = 0;
            for (int k = 200; k < rate - 200; k++)
            {
                double want = 8000 * Math.Sin(2 * Math.PI * 700 * k * every / AudioStream.Rate) + 4000 * Math.Sin(2 * Math.PI * 1900 * k * every / AudioStream.Rate);
                double d = want - samples[k + lag];
                s += want * want;
                e += d * d;
            }
            best = Math.Max(best, 10 * Math.Log10(s / e));
        }
        Assert.True(best > 18, $"signal to noise {best:0.0} dB");
    }

    [Fact]
    public void SilenceAloneSendsOnlyKeepAlives()
    {
        var encoder = new CompactEncoder(8000);
        var bytes = encoder.Encode(new byte[AudioStream.Rate * 4 * 5]);   // five seconds of nothing
        var (samples, quiet) = CompactEncoder.Decode(bytes);
        Assert.Empty(samples);
        Assert.Equal(3, quiet);                 // at 0, 2 and 4 s
        Assert.Equal(3 * CompactEncoder.QuietBytes, bytes.Length);
    }

    [Fact]
    public void TheQueryChoosesTheStream()
    {
        Assert.Equal(12000, StreamServer.CompactRate("q=saver"));
        Assert.Equal(8000, StreamServer.CompactRate("x=1&q=smallest"));
        Assert.Null(StreamServer.CompactRate("q=full"));
        Assert.Null(StreamServer.CompactRate(""));
        var (path, query) = StreamServer.RequestTarget(new MemoryStream("GET /audio?q=saver HTTP/1.1\r\n\r\n"u8.ToArray()));
        Assert.Equal("/audio", path);
        Assert.Equal("q=saver", query);
    }

    [Fact]
    public async Task ThePhoneGetsTheDisplaysAndTheSmallStream()
    {
        using var hub = new AudioStreamHub();
        var radios = new[]
        {
            new StreamRadio("RSPdx", true, 154_430_000, "NFM", "Fire Dispatch", "County Fire", "Fire Dispatch", "", -72, true, false, "Scanning", ""),
        };
        using var server = new StreamServer(hub, 0, () => radios);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        string json = await http.GetStringAsync($"http://127.0.0.1:{server.Port}/status");
        Assert.Contains("\"channel\":\"Fire Dispatch\"", json);
        Assert.Contains("\"hz\":154430000", json);
        Assert.Contains("\"activity\":\"Scanning\"", json);

        using var sender = new AudioSender(hub.Port);
        using var stop = new CancellationTokenSource();
        var feed = Task.Run(async () =>
        {
            var block = new float[2 * 960];
            for (int k = 0; k < 960; k++) block[2 * k] = block[2 * k + 1] = (float)(0.3 * Math.Sin(2 * Math.PI * 800 * k / 48000));
            while (!stop.IsCancellationRequested)
            {
                sender.Give(block);
                await Task.Delay(20);
            }
        });
        Assert.True(SpinWait.SpinUntil(() => hub.Radios == 1, 5000), "the helper did not connect");
        using var response = await http.GetAsync($"http://127.0.0.1:{server.Port}/audio?q=saver", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("12000", response.Headers.GetValues("X-Sample-Rate").Single());
        Assert.Equal("ima-adpcm", response.Headers.GetValues("X-Format").Single());
        await using var body = await response.Content.ReadAsStreamAsync();
        // Half a second of sound (whole packets), or give up after ten seconds on a busy machine.
        var got = new MemoryStream();
        var buffer = new byte[8192];
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var samples = new List<short>();
        try
        {
            int n;
            while (samples.Count < 6000 && (n = await body.ReadAsync(buffer, time.Token)) > 0)
            {
                got.Write(buffer, 0, n);
                try { samples = CompactEncoder.Decode(got.ToArray()).Samples; }
                catch (IndexOutOfRangeException) { }        // a packet still arriving
                catch (ArgumentOutOfRangeException) { }
            }
        }
        catch (OperationCanceledException) { }
        stop.Cancel();
        await feed;
        Assert.True(samples.Count >= 6000, $"only {samples.Count} samples in 10 s");
        // 4 bits a sample and small headers: an eighth of the full stream's 16-bit stereo at twice the rate.
        Assert.True(got.Length < samples.Count * 0.6 + 64, $"{got.Length} bytes for {samples.Count} samples");
    }
}
