// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Net.Http;
using SimpleScanner.Remote;

namespace SimpleScanner.Tests;

/// <summary>The stream to the home network: a helper's sound to the window's hub, mixed, and out of the web server.</summary>
public class StreamTests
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

    [Fact]
    public void ARequestsPathIsRead()
    {
        Assert.Equal("/audio", StreamServer.RequestPath(new MemoryStream("GET /audio?x=1 HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray())));
        Assert.Equal("/", StreamServer.RequestPath(new MemoryStream("GET / HTTP/1.1\r\n\r\n"u8.ToArray())));
        Assert.Null(StreamServer.RequestPath(new MemoryStream("POST / HTTP/1.1\r\n\r\n"u8.ToArray())));
        Assert.Null(StreamServer.RequestPath(new MemoryStream([])));
    }

    [Fact]
    public async Task TwoRadiosAreHeardTogetherOnThePhonesStream()
    {
        using var hub = new AudioStreamHub();
        using var server = new StreamServer(hub, 0);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        string page = await http.GetStringAsync($"http://127.0.0.1:{server.Port}/");
        Assert.Contains("Play", page);
        Assert.Contains($"RATE = {AudioStream.Rate}", page);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync($"http://127.0.0.1:{server.Port}/nothing")).StatusCode);

        // Two helpers: police on the left, fire on the right, sent in real time.
        using var left = new AudioSender(hub.Port);
        using var right = new AudioSender(hub.Port);
        using var stop = new CancellationTokenSource();
        var feed = Task.Run(async () =>
        {
            var l = Tone(960, left: true, hz: 700);
            var r = Tone(960, left: false, hz: 1100, level: 0.25);
            while (!stop.IsCancellationRequested)
            {
                left.Give(l);
                right.Give(r);
                await Task.Delay(20);
            }
        });
        Assert.True(SpinWait.SpinUntil(() => hub.Radios == 2, 3000), $"the helpers did not connect: {hub.Radios}");

        using var response = await http.GetAsync($"http://127.0.0.1:{server.Port}/audio", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(AudioStream.Rate.ToString(), response.Headers.GetValues("X-Sample-Rate").Single());
        await using var body = await response.Content.ReadAsStreamAsync();
        Assert.True(SpinWait.SpinUntil(() => hub.Listeners == 1, 3000));
        var heard = new byte[AudioStream.Rate * 4];      // a second
        int got = 0;
        var until = DateTime.UtcNow.AddSeconds(5);
        while (got < heard.Length && DateTime.UtcNow < until) got += await body.ReadAsync(heard.AsMemory(got));
        stop.Cancel();
        await feed;
        Assert.True(got >= heard.Length / 2, $"too little came: {got} bytes");
        // The second half, once both are flowing: the left tone at 0.5, the right at 0.25 (each ~0.7 of that as RMS).
        var tail = heard.AsSpan(got / 2, got / 2 - got / 2 % 4).ToArray();
        var (lrms, rrms) = Rms(tail, tail.Length);
        Assert.InRange(lrms, 0.2, 0.4);
        Assert.InRange(rrms, 0.1, 0.2);
    }
}
