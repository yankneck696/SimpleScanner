// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SimpleScanner.Dsp;

namespace SimpleScanner.Remote;

/// <summary>
/// The sound of every radio for the stream to the home network (<see cref="StreamServer"/>): 16-bit stereo at
/// <see cref="Rate"/>, little-endian, left then right. Each helper sends its radio's mix, as played (volume, pan and
/// places), to the window's <see cref="AudioStreamHub"/> on this computer only (<see cref="AudioSender"/>).
/// </summary>
public static class AudioStream
{
    /// <summary>Half the radios' 48 kHz: plenty for speech, and under 1 Mbit/s on the network.</summary>
    public const int Rate = ChannelReceiver.AudioRate / 2;
    public const int BytesPerFrame = 4;

    /// <summary>
    /// Stereo frames at 48 kHz (interleaved) as 16-bit frames at <see cref="Rate"/>: each two frames averaged into one.
    /// <paramref name="held"/> carries the odd frame left over to the next call.
    /// </summary>
    public static byte[] ToPcm(ReadOnlySpan<float> stereo, ref (float L, float R)? held)
    {
        int frames = stereo.Length / 2;
        var outFrames = new List<(float, float)>(frames / 2 + 1);
        int k = 0;
        if (held is { } h && frames > 0)
        {
            outFrames.Add(((h.L + stereo[0]) / 2, (h.R + stereo[1]) / 2));
            held = null;
            k = 1;
        }
        for (; k + 1 < frames; k += 2)
            outFrames.Add(((stereo[2 * k] + stereo[2 * k + 2]) / 2, (stereo[2 * k + 1] + stereo[2 * k + 3]) / 2));
        if (k < frames) held = (stereo[2 * k], stereo[2 * k + 1]);
        var bytes = new byte[outFrames.Count * BytesPerFrame];
        for (int f = 0; f < outFrames.Count; f++)
        {
            short l = ToShort(outFrames[f].Item1), r = ToShort(outFrames[f].Item2);
            bytes[4 * f] = (byte)l;
            bytes[4 * f + 1] = (byte)(l >> 8);
            bytes[4 * f + 2] = (byte)r;
            bytes[4 * f + 3] = (byte)(r >> 8);
        }
        return bytes;
    }

    public static short ToShort(float x) => (short)Math.Round(Math.Clamp(x, -1f, 1f) * 32767f);

    /// <summary>What a helper sends first: these four bytes, then its tag (int32, little-endian).</summary>
    public const uint Magic = 0x31415353;   // "SSA1"

    private static int _lastTag;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> Tags = new();

    /// <summary>A tag for one radio's sound, new each time.</summary>
    public static int NewTag() => Interlocked.Increment(ref _lastTag);

    /// <summary>Note which tag a receiver's sound comes with (kept across helper restarts).</summary>
    public static void SetTag(object receiver, int tag) => Tags.AddOrUpdate(receiver, tag);

    /// <summary>The tag a receiver's sound comes with; null when it sends none.</summary>
    public static int? TagOf(object receiver) => Tags.TryGetValue(receiver, out var t) ? (int)t : null;
}

/// <summary>
/// In a helper: its radio's sound, sent to the window's hub on this computer. Never holds the DSP thread up: what the
/// connection cannot take at once is dropped. Gives up quietly when the window is not listening.
/// </summary>
public sealed class AudioSender : IDisposable
{
    private readonly BlockingCollection<byte[]> _queue = new(boundedCapacity: 64);
    private readonly Thread _thread;
    private (float L, float R)? _held;
    private volatile bool _closed;

    public AudioSender(int port, int tag = 0)
    {
        _thread = new Thread(() => Send(port, tag)) { IsBackground = true, Name = "audio to the window" };
        _thread.Start();
    }

    /// <summary>One block of the radio's sound, as <see cref="Receiver.AudioOutput"/> gives it.</summary>
    public void Give(ReadOnlySpan<float> stereo)
    {
        if (_closed) return;
        var bytes = AudioStream.ToPcm(stereo, ref _held);
        if (bytes.Length > 0) _queue.TryAdd(bytes);
    }

    private void Send(int port, int tag)
    {
        try
        {
            using var tcp = new TcpClient { NoDelay = true };
            tcp.Connect(IPAddress.Loopback, port);
            using var stream = tcp.GetStream();
            var head = new byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(head, AudioStream.Magic);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(4), tag);
            stream.Write(head);
            foreach (var block in _queue.GetConsumingEnumerable())
                stream.Write(block);
        }
        catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { _closed = true; }
    }

    public void Dispose()
    {
        _closed = true;
        _queue.CompleteAdding();
    }
}

/// <summary>
/// In the window: the radios' sound from their helpers (each a connection on this computer), mixed into one stream for
/// the listeners (<see cref="Subscribe"/>). Paced by the computer's clock, <see cref="TickMs"/> at a time; a radio
/// behind by a moment is filled with silence, one ahead loses its oldest sound beyond <see cref="MostBufferedMs"/>.
/// </summary>
public sealed class AudioStreamHub : IDisposable
{
    public const int TickMs = 20, MostBufferedMs = 400, PrimeMs = 60;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<Source> _sources = [];
    private readonly List<Listener> _listeners = [];
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();

    /// <summary>The hub of this window, for the stream server; null before one is made.</summary>
    public static AudioStreamHub? Current { get; set; }

    public AudioStreamHub()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        new Thread(Accept) { IsBackground = true, Name = "audio from the helpers" }.Start();
        new Thread(Mix) { IsBackground = true, Name = "audio mix for the stream" }.Start();
    }

    /// <summary>The port on this computer (127.0.0.1) the helpers send to: given them as --audio-sink.</summary>
    public int Port { get; }

    /// <summary>Radios sending now.</summary>
    public int Radios
    {
        get
        {
            lock (_gate) return _sources.Count(s => !s.Closed);
        }
    }

    /// <summary>Listeners now.</summary>
    public int Listeners
    {
        get
        {
            lock (_gate) return _listeners.Count;
        }
    }

    /// <summary>
    /// A listener: the mixed stream's bytes, from now on, until disposed; with a tag, only the sound of the radio sent
    /// with it (<see cref="AudioStream.NewTag"/>), silence while it sends none. One too slow to keep up loses some.
    /// </summary>
    public Listener Subscribe(int? tag = null)
    {
        var l = new Listener(this) { Tag = tag };
        lock (_gate) _listeners.Add(l);
        return l;
    }

    private void Accept()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = _listener.AcceptTcpClient(); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { return; }
            var source = new Source();
            lock (_gate)
            {
                _sources.RemoveAll(s => s.Closed);
                _sources.Add(source);
            }
            new Thread(() => source.Read(client)) { IsBackground = true, Name = "audio from a helper" }.Start();
        }
    }

    private void Mix()
    {
        var clock = Stopwatch.StartNew();
        long done = 0;      // frames mixed since the start
        var mix = Array.Empty<int>();
        var own = Array.Empty<int>();
        while (!_stop.IsCancellationRequested)
        {
            Thread.Sleep(TickMs);
            long due = (long)(clock.Elapsed.TotalSeconds * AudioStream.Rate);
            int frames = (int)Math.Min(due - done, AudioStream.Rate / 2);
            done = due;
            if (frames <= 0) continue;
            Source[] sources;
            Listener[] listeners;
            lock (_gate)
            {
                sources = [.. _sources];
                listeners = [.. _listeners];
            }
            if (mix.Length < 2 * frames)
            {
                mix = new int[2 * frames];
                own = new int[2 * frames];
            }
            Array.Clear(mix, 0, 2 * frames);
            var byTag = new Dictionary<int, int[]>();
            foreach (var l in listeners)
                if (l.Tag is int t && !byTag.ContainsKey(t)) byTag[t] = new int[2 * frames];
            foreach (var s in sources)
            {
                Array.Clear(own, 0, 2 * frames);
                s.TakeInto(own, frames);
                for (int k = 0; k < 2 * frames; k++) mix[k] += own[k];
                if (byTag.TryGetValue(s.Tag, out var mine))
                    for (int k = 0; k < 2 * frames; k++) mine[k] += own[k];
            }
            if (listeners.Length == 0) continue;
            byte[]? all = null;
            var tagged = new Dictionary<int, byte[]>();
            foreach (var l in listeners)
            {
                byte[] bytes;
                if (l.Tag is int t)
                {
                    if (!tagged.TryGetValue(t, out bytes!)) tagged[t] = bytes = ToBytes(byTag[t], frames);
                }
                else bytes = all ??= ToBytes(mix, frames);
                l.Offer(bytes);
            }
        }
    }

    private static byte[] ToBytes(int[] samples, int frames)
    {
        var bytes = new byte[frames * AudioStream.BytesPerFrame];
        for (int k = 0; k < 2 * frames; k++)
        {
            short v = (short)Math.Clamp(samples[k], short.MinValue, short.MaxValue);
            bytes[2 * k] = (byte)v;
            bytes[2 * k + 1] = (byte)(v >> 8);
        }
        return bytes;
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Stop(); } catch (SocketException) { }
        lock (_gate)
            foreach (var l in _listeners) l.Close();
    }

    // One helper's sound: what it sent and is not yet mixed, in 16-bit samples (left, right, ...).
    private sealed class Source
    {
        private readonly short[] _ring = new short[2 * AudioStream.Rate * MostBufferedMs / 1000];
        private int _start, _count;     // in samples
        private bool _primed;
        public bool Closed { get; private set; }

        /// <summary>The radio's tag, from the first bytes it sends; 0 for none.</summary>
        public int Tag { get; private set; }

        public void Read(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    stream.ReadExactly(buffer, 0, 8);
                    if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buffer) != AudioStream.Magic) return;
                    Tag = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(4));
                    int carry = 0;
                    while (true)
                    {
                        int n = stream.Read(buffer, carry, buffer.Length - carry);
                        if (n <= 0) break;
                        n += carry;
                        int whole = n - n % 2;
                        lock (this)
                            for (int k = 0; k < whole; k += 2) Put((short)(buffer[k] | buffer[k + 1] << 8));
                        carry = n - whole;
                        if (carry > 0) buffer[0] = buffer[whole];
                    }
                }
                catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or EndOfStreamException) { }
                finally { Closed = true; }
            }
        }

        // The oldest goes when it is full.
        private void Put(short sample)
        {
            if (_count == _ring.Length)
            {
                _start = (_start + 2) % _ring.Length;
                _count -= 2;
            }
            _ring[(_start + _count) % _ring.Length] = sample;
            _count++;
        }

        // Up to this many frames added into the mix; silence for those it does not have. After running dry it waits for a
        // little to gather, so that the next gap is not at once.
        public void TakeInto(int[] mix, int frames)
        {
            lock (this)
            {
                if (!_primed && _count >= 2 * AudioStream.Rate * PrimeMs / 1000) _primed = true;
                if (!_primed) return;
                int samples = Math.Min(2 * frames, _count - _count % 2);
                for (int k = 0; k < samples; k++) mix[k] += _ring[(_start + k) % _ring.Length];
                _start = (_start + samples) % _ring.Length;
                _count -= samples;
                if (samples < 2 * frames) _primed = false;
            }
        }
    }

    /// <summary>One listener's share of the stream.</summary>
    public sealed class Listener(AudioStreamHub hub) : IDisposable
    {
        /// <summary>Only this radio's sound (see <see cref="Subscribe"/>); null for all mixed.</summary>
        public int? Tag { get; init; }

        private readonly BlockingCollection<byte[]> _queue = new(boundedCapacity: 50);

        internal void Offer(byte[] bytes)
        {
            if (!_queue.IsAddingCompleted) _queue.TryAdd(bytes);
        }

        /// <summary>The next block; null once closed or cancelled.</summary>
        public byte[]? Take(CancellationToken cancel)
        {
            try { return _queue.Take(cancel); }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException) { return null; }
        }

        internal void Close() => _queue.CompleteAdding();

        public void Dispose()
        {
            lock (hub._gate) hub._listeners.Remove(this);
            Close();
        }
    }
}
