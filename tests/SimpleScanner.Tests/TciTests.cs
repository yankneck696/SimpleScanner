// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using SimpleScanner.Remote;

namespace SimpleScanner.Tests;

/// <summary>The TCI server: a WebSocket client sees the radios, tunes them, and takes one radio's sound.</summary>
public class TciTests
{
    private sealed class FakeRadios : ITciRadios
    {
        public volatile TciRadio[] Now =
        [
            new(154_000_000, "nfm", -80, 7),
            new(460_025_000, "nfm", -95, 8),
        ];
        public readonly List<string> Done = [];

        public IReadOnlyList<TciRadio> Radios => Now;

        public void Tune(int trx, double hz)
        {
            lock (Done) Done.Add($"tune {trx} {hz}");
        }

        public void SetModulation(int trx, string modulation)
        {
            lock (Done) Done.Add($"mode {trx} {modulation}");
        }

        public void SetSquelchOn(int trx, bool on)
        {
            lock (Done) Done.Add($"squelch {trx} {on}");
        }

        public void SetSquelchDb(int trx, double db)
        {
            lock (Done) Done.Add($"squelch level {trx} {db}");
        }

        public void SetVolumeDb(int trx, double db)
        {
            lock (Done) Done.Add($"volume {trx} {db}");
        }

        public void SetMuted(int trx, bool muted)
        {
            lock (Done) Done.Add($"mute {trx} {muted}");
        }

        public void SetWidth(int trx, double hz)
        {
            lock (Done) Done.Add($"width {trx} {hz}");
        }
    }

    private static async Task<ClientWebSocket> Connect(int port)
    {
        var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), new CancellationTokenSource(5000).Token);
        return ws;
    }

    private static Task Send(ClientWebSocket ws, string text) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    // Text from the server until it contains what is wanted (binary frames skipped); all of it.
    private static async Task<string> TextUntil(ClientWebSocket ws, string wanted, int ms = 5000)
    {
        var all = new StringBuilder();
        var buffer = new byte[65536];
        using var cancel = new CancellationTokenSource(ms);
        while (!all.ToString().Contains(wanted, StringComparison.Ordinal))
        {
            var r = await ws.ReceiveAsync(buffer, cancel.Token);
            if (r.MessageType == WebSocketMessageType.Text) all.Append(Encoding.UTF8.GetString(buffer, 0, r.Count));
        }
        return all.ToString();
    }

    [Fact]
    public async Task AClientIsToldTheRadiosAndCanTuneThem()
    {
        var radios = new FakeRadios();
        using var server = new TciServer(radios, hub: null, port: 0);
        using var ws = await Connect(server.Port);
        string hello = await TextUntil(ws, "ready;");
        Assert.Contains("protocol:SimpleScanner,1.5;", hello);
        Assert.Contains("receive_only:true;", hello);
        Assert.Contains("trx_count:2;", hello);
        Assert.Contains("modulations_list:am,nfm,wfm;", hello);
        Assert.Contains("vfo:0,0,154000000;", hello);
        Assert.Contains("vfo:1,0,460025000;", hello);
        Assert.Contains("modulation:1,nfm;", hello);
        Assert.True(hello.IndexOf("start;", StringComparison.Ordinal) < hello.IndexOf("ready;", StringComparison.Ordinal));

        await Send(ws, "VFO:1,0,462562500;");
        Assert.Contains("vfo:1,0,462562500;", await TextUntil(ws, "vfo:1,0,462562500;"));
        await Send(ws, "modulation:0,usb;");
        Assert.Contains("modulation:0,nfm;", await TextUntil(ws, "modulation:0,"));
        await Send(ws, "modulation:0,AM;trx:0,true;rx_smeter:0,0;");
        string answers = await TextUntil(ws, "rx_smeter:0,0,");
        Assert.Contains("modulation:0,am;", answers);
        Assert.Contains("trx:0,false;", answers);
        Assert.Contains("rx_smeter:0,0,-80;", answers);
        await Send(ws, "vfo:5,0,1000000;vfo:0,0,1;");      // no such receiver; below the lowest
        Assert.Contains("vfo:0,0,100000;", await TextUntil(ws, "vfo:0,0,100000;"));
        lock (radios.Done)
            Assert.Equal(["tune 1 462562500", "mode 0 am", "tune 0 100000"], radios.Done);
    }

    [Fact]
    public async Task SquelchVolumeMuteWidthAndMetersCanBeUsed()
    {
        var radios = new FakeRadios();
        using var server = new TciServer(radios, hub: null, port: 0);
        using var ws = await Connect(server.Port);
        string hello = await TextUntil(ws, "ready;");
        Assert.Contains("sql_enable:0,false;", hello);
        Assert.Contains("rx_filter_band:0,-6250,6250;", hello);
        await Send(ws, "sql_enable:0,true;sql_level:1,-200;rx_volume:0,0,-12;volume:-80;rx_mute:1,true;mute:false;rx_filter_band:0,-12500,12500;");
        string answers = await TextUntil(ws, "rx_filter_band:0,");
        Assert.Contains("sql_enable:0,true;", answers);
        Assert.Contains("sql_level:1,-140;", answers);
        Assert.Contains("rx_volume:0,0,-12;", answers);
        Assert.Contains("volume:-60;", answers);
        Assert.Contains("rx_mute:1,true;", answers);
        Assert.Contains("mute:false;", answers);
        lock (radios.Done)
            Assert.Equal(["squelch 0 True", "squelch level 1 -140", "volume 0 -12", "volume 0 -60", "volume 1 -60",
                "mute 1 True", "mute 0 False", "mute 1 False", "width 0 25000"], radios.Done);
        await Send(ws, "rx_sensors_enable:true,100;");
        string meters = await TextUntil(ws, "rx_channel_sensors:1,0,-95;", 3000);
        Assert.Contains("rx_channel_sensors:0,0,-80;", meters);
    }

    [Fact]
    public async Task ItCanSayItIsThetisAndLeaveTheStateOut()
    {
        var radios = new FakeRadios();
        var log = new List<string>();
        var options = new TciOptions(System.Net.IPAddress.Loopback, 0, "Thetis", SendState: false, NotifyMs: 50,
            Log: line => { lock (log) log.Add(line); });
        using var server = new TciServer(radios, hub: null, options);
        using var ws = await Connect(server.Port);
        string hello = await TextUntil(ws, "ready;");
        Assert.Contains("protocol:Thetis,2.0;", hello);
        Assert.Contains("device:Thetis;", hello);
        Assert.DoesNotContain("vfo:", hello);
        await Send(ws, "audio_stream_samples:5000;");
        Assert.Contains("audio_stream_samples:2048;", await TextUntil(ws, "audio_stream_samples:"));
        lock (log)
        {
            Assert.Contains(log, l => l.Contains("connected"));
            Assert.Contains(log, l => l.Contains("> audio_stream_samples:5000;"));
        }
    }

    [Fact]
    public async Task ChangesInTheWindowAreSentToClients()
    {
        var radios = new FakeRadios();
        using var server = new TciServer(radios, hub: null, port: 0);
        using var ws = await Connect(server.Port);
        await TextUntil(ws, "ready;");
        radios.Now = [radios.Now[0] with { Hz = 155_250_000, Modulation = "am", SquelchOn = true, SquelchDb = -100 }, radios.Now[1]];
        string said = await TextUntil(ws, "sql_level:0,-100;", 3000);
        Assert.Contains("modulation:0,am;", said);
        Assert.Contains("sql_enable:0,true;", said);
        Assert.Contains("vfo:0,0,155250000;", said);
        Assert.Contains("dds:0,155250000;", said);
    }

    [Fact]
    public async Task ARadiosSoundComesAloneAtTheRateAsked()
    {
        using var hub = new AudioStreamHub();
        var radios = new FakeRadios();
        using var server = new TciServer(radios, hub, port: 0);
        // Radio 0 (tag 7) plays a tone; radio 1 (tag 8) a louder one, which must not be heard on 0.
        using var first = new AudioSender(hub.Port, 7);
        using var second = new AudioSender(hub.Port, 8);
        using var playing = new CancellationTokenSource();
        var feed = Task.Run(async () =>
        {
            int n = 0;
            while (!playing.IsCancellationRequested)
            {
                var a = new float[2 * 960];
                var b = new float[2 * 960];
                for (int k = 0; k < 960; k++, n++)
                {
                    a[2 * k] = a[2 * k + 1] = (float)(0.3 * Math.Sin(2 * Math.PI * 1000 * n / 48000));
                    b[2 * k] = b[2 * k + 1] = (float)(0.9 * Math.Sin(2 * Math.PI * 300 * n / 48000));
                }
                first.Give(a);
                second.Give(b);
                await Task.Delay(20);
            }
        });
        using var ws = await Connect(server.Port);
        await TextUntil(ws, "ready;");
        await Send(ws, "audio_samplerate:48000;audio_stream_channels:2;audio_start:0;");
        var buffer = new byte[1 << 20];
        var samples = new List<float>();
        using var cancel = new CancellationTokenSource(15000);
        int frames = 0, after = 0;
        bool heard = false;
        while (samples.Count < 48000)      // half a second of stereo
        {
            var r = await ws.ReceiveAsync(buffer.AsMemory(), cancel.Token);
            int count = r.Count;
            while (!r.EndOfMessage)
            {
                r = await ws.ReceiveAsync(buffer.AsMemory(count), cancel.Token);
                count += r.Count;
            }
            if (r.MessageType != WebSocketMessageType.Binary) continue;
            var head = buffer.AsSpan(0, 64);
            Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(head));                // receiver 0
            Assert.Equal(48000u, BinaryPrimitives.ReadUInt32LittleEndian(head[4..]));       // rate
            Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(head[8..]));           // float32
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(head[20..]);
            Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(head[24..]));          // received sound
            Assert.Equal(64 + 4 * (int)length, count);
            Assert.Equal(2048u, length);                                                   // TCI's frame at 48 kHz
            Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(head[28..]));          // channels
            Assert.Equal((uint)frames, BinaryPrimitives.ReadUInt32LittleEndian(head[32..])); // counter
            frames++;
            // Past the start, while the sound gathers: from the first frame with the tone in it (on a busy machine
            // the radios' sound can take a while to begin), and the one after.
            if (!heard)
            {
                float peak = 0;
                for (int k = 0; k < length; k++) peak = Math.Max(peak, Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(buffer.AsSpan(64 + 4 * k))));
                heard = peak > 0.1f;
                continue;
            }
            if (++after <= 1) continue;
            for (int k = 0; k < length; k++) samples.Add(BinaryPrimitives.ReadSingleLittleEndian(buffer.AsSpan(64 + 4 * k)));
        }
        playing.Cancel();
        await feed;
        double rms = Math.Sqrt(samples.Average(x => (double)x * x));
        Assert.InRange(rms, 0.15, 0.26);        // 0.3 / √2 = 0.21: the 0.9 tone of the other radio is not in it
        Assert.True(samples.Max() < 0.35);
    }

    [Fact]
    public void TheSoundIsConvertedToTheClientsRateAndChannels()
    {
        var pcm = new byte[480 * 4];
        for (int f = 0; f < 480; f++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(4 * f), 16384);       // left 0.5
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(4 * f + 2), -16384);   // right -0.5
        }
        Assert.Equal(2 * 960, new TciResampler().Convert(pcm, 48000, 2).Length);
        var eight = new TciResampler().Convert(pcm, 8000, 2);
        Assert.Equal(2 * 160, eight.Length);
        Assert.Equal(0.5f, eight[0], 3);
        Assert.Equal(-0.5f, eight[1], 3);
        var mono = new TciResampler().Convert(pcm, 12000, 1);
        Assert.Equal(240, mono.Length);
        Assert.Equal(0f, mono[0], 3);
        Assert.Equal(1024, TciAudio.DefaultSamples(24000));
        Assert.Equal(256, TciAudio.DefaultSamples(8000));
        var frame = TciAudio.Frame(1, 24000, "int16", [0.5f, -0.5f]);
        Assert.Equal(68, frame.Length);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(8)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(20)));
        Assert.InRange(BinaryPrimitives.ReadInt16LittleEndian(frame.AsSpan(64)), (short)16382, (short)16384);
    }

    [Fact]
    public void MessagesAreSplitAndModesMapped()
    {
        var parsed = TciServer.Parse("VFO:0,0,145500000; audio_start:1;start;").ToList();
        Assert.Equal(3, parsed.Count);
        Assert.Equal("vfo", parsed[0].Name);
        Assert.Equal(["0", "0", "145500000"], parsed[0].Args);
        Assert.Equal("start", parsed[2].Name);
        Assert.Empty(parsed[2].Args);
        Assert.Equal("am", TciServer.ModulationFor("SAM"));
        Assert.Equal("nfm", TciServer.ModulationFor("nfm"));
        Assert.Null(TciServer.ModulationFor("digu"));
    }
}
