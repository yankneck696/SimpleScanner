// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using SimpleScanner.Radio;
using SimpleScanner.Radio.SdrPlay;
using System.Globalization;
using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleScanner.Dsp;

namespace SimpleScanner.ViewModels;

/// <summary>A choice in a drop-down: what it says and the value behind it.</summary>
public sealed record Choice(string Label, double Value)
{
    public override string ToString() => Label;
}

/// <summary>A stored channel as a row in the memory list.</summary>
/// <param name="scanned">Whether the radio selected scans a channel.</param>
/// <param name="setScan">Ticks or unticks a channel for the radio selected.</param>
public sealed partial class MemoryRow(MemoryChannel channel, Func<MemoryChannel, bool> scanned, Action<MemoryChannel, bool> setScan, Action changed) : ObservableObject
{
    public MemoryChannel Channel { get; } = channel;
    public string Name => Channel.Name.Length > 0 ? Channel.Name : Channel.Description ?? Channel.Agency ?? "";
    /// <summary>The frequency, then what the channel is for if that is known, otherwise its groups.</summary>
    public string Detail => $"{Channel.FrequencyHz / 1e6:0.0000}  " + (Channel.Tag is { Length: > 0 } tag
        ? string.Join(" · ", new[] { Channel.Agency, tag }.Where(t => !string.IsNullOrEmpty(t)))
        : string.Join(", ", Channel.Groups));

    /// <summary>The Channels table's columns.</summary>
    public string FrequencyText => (Channel.FrequencyHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture);
    public string ModeText => Channel.Mode?.ToString().ToUpperInvariant() ?? "Auto";
    /// <summary>The channel's own groups, then its location (the group the program makes from it).</summary>
    public string GroupsText => string.Join(", ", Channel.Groups.Append(Channel.Location ?? "").Where(g => g.Length > 0));
    public string TagText => Channel.Tag ?? "";

    /// <summary>The radio selected scans this channel.</summary>
    public bool Scan
    {
        get => scanned(Channel);
        set
        {
            if (Scan == value) return;
            setScan(Channel, value);
            OnPropertyChanged();
            changed();
        }
    }

    /// <summary>The tick may be another one: the radio selected has become another.</summary>
    public void ScanChanged() => OnPropertyChanged(nameof(Scan));
}

/// <summary>
/// A frequency of the selected radio's groups, as a line of the In the scan list. Its tick is that radio's
/// tick for the stored channels on that frequency.
/// </summary>
public sealed partial class ActiveFrequency(double place, double hz, string frequency, string name, bool scan, Action<ActiveFrequency> changed) : ObservableObject
{
    /// <summary>The frequency in steps of 100 Hz: stored channels with the same one are one line.</summary>
    public double Place { get; } = place;
    public double Hz { get; } = hz;
    /// <summary>The radio selected is on this frequency: the line is marked.</summary>
    [ObservableProperty] private bool _isTuned;
    public string Frequency { get; } = frequency;
    public string Name { get; } = name;

    public bool Scan
    {
        get => scan;
        set
        {
            if (scan == value) return;
            scan = value;
            OnPropertyChanged();
            changed(this);
        }
    }

    /// <summary>Show a tick that was changed elsewhere, without passing it on.</summary>
    public void Show(bool value)
    {
        if (scan == value) return;
        scan = value;
        OnPropertyChanged(nameof(Scan));
    }
}

/// <summary>A memory group as a tick box in the group selector.</summary>
public sealed partial class GroupRow(string name, bool selected, Action changed) : ObservableObject
{
    public string Name { get; } = name;
    /// <summary>Made by the program from a tag, not by the user.</summary>
    public bool IsAuto { get; } = MemoryStore.IsTagGroup(name);
    /// <summary>Made by the program from a location.</summary>
    public bool IsPlace { get; } = MemoryStore.IsPlaceGroup(name);
    /// <summary>What the selector shows: a tag's or a location's group goes by the tag or location alone, under its own heading.</summary>
    public string Label => MemoryStore.GroupLabel(Name);
    /// <summary>How many stored channels the group holds.</summary>
    [ObservableProperty] private int _count;
    /// <summary>The group matches the filter on the Groups tab.</summary>
    [ObservableProperty] private bool _isShown = true;

    public bool Selected
    {
        get => selected;
        set
        {
            if (selected == value) return;
            selected = value;
            OnPropertyChanged();
            changed();
        }
    }
}

/// <summary>
/// The scanner's front panel: the radios running, which of them the controls work, and what they
/// share: the stored channels and their groups, the timers, the sound device, the window.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    public const double MinHz = RadioViewModel.MinHz, MaxHz = RadioViewModel.MaxHz;

    private readonly Settings _settings;
    private readonly MemoryStore _memories;
    private readonly Trunk.TrunkStore _trunks;
    private const string AllGroups = "All groups", NoGroups = "No groups", DefaultDevice = "System default";
    private readonly DispatcherTimer _timer;
    private bool _loading, _dirty;
    private int _ticks;
    // The groups ticked for each radio. Those of the radio the controls work are the rows' ticks; this holds them between whiles.
    private readonly Dictionary<RadioViewModel, List<string>> _groups = [];

    /// <summary>The radios running, the window's own first; each further one is in a helper program.</summary>
    public IReadOnlyList<RadioViewModel> RadioList { get; }
    /// <summary>The radio the display shows and the controls work.</summary>
    [ObservableProperty] private RadioViewModel _radio;
    /// <summary>The Sound tab: the EQ and compressor for every radio.</summary>
    public SoundViewModel Sound { get; }
    /// <summary>Several radios are running: each has a strip of its own in place of the one display.</summary>
    public bool IsMulti => RadioList.Count > 1;
    public bool IsSingle => RadioList.Count == 1;

    /// <summary>The radios in the Receiver box: those running here and those plugged in and free.</summary>
    [ObservableProperty] private IReadOnlyList<RadioInfo> _receiverChoices = [];
    /// <summary>The radio chosen in the Receiver box, whose settings the Radio part shows; null when the one radio has not been chosen or opened yet.</summary>
    [ObservableProperty] private RadioInfo? _shownReceiver;

    /// <summary>How long Avoid keeps a frequency out of the scan, in minutes; 0 is until the app is closed.</summary>
    public IReadOnlyList<Choice> AvoidTimes { get; } = [new("30 min", 30), new("1 hr", 60), new("Full session", 0)];

    /// <summary>The longest a scan stays on a busy channel, in seconds; 0 (Hold) is until the signal drops.</summary>
    public IReadOnlyList<Choice> ResumeTimes { get; } =
        [new("15s", 15), new("30s", 30), new("1min", 60), new("3min", 180), new("5min", 300), new("10min", 600), new("Hold", 0)];

    /// <summary>Multi Monitor: how long a slot keeps its channel after the signal has dropped, in seconds; one for every radio.</summary>
    public IReadOnlyList<Choice> MultiHangTimes { get; } = [new("2s", 2), new("5s", 5), new("8s", 8), new("10s", 10), new("15s", 15)];

    /// <summary>The small window is showing: the display and one row of buttons.</summary>
    [ObservableProperty] private bool _isMini;
    [ObservableProperty] private Choice _selectedAvoidTime;
    [ObservableProperty] private Choice _selectedResumeTime;
    [ObservableProperty] private Choice _selectedMultiHangTime;
    /// <summary>What the group selector's button says: the groups ticked, or that all or none are.</summary>
    [ObservableProperty] private string _groupsText = AllGroups;
    [ObservableProperty] private MemoryRow? _selectedMemory;
    [ObservableProperty] private string _newName = "";
    [ObservableProperty] private IReadOnlyList<string> _audioDevices = [DefaultDevice];
    [ObservableProperty] private string _selectedAudioDevice = DefaultDevice;
    [ObservableProperty] private string _searchFrom = "144";
    [ObservableProperty] private string _searchTo = "148";

    // ---- the look ----------------------------------------------------------------------------

    public const string StaysDark = "Stays dark", Follows = "Follows";
    /// <summary>Settings, Appearance: follow the Mac, or keep to Light or Dark.</summary>
    public IReadOnlyList<string> Appearances { get; } = ["System", "Light", "Dark"];
    [ObservableProperty] private string _selectedAppearance = "System";
    /// <summary>Settings, Display in Light: the display stays dark like a scanner's LCD, or follows the Light look.</summary>
    public IReadOnlyList<string> DisplayLooks { get; } = [StaysDark, Follows];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayVariant))]
    private string _selectedDisplayLook = StaysDark;
    /// <summary>The look the radios' displays are drawn in: always Dark, or the window's own.</summary>
    public ThemeVariant DisplayVariant => SelectedDisplayLook == Follows ? ThemeVariant.Default : ThemeVariant.Dark;

    partial void OnSelectedAppearanceChanged(string value)
    {
        ApplyAppearance(value);
        if (_loading) return;
        _settings.Appearance = value;
        _dirty = true;
    }

    /// <summary>Settings, Interface size: how much larger or smaller the window draws everything, for a small or a touch screen.</summary>
    /// Auto picks it from the size of the screen (see <see cref="AutoScale"/>).
    public IReadOnlyList<string> InterfaceSizes { get; } = [AutoSize, "80%", "90%", "100%", "110%", "125%"];
    public const string AutoSize = "Auto";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InterfaceScale))]
    private string _selectedInterfaceSize = AutoSize;
    /// <summary>The Interface size as a scale: 1 is as designed; 0 is Auto, which the window works out from its screen.</summary>
    public double InterfaceScale => ScaleOf(SelectedInterfaceSize);

    internal static double ScaleOf(string size) =>
        double.TryParse(size.TrimEnd('%'), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var p)
            ? Math.Clamp(p / 100, 0.5, 2) : 0;

    /// <summary>
    /// Interface size Auto on a screen whose working area is this big (in points, less any menu bar of the window's own):
    /// 100% where the full window fits at its usual size (1130 × 760), else 90% or 80%, whichever fits more of it.
    /// </summary>
    public static double AutoScale(double width, double height)
    {
        double fits = Math.Min(width / 1130, (height - 32) / 760);
        return fits >= 1 ? 1 : fits >= 0.9 ? 0.9 : 0.8;
    }

    partial void OnSelectedInterfaceSizeChanged(string value)
    {
        if (_loading) return;
        _settings.InterfaceScale = ScaleOf(value);
        _dirty = true;
    }

    partial void OnSelectedDisplayLookChanged(string value)
    {
        if (_loading) return;
        _settings.DisplayFollowsLight = value == Follows;
        _dirty = true;
    }

    /// <summary>Give the whole app the look chosen ("System" follows the macOS appearance).</summary>
    public static void ApplyAppearance(string look)
    {
        if (Application.Current is { } app)
            app.RequestedThemeVariant = look switch { "Light" => ThemeVariant.Light, "Dark" => ThemeVariant.Dark, _ => ThemeVariant.Default };
    }

    // ---- the deck and the Groups tab ----------------------------------------------------------

    /// <summary>The deck's line about what is scanned: the groups ticked for the radio selected.</summary>
    [ObservableProperty] private string _groupsSummary = "";
    /// <summary>How many frequencies of those groups are ticked to be scanned.</summary>
    [ObservableProperty] private int _activeCount;
    /// <summary>The Groups tab's filter: only the groups and frequencies whose names hold this are shown.</summary>
    [ObservableProperty] private string _groupFilter = "";
    /// <summary>The frequency list as shown: all of it, or those matching the filter.</summary>
    [ObservableProperty] private IReadOnlyList<ActiveFrequency> _shownActive = [];

    partial void OnGroupFilterChanged(string value) => ApplyFilter();
    partial void OnActiveFrequenciesChanged(IReadOnlyList<ActiveFrequency> value) => ApplyFilter();

    private void ApplyFilter()
    {
        string f = GroupFilter.Trim();
        bool Has(string text) => text.Contains(f, StringComparison.OrdinalIgnoreCase);
        foreach (var g in GroupRows) g.IsShown = f.Length == 0 || Has(g.Label);
        ShownActive = f.Length == 0 ? ActiveFrequencies : ActiveFrequencies.Where(a => Has(a.Name) || a.Frequency.StartsWith(f, StringComparison.Ordinal)).ToList();
    }

    /// <summary>The Search tab's quick range buttons, in the user's order (Edit ranges changes them).</summary>
    [ObservableProperty] private IReadOnlyList<QuickRange> _searchRanges = [];
    /// <summary>There is at least one quick range: otherwise the tab says how to add one.</summary>
    public bool HasSearchRanges => SearchRanges.Count > 0;
    partial void OnSearchRangesChanged(IReadOnlyList<QuickRange> value)
    {
        OnPropertyChanged(nameof(HasSearchRanges));
        // The hunt's choices follow the list, ticked as they were by name.
        if (HuntRanges is null) return;
        MakeHuntRanges(HuntRanges.Where(c => c.IsOn).Select(c => c.Range.Label).ToList());
        HuntRangesTicked();             // a range taken out or renamed is no longer among those ticked
    }

    [RelayCommand]
    private void SetSearchRange(QuickRange range)
    {
        SearchFrom = QuickRange.Text(range.FromMHz);
        SearchTo = QuickRange.Text(range.ToMHz);
    }

    /// <summary>The list from the Edit ranges window: shown at once and saved. Entries that are not valid are left out.</summary>
    public void SetSearchRanges(IEnumerable<QuickRange> ranges)
    {
        var list = QuickRange.Clean(ranges);
        _settings.SearchRanges = list;
        SearchRanges = list;
        _settings.Save();
    }

    /// <summary>The deck's "Controls for" buttons: make this radio the one the controls work, as clicking its display does.</summary>
    [RelayCommand]
    private void SelectRadio(RadioViewModel radio) => Select(radio);

    public System.Collections.ObjectModel.ObservableCollection<MemoryRow> Memories { get; } = [];
    /// <summary>Every memory group with its tick. None ticked means all groups are shown and scanned.</summary>
    public System.Collections.ObjectModel.ObservableCollection<GroupRow> GroupRows { get; } = [];
    /// <summary>The rows of <see cref="GroupRows"/> for the groups the user made, and for those made from the tags.</summary>
    public System.Collections.ObjectModel.ObservableCollection<GroupRow> UserGroupRows { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<GroupRow> AutoGroupRows { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<GroupRow> PlaceGroupRows { get; } = [];
    [ObservableProperty] private bool _hasUserGroups;
    [ObservableProperty] private bool _hasAutoGroups;
    [ObservableProperty] private bool _hasPlaceGroups;

    /// <param name="receivers">One for each radio to run, the window's own first. The first takes the settings of
    /// the radio it will open, or those last used; each other takes the settings kept under its serial number.</param>
    /// <param name="trunks">The stored trunked systems; by default those in the same database as <paramref name="memories"/>.</param>
    /// <param name="streamLogins">Where the stream server's password is kept; by default the system's own place.</param>
    /// <param name="feedLogins">Where each feed's password is kept, by the feed's id; by default the system's own place.</param>
    public MainViewModel(Settings settings, IReadOnlyList<IReceiver> receivers, MemoryStore memories, Trunk.TrunkStore? trunks = null,
        RadioReference.IRrLogins? streamLogins = null, Func<string, RadioReference.IRrLogins>? feedLogins = null)
    {
        _settings = settings;
        _streamLogins = streamLogins;
        _feedLogins = feedLogins;
        _memories = memories;
        _trunks = trunks ?? new Trunk.TrunkStore(memories.FilePath);
        var radios = new List<RadioViewModel>();
        foreach (var rx in receivers)
        {
            var kept = radios.Count == 0 ? settings.ForFirstRadio(rx.Source.Serial)
                : rx.Source.Serial is { } serial ? settings.Entry(serial) : new RadioSettings();
            var radio = new RadioViewModel(rx, kept, memories, trunks: _trunks, listenUnknown: settings.TrunkListenUnknown);
            _groups[radio] = PickedGroups(kept);
            _serials[radio] = radio.Serial;
            radio.IsTaken = s => radios.Any(o => o != radio && o.Serial == s);
            radios.Add(radio);
        }
        RadioList = radios;
        // After RadioList: the TCI server reads the radios as it starts.
        if (settings.TciOn) SetTci(true);
        _radio = radios[0];
        _radio.IsSelected = true;
        foreach (var r in radios)
        {
            r.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(RadioViewModel.IsScanning) or nameof(RadioViewModel.IsSearching) or nameof(RadioViewModel.IsHunting)) ScanStateChanged();
                else if (e.PropertyName is nameof(RadioViewModel.FrequencyHz) && r == _radio) MarkTuned();
                else if (e.PropertyName is nameof(RadioViewModel.Name)) OnPropertyChanged(nameof(GroupsTitle));
                else if (e.PropertyName is nameof(RadioViewModel.IsOn))
                {
                    FollowSerial(r);
                    MarkInUse();
                }
                else if (e.PropertyName is nameof(RadioViewModel.IsBusy) && !r.IsBusy)     // switched on or off, or changed over
                {
                    FollowSerial(r);
                    ListReceivers();
                }
            };
            // The switch for talkgroups not in the list is one for every radio.
            r.Trunk.ListenUnknownChanged += on =>
            {
                foreach (var other in radios.Where(o => o != r)) other.Trunk.SetListenUnknown(on);
                _settings.TrunkListenUnknown = on;
                _dirty = true;
            };
        }
        _loading = true;
        _selectedAvoidTime = AvoidTimes.FirstOrDefault(a => (int)a.Value == settings.AvoidMinutes) ?? AvoidTimes[0];
        _selectedResumeTime = ResumeTimes.FirstOrDefault(r => (int)r.Value == settings.ResumeSeconds) ?? ResumeTimes[^1];
        _selectedMultiHangTime = MultiHangTimes.FirstOrDefault(h => (int)h.Value == settings.MultiHangSeconds)
            ?? MultiHangTimes.First(h => (int)h.Value == Settings.DefaultMultiHangSeconds);
        _isMini = settings.Mini;
        _selectedAppearance = Appearances.Contains(settings.Appearance) ? settings.Appearance : "System";
        _selectedDisplayLook = settings.DisplayFollowsLight ? Follows : StaysDark;
        _selectedInterfaceSize = InterfaceSizes.FirstOrDefault(z => Math.Abs(ScaleOf(z) - settings.InterfaceScale) < 0.001) ?? AutoSize;
        ApplyAppearance(_selectedAppearance);
        _loading = false;
        Sound = new SoundViewModel(settings.Shaping ?? SoundShaping.Default);
        Sound.Changed += s =>
        {
            foreach (var r in RadioList) r.SetShaping(s);
            _settings.Shaping = s;
            _dirty = true;
        };
        foreach (var r in radios)
        {
            r.HitHeard = OnHit;
            r.SetShaping(Sound.Shaping);
            r.SetAvoidTime(_selectedAvoidTime);
            r.SetResumeTime(_selectedResumeTime);
            r.SetMultiHangTime(_selectedMultiHangTime);
        }
        RefreshMemories(_groups[_radio]);
        _loading = true;
        SearchRanges = settings.SearchRanges = QuickRange.Clean(settings.SearchRanges);
        SearchFrom = QuickRange.Text(settings.SearchFromMHz);
        SearchTo = QuickRange.Text(settings.SearchToMHz);
        LogSearchHits = settings.HuntLogSearch;
        MakeHuntRanges(settings.HuntRanges);
        RefreshAudioDevices(settings.AudioDevice);
        _loading = false;
        foreach (var r in radios) r.SetAudioDevice(SelectedAudioDevice == DefaultDevice ? null : SelectedAudioDevice);

        OpenHuntsIfKept();
        InitStreams();
        InitFeeds();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => Tick());
        _timer.Start();
    }

    /// <summary>Switch on every radio that is off, one after another.</summary>
    public async Task StartAll()
    {
        foreach (var r in RadioList)
            if (!r.IsOn) await r.TogglePowerCommand.ExecuteAsync(null);
    }

    /// <summary>Look again for radios, for the Receiver box.</summary>
    public void RefreshRadios()
    {
        foreach (var r in RadioList) r.RefreshRadios();
        ListReceivers();
    }

    // The Receiver box's list, from what each radio last found.
    private void ListReceivers()
    {
        var list = new List<RadioInfo>();
        foreach (var r in RadioList)
            if (InfoOf(r) is { } here && !list.Contains(here)) list.Add(here);
        foreach (var free in RadioList[0].Radios)
            if (!list.Any(r => r.Serial == free.Serial)) list.Add(free);
        var shown = ShownReceiver;
        _loading = true;
        ReceiverChoices = list;
        // The one chosen stays chosen while it is there; otherwise the radio the controls work.
        ShownReceiver = shown is not null && list.Contains(shown) && !IsHere(shown.Serial) ? shown : InfoOf(Radio);
        _loading = false;
        ShownChanged();
    }

    // ---- several radios ----------------------------------------------------------------------

    // ---- TCI ---------------------------------------------------------------------------------------

    private Remote.TciServer? _tci;
    private string _tciText = "";
    private volatile Remote.TciRadio[] _tciRadios = [];

    /// <summary>The TCI server (see Remote.TciServer); kept for the next start.</summary>
    public bool TciOn
    {
        get => _tci is not null;
        set
        {
            if (value == TciOn) return;
            SetTci(value);
            _settings.TciOn = _tci is not null;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    public const string TciThisComputer = "127.0.0.1", TciEveryNetwork = "0.0.0.0";

    /// <summary>Where the TCI server listens, as Thetis sets it: this computer only, every network, or one address.</summary>
    public IReadOnlyList<Choice> TciAddressChoices =>
    [
        new("This computer only (127.0.0.1)", 0),
        new("Every network (0.0.0.0)", 1),
        .. Remote.TciServer.LocalAddresses().Select((a, k) => new Choice($"Only {a}", 2 + k)),
    ];

    private string TciAddress => _settings.TciAddress ?? (_settings.TciAllNetworks ? TciEveryNetwork : TciThisComputer);

    public Choice? SelectedTciAddress
    {
        get
        {
            var all = TciAddressChoices;
            string a = TciAddress;
            return a == TciThisComputer ? all[0] : a == TciEveryNetwork ? all[1]
                : all.FirstOrDefault(c => c.Label == $"Only {a}") ?? all[0];
        }
        set
        {
            if (value is null) return;
            string a = value.Value switch { 0 => TciThisComputer, 1 => TciEveryNetwork, _ => value.Label["Only ".Length..] };
            if (a == TciAddress) return;
            _settings.TciAddress = a;
            TciChanged();
        }
    }

    /// <summary>The TCI port: Thetis and ExpertSDR3 use 50001, ExpertSDR2 40001.</summary>
    public decimal TciPort
    {
        get => _settings.TciPort is > 0 and < 65536 ? _settings.TciPort : Remote.TciServer.DefaultPort;
        set
        {
            int port = (int)Math.Clamp(value, 1024, 65535);
            if (port == _settings.TciPort) return;
            _settings.TciPort = port;
            TciChanged();
        }
    }

    public IReadOnlyList<string> TciIdentities => [.. Remote.TciServer.Identities.Select(i => i.Name)];

    /// <summary>What the server says it is: some programs only work with Thetis or ExpertSDR3.</summary>
    public string TciIdentity
    {
        get => TciIdentities.Contains(_settings.TciIdentity) ? _settings.TciIdentity : TciIdentities[0];
        set
        {
            if (value is null || value == _settings.TciIdentity) return;
            _settings.TciIdentity = value;
            TciChanged();
        }
    }

    public bool TciSendState
    {
        get => _settings.TciSendState;
        set
        {
            if (value == _settings.TciSendState) return;
            _settings.TciSendState = value;
            TciChanged();
        }
    }

    public IReadOnlyList<Choice> TciNotifyChoices { get; } =
        [new("50 ms", 50), new("100 ms", 100), new("200 ms", 200), new("500 ms", 500), new("1 second", 1000)];

    /// <summary>How often changes are sent to programs, at most (Thetis's rate limit).</summary>
    public Choice TciNotify
    {
        get => TciNotifyChoices.FirstOrDefault(c => c.Value == _settings.TciNotifyMs) ?? TciNotifyChoices[1];
        set
        {
            if (value is null || (int)value.Value == _settings.TciNotifyMs) return;
            _settings.TciNotifyMs = (int)value.Value;
            TciChanged();
        }
    }

    public bool TciLog
    {
        get => _settings.TciLog;
        set
        {
            if (value == _settings.TciLog) return;
            _settings.TciLog = value;
            TciChanged();
        }
    }

    // A setting changed: kept, and the server restarted with it if on (programs connected must connect again).
    private void TciChanged()
    {
        _settings.Save();
        OnPropertyChanged(nameof(SelectedTciAddress));
        OnPropertyChanged(nameof(TciPort));
        OnPropertyChanged(nameof(TciIdentity));
        OnPropertyChanged(nameof(TciSendState));
        OnPropertyChanged(nameof(TciNotify));
        OnPropertyChanged(nameof(TciLog));
        if (_tci is not null) SetTci(true);
    }

    /// <summary>Where to connect, or why it could not start; empty while off.</summary>
    public string TciText
    {
        get => _tciText;
        private set
        {
            if (_tciText == value) return;
            _tciText = value;
            OnPropertyChanged();
        }
    }

    private string _tciWhere = "";
    private int _tciClients = -1;

    private void SetTci(bool on)
    {
        _tci?.Dispose();
        _tci = null;
        _tciClients = -1;
        if (!on)
        {
            TciText = "";
            return;
        }
        int port = (int)TciPort;
        string address = TciAddress;
        try
        {
            ShareTciRadios();
            var bind = System.Net.IPAddress.TryParse(address, out var ip) ? ip : System.Net.IPAddress.Loopback;
            var options = new Remote.TciOptions(bind, port, TciIdentity, _settings.TciSendState, _settings.TciNotifyMs,
                _settings.TciLog ? global::SimpleScanner.Radio.RadioLog.Write : null);
            _tci = new Remote.TciServer(new TciRadios(this), Remote.AudioStreamHub.Current, options);
            IEnumerable<string> hosts = address == TciEveryNetwork
                ? Remote.TciServer.LocalAddresses().Select(a => a.ToString()).Prepend("localhost")
                : address == TciThisComputer ? ["localhost"] : [address];
            _tciWhere = string.Join(" or ", hosts.Select(h => $"{h}:{_tci.Port}"));
            ShowTciClients();
        }
        catch (System.Net.Sockets.SocketException e)
        {
            TciText = $"Could not listen on {address}:{port} ({e.Message}). Another program may have that port: choose another.";
        }
    }

    // The line under the switch: where to connect, and how many are.
    private void ShowTciClients()
    {
        if (_tci is null) return;
        int n = _tci.Clients;
        if (n == _tciClients) return;
        _tciClients = n;
        TciText = $"On. Connect to {_tciWhere}." + n switch
        {
            0 => "",
            1 => " 1 program connected.",
            _ => $" {n} programs connected.",
        };
    }

    // What the TCI server is told about the radios: the window's view, taken each tick.
    private void ShareTciRadios()
    {
        _tciRadios = [.. RadioList.Select(r => new Remote.TciRadio(r.FrequencyHz,
            r.Mode switch { global::SimpleScanner.Dsp.Mode.Am => "am", global::SimpleScanner.Dsp.Mode.Wfm => "wfm", _ => "nfm" }, r.Level, r.AudioTag,
            r.SquelchOn, r.SquelchDb, r.Volume <= 0 ? Remote.TciServer.QuietestDb : Math.Max(Remote.TciServer.QuietestDb, 40 * Math.Log10(r.Volume / 100)),
            r.IsMuted, r.SelectedWidth?.Value ?? 0))];
    }

    private sealed class TciRadios(MainViewModel window) : Remote.ITciRadios
    {
        public IReadOnlyList<Remote.TciRadio> Radios => window._tciRadios;

        public void Tune(int trx, double hz) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (trx < window.RadioList.Count) window.RadioList[trx].FrequencyHz = hz;
        });

        public void SetModulation(int trx, string modulation) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (trx < window.RadioList.Count) window.RadioList[trx].SetModeCommand.Execute(modulation.ToUpperInvariant());
        });

        private void On(int trx, Action<RadioViewModel> act) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (trx < window.RadioList.Count) act(window.RadioList[trx]);
        });

        public void SetSquelchOn(int trx, bool on) => On(trx, r =>
        {
            if (on && !r.SquelchOn) r.SquelchDb = new RadioSettings().SquelchDb;
            else if (!on) r.SquelchDb = RadioViewModel.SquelchOffDb;
        });

        public void SetSquelchDb(int trx, double db) => On(trx, r => r.SquelchDb = db);

        // The window's volume is 0 to 100, heard as its square: 40·log10 of it is the dB.
        public void SetVolumeDb(int trx, double db) => On(trx, r =>
            r.Volume = db <= Remote.TciServer.QuietestDb ? 0 : Math.Round(100 * Math.Pow(10, db / 40)));

        public void SetMuted(int trx, bool muted) => On(trx, r => r.IsMuted = muted);

        public void SetWidth(int trx, double hz) => On(trx, r =>
        {
            if (r.Widths.Count > 0) r.SelectedWidth = r.Widths.MinBy(w => Math.Abs(w.Value - hz));
        });
    }

    // ---- PlutoSDRs on the network ----------------------------------------------------------------

    private string? _plutoText;
    private string _plutoStatus = "";

    /// <summary>The network addresses of PlutoSDRs, as typed: several separated by commas.</summary>
    public string PlutoAddressesText
    {
        get => _plutoText ??= string.Join(", ", _settings.PlutoAddresses ?? []);
        set
        {
            _plutoText = value;
            OnPropertyChanged();
        }
    }

    /// <summary>What looking at those addresses found; empty before.</summary>
    public string PlutoStatus
    {
        get => _plutoStatus;
        private set
        {
            _plutoStatus = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Keep the addresses typed, look for PlutoSDRs there, and list those that answer in the Receiver box. Says which
    /// answered, which did not, and what is missing when libiio is not installed.
    /// </summary>
    public void ApplyPlutoAddresses()
    {
        var hosts = (_plutoText ?? "").Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(global::SimpleScanner.Radio.Pluto.PlutoSource.HostOf).Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _settings.PlutoAddresses = hosts;
        _settings.Save();
        global::SimpleScanner.Radio.Pluto.PlutoSource.NetworkAddresses = hosts;
        _plutoText = string.Join(", ", hosts);
        OnPropertyChanged(nameof(PlutoAddressesText));
        if (hosts.Count == 0)
        {
            PlutoStatus = "";
            RefreshRadios();
            return;
        }
        try { global::SimpleScanner.Radio.Pluto.Iio.Ensure(); }
        catch (InvalidOperationException e)
        {
            PlutoStatus = e.Message;
            return;
        }
        var answer = hosts.Where(h => global::SimpleScanner.Radio.Pluto.PlutoSource.Answers(h, TimeSpan.FromMilliseconds(800))).ToList();
        var silent = hosts.Except(answer).ToList();
        RefreshRadios();
        PlutoStatus = string.Join(" ", new[]
        {
            answer.Count > 0 ? $"Found: choose PlutoSDR {string.Join(" or ", answer.Select(h => global::SimpleScanner.Radio.Pluto.PlutoSource.NetworkPrefix + h))} in the Receiver box." : null,
            silent.Count > 0 ? $"No answer from {string.Join(", ", silent)} (libiio's port 30431): check the address, that the radio is on, and that it is on this network." : null,
        }.Where(t => t is not null));
    }

    // ---- a second radio for trunk mode -----------------------------------------------------------

    private readonly Dictionary<RadioViewModel, TrunkPartnerLink> _partners = [];
    private const string NoPartner = "None";

    private static string PartnerLabel(RadioInfo r) => $"{r.Model} {r.Serial}";

    // Every other radio plugged in, running here or not, and the partner kept for this one though it is not plugged in now.
    private List<RadioInfo> PartnerRadios()
    {
        var list = ReceiverChoices.Where(r => r.Serial is { Length: > 0 } && r.Serial != Radio.Serial).ToList();
        if (Radio.TrunkPartner is { Length: > 0 } kept && !list.Any(r => r.Serial == kept)) list.Add(new RadioInfo("Not plugged in:", kept));
        return list;
    }

    /// <summary>
    /// For the radio selected: None, or another radio to take the calls it cannot reach in trunk mode. Every radio plugged
    /// in is offered, running here or not: one not running is started beside this one at the next start.
    /// </summary>
    public IReadOnlyList<string> PartnerChoices => [NoPartner, .. PartnerRadios().Select(PartnerLabel)];

    /// <summary>
    /// The radio selected's partner in trunk mode. A radio is the partner of one other at most: given to this one, it is
    /// taken from any other. Both are marked to be used at start, so the pair runs together from then on.
    /// </summary>
    public string ShownPartner
    {
        get => PartnerRadios().FirstOrDefault(x => x.Serial == Radio.TrunkPartner) is { } p ? PartnerLabel(p) : NoPartner;
        set
        {
            if (value is null) return;          // the list being remade
            var partner = PartnerRadios().FirstOrDefault(p => PartnerLabel(p) == value);
            if (partner is null && value != NoPartner) return;
            if (Radio.TrunkPartner == partner?.Serial) return;
            if (partner is not null)
            {
                foreach (var other in RadioList)
                    if (other != Radio && other.TrunkPartner == partner.Serial)
                    {
                        other.TrunkPartner = null;
                        other.Dirty = true;
                    }
                // Both at the next start, whichever were before.
                if (Radio.Serial is { Length: > 0 } mine) _settings.Entry(mine).Use = true;
                _settings.Entry(partner.Serial).Use = true;
                _settings.Save();
            }
            Radio.TrunkPartner = partner?.Serial;
            Radio.Dirty = true;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PartnerNote));
        }
    }

    /// <summary>What is still to do for the pair to work: empty when the partner is running here, or there is none.</summary>
    public string PartnerNote
    {
        get
        {
            if (Radio.TrunkPartner is not { Length: > 0 } serial || RadioList.Any(r => r != Radio && r.Serial == serial)) return "";
            var info = ReceiverChoices.FirstOrDefault(r => r.Serial == serial);
            return info is null
                ? $"The second radio, {serial}, is not plugged in. Plug it in and start SimpleScanner again."
                : $"Close SimpleScanner and start it again: {PartnerLabel(info)} then runs beside this radio, and in trunk mode takes the calls this one cannot reach.";
        }
    }

    partial void OnReceiverChoicesChanged(IReadOnlyList<RadioInfo> value)
    {
        OnPropertyChanged(nameof(PartnerChoices));
        OnPropertyChanged(nameof(ShownPartner));
        OnPropertyChanged(nameof(PartnerNote));
    }

    // Each trunking radio with a partner here: their link made (or remade, when the partner changed), and stepped.
    private void StepPartners()
    {
        foreach (var r in RadioList)
        {
            var partner = r.TrunkPartner is { Length: > 0 } serial ? RadioList.FirstOrDefault(p => p != r && p.Serial == serial) : null;
            if (_partners.TryGetValue(r, out var link) && link.Partner != partner?.TrunkReceiver)
            {
                link.Dispose();
                _partners.Remove(r);
                link = null;
            }
            if (partner is not null && link is null) _partners[r] = link = new TrunkPartnerLink(r.TrunkReceiver, partner.TrunkReceiver);
            link?.Step();
        }
    }

    private static RadioInfo? InfoOf(RadioViewModel r) =>
        r.Serial is { Length: > 0 } serial ? new RadioInfo(r.Model ?? "Radio", serial, r.Family) : null;

    private bool IsHere(string serial) => RadioList.Any(r => r.Serial == serial);

    partial void OnRadioChanged(RadioViewModel? oldValue, RadioViewModel newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
            _groups[oldValue] = SelectedGroups;
        }
        newValue.IsSelected = true;
        // The ticks are the selected radio's own.
        RefreshMemories(_groups[newValue]);
        OnPropertyChanged(nameof(GroupsTitle));
        OnPropertyChanged(nameof(PartnerChoices));
        OnPropertyChanged(nameof(ShownPartner));
        OnPropertyChanged(nameof(PartnerNote));
        _loading = true;
        ShownReceiver = InfoOf(newValue);
        _loading = false;
        ShownChanged();
        ScanStateChanged();
    }

    /// <summary>Make this radio the one the controls work, as clicking its strip does.</summary>
    public void Select(RadioViewModel radio)
    {
        if (RadioList.Contains(radio)) Radio = radio;
    }

    /// <summary>Choosing a radio that is running here in the Receiver box selects it, as clicking its strip does.</summary>
    partial void OnShownReceiverChanged(RadioInfo? value)
    {
        if (_loading) return;
        if (value is not null && RadioList.FirstOrDefault(r => r.Serial == value.Serial) is { } here) Radio = here;
        ShownChanged();
    }

    private void ShownChanged()
    {
        OnPropertyChanged(nameof(ShownIsHere));
        OnPropertyChanged(nameof(ShownIsElsewhere));
        OnPropertyChanged(nameof(ShownUse));
        OnPropertyChanged(nameof(CanSetUse));
        OnPropertyChanged(nameof(CanChangeOver));
    }

    /// <summary>The radio chosen in the Receiver box is one running here, so the Radio part shows and sets it.</summary>
    public bool ShownIsHere => ShownReceiver is null || IsHere(ShownReceiver.Serial);
    /// <summary>The radio chosen in the Receiver box is plugged in but not run by this program now.</summary>
    public bool ShownIsElsewhere => !ShownIsHere;
    private string? ShownSerial => ShownReceiver?.Serial ?? Radio.Serial;
    public bool CanSetUse => ShownSerial is { Length: > 0 };

    /// <summary>The radio chosen in the Receiver box is one to use at start: ticked in the chooser, or run without asking (see <see cref="AskAtStart"/>). Takes effect when the app is next started.</summary>
    public bool ShownUse
    {
        get => ShownSerial is { } serial && _settings.Radios.TryGetValue(serial, out var kept) && kept.Use;
        set
        {
            if (ShownSerial is not { Length: > 0 } serial || value == ShownUse) return;
            _settings.Entry(serial).Use = value;
            _settings.Save();
            OnPropertyChanged();
            Radio.Status = !value && !_settings.Radios.Values.Any(r => r.Use)
                ? "With no radio marked for use, you are asked at the next start"
                : value == IsHere(serial) ? "" : "Takes effect when the app is next started";
        }
    }

    /// <summary>The chooser is shown at each start, with the radios marked for use ticked; off, they are used without asking.</summary>
    public bool AskAtStart
    {
        get => _settings.AskAtStart;
        set
        {
            if (value == _settings.AskAtStart) return;
            _settings.AskAtStart = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>This build has a choice of RSP driver.</summary>
    public bool HasRspDriverChoice { get; } = RspDrivers.HasSimpleRsp;
    public IReadOnlyList<string> RspDriverNames => RspDrivers.Names;

    /// <summary>The RSP driver chosen. The receivers are running with the one before, so a change takes effect when the app is next started.</summary>
    public string SelectedRspDriver
    {
        get => RspDrivers.Name(_settings.RspDriver is { } chosen ? RspDrivers.For(chosen) : RspDrivers.Current);
        set
        {
            if (value is null || value == SelectedRspDriver) return;
            var driver = RspDrivers.Named(value);
            _settings.RspDriver = driver;
            _settings.Save();
            OnPropertyChanged();
            Radio.Status = driver == RspDrivers.Current ? "" : "Takes effect when the app is next started";
        }
    }

    /// <summary>With one radio running, it can be changed over to the free one chosen in the Receiver box.</summary>
    public bool CanChangeOver => IsSingle && ShownIsElsewhere;

    /// <summary>Stop using the radio in use and use the one chosen in the Receiver box instead, now.</summary>
    [RelayCommand]
    private void ChangeOver()
    {
        if (!CanChangeOver || ShownReceiver is not { } to) return;
        var radio = RadioList[0];
        if (radio.Serial is { Length: > 0 } from && _settings.Radios.TryGetValue(from, out var old)) old.Use = false;
        _settings.Entry(to.Serial).Use = true;
        radio.ChangeTo(to);
        FollowSerial(radio);
        _dirty = true;
        ListReceivers();
    }

    // The groups kept for a radio. One that has none of its own yet starts with the ones that were shared. No group
    // ticked was every group before 0.1.6, and is none now: a list kept empty without NoGroups is every group.
    private List<string> PickedGroups(RadioSettings kept)
    {
        List<string> picked = [.. kept.Groups ?? _settings.Groups ?? (_settings.Group is { } g && g != AllGroups ? [g] : [])];
        return picked.Count == 0 && !kept.NoGroups ? AllGroupNames() : picked;
    }

    private static void KeepGroups(RadioSettings entry, List<string> groups)
    {
        entry.Groups = groups;
        entry.NoGroups = groups.Count == 0;
    }

    // The radio each receiver was last seen to be, by serial number.
    private readonly Dictionary<RadioViewModel, string?> _serials = [];

    // A receiver may have become another radio (changed over), or a radio not known until it was opened. The groups and
    // the ticks belong to the radio: those of the one before are kept for it, and the new one's own are taken up.
    private void FollowSerial(RadioViewModel r)
    {
        // Until it is done changing over, the serial number is still the one before.
        if (!r.IsBusy && r.Serial is { Length: > 0 } open) r.TakeBiasT(_settings.Radios.GetValueOrDefault(open));
        if (r.Serial is not { Length: > 0 } now || _serials[r] == now) return;
        string? was = _serials[r];
        _serials[r] = now;
        if (was is { Length: > 0 })
        {
            KeepGroups(_settings.Entry(was), GroupsOf(r));
            if (_settings.Radios.TryGetValue(now, out var kept) && kept.Groups is not null)
            {
                _groups[r] = PickedGroups(kept);
                if (r == Radio) RefreshMemories(_groups[r]);
            }
            _dirty = true;
        }
        if (r != Radio) return;
        foreach (var m in Memories) m.ScanChanged();
        RefreshActive();
    }

    // The radio that is run when none is marked is the one in use: mark it, so the Use box says what is so.
    private void MarkInUse()
    {
        if (_settings.Radios.Values.Any(r => r.Use)) return;
        if (RadioList[0] is not { IsOn: true, Serial: { Length: > 0 } serial }) return;
        _settings.Entry(serial).Use = true;
        _dirty = true;
        ShownChanged();
    }

    private void ScanStateChanged()
    {
        OnPropertyChanged(nameof(IsScanning));
        OnPropertyChanged(nameof(ScanText));
        RefreshActive();
    }

    /// <summary>
    /// The frequencies of the selected radio's groups, for the In the scan list on Groups, each with that
    /// radio's own tick: the ticked ones are what it scans, whatever the other radios scan.
    /// </summary>
    [ObservableProperty] private IReadOnlyList<ActiveFrequency> _activeFrequencies = [];
    [ObservableProperty] private string _activeTitle = "Active Frequencies";

    private static double Place(double hz) => Math.Round(hz / 100);

    private void RefreshActive()
    {
        // A frequency shared by several stored channels is one line, as it is visited once: ticked if any of them is.
        var lines = Memories.GroupBy(m => Place(m.Channel.FrequencyHz))
            .Select(g => (Place: g.Key, Hz: g.First().Channel.FrequencyHz, (g.FirstOrDefault(m => m.Scan) ?? g.First()).Name, Scan: g.Any(m => m.Scan)))
            .OrderBy(l => l.Hz).ToList();
        // The same lines as before: only the ticks are brought up to date, so the list stays where it was scrolled to.
        if (lines.Select(l => (l.Place, l.Name)).SequenceEqual(ActiveFrequencies.Select(a => (a.Place, a.Name))))
            for (int i = 0; i < lines.Count; i++) ActiveFrequencies[i].Show(lines[i].Scan);
        else
            ActiveFrequencies = lines.Select(l => new ActiveFrequency(l.Place, l.Hz, (l.Hz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture),
                l.Name, l.Scan, ActiveTicked)).ToList();
        ActiveTitle = $"Active Frequencies ({lines.Count(l => l.Scan)})";
        ActiveCount = lines.Count(l => l.Scan);
        MarkTuned();
    }

    private ActiveFrequency? _tunedLine;

    // Mark the line of the frequency the radio selected is on, if it has one.
    private void MarkTuned()
    {
        double place = Place(Radio.FrequencyHz);
        if (_tunedLine is { } was && was.Place == place && ActiveFrequencies.Contains(was)) return;
        if (_tunedLine is not null) _tunedLine.IsTuned = false;
        _tunedLine = ActiveFrequencies.FirstOrDefault(a => a.Place == place);
        if (_tunedLine is not null) _tunedLine.IsTuned = true;
    }

    /// <summary>
    /// A line of the scan list was clicked: the radio selected ends its scan and tunes to that frequency, as
    /// picking its stored channel does (the one being scanned there, if several share it).
    /// </summary>
    public void TuneActive(ActiveFrequency line)
    {
        var on = Memories.Where(m => Place(m.Channel.FrequencyHz) == line.Place).ToList();
        if ((on.FirstOrDefault(m => m.Scan) ?? on.FirstOrDefault()) is not { } row) return;
        Tune(row.Channel);
        MarkTuned();
    }

    /// <summary>
    /// The arrows by the scan list's heading: tune to the next ticked line below (by 1) or above (by -1) the
    /// frequency the radio selected is on, going round at the end. Lines hidden by the filter are passed over.
    /// Returns the line tuned to, or null when no line is ticked.
    /// </summary>
    public ActiveFrequency? StepActive(int by)
    {
        var ticked = ShownActive.Where(a => a.Scan).ToList();
        if (ticked.Count == 0) return null;
        double here = Place(Radio.FrequencyHz);
        var next = by > 0
            ? ticked.FirstOrDefault(a => a.Place > here) ?? ticked[0]
            : ticked.LastOrDefault(a => a.Place < here) ?? ticked[^1];
        TuneActive(next);
        return next;
    }

    private bool _ticking;

    // Tick or untick a channel for the radio selected, and no other. While it is the only radio this program knows, the
    // tick is the channel's own: the channel editor then shows the same, and a radio added later starts with it.
    private void SetScan(MemoryChannel c, bool on)
    {
        if (Radio.Serial is { Length: > 0 } serial && (IsMulti || _settings.Radios.Keys.Any(k => k != serial))) c.SetScan(serial, on);
        else c.SetScanForAll(on);
    }

    // A frequency was ticked or unticked in the In the scan list: every stored channel shown on it takes the tick.
    private void ActiveTicked(ActiveFrequency line)
    {
        _ticking = true;
        foreach (var m in Memories.Where(m => Place(m.Channel.FrequencyHz) == line.Place)) m.Scan = line.Scan;
        _ticking = false;
        ScanTicksChanged();
    }

    // A Scan tick of the radio selected has changed, on Groups or Channels: its scan takes it up at once. The others' lists
    // are as they were, so their scans go on.
    private void ScanTicksChanged()
    {
        if (_ticking) return;
        _memories.Save();
        Rescan();
        RefreshActive();
    }

    /// <summary>The radio the controls work is scanning or searching: the Scan button stops it.</summary>
    public bool IsScanning => Radio.IsScanning;
    public string ScanText => IsScanning ? "Stop" : "Scan";

    // ---- memories and scanning --------------------------------------------------------------

    /// <summary>The groups ticked in the selector, which are those of the radio the controls work; empty means none.</summary>
    private List<string> SelectedGroups => GroupRows.Where(g => g.Selected).Select(g => g.Name).ToList();

    /// <summary>The groups ticked for a radio, each radio having its own; empty means none. Groups that are no longer there are left out.</summary>
    private List<string> GroupsOf(RadioViewModel radio) => radio == Radio
        ? SelectedGroups
        : GroupRows.Where(g => _groups[radio].Any(w => MemoryStore.SameGroup(w, g.Name))).Select(g => g.Name).ToList();

    /// <summary>The heading over the user groups on Operate: with several radios it says whose ticks these are.</summary>
    public string GroupsTitle => IsMulti ? $"User Groups · {Radio.Name}" : "User Groups";

    /// <summary>Every group, in the order the selector lists them: the user's own, then those made from the locations and the tags.</summary>
    private List<string> AllGroupNames() =>
        [.. _memories.GroupNames().Where(n => !MemoryStore.IsAutoGroup(n)), .. _memories.PlaceGroupNames(), .. _memories.TagGroupNames()];

    private void RefreshMemories(IReadOnlyCollection<string>? select = null)
    {
        _loading = true;
        // The group rows are rebuilt only when the set of groups has changed, so an open selector keeps its rows.
        var wanted = select ?? SelectedGroups;
        // The user's own groups first, then the ones made from the locations and the tags. A tag's group keeps its tick
        // when its name changes spelling.
        var names = AllGroupNames();
        if (select is not null || !names.SequenceEqual(GroupRows.Select(g => g.Name)))
        {
            GroupRows.Clear();
            UserGroupRows.Clear();
            AutoGroupRows.Clear();
            PlaceGroupRows.Clear();
            foreach (string n in names)
            {
                var row = new GroupRow(n, wanted.Any(w => MemoryStore.SameGroup(w, n)), OnGroupsChanged);
                GroupRows.Add(row);
                (row.IsPlace ? PlaceGroupRows : row.IsAuto ? AutoGroupRows : UserGroupRows).Add(row);
            }
            HasUserGroups = UserGroupRows.Count > 0;
            HasAutoGroups = AutoGroupRows.Count > 0;
            HasPlaceGroups = PlaceGroupRows.Count > 0;
        }
        foreach (var row in GroupRows) row.Count = _memories.Channels.Count(c => MemoryStore.InGroup(c, row.Name));
        var shown = SelectedGroups;
        var labels = shown.Select(MemoryStore.GroupLabel).ToList();
        GroupsSummary = labels.Count == 0 ? "No groups ticked" : labels.Count <= 2 ? string.Join(", ", labels)
            : $"{labels[0]}, {labels[1]}  +{labels.Count - 2}";
        GroupsText = shown.Count == 0 ? NoGroups : shown.Count == GroupRows.Count ? AllGroups : shown.Count == 1 ? shown[0] : $"{shown.Count} groups";
        Memories.Clear();
        // A channel in several of the groups shown appears once, under the first of them.
        string First(MemoryChannel c) =>
            shown.Where(g => MemoryStore.InGroup(c, g)).Order().FirstOrDefault() ?? "";
        foreach (var c in _memories.Channels.Where(c => shown.Any(g => MemoryStore.InGroup(c, g)))
                     .OrderBy(First).ThenBy(c => c.FrequencyHz))
            Memories.Add(new MemoryRow(c, c => c.ScannedBy(Radio.Serial), SetScan, ScanTicksChanged));
        _loading = false;
        RefreshActive();
        ApplyFilter();
    }

    /// <summary>The stored channels, for the channel editor.</summary>
    public MemoryStore Store => _memories;

    /// <summary>The stored trunked systems, for the RadioReference browser to load into.</summary>
    public Trunk.TrunkStore Trunks => _trunks;

    /// <summary>Where the main window was when it was last closed, kept with the settings.</summary>
    public Settings.Place? WindowPlace
    {
        get => _settings.Window;
        set
        {
            if (value == _settings.Window) return;
            _settings.Window = value;
            _settings.Save();
        }
    }

    /// <summary>Where the small window was and how big, kept with the settings.</summary>
    public Settings.Place? MiniWindowPlace
    {
        get => _settings.MiniWindow;
        set
        {
            if (value == _settings.MiniWindow) return;
            _settings.MiniWindow = value;
            _settings.Save();
        }
    }

    /// <summary>The channel editor's column widths, kept with the settings.</summary>
    public Dictionary<string, double>? ChannelColumns
    {
        get => _settings.ChannelColumns;
        set
        {
            _settings.ChannelColumns = value;
            _settings.Save();
        }
    }

    /// <summary>The RadioReference browser's account name and place, kept with the settings.</summary>
    public Settings.RrPlace RadioReferencePlace => _settings.RadioReference ??= new Settings.RrPlace();

    public void SaveSettings() => _settings.Save();

    /// <summary>The settings themselves, for windows that keep a few of their own there (the hunter's fill-in).</summary>
    internal Settings Settings => _settings;

    /// <summary>The channel editor has changed the stored channels: show them again.</summary>
    public void MemoriesEdited()
    {
        RefreshMemories();
        foreach (var r in RadioList) r.StoreChanged();
        // A tone filter ticked or a tone changed is taken up by the scans at once.
        Rescan();
    }

    private int _diskTicks;
    /// <summary>The channels were read again after something else changed the file; the channel editor shows them again too.</summary>
    public event Action? Reloaded;

    // The stored channels have been read again from the file, changed by something other than this
    // program. Every channel is a new object. A scan in progress goes on with the channels it began with.
    private void MemoriesReloaded()
    {
        RefreshMemories();
        foreach (var r in RadioList) r.StoreReloaded();
        Radio.Status = RadioList.Any(r => r.IsScanning)
            ? "The stored channels were changed outside the program and read again; the scan goes on with the ones it began with"
            : "The stored channels were changed outside the program and read again";
        Reloaded?.Invoke();
    }

    /// <summary>The channel editor has renamed a group: if it was ticked here, the new name is.</summary>
    public void GroupRenamed(string old, string name)
    {
        foreach (var r in RadioList) _groups[r] = _groups[r].Select(g => g == old ? name : g).Distinct().ToList();
        RefreshMemories(SelectedGroups.Select(g => g == old ? name : g).Distinct().ToList());
    }

    /// <summary>Tune the radio the controls work to a stored channel (and end its scan), as picking it in the list does.</summary>
    public void Tune(MemoryChannel c) => Radio.Tune(c);

    private void StopScans()
    {
        foreach (var r in RadioList)
            if (r.IsScanning) r.StopScan();
    }

    // A group was ticked or unticked in the selector.
    private void OnGroupsChanged()
    {
        if (_loading) return;
        // The ticks are the selected radio's: its scan ends; the others' are not touched.
        if (Radio.IsScanning) Radio.StopScan();
        RefreshMemories();
        _dirty = true;
    }

    /// <summary>Tick every group: all of them are shown and scanned by the radio selected.</summary>
    [RelayCommand]
    private void ShowAllGroups()
    {
        if (GroupRows.All(g => g.Selected)) return;
        if (Radio.IsScanning) Radio.StopScan();
        RefreshMemories(AllGroupNames());
        _dirty = true;
    }

    /// <summary>Untick every group: the radio selected shows and scans nothing until one is ticked again.</summary>
    [RelayCommand]
    private void ClearGroups()
    {
        if (SelectedGroups.Count == 0) return;
        if (Radio.IsScanning) Radio.StopScan();
        RefreshMemories([]);
        _dirty = true;
    }

    /// <summary>Picking a stored channel tunes to it (and ends a scan).</summary>
    partial void OnSelectedMemoryChanged(MemoryRow? value)
    {
        if (_loading || value is null) return;
        Tune(value.Channel);
    }

    // tones: what TSQL asks of the frequency (see ToneCode.WantedOf).
    private static ScanChannel ToScan(MemoryChannel c, ToneCode[]? tones = null)
    {
        var band = BandPlan.Find(c.FrequencyHz);
        var mode = c.Mode ?? band.Mode;
        double width = c.BandwidthHz ?? (mode == band.Mode ? band.BandwidthHz
            : mode switch { Mode.Am => BandPlan.AmAir, Mode.Wfm => BandPlan.Wfm, _ => BandPlan.NfmWide });
        return new ScanChannel(c.Name, c.FrequencyHz, mode, width, tones);
    }

    /// <summary>The output devices present now, keeping the choice if it is still there.</summary>
    private void RefreshAudioDevices(string? wanted)
    {
        var names = Audio.AudioOut.Devices();
        AudioDevices = [DefaultDevice, .. names];
        SelectedAudioDevice = wanted is not null && names.Contains(wanted) ? wanted : DefaultDevice;
    }

    partial void OnSelectedAudioDeviceChanged(string value)
    {
        if (_loading || value is null) return;
        foreach (var r in RadioList) r.SetAudioDevice(value == DefaultDevice ? null : value);
        _dirty = true;
    }

    /// <summary>Look again for output devices (one plugged in since the list was made).</summary>
    [RelayCommand]
    private void RescanAudioDevices()
    {
        _loading = true;
        RefreshAudioDevices(SelectedAudioDevice);
        _loading = false;
    }

    /// <summary>
    /// Search a range of frequencies for anything active, on the band plan's channel raster (or
    /// the step chosen), or stop searching. A frequency skipped is left out for ten minutes.
    /// </summary>
    [RelayCommand]
    private void ToggleSearch()
    {
        var radio = Radio;
        if (radio.IsScanning)
        {
            radio.StopScan();
            return;
        }
        if (!TryMHz(SearchFrom, out double lo) || !TryMHz(SearchTo, out double hi) || hi <= lo)
        {
            radio.Status = "Enter the search range in MHz, such as 144 to 148";
            return;
        }
        if (!radio.IsOn)
        {
            radio.Status = "Start the radio first";
            return;
        }
        var list = Hunter.HuntList.Raster(lo, hi, radio.SelectedStep.Value);
        if (list.Count == 0) return;
        _settings.SearchFromMHz = lo / 1e6;
        _settings.SearchToMHz = hi / 1e6;
        _dirty = true;
        radio.StartSearch(list, LogSearchHits);
    }

    private static bool TryMHz(string text, out double hz)
    {
        bool ok = double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double v);
        hz = v * 1e6;
        return ok && hz is >= MinHz and <= MaxHz;
    }

    // What each radio that is scanning from the stored channels was last given, so that a change of ticks
    // starts again only the scans whose list it changes.
    private readonly Dictionary<RadioViewModel, List<ScanChannel>> _scanLists = [];

    private IEnumerable<RadioViewModel> Scanners => RadioList.Where(r => r.IsOn && r.IsScanning && !r.IsSearching && !r.IsHunting);

    /// <summary>
    /// Scan the ticked channels of the selected radio's groups with that radio, or stop its scan (or its
    /// search). Each radio scans its own groups in full and the others are left as they are: two radios
    /// whose groups have channels in common both scan them.
    /// </summary>
    [RelayCommand]
    private void ToggleScan() => ToggleScanFor(Radio);

    /// <summary>Start or stop a radio's scan, whichever radio the controls are working (the web page's Scan button).</summary>
    internal void ToggleScanFor(RadioViewModel radio)
    {
        if (radio.IsScanning)
        {
            radio.StopScan();
            return;
        }
        if (!radio.IsOn)
        {
            radio.Status = "Start the radio first";
            return;
        }
        if (ScanListOf(radio) is not (var members, var list))
        {
            radio.Status = GroupsOf(radio).Count == 0 ? "No groups are ticked: tick one or more on Groups"
                : "No channels are ticked for scanning in the groups shown";
            return;
        }
        radio.StartScan(members, list);
        _scanLists[radio] = list;
        RefreshActive();
    }

    /// <summary>The Scan button on a radio's own display: select that radio, then start or stop its scan as the Scan button on Operate does.</summary>
    [RelayCommand]
    private void ToggleScanOf(RadioViewModel radio)
    {
        Select(radio);
        if (Radio == radio) ToggleScan();
    }

    // Scan ticks or channels have changed: each radio scanning takes up its own list again, if the change touched it.
    private void Rescan()
    {
        foreach (var radio in Scanners.ToList())
        {
            if (ScanListOf(radio) is not (var members, var list))
            {
                radio.StopScan();
                radio.Status = "No channels are ticked for scanning in this radio's groups";
                _scanLists.Remove(radio);
                continue;
            }
            if (_scanLists.TryGetValue(radio, out var had) && had.Select(ScanKey).SequenceEqual(list.Select(ScanKey))) continue;
            _scanLists[radio] = list;
            radio.StartScan(members, list);
        }
    }

    // What makes two scan lists the same: their frequencies, how each is received, and what TSQL asks of each.
    private static string ScanKey(ScanChannel c) => $"{c.FrequencyHz} {c.Mode} {c.BandwidthHz} {string.Join(",", c.Tones ?? [])}";

    /// <summary>
    /// What a radio scans: the stored channels of its own groups that are ticked for it, and the scan list made from them
    /// (a frequency several stored channels have is visited once). Null when none is ticked.
    /// </summary>
    private (List<MemoryChannel> Members, List<ScanChannel> List)? ScanListOf(RadioViewModel radio)
    {
        var groups = GroupsOf(radio);
        var members = _memories.Channels.Where(c => c.ScannedBy(radio.Serial) && groups.Any(g => MemoryStore.InGroup(c, g))).ToList();
        if (members.Count == 0) return null;
        // A frequency's channels in the scan decide what TSQL asks of it: only those, since only they are shown there.
        var list = members.GroupBy(c => Math.Round(c.FrequencyHz / 100)).OrderBy(g => g.First().FrequencyHz)
            .Select(g => ToScan(g.First(), ToneCode.WantedOf(g))).ToList();
        return (members, list);
    }

    /// <summary>Takes effect at once, on the channel the scan is stopped on as well.</summary>
    partial void OnSelectedResumeTimeChanged(Choice value)
    {
        if (_loading) return;
        foreach (var r in RadioList) r.SetResumeTime(value);
        _dirty = true;
    }

    /// <summary>Takes effect at once, on every radio, on the slots holding a channel as well.</summary>
    partial void OnSelectedMultiHangTimeChanged(Choice value)
    {
        if (_loading) return;
        foreach (var r in RadioList) r.SetMultiHangTime(value);
        _dirty = true;
    }

    /// <summary>A change of timer applies to what is avoided from now on; those already avoided keep the time they had.</summary>
    partial void OnSelectedAvoidTimeChanged(Choice value)
    {
        if (_loading) return;
        foreach (var r in RadioList) r.SetAvoidTime(value);
        _dirty = true;
    }

    /// <summary>Store the present frequency under the name typed, in the group shown.</summary>
    [RelayCommand]
    private void StoreChannel()
    {
        var radio = Radio;
        string name = NewName.Trim();
        if (name.Length == 0)
        {
            radio.Status = "Type a name for the channel first";
            return;
        }
        // A channel already stored here is renamed and keeps what else is known about it.
        var all = _memories.FindAll(radio.FrequencyHz);
        var channel = radio.Picked is not null && all.Contains(radio.Picked) ? radio.Picked : all.FirstOrDefault();
        if (channel is null)
        {
            channel = new MemoryChannel { FrequencyHz = radio.FrequencyHz };
            _memories.Channels.Add(channel);
        }
        channel.Name = name;
        channel.Mode = radio.AutoMode ? null : radio.Mode;
        channel.BandwidthHz = radio.AutoMode ? null : radio.SelectedWidth?.Value;
        // One group shown: it goes there (unless it is a tag's group, which nothing can be put in).
        // Otherwise it stays where it was, or goes in "My channels".
        string? group = SelectedGroups is [var only] && !MemoryStore.IsAutoGroup(only) ? only : channel.Groups.Count == 0 ? "My channels" : null;
        if (group is not null && !channel.Groups.Contains(group)) channel.Groups.Add(group);
        radio.Picked = channel;
        _memories.Save();
        NewName = "";
        radio.Status = "";
        RefreshMemories();
        foreach (var r in RadioList) r.StoreChanged();
    }

    [RelayCommand]
    private void DeleteChannel()
    {
        if (SelectedMemory is null) return;
        StopScans();
        _memories.Channels.Remove(SelectedMemory.Channel);
        _memories.Save();
        RefreshMemories();
    }

    // ---- the window -------------------------------------------------------------------------

    /// <summary>Go between the full window and the small one. The window follows <see cref="IsMini"/>.</summary>
    [RelayCommand]
    private void ToggleMini() => IsMini = !IsMini;

    partial void OnIsMiniChanged(bool value)
    {
        _settings.Mini = value;
        _dirty = true;
    }

    private void Tick()
    {
        if (++_diskTicks >= 20)     // once a second
        {
            _diskTicks = 0;
            if (_memories.ReloadIfChangedOnDisk()) MemoriesReloaded();
            _trunks.ReloadIfChangedOnDisk();
            ShowTciClients();
        }
        foreach (var r in RadioList) r.Tick();
        StepPartners();
        if (_tci is not null) ShareTciRadios();
        Sound.RadioName = Radio.Name;
        Sound.RadioOn = Radio.ShapingOn;
        Sound.ReductionDb = Math.Round(Radio.ShapingReductionDb, 1);
        StreamTick();
        FeedTick();
        if (++_ticks % 100 == 0 && (_dirty || RadioList.Any(r => r.Dirty))) Save();
    }

    private void Save()
    {
        _dirty = false;
        foreach (var r in RadioList)
        {
            FollowSerial(r);        // the groups are saved under the radio they belong to
            r.Dirty = false;
            if (r.Serial is not { Length: > 0 } serial) continue;
            var entry = _settings.Entry(serial);
            r.WriteTo(entry);
            KeepGroups(entry, GroupsOf(r));
        }
        // What the window's own radio has goes in the one-radio fields too, for a build from before.
        var first = RadioList[0];
        var flat = _settings.Flat();
        first.WriteTo(flat);
        _settings.SetFlat(flat);
        if (first.ChosenSerial is { Length: > 0 } chosen) _settings.RadioSerial = chosen;
        _settings.AvoidMinutes = (int)SelectedAvoidTime.Value;
        _settings.ResumeSeconds = (int)SelectedResumeTime.Value;
        _settings.MultiHangSeconds = (int)SelectedMultiHangTime.Value;
        _settings.Shaping = Sound.Shaping;
        _settings.Groups = GroupsOf(first);       // the shared ones of before, for a build from before
        _settings.Group = null;
        _settings.AudioDevice = SelectedAudioDevice == DefaultDevice ? null : SelectedAudioDevice;
        _settings.Save();
    }

    public void Shutdown()
    {
        _timer.Stop();
        KeepFeedPasswords();        // one typed in the last moment, before the settings say whether one is kept
        Save();
        StopFeeds();
        StopStreams();
        // A search that logs: its last stop is a hit, to be kept before the radios go. A helper's comes with its next
        // status, a twentieth of a second later.
        bool waiting = false;
        foreach (var r in RadioList) waiting |= r.EndHits();
        if (waiting) Thread.Sleep(200);
        foreach (var r in RadioList)
        {
            r.TakeHits();
            r.Dispose();
            r.TakeHits();
        }
        _hunts?.Dispose();
    }
}
