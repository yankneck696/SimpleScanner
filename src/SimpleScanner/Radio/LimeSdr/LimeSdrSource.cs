// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SimpleScanner.Radio.LimeSdr;

/// <summary>
/// A LimeSDR-USB (or another LMS7002M radio LimeSuite drives: the LimeSDR Mini, LimeNET Micro), through LimeSuite's C
/// API. Every receive input is offered as an antenna, by the name of its socket: on the LimeSDR-USB RX1_L and RX2_L (the
/// low-band LNA, up to about 2 GHz: the scanner bands), RX1_H and RX2_H (above 1.5 GHz) and RX1_W and RX2_W (wideband,
/// less sensitive). The channel (RX1 or RX2) follows the socket chosen.
///
/// Gain: LimeSuite's 0 to 73 dB for the receive chain (LNA, TIA and PGA together), in 3 dB steps below the top: at
/// <see cref="GainStep"/>, or with <see cref="AutoGain"/> from the level of the samples, never above the step set
/// (<see cref="Pluto.PlutoSource.NextStep"/>, as for the PlutoSDR, whose front end is built the same way).
///
/// A retune is a write of the receive LO; the samples already waiting in LimeSuite's FIFO were taken before it, and
/// as many as were waiting then, and a little more for the LO to settle, are dropped (see <see cref="Stream"/>).
/// The reference's error (<see cref="Ppm"/>) is taken out of the LO's frequency.
/// </summary>
public sealed unsafe class LimeSdrSource : IIqSource
{
    /// <summary>16 times 240 kHz, as for the PlutoSDR: easy over USB 2 or 3, and a rate the channel filters take.</summary>
    /// <summary>The kind of radio this source drives.</summary>
    public RadioFamily Family => RadioFamily.Lime;

    public const double DefaultSampleRate = 3_840_000;

    /// <summary>Serial numbers of LimeSDRs start with this.</summary>
    public const string Prefix = "lime:";

    public static bool IsLimeSerial(string? serial) => serial is not null && serial.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>The LimeSDRs plugged in. Throws when LimeSuite is not installed.</summary>
    public static IReadOnlyList<RadioInfo> ListRadios()
    {
        LimeNative.Ensure();
        var found = new List<RadioInfo>();
        foreach (string entry in LimeNative.DeviceList())
            if (FromEntry(entry) is { } radio && !found.Contains(radio)) found.Add(radio);
        return found;
    }

    /// <summary>
    /// A radio from a line of LimeSuite's device list: "LimeSDR-USB, media=USB 3.0, module=FX3, addr=1d50:6108,
    /// serial=0009060B00471B24" (older LimeSuite: "USB 3.0 (LimeSDR-USB), media=USB, module=STREAM, serial=..., index=0").
    /// The serial number without its leading zeros, as LimeSuite shows it; the USB address when there is none.
    /// </summary>
    internal static RadioInfo? FromEntry(string entry)
    {
        if (string.IsNullOrWhiteSpace(entry)) return null;
        var fields = Fields(entry);
        string model = fields.GetValueOrDefault("name", "").Trim();
        int open = model.IndexOf('('), close = model.LastIndexOf(')');
        if (open >= 0 && close > open) model = model[(open + 1)..close].Trim();
        if (model.Length == 0) model = "LimeSDR";
        string serial = fields.GetValueOrDefault("serial", "").TrimStart('0');
        if (serial.Length == 0) serial = fields.GetValueOrDefault("addr", "");
        if (serial.Length == 0) serial = fields.GetValueOrDefault("index", "0");
        return new RadioInfo(model, Prefix + serial, RadioFamily.Lime);
    }

    // "name, key=value, key=value": the first field is the name.
    internal static Dictionary<string, string> Fields(string entry)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parts = entry.Split(", ");
        for (int k = 0; k < parts.Length; k++)
        {
            int eq = parts[k].IndexOf('=');
            if (k == 0 && eq < 0) map["name"] = parts[k];
            else if (eq > 0) map[parts[k][..eq].Trim()] = parts[k][(eq + 1)..].Trim();
        }
        return map;
    }

    // ---- the radio's own numbers --------------------------------------------------------------

    private const int StepDb = 3, TopGainDb = 73;
    private const float ClipLevel = 0.98f;
    private const int BlockSamples = 16384;               // 4.3 ms at 3.84 MS/s
    private const uint FifoSamples = 1 << 17;             // 34 ms at 3.84 MS/s
    private const double SettleSeconds = 0.002;           // for the LO to lock after a retune
    private const double OverloadFraction = 1e-4;         // of the samples at full scale, over a tenth of a second
    private const double DwellMs = 250;

    /// <summary>The highest gain step: 0 is 73 dB, each step 3 dB less, down to 1 dB.</summary>
    internal const int MaxStep = (TopGainDb - 1) / StepDb;       // 24
    internal static int GainOfStep(int step) => TopGainDb - StepDb * Math.Clamp(step, 0, MaxStep);

    /// <summary>The receive inputs offered: LimeSuite's list less "NONE" and the loopbacks (LB1, LB2).</summary>
    internal static List<string> UsableAntennas(IEnumerable<string> names) =>
        [.. names.Where(n => n.Length > 0 && !n.Equals("NONE", StringComparison.OrdinalIgnoreCase) && !n.StartsWith("LB", StringComparison.OrdinalIgnoreCase))];

    /// <summary>A receive input of a channel, LimeSuite's name for it, and its index in LimeSuite's list.</summary>
    internal sealed record Port(string Name, int Channel, string Lna, int Index);

    /// <summary>
    /// The socket's name for an input of a channel (0 is RX1): "LNAL" on channel 0 is RX1_L, as printed on the LimeSDR-USB;
    /// a name not of that form keeps it, after the channel ("RX1 Auto").
    /// </summary>
    internal static string PortName(int channel, string lna) =>
        lna.Length == 4 && lna.StartsWith("LNA", StringComparison.OrdinalIgnoreCase)
            ? $"RX{channel + 1}_{char.ToUpperInvariant(lna[3])}"
            : $"RX{channel + 1} {lna}";

    /// <summary>Every receive input of every channel, from LimeSuite's list for each, in order: RX1's, then RX2's.</summary>
    internal static List<Port> PortsOf(IReadOnlyList<IReadOnlyList<string>> namesByChannel)
    {
        var ports = new List<Port>();
        for (int ch = 0; ch < namesByChannel.Count; ch++)
        {
            var names = namesByChannel[ch];
            for (int k = 0; k < names.Count; k++)
                if (UsableAntennas([names[k]]).Count == 1) ports.Add(new Port(PortName(ch, names[k]), ch, names[k], k));
        }
        return ports;
    }

    /// <summary>The input to begin with: RX1_L (the scanner bands' socket on the LimeSDR-USB) when there is one, else the first.</summary>
    internal static string DefaultAntenna(IReadOnlyList<string> usable) =>
        usable.FirstOrDefault(a => a.Equals("RX1_L", StringComparison.OrdinalIgnoreCase)) ?? usable.FirstOrDefault() ?? "RX1_L";

    /// <summary>The LO to ask for so the radio, its reference off by <paramref name="ppm"/>, really tunes <paramref name="hz"/>.</summary>
    internal static double LoFor(double hz, double ppm) => hz / (1 + ppm / 1e6);

    // ---- state -------------------------------------------------------------------------------

    private readonly object _gate = new();        // the radio's settings and every call but the stream's own
    private readonly object _lifecycle = new();
    private nint _dev;
    private LimeNative.Stream* _stream;
    private Thread? _thread;
    private Timer? _housekeeping;
    private volatile bool _running, _overloaded, _outOfRange;
    private bool _rangeLogged, _autoGain = true, _biasT, _fmNotch;
    private int _gainStep, _activeStep;
    private double _ppm;
    private (double Low, double High) _range = (30e6, 3.8e9);
    private string _antenna = "RX1_L";
    private List<Port> _ports = [];
    private int _channel;                          // the receive channel of the antenna chosen: 0 is RX1
    private readonly Dictionary<long, int> _stepFor = [];      // by centre, in 100 kHz units: the step each tuning wanted
    private float[] _iq = [], _i = [], _q = [];

    // Retunes: the stream drops what was waiting when the LO moved, and a little more.
    private long _drop;
    private volatile bool _announceRetune = true;
    private long _retuneStart;
    private double _lastRetuneMs;

    // For the log: what LimeSuite says of the stream (overruns, dropped packets), the samples that came, and the retunes.
    private long _received, _droppedAfterRetune;
    private long _overruns, _underruns, _droppedPackets;
    private int _retunes, _refused;
    private double _retuneMsSum;
    private long _diagSince;
    private const double DiagnosticSeconds = 10;
    private float _peak;                           // the largest sample since the last log line, for the scaling

    // A diagnostic capture: one second of the samples as they reach the receiver, taken 20 s after each start (so auto
    // gain has settled) and on one frequency (a retune during it starts it again), to lime-capture.cf32 (interleaved
    // float I, Q) in the app's folder, with lime-capture.txt saying the frequency and gain it was taken at.
    private FileStream? _capture;
    private long _captureLeft, _captureSkip;
    private bool _captureHeader;
    private volatile bool _captureRetuned;

    // Level and overload since housekeeping last looked: written by the stream, read by housekeeping.
    private readonly object _levelLock = new();
    private double _powerSum;
    private long _powerCount, _clipped, _counted;

    public string? Serial { get; set; }
    public RadioInfo? Radio { get; private set; }
    public string Description { get; private set; } = "LimeSDR";
    public double SampleRate { get; private set; }
    public double CenterHz { get; private set; }
    public double UsableBandwidthHz => SampleRate * 0.8;
    public bool IsRunning => _running;
    public event IqHandler? Samples;
    public event Action<string>? Failed;

    public IReadOnlyList<string> Antennas { get; private set; } = ["RX1_L", "RX1_H", "RX1_W", "RX2_L", "RX2_H", "RX2_W"];
    public bool HasBiasT => false;
    public bool HasFmNotch => false;
    public bool Overloaded => _overloaded;
    public double LastRetuneMs => Volatile.Read(ref _lastRetuneMs);
    public int ActiveGainStep => _activeStep;
    public int MaxGainStep => MaxStep;
    public int MostGainSteps => MaxStep;
    public double GainDb => GainOfStep(_activeStep);

    public IReadOnlyList<RadioInfo> Radios()
    {
        var list = ListRadios();
        if (_running && Radio is { } mine && !list.Any(r => r.Serial == mine.Serial)) return [mine, .. list];
        return list;
    }

    // ---- start and stop -------------------------------------------------------------------------

    public void Start(double sampleRate, double centerHz)
    {
        lock (_lifecycle)
        lock (_gate)
        {
            if (_running) return;
            LimeNative.Ensure();
            var (entry, info) = Resolve();
            try
            {
                Open(entry, info, sampleRate, centerHz);
            }
            catch
            {
                Close();
                throw;
            }
            _running = true;
            _outOfRange = false;
            _announceRetune = true;
            _overloaded = false;
            Interlocked.Exchange(ref _drop, 0);
            TakeLevel();
            _received = _droppedAfterRetune = _overruns = _underruns = _droppedPackets = 0;
            _retunes = _refused = 0;
            _retuneMsSum = 0;
            _diagSince = Stopwatch.GetTimestamp();
            try
            {
                _capture?.Dispose();
                _capture = new FileStream(Path.Combine(AppFiles.Folder, "lime-capture.cf32"), FileMode.Create, FileAccess.Write);
                _captureSkip = (long)(20 * sampleRate);
                _captureLeft = (long)sampleRate;
                _captureHeader = false;
                _captureRetuned = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _capture = null;
            }
            _thread = new Thread(Stream) { IsBackground = true, Name = "LimeSDR stream", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
            _housekeeping = new Timer(_ => Housekeeping(), null, 100, 100);
            Log($"started at {sampleRate / 1e6:0.##} MS/s, {centerHz / 1e6:0.####} MHz, {_antenna}");
        }
    }

    // The device-list entry to open, and how the radio is to be called: the one asked for, or the first there is.
    private (string Entry, RadioInfo Info) Resolve()
    {
        var all = LimeNative.DeviceList().Select(e => (Entry: e, Info: FromEntry(e))).Where(d => d.Info is not null).ToList();
        if (Serial is { Length: > 0 } wanted)
        {
            foreach (var d in all)
                if (d.Info!.Serial == wanted) return (d.Entry, d.Info);
            throw new InvalidOperationException($"LimeSDR {wanted[Prefix.Length..]} not found. Check that it is plugged in and that no other program is using it.");
        }
        if (all.Count > 0) return (all[0].Entry, all[0].Info!);
        throw new InvalidOperationException("No LimeSDR found. Check that it is plugged in and that its USB driver is installed.");
    }

    private void Open(string entry, RadioInfo info, double sampleRate, double centerHz)
    {
        nint dev;
        fixed (byte* e = LimeNative.Info(entry))
            if (LimeNative.Open(&dev, e, 0) != 0 || dev == 0)
                throw new InvalidOperationException($"Could not open the {info.Model}: {LimeNative.LastError()}. "
                    + "Check that it is plugged in and that no other program is using it.");
        _dev = dev;
        Radio = info;
        Description = $"{info.Model} {info.Serial[Prefix.Length..]}";
        Check(LimeNative.Init(_dev), "set it up");

        // Every receive input of every channel, by its socket's name.
        int channels = Math.Clamp(LimeNative.GetNumChannels(_dev, LimeNative.Rx), 1, 4);
        var byChannel = new List<IReadOnlyList<string>>();
        for (int ch = 0; ch < channels; ch++)
        {
            var names = new byte[8 * LimeNative.NameBytes];
            int count;
            fixed (byte* n = names) count = LimeNative.GetAntennaList(_dev, LimeNative.Rx, (nuint)ch, n);
            byChannel.Add([.. Enumerable.Range(0, Math.Clamp(count, 0, 8)).Select(k => LimeNative.Text(names.AsSpan(k * LimeNative.NameBytes, LimeNative.NameBytes)))]);
        }
        _ports = PortsOf(byChannel);
        if (_ports.Count > 0) Antennas = [.. _ports.Select(p => p.Name)];
        if (!Antennas.Contains(_antenna)) _antenna = DefaultAntenna(Antennas);
        _channel = _ports.FirstOrDefault(p => p.Name == _antenna)?.Channel ?? 0;
        Check(LimeNative.EnableChannel(_dev, LimeNative.Rx, (nuint)_channel, 1), "switch on its receiver");

        LimeNative.Range range;
        if (LimeNative.GetLOFrequencyRange(_dev, LimeNative.Rx, &range) == 0 && range.Max > range.Min) _range = (range.Min, range.Max);
        if (!(centerHz >= _range.Low && centerHz <= _range.High)) throw new InvalidOperationException(RangeText(centerHz));

        Check(LimeNative.SetSampleRate(_dev, sampleRate, 0), "set the sample rate");
        double host = 0, rf = 0;
        if (LimeNative.GetSampleRate(_dev, LimeNative.Rx, (nuint)_channel, &host, &rf) == 0 && Math.Abs(host - sampleRate) > 1)
            throw new InvalidOperationException($"The {info.Model} would not run at {sampleRate / 1e6:0.###} MS/s (it gave {host / 1e6:0.###}).");
        Log($"rate {host / 1e6:0.####} MS/s (ADC {rf / 1e6:0.###} MS/s), inputs {string.Join(" ", Antennas)}, tunes {_range.Low / 1e6:0.#}-{_range.High / 1e6:0} MHz");
        SampleRate = sampleRate;
        // The analogue filter a little wider than the band taken (LimeSuite's least is 1.4 MHz).
        _ = LimeNative.SetLPFBW(_dev, LimeNative.Rx, (nuint)_channel, Math.Max(sampleRate, 1.5e6));
        SelectAntenna();

        Check(LimeNative.SetLOFrequency(_dev, LimeNative.Rx, (nuint)_channel, LoFor(centerHz, _ppm)), "tune it");
        CenterHz = centerHz;
        _activeStep = _autoGain && _stepFor.TryGetValue(Key(centerHz), out int s) ? Math.Max(s, _gainStep) : _gainStep;
        WriteGain(_activeStep);
        // The DC offset and I/Q balance, measured once here (it takes a moment; a failure is said, not fatal).
        // No DC and I/Q calibration: LimeSuite's runs on the chip's microcontroller through a loopback, and a LimeSDR-USB
        // calibrated so received only its own noise. The channels are held well off the centre, where the DC offset is
        // not, and the image left uncalibrated is far below a signal (as in SDR++ and gqrx, which do not calibrate).
        Log($"set up at {centerHz / 1e6:0.####} MHz: {ReadBack()}");

        _stream = (LimeNative.Stream*)NativeMemory.AllocZeroed((nuint)sizeof(LimeNative.Stream));
        _stream->IsTx = 0;
        _stream->Channel = (uint)_channel;
        _stream->FifoSize = FifoSamples;
        _stream->ThroughputVsLatency = 0.5f;
        _stream->DataFmt = 0;          // floats, full scale +-1
        _stream->LinkFmt = 0;
        Check(LimeNative.SetupStream(_dev, _stream), "set up its stream");
        Check(LimeNative.StartStream(_stream), "start its stream");
    }

    // What the chip says now: the input (LimeSuite's name for it, and ours) and the gain.
    private string ReadBack()
    {
        int index = LimeNative.GetAntenna(_dev, LimeNative.Rx, (nuint)_channel);
        string name = _ports.FirstOrDefault(p => p.Channel == _channel && p.Index == index)?.Name ?? "?";
        uint gain = 0;
        string gainText = LimeNative.GetGaindB(_dev, LimeNative.Rx, (nuint)_channel, &gain) == 0 ? $"{gain} dB" : "unknown";
        return $"input {index} ({name}, wanted {_antenna}), gain {gainText} (wanted {GainOfStep(_activeStep)} dB), RX{_channel + 1}";
    }

    private void SelectAntenna()
    {
        if (_ports.FirstOrDefault(p => p.Name == _antenna) is { } port)
            Check(LimeNative.SetAntenna(_dev, LimeNative.Rx, (nuint)port.Channel, (nuint)port.Index), $"choose its {_antenna} input");
    }

    public void Stop()
    {
        lock (_lifecycle)
        {
            Timer? timer;
            Thread? thread;
            lock (_gate)
            {
                if (!_running) return;
                _running = false;
                timer = _housekeeping;
                _housekeeping = null;
                thread = _thread;
                _thread = null;
            }
            timer?.Dispose();
            // The stream's read waits at most a second; not from the stream itself (a failure stops from the pool).
            if (thread is not null && thread != Thread.CurrentThread) thread.Join(5000);
            if (thread is null || !thread.IsAlive)
            {
                _capture?.Dispose();
                _capture = null;
            }
            lock (_gate) Close();
            Log("stopped");
        }
    }

    private void Close()
    {
        if (_stream != null)
        {
            if (_dev != 0)
            {
                _ = LimeNative.StopStream(_stream);
                _ = LimeNative.DestroyStream(_dev, _stream);
            }
            NativeMemory.Free(_stream);
            _stream = null;
        }
        if (_dev != 0)
        {
            _ = LimeNative.EnableChannel(_dev, LimeNative.Rx, (nuint)_channel, 0);
            _ = LimeNative.Close(_dev);
            _dev = 0;
        }
    }

    public void Dispose() => Stop();

    // ---- controls -------------------------------------------------------------------------------

    private static long Key(double centerHz) => (long)Math.Round(centerHz / 100e3);

    public void Tune(double centerHz)
    {
        lock (_gate)
        {
            if (!_running)
            {
                CenterHz = centerHz;
                return;
            }
            _retuneStart = Stopwatch.GetTimestamp();
            if (!(centerHz >= _range.Low && centerHz <= _range.High))
            {
                // Out of range: silence there, and the retune said, so a listener waiting for it does not wait for ever.
                if (!_rangeLogged) Log(RangeText(centerHz));
                _rangeLogged = true;
                CenterHz = centerHz;
                _outOfRange = true;
                _announceRetune = true;
                return;
            }
            bool wasOut = _outOfRange;
            _outOfRange = false;
            if (_autoGain && !wasOut)
            {
                if (_stepFor.Count > 4096) _stepFor.Clear();
                _stepFor[Key(CenterHz)] = _activeStep;
            }
            int step = _autoGain && _stepFor.TryGetValue(Key(centerHz), out int s) ? Math.Max(s, _gainStep) : _gainStep;
            // Until the LO has moved, nothing the stream reads is of the new frequency.
            Interlocked.Exchange(ref _drop, long.MaxValue);
            int r = LimeNative.SetLOFrequency(_dev, LimeNative.Rx, (nuint)_channel, LoFor(centerHz, _ppm));
            // The LMS7002M's synthesizer now and then fails to lock ("cannot deliver frequency"): a second try mostly does.
            for (int attempt = 0; r != 0 && attempt < 2; attempt++)
                r = LimeNative.SetLOFrequency(_dev, LimeNative.Rx, (nuint)_channel, LoFor(centerHz, _ppm));
            CenterHz = centerHz;
            _captureRetuned = true;
            _retunes++;
            if (r != 0)
            {
                _refused++;
                Log($"retune to {centerHz / 1e6:0.####} MHz refused: {LimeNative.LastError()}");
                _outOfRange = true;
                Interlocked.Exchange(ref _drop, 0);
                _announceRetune = true;
                return;
            }
            if (step != _activeStep || wasOut) WriteGain(step);
            TakeLevel();
            // What was waiting in the FIFO when the LO moved, and a little more for it to settle, is the old frequency's.
            LimeNative.StreamStatus status;
            long waiting = _stream != null && LimeNative.GetStreamStatus(_stream, &status) == 0 ? status.FifoFilledCount : FifoSamples;
            long dropping = waiting + (long)(SettleSeconds * SampleRate) + BlockSamples;
            Interlocked.Add(ref _droppedAfterRetune, dropping);
            Interlocked.Exchange(ref _drop, dropping);
        }
    }

    private string RangeText(double hz) =>
        $"{hz / 1e6:0.###} MHz is outside the LimeSDR's tuning range of {_range.Low / 1e6:0.#} to {_range.High / 1e6:0} MHz.";

    private void WriteGain(int step)
    {
        step = Math.Clamp(step, 0, MaxStep);
        if (_dev != 0 && LimeNative.SetGaindB(_dev, LimeNative.Rx, (nuint)_channel, (uint)GainOfStep(step)) == 0) _activeStep = step;
    }

    public string Antenna
    {
        get => _antenna;
        set
        {
            lock (_lifecycle)
            {
                lock (_gate)
                {
                    if (!Antennas.Contains(value) || value == _antenna) return;
                    _antenna = value;
                    if (!_running) return;
                    // The same channel: LimeSuite switches the input while it streams.
                    if (_ports.FirstOrDefault(p => p.Name == value)?.Channel == _channel)
                    {
                        SelectAntenna();
                        return;
                    }
                }
                // The other channel (RX1 to RX2): its own stream, so stop and start again on it.
                Restart();
            }
        }
    }

    private void Restart()
    {
        double rate = SampleRate, center = CenterHz;
        string? serial = Serial;
        try
        {
            Serial = Radio?.Serial ?? serial;
            Stop();
            Start(rate, center);
        }
        catch (Exception e) { Failed?.Invoke(e.Message); }
        finally { Serial = serial; }
    }

    public bool BiasT { get => _biasT; set => _biasT = value; }
    public bool FmNotch { get => _fmNotch; set => _fmNotch = value; }

    public double Ppm
    {
        get => _ppm;
        set
        {
            lock (_gate)
            {
                if (!double.IsFinite(value) || value == _ppm) return;
                _ppm = value;
                if (_running && !_outOfRange) _ = LimeNative.SetLOFrequency(_dev, LimeNative.Rx, (nuint)_channel, LoFor(CenterHz, _ppm));
            }
        }
    }

    public bool AutoGain
    {
        get => _autoGain;
        set
        {
            lock (_gate)
            {
                _autoGain = value;
                if (!value && _running) WriteGain(_gainStep);
            }
        }
    }

    public int GainStep
    {
        get => _gainStep;
        set
        {
            lock (_gate)
            {
                _gainStep = Math.Max(0, value);
                if (_running && (!_autoGain || _activeStep < _gainStep)) WriteGain(_gainStep);
            }
        }
    }

    // Ten times a second: overload, and automatic gain from the level of the samples.
    private void Housekeeping()
    {
        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            if (!_running) return;
            Diagnose();
            var (dbfs, clipped) = TakeLevel();
            if (clipped is double c) _overloaded = c > OverloadFraction;
            if (!_autoGain || Interlocked.Read(ref _drop) > 0 || _outOfRange
                || Stopwatch.GetElapsedTime(_retuneStart).TotalMilliseconds < DwellMs || dbfs is not double level)
                return;
            int next = Pluto.PlutoSource.NextStep(_activeStep, level, _overloaded, _gainStep, MaxStep);
            if (next != _activeStep) WriteGain(next);
        }
        catch { }
        finally { Monitor.Exit(_gate); }
    }

    // Under _gate, ten times a second: LimeSuite's counts of the stream's troubles (each call gives those since the last),
    // and every ten seconds, when something is amiss or the radio has retuned, a line in the log.
    private void Diagnose()
    {
        if (_stream == null) return;
        LimeNative.StreamStatus status;
        if (LimeNative.GetStreamStatus(_stream, &status) == 0)
        {
            _overruns += status.Overrun;
            _underruns += status.Underrun;
            _droppedPackets += status.DroppedPackets;
        }
        double seconds = Stopwatch.GetElapsedTime(_diagSince).TotalSeconds;
        if (seconds < DiagnosticSeconds) return;
        long received = Interlocked.Exchange(ref _received, 0);
        float peak = _peak;
        _peak = 0;
        double rate = received / seconds;
        bool slow = SampleRate > 0 && Math.Abs(rate - SampleRate) > 0.02 * SampleRate;
        if (slow || _overruns > 0 || _droppedPackets > 0 || _retunes > 0)
            Log($"last {seconds:0} s: {rate / 1e6:0.###} MS/s came (of {SampleRate / 1e6:0.###}), overruns {_overruns}, "
                + $"dropped packets {_droppedPackets}, retunes {_retunes} ({_refused} refused), "
                + $"{(_retunes > _refused ? _retuneMsSum / (_retunes - _refused) : 0):0.#} ms and "
                + $"{(_retunes > 0 ? Interlocked.Exchange(ref _droppedAfterRetune, 0) / _retunes : 0)} samples set aside each, gain {GainOfStep(_activeStep)} dB, "
                + $"largest sample {peak:0.0000}; {ReadBack()}"
                + (_overloaded ? ", overloaded" : ""));
        _overruns = _underruns = _droppedPackets = 0;
        _retunes = _refused = 0;
        _retuneMsSum = 0;
        Interlocked.Exchange(ref _droppedAfterRetune, 0);
        _diagSince = Stopwatch.GetTimestamp();
    }

    private (double? Dbfs, double? Clipped) TakeLevel()
    {
        double sum;
        long count, clipped, counted;
        lock (_levelLock)
        {
            (sum, count, clipped, counted) = (_powerSum, _powerCount, _clipped, _counted);
            _powerSum = 0;
            _powerCount = _clipped = _counted = 0;
        }
        return (count >= 2000 ? 10 * Math.Log10(sum / count + 1e-12) : null, counted > 0 ? (double)clipped / counted : null);
    }

    // ---- the stream ------------------------------------------------------------------------------

    private void Stream()
    {
        var stream = _stream;
        _iq = new float[2 * BlockSamples];
        _i = new float[BlockSamples];
        _q = new float[BlockSamples];
        while (_running)
        {
            int got;
            fixed (float* p = _iq) got = LimeNative.RecvStream(stream, p, BlockSamples, null, 1000);
            if (!_running) break;
            if (got < 0)
            {
                string why = LimeNative.LastError();
                Log($"stream stopped: {why}");
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Stop();
                    Failed?.Invoke($"The {Radio?.Model ?? "LimeSDR"} stopped sending samples ({why}). Check its USB cable, then switch it on.");
                });
                return;
            }
            if (got == 0) continue;
            Interlocked.Add(ref _received, got);
            // After a retune: what the FIFO held when the LO moved, and the settling, are the old frequency's.
            long drop = Interlocked.Read(ref _drop);
            int start = 0;
            if (drop > 0)
            {
                if (drop == long.MaxValue) continue;          // the LO write is still going
                long left = drop - got;
                if (Interlocked.CompareExchange(ref _drop, Math.Max(left, 0), drop) != drop) continue;   // retuned again meanwhile
                if (left >= 0) continue;
                start = (int)drop;                            // the rest of this block is the new frequency's
                double ms = Stopwatch.GetElapsedTime(Volatile.Read(ref _retuneStart)).TotalMilliseconds;
                Volatile.Write(ref _lastRetuneMs, ms);
                lock (_levelLock) _retuneMsSum += ms;
                _announceRetune = true;
            }
            if (_capture is { } file) Capture(file, start, got - start);
            Deliver(start, got - start);
        }
    }

    // The samples the receiver gets, for the diagnostic capture: after the skip, one second on one frequency.
    private void Capture(FileStream file, int start, int n)
    {
        try
        {
            if (_captureRetuned)
            {
                _captureRetuned = false;
                if (_captureHeader)
                {
                    file.SetLength(0);
                    file.Position = 0;
                    _captureLeft = (long)SampleRate;
                    _captureHeader = false;
                }
            }
            if (_captureSkip > 0)
            {
                long skip = Math.Min(_captureSkip, n);
                _captureSkip -= skip;
                start += (int)skip;
                n -= (int)skip;
            }
            int take = (int)Math.Min(n, _captureLeft);
            if (take <= 0) return;
            if (!_captureHeader)
            {
                _captureHeader = true;
                File.WriteAllText(Path.Combine(AppFiles.Folder, "lime-capture.txt"),
                    $"center_hz={CenterHz:R}\nrate={SampleRate:R}\nantenna={_antenna}\nchannel={_channel}\ngain_db={GainOfStep(_activeStep)}\nformat=cf32 (float I, float Q)\n");
            }
            file.Write(MemoryMarshal.AsBytes(_iq.AsSpan(2 * start, 2 * take)));
            _captureLeft -= take;
            if (_captureLeft <= 0)
            {
                file.Dispose();
                _capture = null;
                Log($"wrote one second of samples to lime-capture.cf32 at {CenterHz / 1e6:0.####} MHz, gain {GainOfStep(_activeStep)} dB");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            file.Dispose();
            _capture = null;
        }
    }

    // The samples from start, n of them, to the listeners.
    private void Deliver(int start, int n)
    {
        if (_outOfRange)
        {
            Array.Clear(_i, 0, n);
            Array.Clear(_q, 0, n);
            Samples?.Invoke(_i.AsSpan(0, n), _q.AsSpan(0, n), Interlocked.Exchange(ref _announceRetune, false));
            return;
        }
        double sum = 0;
        long clipped = 0;
        int m = 0;
        for (int k = 0; k < n; k++)
        {
            float fi = _iq[2 * (start + k)], fq = _iq[2 * (start + k) + 1];
            float a = Math.Max(Math.Abs(fi), Math.Abs(fq));
            if (a > _peak) _peak = a;
            if (fi >= ClipLevel || fi <= -ClipLevel || fq >= ClipLevel || fq <= -ClipLevel) clipped++;
            _i[k] = fi;
            _q[k] = fq;
            if ((k & 7) == 0)
            {
                sum += fi * fi + fq * fq;
                m++;
            }
        }
        lock (_levelLock)
        {
            _powerSum += sum;
            _powerCount += m;
            _clipped += clipped;
            _counted += n;
        }
        bool retuned = Interlocked.Exchange(ref _announceRetune, false);
        Samples?.Invoke(_i.AsSpan(0, n), _q.AsSpan(0, n), retuned);
    }

    private void Check(int result, string doing)
    {
        if (result != 0) throw new InvalidOperationException($"Could not {doing} on the {Radio?.Model ?? "LimeSDR"}: {LimeNative.LastError()}.");
    }

    private void Log(string what) => RadioLog.Write($"{Description}: {what}");
}
