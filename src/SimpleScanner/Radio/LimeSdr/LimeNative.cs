// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Runtime.InteropServices;
using System.Text;

namespace SimpleScanner.Radio.LimeSdr;

/// <summary>
/// The calls of LimeSuite's C API (lime/LimeSuite.h, the "LMS API") the scanner needs, for the LimeSDR-USB and the
/// other LMS7002M radios LimeSuite drives. Bound by hand, as libiio and librtlsdr are: the library is optional, and a
/// missing one is said plainly when a LimeSDR is wanted. Every call is cdecl; bool is one byte, size_t a pointer's width.
/// </summary>
internal static unsafe class LimeNative
{
    private static readonly object Gate = new();
    private static bool _tried;
    private static string? _missing;

    /// <summary>lms_stream_t, as LimeSuite lays it out.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Stream
    {
        public nuint Handle;              // size_t, set by LMS_SetupStream
        public byte IsTx;                 // bool
        public uint Channel;
        public uint FifoSize;             // samples
        public float ThroughputVsLatency; // 0 lowest latency .. 1 most throughput
        public int DataFmt;               // 0 F32 (+-1), 1 I16, 2 I12
        public int LinkFmt;               // 0 the default for the data format
    }

    /// <summary>lms_stream_status_t.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StreamStatus
    {
        public byte Active;
        public uint FifoFilledCount, FifoSize, Underrun, Overrun, DroppedPackets;
        public double SampleRate, LinkRate;
        public ulong Timestamp;
    }

    /// <summary>lms_range_t.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Range
    {
        public double Min, Max, Step;
    }

    public const int InfoBytes = 256, NameBytes = 16;
    public const byte Rx = 0;

    public static delegate* unmanaged[Cdecl]<byte*, int> GetDeviceList;
    public static delegate* unmanaged[Cdecl]<nint*, byte*, nint, int> Open;
    public static delegate* unmanaged[Cdecl]<nint, int> Close;
    public static delegate* unmanaged[Cdecl]<nint, int> Init;
    public static delegate* unmanaged[Cdecl]<nint, byte, int> GetNumChannels;
    public static delegate* unmanaged[Cdecl]<nint, byte, nuint, byte, int> EnableChannel;
    public static delegate* unmanaged[Cdecl]<nint, double, nuint, int> SetSampleRate;
    public static delegate* unmanaged[Cdecl]<nint, byte, nuint, double*, double*, int> GetSampleRate;
    public static delegate* unmanaged[Cdecl]<nint, byte, nuint, double, int> SetLOFrequency;
    public static delegate* unmanaged[Cdecl]<nint, byte, Range*, int> GetLOFrequencyRange;
    public static delegate* unmanaged[Cdecl]<nint, byte, nuint, byte*, int> GetAntennaList;
    public static delegate* unmanaged[Cdecl]<nint, byte, nuint, nuint, int> SetAntenna;
    public static delegate* unmanaged[Cdecl]<nint, byte, nuint, int> GetAntenna;
    public static delegate* unmanaged[Cdecl]<nint, byte, nuint, uint*, int> GetGaindB;
    public static delegate* unmanaged[Cdecl]<nint, byte, nuint, uint, int> SetGaindB;
    public static delegate* unmanaged[Cdecl]<nint, byte, nuint, double, int> SetLPFBW;
    public static delegate* unmanaged[Cdecl]<nint, byte, nuint, double, uint, int> Calibrate;
    public static delegate* unmanaged[Cdecl]<nint, Stream*, int> SetupStream;
    public static delegate* unmanaged[Cdecl]<nint, Stream*, int> DestroyStream;
    public static delegate* unmanaged[Cdecl]<Stream*, int> StartStream;
    public static delegate* unmanaged[Cdecl]<Stream*, int> StopStream;
    public static delegate* unmanaged[Cdecl]<Stream*, void*, nuint, void*, uint, int> RecvStream;
    public static delegate* unmanaged[Cdecl]<Stream*, StreamStatus*, int> GetStreamStatus;
    public static delegate* unmanaged[Cdecl]<byte*> GetLastErrorMessage;

    /// <summary>Loads LimeSuite once. Throws <see cref="InvalidOperationException"/>, saying what to install, when it is not there.</summary>
    public static void Ensure()
    {
        lock (Gate)
        {
            if (!_tried)
            {
                _tried = true;
                _missing = Load();
            }
            if (_missing is not null) throw new InvalidOperationException(_missing);
        }
    }

    private static string[] Candidates() =>
        OperatingSystem.IsWindows() ? ["LimeSuite.dll", @"C:\Program Files\PothosSDR\bin\LimeSuite.dll"]
        : OperatingSystem.IsMacOS() ? ["/opt/homebrew/lib/libLimeSuite.dylib", "/usr/local/lib/libLimeSuite.dylib", "libLimeSuite.dylib"]
        : ["libLimeSuite.so.23.11-1", "libLimeSuite.so.22.09-1", "libLimeSuite.so.20.10-1", "libLimeSuite.so", "/usr/local/lib/libLimeSuite.so"];

    private static string? Load()
    {
        nint lib = 0;
        foreach (string c in Candidates())
            if (NativeLibrary.TryLoad(c, out lib)) break;
        if (lib == 0)
            return "LimeSuite is not installed. A LimeSDR needs it: on Windows LimeSuite.dll (from Lime's LimeSuite installer, "
                + "PothosSDR or radioconda) beside SimpleScanner or on the PATH, with the LimeSDR's USB driver; on Linux the "
                + "package limesuite (liblimesuite); on macOS `brew install limesuite`.";
        try
        {
            nint F(string name) => NativeLibrary.GetExport(lib, name);
            GetDeviceList = (delegate* unmanaged[Cdecl]<byte*, int>)F("LMS_GetDeviceList");
            Open = (delegate* unmanaged[Cdecl]<nint*, byte*, nint, int>)F("LMS_Open");
            Close = (delegate* unmanaged[Cdecl]<nint, int>)F("LMS_Close");
            Init = (delegate* unmanaged[Cdecl]<nint, int>)F("LMS_Init");
            GetNumChannels = (delegate* unmanaged[Cdecl]<nint, byte, int>)F("LMS_GetNumChannels");
            EnableChannel = (delegate* unmanaged[Cdecl]<nint, byte, nuint, byte, int>)F("LMS_EnableChannel");
            SetSampleRate = (delegate* unmanaged[Cdecl]<nint, double, nuint, int>)F("LMS_SetSampleRate");
            GetSampleRate = (delegate* unmanaged[Cdecl]<nint, byte, nuint, double*, double*, int>)F("LMS_GetSampleRate");
            SetLOFrequency = (delegate* unmanaged[Cdecl]<nint, byte, nuint, double, int>)F("LMS_SetLOFrequency");
            GetLOFrequencyRange = (delegate* unmanaged[Cdecl]<nint, byte, Range*, int>)F("LMS_GetLOFrequencyRange");
            GetAntennaList = (delegate* unmanaged[Cdecl]<nint, byte, nuint, byte*, int>)F("LMS_GetAntennaList");
            SetAntenna = (delegate* unmanaged[Cdecl]<nint, byte, nuint, nuint, int>)F("LMS_SetAntenna");
            GetAntenna = (delegate* unmanaged[Cdecl]<nint, byte, nuint, int>)F("LMS_GetAntenna");
            GetGaindB = (delegate* unmanaged[Cdecl]<nint, byte, nuint, uint*, int>)F("LMS_GetGaindB");
            SetGaindB = (delegate* unmanaged[Cdecl]<nint, byte, nuint, uint, int>)F("LMS_SetGaindB");
            SetLPFBW = (delegate* unmanaged[Cdecl]<nint, byte, nuint, double, int>)F("LMS_SetLPFBW");
            Calibrate = (delegate* unmanaged[Cdecl]<nint, byte, nuint, double, uint, int>)F("LMS_Calibrate");
            SetupStream = (delegate* unmanaged[Cdecl]<nint, Stream*, int>)F("LMS_SetupStream");
            DestroyStream = (delegate* unmanaged[Cdecl]<nint, Stream*, int>)F("LMS_DestroyStream");
            StartStream = (delegate* unmanaged[Cdecl]<Stream*, int>)F("LMS_StartStream");
            StopStream = (delegate* unmanaged[Cdecl]<Stream*, int>)F("LMS_StopStream");
            RecvStream = (delegate* unmanaged[Cdecl]<Stream*, void*, nuint, void*, uint, int>)F("LMS_RecvStream");
            GetStreamStatus = (delegate* unmanaged[Cdecl]<Stream*, StreamStatus*, int>)F("LMS_GetStreamStatus");
            GetLastErrorMessage = (delegate* unmanaged[Cdecl]<byte*>)F("LMS_GetLastErrorMessage");
        }
        catch (EntryPointNotFoundException e)
        {
            return $"The LimeSuite installed is missing a call SimpleScanner needs ({e.Message}). Install LimeSuite 20.10 or newer.";
        }
        return null;
    }

    /// <summary>What LimeSuite last said went wrong, or a plain word when it said nothing.</summary>
    public static string LastError()
    {
        string? text = GetLastErrorMessage != null ? Marshal.PtrToStringUTF8((nint)GetLastErrorMessage()) : null;
        return string.IsNullOrWhiteSpace(text) ? "no reason given" : text.Trim();
    }

    /// <summary>The device list's entries: each a line as LimeSuite writes it ("LimeSDR-USB, media=USB 3.0, ..., serial=...").</summary>
    public static List<string> DeviceList()
    {
        int count = GetDeviceList(null);
        if (count <= 0) return [];
        var buffer = new byte[(count + 4) * InfoBytes];
        fixed (byte* b = buffer) count = Math.Min(GetDeviceList(b), count + 4);
        var list = new List<string>();
        for (int k = 0; k < count; k++) list.Add(Text(buffer.AsSpan(k * InfoBytes, InfoBytes)));
        return list;
    }

    /// <summary>A NUL-terminated string from a fixed buffer.</summary>
    public static string Text(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end >= 0 ? bytes[..end] : bytes).Trim();
    }

    public static byte[] Info(string entry)
    {
        var b = new byte[InfoBytes];
        Encoding.UTF8.GetBytes(entry.AsSpan(0, Math.Min(entry.Length, InfoBytes - 1)), b);
        return b;
    }
}
