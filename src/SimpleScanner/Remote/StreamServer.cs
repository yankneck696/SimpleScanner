// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace SimpleScanner.Remote;

/// <summary>
/// The scanner's sound on the home network, for a phone's or tablet's web browser: a page at http://(this computer):port/
/// with a Play button, and the sound itself at /audio (see <see cref="AudioStream"/>), played by the page with the
/// browser's Web Audio. No password and no encryption: anyone on the network who has the address can listen, so it is
/// off until switched on, and is meant for a home network, not the internet.
/// </summary>
public sealed class StreamServer : IDisposable
{
    public const int DefaultPort = 8765;

    private readonly TcpListener _listener;
    private readonly AudioStreamHub _hub;
    private readonly CancellationTokenSource _stop = new();

    /// <summary>Starts listening on every network of this computer. Throws <see cref="SocketException"/> when the port is taken.</summary>
    public StreamServer(AudioStreamHub hub, int port)
    {
        _hub = hub;
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        new Thread(Accept) { IsBackground = true, Name = "stream server" }.Start();
    }

    public int Port { get; }

    /// <summary>The addresses to open on a phone: one for each network this computer is on.</summary>
    public IReadOnlyList<string> Addresses => [.. LocalAddresses().Select(a => $"http://{a}:{Port}/")];

    internal static IEnumerable<IPAddress> LocalAddresses()
    {
        NetworkInterface[] all;
        try { all = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { yield break; }
        foreach (var nic in all)
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch (NetworkInformationException) { continue; }
            foreach (var u in props.UnicastAddresses)
                if (u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address)
                    && !u.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    yield return u.Address;
        }
    }

    private void Accept()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = _listener.AcceptTcpClient(); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { return; }
            new Thread(() => Serve(client)) { IsBackground = true, Name = "stream listener" }.Start();
        }
    }

    // One request: the page, the sound, or not found.
    private void Serve(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                client.ReceiveTimeout = 5000;
                string? path = RequestPath(stream);
                client.ReceiveTimeout = 0;
                if (path is null) return;
                if (path == "/audio")
                {
                    Write(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nCache-Control: no-store\r\n"
                        + $"X-Sample-Rate: {AudioStream.Rate}\r\nConnection: close\r\n\r\n");
                    using var listener = _hub.Subscribe();
                    while (listener.Take(_stop.Token) is { } block) stream.Write(block);
                    return;
                }
                if (path is "/" or "/index.html")
                {
                    byte[] body = Encoding.UTF8.GetBytes(Page);
                    Write(stream, $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    stream.Write(body);
                    return;
                }
                Write(stream, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
        }
    }

    // The path of a GET request, from its first line; the headers after it are read and passed over. Null for anything else.
    internal static string? RequestPath(Stream stream)
    {
        var head = new StringBuilder();
        int c;
        while (head.Length < 8192 && (c = stream.ReadByte()) >= 0)
        {
            head.Append((char)c);
            int n = head.Length;
            if (n >= 4 && head[n - 4] == '\r' && head[n - 3] == '\n' && head[n - 2] == '\r' && head[n - 1] == '\n') break;
            if (n >= 2 && head[n - 2] == '\n' && head[n - 1] == '\n') break;
        }
        string first = head.ToString().Split('\n')[0].Trim();
        var parts = first.Split(' ');
        if (parts.Length < 2 || parts[0] != "GET") return null;
        string path = parts[1];
        int q = path.IndexOf('?');
        return q >= 0 ? path[..q] : path;
    }

    private static void Write(Stream stream, string text) => stream.Write(Encoding.ASCII.GetBytes(text));

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Stop(); } catch (SocketException) { }
    }

    /// <summary>The page: Play and Stop, the volume, and what is happening. Plays /audio with Web Audio.</summary>
    internal static readonly string Page = """
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>SimpleScanner</title>
        <style>
          body { font-family: system-ui, sans-serif; background: #15181d; color: #e8e8e8; margin: 0; padding: 24px; text-align: center; }
          h1 { font-size: 1.3em; font-weight: 600; margin: 8px 0 24px; }
          button { font-size: 1.4em; padding: 18px 0; width: 100%; max-width: 360px; border: 0; border-radius: 14px; background: #2f7d4f; color: #fff; }
          button.stop { background: #8a3a3a; }
          label { display: block; margin: 28px auto 8px; max-width: 360px; text-align: left; color: #aaa; }
          input[type=range] { width: 100%; max-width: 360px; }
          #state { margin-top: 20px; color: #aaa; min-height: 1.4em; }
          p.note { color: #777; font-size: 0.85em; max-width: 360px; margin: 32px auto 0; }
        </style></head>
        <body>
        <h1>SimpleScanner</h1>
        <button id="go">Play</button>
        <label for="vol">Volume</label>
        <input id="vol" type="range" min="0" max="1.5" step="0.05" value="1">
        <div id="state">Stopped</div>
        <p class="note">Left and right are as the scanner plays them. On an iPhone, turn the ringer switch on (not silent), and keep the screen on.</p>
        <script>
        const RATE = __RATE__;
        let ctx = null, gain = null, ctrl = null, next = 0, playing = false;
        const go = document.getElementById('go'), vol = document.getElementById('vol'), state = document.getElementById('state');
        vol.oninput = () => { if (gain) gain.gain.value = vol.value; };
        go.onclick = () => playing ? stop() : start();
        function stop() {
          playing = false;
          if (ctrl) ctrl.abort();
          if (ctx) ctx.close();
          ctx = null; gain = null; ctrl = null;
          go.textContent = 'Play'; go.className = ''; state.textContent = 'Stopped';
        }
        async function start() {
          ctx = new (window.AudioContext || window.webkitAudioContext)();
          gain = ctx.createGain(); gain.gain.value = vol.value; gain.connect(ctx.destination);
          playing = true; go.textContent = 'Stop'; go.className = 'stop'; state.textContent = 'Connecting...';
          await ctx.resume();
          while (playing) {
            try { await listen(); } catch (e) { }
            if (playing) { state.textContent = 'Connection lost: trying again...'; await new Promise(r => setTimeout(r, 2000)); }
          }
        }
        async function listen() {
          ctrl = new AbortController();
          const res = await fetch('audio', { signal: ctrl.signal, cache: 'no-store' });
          const reader = res.body.getReader();
          let rest = new Uint8Array(0);
          next = 0;
          state.textContent = 'Playing';
          while (playing) {
            const { value, done } = await reader.read();
            if (done) return;
            let buf = value;
            if (rest.length) { buf = new Uint8Array(rest.length + value.length); buf.set(rest); buf.set(value, rest.length); }
            const usable = buf.length - (buf.length % 4);
            rest = buf.slice(usable);
            if (!usable) continue;
            const pcm = new Int16Array(buf.slice(0, usable).buffer);
            const n = pcm.length / 2;
            const ab = ctx.createBuffer(2, n, RATE);
            const L = ab.getChannelData(0), R = ab.getChannelData(1);
            for (let i = 0; i < n; i++) { L[i] = pcm[2 * i] / 32768; R[i] = pcm[2 * i + 1] / 32768; }
            const now = ctx.currentTime;
            if (next < now + 0.02) next = now + 0.25;   // ran dry: a cushion again
            if (next > now + 1.5) continue;             // fallen behind: catch up
            const src = ctx.createBufferSource();
            src.buffer = ab; src.connect(gain); src.start(next);
            next += ab.duration;
          }
        }
        </script>
        </body></html>
        """.Replace("__RATE__", AudioStream.Rate.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
