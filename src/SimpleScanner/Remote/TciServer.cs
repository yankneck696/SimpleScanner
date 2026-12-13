// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Net.NetworkInformation;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SimpleScanner.Remote;

/// <summary>One radio as a TCI client sees it.</summary>
/// <param name="Hz">Where it is tuned.</param>
/// <param name="Modulation">am, nfm or wfm (see <see cref="TciServer.Modulations"/>).</param>
/// <param name="LevelDb">The signal's level.</param>
/// <param name="AudioTag">Which sound in the hub is this radio's (see <see cref="AudioStream.NewTag"/>); null for none.</param>
/// <param name="SquelchOn">The squelch is on.</param>
/// <param name="SquelchDb">Its level, as the window's slider (-140 to -40).</param>
/// <param name="VolumeDb">The volume: 0 is full, down to <see cref="TciServer.QuietestDb"/>.</param>
/// <param name="Muted">This computer's speakers are silenced (the sound still goes out by TCI).</param>
/// <param name="WidthHz">The channel's width.</param>
public sealed record TciRadio(double Hz, string Modulation, double LevelDb, int? AudioTag,
    bool SquelchOn = false, double SquelchDb = -140, double VolumeDb = 0, bool Muted = false, double WidthHz = 12_500);

/// <summary>How the TCI server is set up (the TCI card in Settings).</summary>
/// <param name="Address">Where it listens: 127.0.0.1 for this computer only, 0.0.0.0 for every network, or one of
/// this computer's addresses.</param>
/// <param name="Identity">What it says it is: SimpleScanner, Thetis or ExpertSDR3 (for programs that only accept
/// those; see <see cref="TciServer.Identities"/>).</param>
/// <param name="SendState">Tell a program the radios' frequencies, modes and the rest when it connects.</param>
/// <param name="NotifyMs">How often changes in the window are sent, at most.</param>
/// <param name="Log">Each text message in and out, for SimpleScanner.log; null for none.</param>
public sealed record TciOptions(IPAddress Address, int Port = TciServer.DefaultPort, string Identity = "SimpleScanner",
    bool SendState = true, int NotifyMs = TciServer.WatchMs, Action<string>? Log = null);

/// <summary>The radios a TCI server serves; called from the server's threads.</summary>
public interface ITciRadios
{
    /// <summary>The radios now, in the order of the TCI receivers (trx 0, 1, ...).</summary>
    IReadOnlyList<TciRadio> Radios { get; }

    /// <summary>Tune one (as typing the frequency in the window does: a scan or trunking there stops).</summary>
    void Tune(int trx, double hz);

    /// <summary>Change one's mode: am, nfm or wfm.</summary>
    void SetModulation(int trx, string modulation);

    /// <summary>Squelch on (at its usual level if it was off) or off.</summary>
    void SetSquelchOn(int trx, bool on) { }

    /// <summary>The squelch's level (which turns it on), -140 to -40 dB.</summary>
    void SetSquelchDb(int trx, double db) { }

    /// <summary>The volume, 0 dB (full) down to <see cref="TciServer.QuietestDb"/>.</summary>
    void SetVolumeDb(int trx, double db) { }

    /// <summary>Silence this computer's speakers, or not.</summary>
    void SetMuted(int trx, bool muted) { }

    /// <summary>The channel's width: the nearest the mode offers.</summary>
    void SetWidth(int trx, double hz) { }
}

/// <summary>
/// A TCI server (the Transceiver Control Interface of Expert Electronics, protocol 1.5): programs such as loggers,
/// band maps and decoders connect over a WebSocket, read and set each radio's frequency and mode, and take its sound.
/// SimpleScanner only receives: it says so (receive_only), and turning a transmitter on is answered "false".
/// One TCI receiver (trx) per radio, each with one channel. The sound is each radio's own, as played (volume and
/// squelch), in the client's choice of rate (8, 12, 24 or 48 kHz), sample type and one or two channels.
/// </summary>
public sealed class TciServer : IDisposable
{
    public const int DefaultPort = 40001;
    public const string ProtocolVersion = "1.5";

    /// <summary>What the server can say it is: name, protocol line and device line.</summary>
    public static readonly (string Name, string Protocol, string Version, string Device)[] Identities =
    [
        ("SimpleScanner", "SimpleScanner", ProtocolVersion, "SimpleScanner"),
        ("Thetis", "Thetis", "2.0", "Thetis"),
        ("ExpertSDR3", "ExpertSDR3", "2.1", "SunSDR2PRO"),
    ];
    public static readonly string[] Modulations = ["am", "nfm", "wfm"];
    public static readonly int[] AudioRates = [8000, 12000, 24000, 48000];
    public const double MinHz = 100_000, MaxHz = 2_000_000_000;
    public const int WatchMs = 100;
    public const double QuietestDb = -60, SquelchLowestDb = -140, SquelchHighestDb = -40;

    private readonly ITciRadios _radios;
    private readonly AudioStreamHub? _hub;
    private readonly TcpListener _listener;
    private readonly List<Client> _clients = [];
    private readonly CancellationTokenSource _stop = new();

    private readonly TciOptions _options;
    private readonly (string Name, string Protocol, string Version, string Device) _identity;

    /// <param name="anyAddress">Take connections from other computers too; otherwise from this one only.</param>
    /// <param name="port">0 for any free port (see <see cref="Port"/>).</param>
    public TciServer(ITciRadios radios, AudioStreamHub? hub, int port = DefaultPort, bool anyAddress = false)
        : this(radios, hub, new TciOptions(anyAddress ? IPAddress.Any : IPAddress.Loopback, port)) { }

    public TciServer(ITciRadios radios, AudioStreamHub? hub, TciOptions options)
    {
        _radios = radios;
        _hub = hub;
        _options = options with { NotifyMs = Math.Clamp(options.NotifyMs, 30, 1000) };
        _identity = Identities.FirstOrDefault(i => i.Name.Equals(options.Identity, StringComparison.OrdinalIgnoreCase));
        if (_identity.Name is null) _identity = Identities[0];
        _listener = new TcpListener(options.Address, options.Port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        new Thread(Accept) { IsBackground = true, Name = "TCI connections" }.Start();
        new Thread(Watch) { IsBackground = true, Name = "TCI changes" }.Start();
    }

    public int Port { get; }

    /// <summary>Programs connected now.</summary>
    public int Clients
    {
        get
        {
            lock (_clients) return _clients.Count;
        }
    }

    private void Accept()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = _listener.AcceptTcpClient(); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { return; }
            tcp.NoDelay = true;
            var client = new Client(this, tcp);
            lock (_clients) _clients.Add(client);
            new Thread(client.Run) { IsBackground = true, Name = "TCI client" }.Start();
        }
    }

    // Tell every client what changed in the window (a scan stepping on, a mode button), as a radio would.
    private void Watch()
    {
        IReadOnlyList<TciRadio> last = _radios.Radios;
        while (!_stop.Token.WaitHandle.WaitOne(_options.NotifyMs))
        {
            var now = _radios.Radios;
            var said = new StringBuilder();
            for (int trx = 0; trx < Math.Min(now.Count, last.Count); trx++)
            {
                if (Hz(now[trx].Hz) != Hz(last[trx].Hz))
                    said.Append(Say("dds", trx, Hz(now[trx].Hz))).Append(Say("vfo", trx, 0, Hz(now[trx].Hz)));
                if (now[trx].Modulation != last[trx].Modulation) said.Append(Say("modulation", trx, now[trx].Modulation));
                if (now[trx].SquelchOn != last[trx].SquelchOn) said.Append(Say("sql_enable", trx, Bool(now[trx].SquelchOn)));
                if (Db(now[trx].SquelchDb) != Db(last[trx].SquelchDb)) said.Append(Say("sql_level", trx, Db(now[trx].SquelchDb)));
                if (Db(now[trx].VolumeDb) != Db(last[trx].VolumeDb)) said.Append(Say("rx_volume", trx, 0, Db(now[trx].VolumeDb)));
                if (now[trx].Muted != last[trx].Muted) said.Append(Say("rx_mute", trx, Bool(now[trx].Muted)));
                if (Hz(now[trx].WidthHz) != Hz(last[trx].WidthHz)) said.Append(Band(trx, now[trx].WidthHz));
            }
            last = now;
            Client[] clients;
            lock (_clients) clients = [.. _clients];
            foreach (var c in clients)
            {
                string meters = c.MetersDue(now);
                if (said.Length + meters.Length > 0) c.SendText(said + meters);
            }
        }
    }

    private void Gone(Client c)
    {
        lock (_clients) _clients.Remove(c);
    }

    /// <summary>This computer's IPv4 addresses on its networks (not loopback, not link-local), for the Listen on choices.</summary>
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

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Stop(); } catch (SocketException) { }
        Client[] clients;
        lock (_clients) clients = [.. _clients];
        foreach (var c in clients) c.Close();
    }

    // ---- the words ----------------------------------------------------------------------------------

    internal static string Hz(double hz) => Math.Round(hz).ToString("0", CultureInfo.InvariantCulture);

    internal static string Db(double db) => Math.Round(db).ToString("0", CultureInfo.InvariantCulture);

    internal static string Bool(bool b) => b ? "true" : "false";

    // The filter's edges around the channel: half the width each side.
    internal static string Band(int trx, double width) => Say("rx_filter_band", trx, Hz(-width / 2), Hz(width / 2));

    internal static bool? ParseBool(string s) => s.ToLowerInvariant() switch
    {
        "true" or "1" => true,
        "false" or "0" => false,
        _ => null,
    };

    internal static string Say(string name, params object[] args) =>
        args.Length == 0 ? name + ";" : name + ":" + string.Join(",", args.Select(a => Convert.ToString(a, CultureInfo.InvariantCulture))) + ";";

    /// <summary>The messages in a text frame: name (lower case) and arguments.</summary>
    internal static IEnumerable<(string Name, string[] Args)> Parse(string text)
    {
        foreach (var part in text.Split(';'))
        {
            var command = part.Trim();
            if (command.Length == 0) continue;
            int colon = command.IndexOf(':');
            if (colon < 0) yield return (command.ToLowerInvariant(), []);
            else yield return (command[..colon].Trim().ToLowerInvariant(),
                command[(colon + 1)..].Split(',').Select(a => a.Trim()).ToArray());
        }
    }

    /// <summary>What SimpleScanner can do for a TCI modulation; null for one it cannot (SSB, CW, digital).</summary>
    internal static string? ModulationFor(string asked) => asked.ToLowerInvariant() switch
    {
        "am" or "sam" or "dsb" => "am",
        "nfm" or "fm" => "nfm",
        "wfm" => "wfm",
        _ => null,
    };

    /// <summary>The messages a client is sent on connecting, ending with ready.</summary>
    internal string Greeting()
    {
        var radios = _radios.Radios;
        var b = new StringBuilder();
        b.Append(Say("protocol", _identity.Protocol, _identity.Version));
        b.Append(Say("device", _identity.Device));
        b.Append(Say("receive_only", "true"));
        b.Append(Say("trx_count", Math.Max(1, radios.Count)));
        b.Append(Say("channels_count", 1));
        b.Append(Say("vfo_limits", Hz(MinHz), Hz(MaxHz)));
        b.Append(Say("if_limits", -24000, 24000));
        b.Append("modulations_list:" + string.Join(",", Modulations) + ";");
        b.Append(Say("audio_samplerate", 48000));
        b.Append(Say("volume", radios.Count > 0 ? Db(radios[0].VolumeDb) : "0"));
        b.Append(Say("mute", Bool(radios.Count > 0 && radios.All(r => r.Muted))));
        for (int trx = 0; trx < (_options.SendState ? radios.Count : 0); trx++)
        {
            var r = radios[trx];
            b.Append(Say("rx_enable", trx, "true"));
            b.Append(Say("tx_enable", trx, "false"));
            b.Append(Say("dds", trx, Hz(r.Hz)));
            b.Append(Say("if", trx, 0, 0));
            b.Append(Say("vfo", trx, 0, Hz(r.Hz)));
            b.Append(Say("modulation", trx, r.Modulation));
            b.Append(Say("trx", trx, "false"));
            b.Append(Say("tune", trx, "false"));
            b.Append(Say("split_enable", trx, "false"));
            b.Append(Say("sql_enable", trx, Bool(r.SquelchOn)));
            b.Append(Say("sql_level", trx, Db(r.SquelchDb)));
            b.Append(Say("rx_volume", trx, 0, Db(r.VolumeDb)));
            b.Append(Say("rx_mute", trx, Bool(r.Muted)));
            b.Append(Band(trx, r.WidthHz));
        }
        b.Append(Say("start"));
        b.Append(Say("ready"));
        return b.ToString();
    }

    // ---- one connected program ----------------------------------------------------------------------

    private sealed class Client(TciServer server, TcpClient tcp)
    {
        private readonly object _sendGate = new();
        private readonly CancellationTokenSource _closed = new();
        private Stream _stream = Stream.Null;
        private int _rate = 48000, _channels = 2;
        private string _sampleType = "float32";
        private readonly Dictionary<int, CancellationTokenSource> _audio = [];
        private volatile int _metersEveryMs;
        private volatile int _blockSamples;
        private long _metersAt;

        /// <summary>The receivers' levels, when this client asked for them (rx_sensors_enable) and they are due.</summary>
        public string MetersDue(IReadOnlyList<TciRadio> radios)
        {
            int every = _metersEveryMs;
            if (every <= 0) return "";
            long now = Environment.TickCount64;
            if (now - _metersAt < every - server._options.NotifyMs / 2) return "";
            _metersAt = now;
            var b = new StringBuilder();
            for (int trx = 0; trx < radios.Count; trx++)
                b.Append(Say("rx_channel_sensors", trx, 0, Db(radios[trx].LevelDb)));
            return b.ToString();
        }

        private string _who = "?";

        public void Run()
        {
            try
            {
                _who = tcp.Client.RemoteEndPoint?.ToString() ?? "?";
                server._options.Log?.Invoke($"TCI {_who} connected");
                _stream = tcp.GetStream();
                if (!Handshake()) return;
                SendText(server.Greeting());
                var message = new MemoryStream();
                int messageOp = 0;
                while (!_closed.IsCancellationRequested)
                {
                    var (fin, op, payload) = ReadFrame();
                    if (op == 0x8)
                    {
                        Send(0x8, payload.Length >= 2 ? payload[..2] : []);
                        break;
                    }
                    if (op == 0x9) { Send(0xA, payload); continue; }
                    if (op == 0xA) continue;
                    if (op != 0) { message.SetLength(0); messageOp = op; }
                    message.Write(payload);
                    if (message.Length > 1 << 20) break;
                    if (!fin) continue;
                    if (messageOp == 0x1)
                    {
                        string text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                        server._options.Log?.Invoke($"TCI {_who} > {text}");
                        Answer(text);
                    }
                    message.SetLength(0);
                }
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or EndOfStreamException or InvalidDataException) { }
            finally
            {
                Close();
                server.Gone(this);
                server._options.Log?.Invoke($"TCI {_who} gone");
            }
        }

        public void Close()
        {
            if (_closed.IsCancellationRequested) return;
            _closed.Cancel();
            lock (_audio)
                foreach (var a in _audio.Values) a.Cancel();
            tcp.Dispose();
        }

        // The HTTP request that opens the WebSocket (RFC 6455), answered with 101.
        private bool Handshake()
        {
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (_stream.Read(one, 0, 1) <= 0 || head.Length > 16384) return false;
                head.Append((char)one[0]);
            }
            string? key = null;
            foreach (var line in head.ToString().Split("\r\n"))
            {
                int colon = line.IndexOf(':');
                if (colon > 0 && line[..colon].Trim().Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                    key = line[(colon + 1)..].Trim();
            }
            if (key is null)
            {
                var text = "SimpleScanner TCI server: connect with a TCI program (WebSocket).\n";
                Write($"HTTP/1.1 400 Bad Request\r\nContent-Type: text/plain\r\nContent-Length: {text.Length}\r\nConnection: close\r\n\r\n{text}");
                return false;
            }
            string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            Write("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                  $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
            return true;
        }

        private void Write(string text)
        {
            lock (_sendGate) _stream.Write(Encoding.ASCII.GetBytes(text));
        }

        private (bool Fin, int Op, byte[] Payload) ReadFrame()
        {
            var two = new byte[2];
            _stream.ReadExactly(two);
            bool fin = (two[0] & 0x80) != 0;
            int op = two[0] & 0x0F;
            bool masked = (two[1] & 0x80) != 0;
            long length = two[1] & 0x7F;
            if (length == 126)
            {
                var b = new byte[2];
                _stream.ReadExactly(b);
                length = BinaryPrimitives.ReadUInt16BigEndian(b);
            }
            else if (length == 127)
            {
                var b = new byte[8];
                _stream.ReadExactly(b);
                length = (long)BinaryPrimitives.ReadUInt64BigEndian(b);
            }
            if (length > 1 << 20) throw new InvalidDataException("A TCI message too long.");
            var mask = new byte[4];
            if (masked) _stream.ReadExactly(mask);
            var payload = new byte[length];
            _stream.ReadExactly(payload);
            if (masked)
                for (int k = 0; k < payload.Length; k++) payload[k] ^= mask[k % 4];
            return (fin, op, payload);
        }

        public void SendText(string text)
        {
            if (_closed.IsCancellationRequested) return;
            server._options.Log?.Invoke($"TCI {_who} < {text}");
            Send(0x1, Encoding.UTF8.GetBytes(text));
        }

        private void Send(int op, ReadOnlySpan<byte> payload)
        {
            if (_closed.IsCancellationRequested) return;
            Span<byte> head = stackalloc byte[10];
            int n;
            head[0] = (byte)(0x80 | op);
            if (payload.Length < 126) { head[1] = (byte)payload.Length; n = 2; }
            else if (payload.Length <= ushort.MaxValue)
            {
                head[1] = 126;
                BinaryPrimitives.WriteUInt16BigEndian(head[2..], (ushort)payload.Length);
                n = 4;
            }
            else
            {
                head[1] = 127;
                BinaryPrimitives.WriteUInt64BigEndian(head[2..], (ulong)payload.Length);
                n = 10;
            }
            try
            {
                lock (_sendGate)
                {
                    _stream.Write(head[..n]);
                    _stream.Write(payload);
                }
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { Close(); }
        }

        // ---- commands ----

        private void Answer(string text)
        {
            var reply = new StringBuilder();
            foreach (var (name, args) in Parse(text))
            {
                try { Do(name, args, reply); }
                catch (Exception e) when (e is FormatException or OverflowException or IndexOutOfRangeException) { }
            }
            if (reply.Length > 0) SendText(reply.ToString());
        }

        private static int Int(string s) => int.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture);

        private static double Number(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

        private void Do(string name, string[] a, StringBuilder reply)
        {
            var radios = server._radios.Radios;
            int trx = a.Length > 0 && int.TryParse(a[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int t) ? t : -1;
            bool known = trx >= 0 && trx < radios.Count;
            switch (name)
            {
                case "vfo":     // vfo:trx,channel[,hz]
                    if (!known || a.Length < 2) return;
                    double hz = radios[trx].Hz;
                    if (a.Length >= 3)
                    {
                        hz = Math.Clamp(Number(a[2]), MinHz, MaxHz);
                        server._radios.Tune(trx, hz);
                    }
                    reply.Append(Say("vfo", trx, a[1], Hz(hz)));
                    break;
                case "dds":     // dds:trx[,hz]: the centre; here the same as the channel
                    if (!known) return;
                    double centre = radios[trx].Hz;
                    if (a.Length >= 2)
                    {
                        centre = Math.Clamp(Number(a[1]), MinHz, MaxHz);
                        server._radios.Tune(trx, centre);
                    }
                    reply.Append(Say("dds", trx, Hz(centre)));
                    break;
                case "if":      // the channel's offset from the centre: always 0
                    if (!known || a.Length < 2) return;
                    reply.Append(Say("if", trx, a[1], 0));
                    break;
                case "modulation":
                    if (!known) return;
                    string mode = radios[trx].Modulation;
                    if (a.Length >= 2 && ModulationFor(a[1]) is { } m)
                    {
                        server._radios.SetModulation(trx, m);
                        mode = m;
                    }
                    reply.Append(Say("modulation", trx, mode));
                    break;
                case "rx_smeter":
                    if (!known) return;
                    reply.Append(Say("rx_smeter", trx, a.Length > 1 ? a[1] : "0",
                        Math.Round(radios[trx].LevelDb).ToString("0", CultureInfo.InvariantCulture)));
                    break;
                case "rx_enable":
                    if (known) reply.Append(Say("rx_enable", trx, "true"));
                    break;
                case "trx" or "tune" or "tx_enable" or "split_enable" or "rit_enable" or "xit_enable":
                    if (known) reply.Append(Say(name, trx, "false"));      // receive only
                    break;
                case "sql_enable":      // sql_enable:trx[,on]
                    if (!known) return;
                    bool sqlOn = radios[trx].SquelchOn;
                    if (a.Length >= 2 && ParseBool(a[1]) is bool on)
                    {
                        server._radios.SetSquelchOn(trx, on);
                        sqlOn = on;
                    }
                    reply.Append(Say("sql_enable", trx, Bool(sqlOn)));
                    break;
                case "sql_level":       // sql_level:trx[,dB]
                    if (!known) return;
                    double level = radios[trx].SquelchDb;
                    if (a.Length >= 2)
                    {
                        level = Math.Clamp(Number(a[1]), SquelchLowestDb, SquelchHighestDb);
                        server._radios.SetSquelchDb(trx, level);
                    }
                    reply.Append(Say("sql_level", trx, Db(level)));
                    break;
                case "rx_volume":       // rx_volume:trx,channel[,dB]
                    if (!known) return;
                    double vol = radios[trx].VolumeDb;
                    if (a.Length >= 3)
                    {
                        vol = Math.Clamp(Number(a[2]), QuietestDb, 0);
                        server._radios.SetVolumeDb(trx, vol);
                    }
                    reply.Append(Say("rx_volume", trx, a.Length > 1 ? a[1] : "0", Db(vol)));
                    break;
                case "volume":          // volume[:dB]: every radio
                    double all = radios.Count > 0 ? radios[0].VolumeDb : 0;
                    if (a.Length >= 1)
                    {
                        all = Math.Clamp(Number(a[0]), QuietestDb, 0);
                        for (int k = 0; k < radios.Count; k++) server._radios.SetVolumeDb(k, all);
                    }
                    reply.Append(Say("volume", Db(all)));
                    break;
                case "rx_mute":         // rx_mute:trx[,muted]
                    if (!known) return;
                    bool muted = radios[trx].Muted;
                    if (a.Length >= 2 && ParseBool(a[1]) is bool m2)
                    {
                        server._radios.SetMuted(trx, m2);
                        muted = m2;
                    }
                    reply.Append(Say("rx_mute", trx, Bool(muted)));
                    break;
                case "mute":            // mute[:muted]: every radio
                    bool allMuted = radios.Count > 0 && radios.All(r => r.Muted);
                    if (a.Length >= 1 && ParseBool(a[0]) is bool m3)
                    {
                        for (int k = 0; k < radios.Count; k++) server._radios.SetMuted(k, m3);
                        allMuted = m3;
                    }
                    reply.Append(Say("mute", Bool(allMuted)));
                    break;
                case "rx_filter_band":  // rx_filter_band:trx[,low,high]: the width is high - low
                    if (!known) return;
                    double width = radios[trx].WidthHz;
                    if (a.Length >= 3)
                    {
                        width = Math.Abs(Number(a[2]) - Number(a[1]));
                        server._radios.SetWidth(trx, width);
                        width = radios[trx].WidthHz;    // the nearest offered: the change is sent when it is made
                    }
                    reply.Append(Band(trx, width));
                    break;
                case "rx_sensors_enable":   // rx_sensors_enable:on[,ms]: each receiver's level, now and then
                    if (a.Length >= 1 && ParseBool(a[0]) is bool sensors)
                    {
                        _metersEveryMs = !sensors ? 0
                            : a.Length >= 2 ? Math.Clamp(Int(a[1]), 30, 1000) : 200;
                    }
                    reply.Append(_metersEveryMs > 0 ? Say("rx_sensors_enable", "true", _metersEveryMs) : Say("rx_sensors_enable", "false"));
                    break;
                case "audio_samplerate":
                    if (a.Length >= 1 && AudioRates.Contains(Int(a[0]))) _rate = Int(a[0]);
                    reply.Append(Say("audio_samplerate", _rate));
                    break;
                case "audio_stream_sample_type":
                    if (a.Length >= 1 && SampleFormat(a[0].ToLowerInvariant()) >= 0) _sampleType = a[0].ToLowerInvariant();
                    reply.Append(Say("audio_stream_sample_type", _sampleType));
                    break;
                case "audio_stream_samples":    // samples in a frame, 100 to 2048; 0 for the rate's own
                    if (a.Length >= 1) _blockSamples = Math.Clamp(Int(a[0]), 100, 2048);
                    reply.Append(Say("audio_stream_samples", BlockSamples(_rate)));
                    break;
                case "audio_stream_channels":
                    if (a.Length >= 1) _channels = Math.Clamp(Int(a[0]), 1, 2);
                    reply.Append(Say("audio_stream_channels", _channels));
                    break;
                case "audio_start":
                    if (!known) return;
                    StartAudio(trx, radios[trx].AudioTag);
                    reply.Append(Say("audio_start", trx));
                    break;
                case "audio_stop":
                    if (!known) return;
                    StopAudio(trx);
                    reply.Append(Say("audio_stop", trx));
                    break;
                case "protocol":
                    reply.Append(Say("protocol", server._identity.Protocol, server._identity.Version));
                    break;
                case "device":
                    reply.Append(Say("device", server._identity.Device));
                    break;
                case "receive_only":
                    reply.Append(Say("receive_only", "true"));
                    break;
                case "trx_count":
                    reply.Append(Say("trx_count", Math.Max(1, radios.Count)));
                    break;
                case "modulations_list":
                    reply.Append("modulations_list:" + string.Join(",", Modulations) + ";");
                    break;
                case "start":
                    reply.Append(Say("start"));
                    break;
            }
        }

        // ---- sound ----

        /// <summary>The TCI code of a sample type; -1 for none.</summary>
        internal static int SampleFormat(string type) => type switch
        {
            "int16" => 0,
            "int24" => 1,
            "int32" => 2,
            "float32" => 3,
            _ => -1,
        };

        private void StartAudio(int trx, int? tag)
        {
            var stop = new CancellationTokenSource();
            lock (_audio)
            {
                if (_audio.Remove(trx, out var old)) old.Cancel();
                _audio[trx] = stop;
            }
            new Thread(() => SendAudio(trx, tag, stop.Token)) { IsBackground = true, Name = "TCI sound" }.Start();
        }

        private void StopAudio(int trx)
        {
            lock (_audio)
                if (_audio.Remove(trx, out var old)) old.Cancel();
        }

        private void SendAudio(int trx, int? tag, CancellationToken stop)
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(stop, _closed.Token);
            using var listener = tag is int t ? server._hub?.Subscribe(t) : null;
            var resampler = new TciResampler();
            var pending = new List<float>();
            int pendingRate = 0, pendingChannels = 0;
            uint count = 0;
            var silence = new byte[AudioStream.Rate * AudioStreamHub.TickMs / 1000 * AudioStream.BytesPerFrame];
            while (!both.IsCancellationRequested)
            {
                byte[]? block;
                if (listener is not null) block = listener.Take(both.Token);
                else
                {
                    both.Token.WaitHandle.WaitOne(AudioStreamHub.TickMs);     // no sound for it: silence, in time
                    block = silence;
                }
                if (block is null || both.IsCancellationRequested) break;
                int rate = _rate, channels = _channels, size = BlockSamples(rate);
                string type = _sampleType;
                if ((rate, channels) != (pendingRate, pendingChannels))
                {
                    pending.Clear();        // a change of rate or channels starts afresh
                    (pendingRate, pendingChannels) = (rate, channels);
                }
                pending.AddRange(resampler.Convert(block, rate, channels));
                // Frames of the size asked for (TCI's own sizes by default), whole frames of every channel.
                size -= size % channels;
                while (pending.Count >= size)
                {
                    var samples = pending.GetRange(0, size).ToArray();
                    pending.RemoveRange(0, size);
                    Send(0x2, TciAudio.Frame(trx, rate, type, samples, channels, count++));
                }
            }
        }

        /// <summary>The samples in each sound frame: as asked (audio_stream_samples), or TCI's own for the rate.</summary>
        private int BlockSamples(int rate) => _blockSamples > 0 ? _blockSamples : TciAudio.DefaultSamples(rate);
    }
}

/// <summary>The radios' 24 kHz 16-bit stereo as floats at a TCI client's rate and channels.</summary>
internal sealed class TciResampler
{
    private int _rate;
    private float _lastL, _lastR, _sumL, _sumR;
    private int _summed;

    /// <param name="pcm">16-bit stereo at <see cref="AudioStream.Rate"/>, as the hub gives it.</param>
    /// <returns>Interleaved samples (left, right, ... or one channel), -1 to 1.</returns>
    public float[] Convert(byte[] pcm, int rate, int channels)
    {
        if (rate != _rate)
        {
            _rate = rate;
            _summed = 0;
            _sumL = _sumR = 0;
        }
        int frames = pcm.Length / AudioStream.BytesPerFrame;
        var outFrames = new List<(float L, float R)>(frames * 2);
        for (int f = 0; f < frames; f++)
        {
            float l = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(4 * f)) / 32768f;
            float r = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(4 * f + 2)) / 32768f;
            if (rate > AudioStream.Rate)
            {
                // 48 kHz: one between each two, halfway
                outFrames.Add(((_lastL + l) / 2, (_lastR + r) / 2));
                outFrames.Add((l, r));
            }
            else if (rate < AudioStream.Rate)
            {
                // 12 or 8 kHz: each two or three averaged
                int every = AudioStream.Rate / rate;
                _sumL += l;
                _sumR += r;
                if (++_summed == every)
                {
                    outFrames.Add((_sumL / every, _sumR / every));
                    _summed = 0;
                    _sumL = _sumR = 0;
                }
            }
            else outFrames.Add((l, r));
            _lastL = l;
            _lastR = r;
        }
        var samples = new float[outFrames.Count * channels];
        for (int k = 0; k < outFrames.Count; k++)
        {
            if (channels == 2)
            {
                samples[2 * k] = outFrames[k].L;
                samples[2 * k + 1] = outFrames[k].R;
            }
            else samples[k] = (outFrames[k].L + outFrames[k].R) / 2;
        }
        return samples;
    }
}

/// <summary>TCI's binary frames.</summary>
internal static class TciAudio
{
    public const int HeaderBytes = 64, RxAudio = 1;

    /// <summary>
    /// A frame of received sound: 16 little-endian uint32 (receiver, rate, sample type, codec 0, crc 0, number of
    /// samples (of every channel together), stream type 1, channels, frame counter, then 7 reserved), then the samples.
    /// </summary>
    /// <summary>TCI's samples in a frame for each rate, unless the client asks otherwise.</summary>
    public static int DefaultSamples(int rate) => rate switch { >= 48000 => 2048, >= 24000 => 1024, >= 12000 => 512, _ => 256 };

    public static byte[] Frame(int trx, int rate, string sampleType, float[] samples, int channels = 2, uint count = 0)
    {
        int format = sampleType switch { "int16" => 0, "int24" => 1, "int32" => 2, _ => 3 };
        int size = format switch { 0 => 2, 1 => 3, _ => 4 };
        var frame = new byte[HeaderBytes + samples.Length * size];
        var head = frame.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(head[0..], (uint)trx);
        BinaryPrimitives.WriteUInt32LittleEndian(head[4..], (uint)rate);
        BinaryPrimitives.WriteUInt32LittleEndian(head[8..], (uint)format);
        BinaryPrimitives.WriteUInt32LittleEndian(head[20..], (uint)samples.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(head[24..], RxAudio);
        BinaryPrimitives.WriteUInt32LittleEndian(head[28..], (uint)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(head[32..], count);
        var data = frame.AsSpan(HeaderBytes);
        for (int k = 0; k < samples.Length; k++)
        {
            float x = Math.Clamp(samples[k], -1f, 1f);
            switch (format)
            {
                case 0:
                    BinaryPrimitives.WriteInt16LittleEndian(data[(2 * k)..], (short)Math.Round(x * 32767f));
                    break;
                case 1:
                    int v24 = (int)Math.Round(x * 8388607f);
                    data[3 * k] = (byte)v24;
                    data[3 * k + 1] = (byte)(v24 >> 8);
                    data[3 * k + 2] = (byte)(v24 >> 16);
                    break;
                case 2:
                    BinaryPrimitives.WriteInt32LittleEndian(data[(4 * k)..], (int)Math.Round(x * 2147483647.0));
                    break;
                default:
                    BinaryPrimitives.WriteSingleLittleEndian(data[(4 * k)..], x);
                    break;
            }
        }
        return frame;
    }
}
