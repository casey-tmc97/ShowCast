using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using ReactiveUI;
using ShowCast.Core;

namespace ShowCast.ViewModels;

/// <summary>Backs the Timecode &amp; Recorder settings dialog: LTC input and local recorder options.</summary>
public class TimecodeRecorderSettingsViewModel : ReactiveObject
{
    readonly MainViewModel _main;
    readonly List<Guid>    _outputIds      = new();   // parallel to Outputs (index 0 = selected output)
    readonly List<Guid>    _audioOutputIds = new();   // parallel to AudioOutputs (index 0 = none)

    public static IReadOnlyList<string> SourceTypes { get; } = ["None", "NDI", "ASIO"];
    public static IReadOnlyList<string> Containers  { get; } = ["MOV", "MP4"];
    public static IReadOnlyList<string> VideoCodecs { get; } =
    [
        "H.264 (x264, CPU)",
        "H.264 (NVIDIA NVENC)",
        "HEVC (x265, CPU)",
        "HEVC (NVIDIA NVENC)",
        "Apple ProRes 422",
        "Apple ProRes 422 HQ",
    ];
    public static IReadOnlyList<string> AudioCodecs { get; } = ["PCM 24-bit", "AAC"];

    public TimecodeRecorderSettingsViewModel(MainViewModel main)
    {
        _main = main;
        var ltc = main.ShowFile.Settings.Ltc;
        var rec = main.ShowFile.Settings.Recorder;

        // ── LTC ──
        AsioDrivers = AsioLtcSource.DriverNames().ToList();
        _selectedSourceIndex = (int)ltc.SourceType;
        _ndiSourceName       = ltc.NdiSourceName;
        if (!string.IsNullOrEmpty(ltc.NdiSourceName)) NdiSources.Add(ltc.NdiSourceName);
        _asioDriver          = ltc.AsioDriver;
        _pendingChannel      = ltc.Channel;
        RebuildChannels();

        // ── Recorder ──
        Outputs.Add("Selected output");
        _outputIds.Add(Guid.Empty);
        foreach (var o in main.OutputStates)
        {
            Outputs.Add($"{o.Name}  ({o.Config.Width}×{o.Config.Height} @ {o.Config.FrameRate:0.##})");
            _outputIds.Add(o.Config.Id);
        }
        _selectedOutputIndex = Math.Max(0, _outputIds.IndexOf(rec.OutputId));

        AudioOutputs.Add("None");
        _audioOutputIds.Add(Guid.Empty);
        foreach (var o in main.OutputStates.Where(o => o.Type == OutputType.NDI))
        {
            AudioOutputs.Add($"{o.Name} (NDI audio)");
            _audioOutputIds.Add(o.Config.Id);
        }
        _selectedAudioOutputIndex = Math.Max(0, _audioOutputIds.IndexOf(rec.AudioOutputId));

        _folder            = rec.ResolveFolder();
        _fileNamePattern   = rec.FileNamePattern;
        _containerIndex    = (int)rec.Container;
        _videoCodecIndex   = (int)rec.VideoCodec;
        _videoBitrateMbps  = rec.VideoBitrateMbps;
        _audioCodecIndex   = (int)rec.AudioCodec;
        _audioBitrateKbps  = rec.AudioBitrateKbps;
        _ltcAudioTrack     = rec.LtcAudioTrack;
        _timeOfDayFallback = rec.TimeOfDayFallback;
        _ffmpegPath        = rec.FfmpegPath;
    }

    // ── LTC input ─────────────────────────────────────────────────────────────

    int _selectedSourceIndex;
    public int SelectedSourceIndex
    {
        get => _selectedSourceIndex;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedSourceIndex, value);
            this.RaisePropertyChanged(nameof(IsNdi));
            this.RaisePropertyChanged(nameof(IsAsio));
            this.RaisePropertyChanged(nameof(HasSource));
            RebuildChannels();
        }
    }

    public bool IsNdi     => _selectedSourceIndex == (int)LtcSourceType.Ndi;
    public bool IsAsio    => _selectedSourceIndex == (int)LtcSourceType.Asio;
    public bool HasSource => IsNdi || IsAsio;

    public ObservableCollection<string> NdiSources { get; } = new();

    string _ndiSourceName;
    public string NdiSourceName
    {
        get => _ndiSourceName;
        set => this.RaiseAndSetIfChanged(ref _ndiSourceName, value ?? "");
    }

    /// <summary>Replaces the NDI list with what is on the network now; keeps the stored choice listed.</summary>
    public void SetNdiSources(IEnumerable<string> found)
    {
        var keep = _ndiSourceName;
        NdiSources.Clear();
        foreach (var s in found) NdiSources.Add(s);
        if (!string.IsNullOrEmpty(keep) && !NdiSources.Contains(keep)) NdiSources.Insert(0, keep);
        NdiSourceName = keep;
    }

    public List<string> AsioDrivers { get; }

    string _asioDriver;
    public string AsioDriver
    {
        get => _asioDriver;
        set
        {
            this.RaiseAndSetIfChanged(ref _asioDriver, value ?? "");
            RebuildChannels();
        }
    }

    public ObservableCollection<string> Channels { get; } = new();

    int _pendingChannel;
    int _selectedChannelIndex;
    public int SelectedChannelIndex
    {
        get => _selectedChannelIndex;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedChannelIndex, value);
            if (value >= 0) _pendingChannel = value;
        }
    }

    void RebuildChannels()
    {
        int keep = _pendingChannel;
        Channels.Clear();
        IReadOnlyList<string> names = Array.Empty<string>();
        if (IsAsio && !string.IsNullOrEmpty(_asioDriver))
        {
            // A driver in use by the running LTC input can't be opened twice; ask the running source.
            var running = _main.Ltc.AsioSource;
            names = running is not null && running.DriverName == _asioDriver && running.ChannelNames.Count > 0
                ? running.ChannelNames
                : AsioLtcSource.QueryChannelNames(_asioDriver);
        }

        int count = names.Count > 0 ? names.Count : (IsAsio ? 32 : 16);
        for (int i = 0; i < count; i++)
            Channels.Add(names.Count > 0 ? $"{i + 1}: {names[i]}" : $"Channel {i + 1}");

        SelectedChannelIndex = Math.Clamp(keep, 0, Channels.Count - 1);
    }

    // ── Recorder ──────────────────────────────────────────────────────────────

    public List<string> Outputs      { get; } = new();
    public List<string> AudioOutputs { get; } = new();

    int _selectedOutputIndex;
    public int SelectedOutputIndex
    {
        get => _selectedOutputIndex;
        set => this.RaiseAndSetIfChanged(ref _selectedOutputIndex, value);
    }

    int _selectedAudioOutputIndex;
    public int SelectedAudioOutputIndex
    {
        get => _selectedAudioOutputIndex;
        set => this.RaiseAndSetIfChanged(ref _selectedAudioOutputIndex, value);
    }

    string _folder;
    public string Folder
    {
        get => _folder;
        set => this.RaiseAndSetIfChanged(ref _folder, value ?? "");
    }

    string _fileNamePattern;
    public string FileNamePattern
    {
        get => _fileNamePattern;
        set => this.RaiseAndSetIfChanged(ref _fileNamePattern, value ?? "");
    }

    int _containerIndex;
    public int ContainerIndex
    {
        get => _containerIndex;
        set { this.RaiseAndSetIfChanged(ref _containerIndex, value); RaiseFormatNotes(); }
    }

    int _videoCodecIndex;
    public int VideoCodecIndex
    {
        get => _videoCodecIndex;
        set { this.RaiseAndSetIfChanged(ref _videoCodecIndex, value); RaiseFormatNotes(); }
    }

    public bool UsesBitrate => _videoCodecIndex < (int)RecordVideoCodec.ProRes422;

    int _videoBitrateMbps;
    public int VideoBitrateMbps
    {
        get => _videoBitrateMbps;
        set => this.RaiseAndSetIfChanged(ref _videoBitrateMbps, value);
    }

    int _audioCodecIndex;
    public int AudioCodecIndex
    {
        get => _audioCodecIndex;
        set { this.RaiseAndSetIfChanged(ref _audioCodecIndex, value); RaiseFormatNotes(); }
    }

    int _audioBitrateKbps;
    public int AudioBitrateKbps
    {
        get => _audioBitrateKbps;
        set => this.RaiseAndSetIfChanged(ref _audioBitrateKbps, value);
    }

    bool _ltcAudioTrack;
    public bool LtcAudioTrack
    {
        get => _ltcAudioTrack;
        set => this.RaiseAndSetIfChanged(ref _ltcAudioTrack, value);
    }

    bool _timeOfDayFallback;
    public bool TimeOfDayFallback
    {
        get => _timeOfDayFallback;
        set => this.RaiseAndSetIfChanged(ref _timeOfDayFallback, value);
    }

    string _ffmpegPath;
    public string FfmpegPath
    {
        get => _ffmpegPath;
        set
        {
            this.RaiseAndSetIfChanged(ref _ffmpegPath, value ?? "");
            this.RaisePropertyChanged(nameof(FfmpegStatus));
        }
    }

    public string FfmpegStatus =>
        OutputRecorder.FindFfmpeg(_ffmpegPath) is { } found
            ? $"Using {found}"
            : string.IsNullOrWhiteSpace(_ffmpegPath)
                ? "ffmpeg.exe not found (the installer puts it in the ffmpeg folder next to ShowCast). Reinstall, or browse to one."
                : "That file does not exist.";

    /// <summary>Explains container/codec pairs the recorder will adjust.</summary>
    public string FormatNote
    {
        get
        {
            var (container, audio) = OutputRecorder.Normalize(Snapshot());
            var notes = new List<string>();
            if (container != (RecordContainer)_containerIndex) notes.Add("ProRes is always recorded as MOV.");
            if (audio != (RecordAudioCodec)_audioCodecIndex)   notes.Add("MP4 records audio as AAC.");
            return string.Join(" ", notes);
        }
    }

    void RaiseFormatNotes()
    {
        this.RaisePropertyChanged(nameof(UsesBitrate));
        this.RaisePropertyChanged(nameof(FormatNote));
    }

    RecorderSettings Snapshot() => new()
    {
        OutputId          = _outputIds.ElementAtOrDefault(_selectedOutputIndex),
        AudioOutputId     = _audioOutputIds.ElementAtOrDefault(_selectedAudioOutputIndex),
        Folder            = _folder.Trim(),
        FileNamePattern   = string.IsNullOrWhiteSpace(_fileNamePattern) ? "{output}_{date}_{time}" : _fileNamePattern.Trim(),
        Container         = (RecordContainer)Math.Max(0, _containerIndex),
        VideoCodec        = (RecordVideoCodec)Math.Max(0, _videoCodecIndex),
        VideoBitrateMbps  = Math.Clamp(_videoBitrateMbps, 1, 400),
        AudioCodec        = (RecordAudioCodec)Math.Max(0, _audioCodecIndex),
        AudioBitrateKbps  = Math.Clamp(_audioBitrateKbps, 64, 512),
        LtcAudioTrack     = _ltcAudioTrack,
        TimeOfDayFallback = _timeOfDayFallback,
        FfmpegPath        = _ffmpegPath.Trim(),
    };

    // ── Live status ───────────────────────────────────────────────────────────

    string _liveStatus = "";
    public string LiveStatus
    {
        get => _liveStatus;
        private set => this.RaiseAndSetIfChanged(ref _liveStatus, value);
    }

    public void RefreshLiveStatus()
    {
        if (_main.Ltc.TryGetCurrent(out var tc, out double fps))
            LiveStatus = $"Locked  {tc}  ({(tc.DropFrame ? "29.97 drop-frame" : $"{fps:0.##} fps")})";
        else if (_main.Ltc.Settings is { SourceType: not LtcSourceType.None } && _main.Ltc.Error is { } err)
            LiveStatus = $"{MainViewModel.NoLtcText}: {err}";
        else
            LiveStatus = MainViewModel.NoLtcText;
    }

    // ── Apply ─────────────────────────────────────────────────────────────────

    public void Apply()
    {
        var s = _main.ShowFile.Settings;
        s.Ltc = new LtcSettings
        {
            SourceType    = (LtcSourceType)Math.Max(0, _selectedSourceIndex),
            NdiSourceName = _ndiSourceName.Trim(),
            AsioDriver    = _asioDriver,
            Channel       = Math.Max(0, _pendingChannel),
        };
        s.Recorder = Snapshot();
        _main.RestartLtc();
    }
}
