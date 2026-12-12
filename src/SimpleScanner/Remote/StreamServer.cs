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
/// <summary>One radio as the phone page (and the Android app) shows it: what its display shows, read once a tick.</summary>
/// <param name="Name">The radio's name among several.</param>
/// <param name="On">Receiving.</param>
/// <param name="Hz">Where it is tuned (in trunk mode, the call's or control channel's frequency).</param>
/// <param name="Mode">AM, NFM or WFM, or the digital mode heard.</param>
/// <param name="Channel">The stored channel's or talkgroup's name.</param>
/// <param name="Detail">Whose it is: agency and description, or the trunked call.</param>
/// <param name="Info">Tag, tone, station class and the rest.</param>
/// <param name="Digital">The digital signal's numbers: NAC, talkgroup, radio ID, callsigns.</param>
/// <param name="LevelDb">The signal's level.</param>
/// <param name="Open">The squelch is open: something is heard.</param>
/// <param name="Encrypted">An encrypted call: silent.</param>
/// <param name="Activity">Scanning, Searching, Trunking or Holding.</param>
/// <param name="Status">The line under the controls: what is going on or what went wrong.</param>
public sealed record StreamRadio(string Name, bool On, double Hz, string Mode, string Channel, string Detail, string Info,
    string Digital, double LevelDb, bool Open, bool Encrypted, string Activity, string Status);

public sealed class StreamServer : IDisposable
{
    public const int DefaultPort = 8765;

    private readonly TcpListener _listener;
    private readonly AudioStreamHub _hub;
    private readonly Func<IReadOnlyList<StreamRadio>>? _radios;
    private readonly CancellationTokenSource _stop = new();

    private static readonly System.Text.Json.JsonSerializerOptions StatusJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>Starts listening on every network of this computer. Throws <see cref="SocketException"/> when the port is taken.</summary>
    /// <param name="radios">What each radio's display shows, for /status; null for none.</param>
    public StreamServer(AudioStreamHub hub, int port, Func<IReadOnlyList<StreamRadio>>? radios = null)
    {
        _hub = hub;
        _radios = radios;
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
                var (path, query) = RequestTarget(stream);
                client.ReceiveTimeout = 0;
                if (path is null) return;
                if (path == "/audio" && CompactRate(query) is int rate)
                {
                    // Small, for mobile data: see CompactEncoder.
                    Write(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nCache-Control: no-store\r\n"
                        + $"X-Sample-Rate: {rate}\r\nX-Format: ima-adpcm\r\nConnection: close\r\n\r\n");
                    var encoder = new CompactEncoder(rate);
                    using var compact = _hub.Subscribe();
                    while (compact.Take(_stop.Token) is { } block)
                    {
                        var packets = encoder.Encode(block);
                        if (packets.Length > 0) stream.Write(packets);
                    }
                    return;
                }
                if (path == "/audio")
                {
                    Write(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nCache-Control: no-store\r\n"
                        + $"X-Sample-Rate: {AudioStream.Rate}\r\nConnection: close\r\n\r\n");
                    using var listener = _hub.Subscribe();
                    while (listener.Take(_stop.Token) is { } block) stream.Write(block);
                    return;
                }
                if (path == "/status")
                {
                    // What the radios' displays show, as JSON: polled by the page and the Android app.
                    byte[] json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                        new { radios = _radios?.Invoke() ?? [] }, StatusJson);
                    Write(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nCache-Control: no-store\r\n"
                        + $"Access-Control-Allow-Origin: *\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n");
                    stream.Write(json);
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

    /// <summary>The rate of the small stream a request's query asks for (q=saver: 12 kHz, q=smallest: 8 kHz); null for the full one.</summary>
    internal static int? CompactRate(string query)
    {
        foreach (var part in query.Split('&'))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0] == "q")
                return kv[1] switch { "saver" => 12000, "smallest" => 8000, _ => null };
        }
        return null;
    }

    // The path of a GET request, from its first line; the headers after it are read and passed over. Null for anything else.
    internal static string? RequestPath(Stream stream) => RequestTarget(stream).Path;

    // The path and the query (without the ?) of a GET request.
    internal static (string? Path, string Query) RequestTarget(Stream stream)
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
        if (parts.Length < 2 || parts[0] != "GET") return (null, "");
        string path = parts[1];
        int q = path.IndexOf('?');
        return q >= 0 ? (path[..q], path[(q + 1)..]) : (path, "");
    }

    private static void Write(Stream stream, string text) => stream.Write(Encoding.ASCII.GetBytes(text));

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Stop(); } catch (SocketException) { }
    }

    /// <summary>The page: Play and Stop, the quality, the volume, and what is happening. Plays /audio with Web Audio.</summary>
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
          input[type=range], select { width: 100%; max-width: 360px; }
          select { font-size: 1em; padding: 10px; border-radius: 10px; background: #23272e; color: #e8e8e8; border: 1px solid #3a3f47; }
          #state, #used { margin-top: 20px; color: #aaa; min-height: 1.4em; }
          #used { margin-top: 6px; font-size: 0.9em; }
          .radio { background: #0d1a12; border: 1px solid #24352a; border-radius: 12px; padding: 12px 14px; margin: 0 auto 14px; max-width: 360px; text-align: left; }
          .radio.open { border-color: #3fae6a; }
          .top { display: flex; justify-content: space-between; color: #8fa89a; font-size: 0.85em; }
          .hz { font-family: ui-monospace, monospace; font-size: 1.9em; color: #9fffc0; margin: 2px 0; }
          .ch { font-size: 1.15em; font-weight: 600; color: #e8fff0; min-height: 1.2em; }
          .sub { color: #a9c2b3; font-size: 0.9em; min-height: 1.1em; }
          .dig { color: #ffd58a; font-size: 0.9em; }
          .enc { color: #ff8a8a; }
          .bar { height: 6px; background: #1d2a22; border-radius: 3px; margin-top: 8px; overflow: hidden; }
          .bar > div { height: 100%; background: #3fae6a; }
          p.note { color: #777; font-size: 0.85em; max-width: 360px; margin: 32px auto 0; }
        </style></head>
        <body>
        <h1>SimpleScanner</h1>
        <div id="radios"></div>
        <button id="go">Play</button>
        <label for="q">Quality</label>
        <select id="q">
          <option value="saver">Data saver: about 22 MB an hour of talk (mobile data)</option>
          <option value="smallest">Smallest: about 15 MB an hour of talk</option>
          <option value="full">Full: stereo, about 350 MB an hour (Wi-Fi)</option>
        </select>
        <label for="vol">Volume</label>
        <input id="vol" type="range" min="0" max="1.5" step="0.05" value="1">
        <div id="state">Stopped</div>
        <div id="used"></div>
        <p class="note">Data saver and Smallest are one channel, and send almost nothing while the squelch is shut. Full keeps left and right as the scanner plays them. On an iPhone, turn the ringer switch on (not silent), and keep the screen on.</p>
        <script>
        const RATE = __RATE__;
        const STEPS = [7,8,9,10,11,12,13,14,16,17,19,21,23,25,28,31,34,37,41,45,50,55,60,66,73,80,88,97,107,118,130,143,157,173,190,209,230,253,279,307,337,371,408,449,494,544,598,658,724,796,876,963,1060,1166,1282,1411,1552,1707,1878,2066,2272,2499,2749,3024,3327,3660,4026,4428,4871,5358,5894,6484,7132,7845,8630,9493,10442,11487,12635,13899,15289,16818,18500,20350,22385,24623,27086,29794,32767];
        const INDEX = [-1,-1,-1,-1,2,4,6,8,-1,-1,-1,-1,2,4,6,8];
        let ctx = null, gain = null, ctrl = null, next = 0, playing = false, used = 0;
        const go = document.getElementById('go'), vol = document.getElementById('vol'), state = document.getElementById('state');
        const sel = document.getElementById('q'), usedText = document.getElementById('used');
        try { const kept = localStorage.getItem('quality'); if (kept) sel.value = kept; } catch (e) { }
        // What the radios' displays show, once a second while the page is in view.
        const radiosDiv = document.getElementById('radios');
        function esc(t) { return String(t || '').replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]); }
        function mhz(hz) { return (hz / 1e6).toFixed(4) + ' MHz'; }
        async function status() {
          if (document.hidden) return;
          try {
            const r = await fetch('status', { cache: 'no-store' });
            const s = await r.json();
            radiosDiv.innerHTML = s.radios.map(x => {
              const pct = Math.max(0, Math.min(100, (x.levelDb + 130) / 90 * 100));
              return '<div class="radio' + (x.open ? ' open' : '') + '">'
                + '<div class="top"><span>' + esc(x.name) + '</span><span>' + esc(x.on ? x.activity || x.mode : 'Off') + '</span></div>'
                + '<div class="hz">' + (x.on ? mhz(x.hz) : '—') + '</div>'
                + '<div class="ch">' + esc(x.channel) + '</div>'
                + '<div class="sub">' + esc(x.detail) + '</div>'
                + (x.info ? '<div class="sub">' + esc(x.info) + '</div>' : '')
                + (x.digital ? '<div class="dig' + (x.encrypted ? ' enc' : '') + '">' + esc(x.digital) + (x.encrypted ? ' (encrypted)' : '') + '</div>' : '')
                + '<div class="top" style="margin-top:6px"><span>' + esc(x.mode) + '</span><span>' + Math.round(x.levelDb) + ' dB</span></div>'
                + '<div class="bar"><div style="width:' + pct + '%"></div></div>'
                + (x.status ? '<div class="sub" style="margin-top:6px">' + esc(x.status) + '</div>' : '')
                + '</div>';
            }).join('');
          } catch (e) { }
        }
        status(); setInterval(status, 1000);
        vol.oninput = () => { if (gain) gain.gain.value = vol.value; };
        go.onclick = () => playing ? stop() : start();
        sel.onchange = () => {
          try { localStorage.setItem('quality', sel.value); } catch (e) { }
          if (ctrl) ctrl.abort();             // the loop connects again at the new quality
        };
        function count(n) {
          used += n;
          usedText.textContent = 'Data used: ' + (used < 1e6 ? Math.round(used / 1e3) + ' kB' : (used / 1e6).toFixed(1) + ' MB');
        }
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
            let quality = sel.value;
            try { await listen(quality); } catch (e) { }
            if (playing && quality === sel.value) { state.textContent = 'Connection lost: trying again...'; await new Promise(r => setTimeout(r, 2000)); }
          }
        }
        // Plays one buffer at the end of what is queued; a cushion when it ran dry, dropped when far behind.
        function play(ab, cushion) {
          const now = ctx.currentTime;
          if (next < now + 0.02) next = now + cushion;
          if (next > now + 1.5) return;
          const src = ctx.createBufferSource();
          src.buffer = ab; src.connect(gain); src.start(next);
          next += ab.duration;
        }
        async function listen(quality) {
          ctrl = new AbortController();
          const res = await fetch(quality === 'full' ? 'audio' : 'audio?q=' + quality, { signal: ctrl.signal, cache: 'no-store' });
          const reader = res.body.getReader();
          next = 0;
          state.textContent = 'Playing';
          if (quality === 'full') return full(reader);
          return compact(reader, parseInt(res.headers.get('X-Sample-Rate') || '12000', 10));
        }
        async function full(reader) {
          let rest = new Uint8Array(0);
          while (playing) {
            const { value, done } = await reader.read();
            if (done) return;
            count(value.length);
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
            play(ab, 0.25);
          }
        }
        // Packets of IMA ADPCM ('V') and silence ('Q'), made into sound at RATE (some phones will not play 8 kHz).
        async function compact(reader, rate) {
          const up = Math.round(RATE / rate);
          let buf = new Uint8Array(0), last = 0;
          while (playing) {
            const { value, done } = await reader.read();
            if (done) return;
            count(value.length);
            const joined = new Uint8Array(buf.length + value.length); joined.set(buf); joined.set(value, buf.length);
            buf = joined;
            let at = 0;
            while (at < buf.length) {
              if (buf[at] === 81) {                         // 'Q'
                if (buf.length - at < 3) break;
                at += 3; last = 0;
                state.textContent = 'Playing (quiet)';
                continue;
              }
              if (buf[at] !== 86) { at = buf.length; break; }   // lost the thread: wait for the next connection
              if (buf.length - at < 6) break;
              const n = buf[at + 1] | buf[at + 2] << 8, size = 6 + ((n + 1) >> 1);
              if (buf.length - at < size) break;
              let pred = (buf[at + 3] | buf[at + 4] << 8) << 16 >> 16, index = buf[at + 5];
              const ab = ctx.createBuffer(1, n * up, RATE), out = ab.getChannelData(0);
              for (let k = 0; k < n; k++) {
                const b = buf[at + 6 + (k >> 1)], nib = k & 1 ? b >> 4 : b & 15, step = STEPS[index];
                let diff = step >> 3;
                if (nib & 4) diff += step;
                if (nib & 2) diff += step >> 1;
                if (nib & 1) diff += step >> 2;
                pred = Math.max(-32768, Math.min(32767, nib & 8 ? pred - diff : pred + diff));
                index = Math.max(0, Math.min(88, index + INDEX[nib]));
                const s = pred / 32768;
                for (let j = 1; j <= up; j++) out[k * up + j - 1] = last + (s - last) * j / up;
                last = s;
              }
              play(ab, 0.4);
              state.textContent = 'Playing';
              at += size;
            }
            buf = buf.slice(at);
          }
        }
        </script>
        </body></html>
        """.Replace("__RATE__", AudioStream.Rate.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
