// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using CommunityToolkit.Mvvm.ComponentModel;
using SimpleScanner.Dsp;

namespace SimpleScanner.ViewModels;

// The leveller and tone control: each call brought to one loudness and made clearer (see Dsp.AudioShaper).
public partial class RadioViewModel
{
    public const string Custom = "Custom";

    public static string[] Levellers { get; } = ["Off", "Light", "Medium", "Strong"];

    /// <summary>Tone presets: low, mid and high, in dB.</summary>
    public static IReadOnlyList<(string Name, double Low, double Mid, double High)> TonePresets { get; } =
    [
        ("Flat", 0, 0, 0),
        ("Voice clarity", -6, 4, 0),
        ("Less hiss", 0, 2, -8),
    ];

    public static IReadOnlyList<string> Tones { get; } = [.. TonePresets.Select(p => p.Name), Custom];

    /// <summary>Off, Light, Medium or Strong.</summary>
    [ObservableProperty] private string _leveller = "Off";
    [ObservableProperty] private double _eqLowDb;
    [ObservableProperty] private double _eqMidDb;
    [ObservableProperty] private double _eqHighDb;

    /// <summary>The preset the three sliders match, or Custom; choosing a preset sets them.</summary>
    public string Tone
    {
        get => TonePresets.FirstOrDefault(p => p.Low == EqLowDb && p.Mid == EqMidDb && p.High == EqHighDb).Name ?? Custom;
        set
        {
            var preset = TonePresets.FirstOrDefault(p => p.Name == value);
            if (preset.Name is null) return;
            _shapingQuiet = true;
            EqLowDb = preset.Low;
            EqMidDb = preset.Mid;
            EqHighDb = preset.High;
            _shapingQuiet = false;
            ApplyShaping();
        }
    }

    public string EqLowText => DbText(EqLowDb);
    public string EqMidText => DbText(EqMidDb);
    public string EqHighText => DbText(EqHighDb);

    private bool _shapingQuiet;

    private static string DbText(double db) => db == 0 ? "0 dB" : $"{db:+0;-0} dB";

    private static double Db(double db) => double.IsFinite(db) ? Math.Round(Math.Clamp(db, -AudioShaping.MaxDb, AudioShaping.MaxDb)) : 0;

    partial void OnLevellerChanged(string value) => ApplyShaping();
    partial void OnEqLowDbChanged(double value) => ApplyShaping();
    partial void OnEqMidDbChanged(double value) => ApplyShaping();
    partial void OnEqHighDbChanged(double value) => ApplyShaping();

    private void ApplyShaping()
    {
        if (_shapingQuiet) return;
        int level = Math.Max(0, Array.IndexOf(Levellers, Leveller));
        _rx.Shaping = new AudioShaping(level, Db(EqLowDb), Db(EqMidDb), Db(EqHighDb));
        OnPropertyChanged(nameof(Tone));
        OnPropertyChanged(nameof(EqLowText));
        OnPropertyChanged(nameof(EqMidText));
        OnPropertyChanged(nameof(EqHighText));
        if (!_loading) Dirty = true;
    }

    private void LoadShaping(RadioSettings s)
    {
        _shapingQuiet = true;
        Leveller = Levellers.Contains(s.Leveller) ? s.Leveller : "Off";
        EqLowDb = Db(s.EqLowDb);
        EqMidDb = Db(s.EqMidDb);
        EqHighDb = Db(s.EqHighDb);
        _shapingQuiet = false;
        ApplyShaping();
    }

    private void WriteShaping(RadioSettings s)
    {
        s.Leveller = Leveller;
        s.EqLowDb = Db(EqLowDb);
        s.EqMidDb = Db(EqMidDb);
        s.EqHighDb = Db(EqHighDb);
    }
}
