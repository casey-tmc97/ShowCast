using System;
using System.IO;
using System.Linq;
using ReactiveUI;
using ShowCast.Core;

namespace ShowCast.ViewModels;

/// <summary>LTC input readout and the local output recorder.</summary>
public partial class MainViewModel
{
    public const string NoLtcText = "No LTC Detected";

    // ── LTC ───────────────────────────────────────────────────────────────────

    public LtcReader Ltc { get; } = new();

    string _ltcText = NoLtcText;
    public string LtcText
    {
        get => _ltcText;
        private set => this.RaiseAndSetIfChanged(ref _ltcText, value);
    }

    bool _ltcLocked;
    public bool LtcLocked
    {
        get => _ltcLocked;
        private set => this.RaiseAndSetIfChanged(ref _ltcLocked, value);
    }

    /// <summary>Restarts the LTC input from the current settings (after load or a settings change).</summary>
    public void RestartLtc() => Ltc.Start(_showFile.Settings.Ltc);

    /// <summary>Called by the UI on a short timer to refresh the timecode and recorder readouts.</summary>
    public void RefreshLiveStatus()
    {
        if (Ltc.TryGetCurrent(out var tc, out _))
        {
            LtcText   = tc.ToString();
            LtcLocked = true;
        }
        else
        {
            LtcText   = NoLtcText;
            LtcLocked = false;
        }

        if (_recorder is { } r)
        {
            var elapsed = TimeSpan.FromSeconds(r.FramesWritten / r.FrameRate);
            RecordingText = $"REC {elapsed:hh\\:mm\\:ss}  {Path.GetFileName(r.FilePath)}";
        }
    }

    // ── Companion state ───────────────────────────────────────────────────────

    /// <summary>Recorder section of the Companion state message.</summary>
    string BuildRecordingStateJson()
    {
        var r = _recorder;
        long elapsedMs = r is null ? 0 : (long)(r.FramesWritten / r.FrameRate * 1000);
        string file = r is null ? "" : Path.GetFileName(r.FilePath);
        return $"{{\"active\":{(r is not null ? "true" : "false")},\"elapsedMs\":{elapsedMs}," +
               $"\"fileName\":\"{EscapeJson(file)}\",\"message\":\"{EscapeJson(RecordingMessage)}\"}}";
    }

    /// <summary>Incoming LTC section of the Companion state message.</summary>
    string BuildLtcStateJson()
    {
        bool locked = Ltc.TryGetCurrent(out var tc, out _);
        return $"{{\"locked\":{(locked ? "true" : "false")},\"timecode\":\"{(locked ? tc.ToString() : "")}\"}}";
    }

    // ── Recorder ──────────────────────────────────────────────────────────────

    OutputRecorder? _recorder;
    NdiSender?      _recorderAudioSender;
    AudioMixRing?   _recorderMix;

    bool _isRecording;
    public bool IsRecording
    {
        get => _isRecording;
        private set => this.RaiseAndSetIfChanged(ref _isRecording, value);
    }

    string _recordingText = "";
    public string RecordingText
    {
        get => _recordingText;
        private set => this.RaiseAndSetIfChanged(ref _recordingText, value);
    }

    /// <summary>Last recorder problem (shown until the next start), or empty.</summary>
    string _recordingMessage = "";
    public string RecordingMessage
    {
        get => _recordingMessage;
        private set => this.RaiseAndSetIfChanged(ref _recordingMessage, value);
    }

    /// <summary>The output the recorder will capture: the configured one, else the selected output.</summary>
    public OutputState? RecordTarget =>
        OutputStates.FirstOrDefault(o => o.Config.Id == _showFile.Settings.Recorder.OutputId)
        ?? SelectedOutput;

    public void ToggleRecording()
    {
        Console.WriteLine($"[Recorder] {(IsRecording ? "STOP" : "REC")} pressed");
        if (IsRecording) StopRecording();
        else StartRecording();
    }

    public bool StartRecording()
    {
        if (_recorder is not null) { Console.WriteLine("[Recorder] already recording"); return true; }
        RecordingMessage = "";
        var settings = _showFile.Settings.Recorder;

        var target = RecordTarget;
        if (target is null) { Fail("No output to record"); return false; }

        var ffmpeg = OutputRecorder.FindFfmpeg(settings.FfmpegPath);
        if (ffmpeg is null)
        {
            Fail("ffmpeg.exe not found. Set its path in Settings > Timecode & Recorder.");
            return false;
        }
        Console.WriteLine($"[Recorder] output '{target.Name}' {target.Config.Width}x{target.Config.Height} @ {target.Config.FrameRate}, ffmpeg {ffmpeg}");

        OutputRecorder? recorder = null;
        try
        {
            // Program audio comes from an NDI output's stream (the only outputs that carry audio).
            AudioMixRing? mix = _showFile.Outputs.Any(o => o.Id == settings.AudioOutputId)
                ? new AudioMixRing() : null;
            _recorderMix = mix;
            ReattachRecorderAudio();

            recorder = new OutputRecorder(target, settings, mix);
            var started = recorder;
            started.Failed += msg => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                Console.WriteLine($"[Recorder] failed: {msg}");
                if (_recorder != started) return;
                StopRecording();
                RecordingMessage = msg;
            });
            recorder.Start(ffmpeg, Ltc);
        }
        catch (Exception ex)
        {
            recorder?.Dispose();
            DetachRecorderAudio();
            Fail($"Could not start recording: {ex.Message}");
            Console.WriteLine(ex);
            return false;
        }

        _recorder   = recorder;
        IsRecording = true;
        RecordingText = $"REC 00:00:00  {Path.GetFileName(recorder.FilePath)}";
        Console.WriteLine($"[Recorder] recording to {recorder.FilePath} from {recorder.StartTimecode}{(recorder.StartedFromLtc ? " (LTC)" : " (no LTC)")}");
        if (!recorder.StartedFromLtc)
            RecordingMessage = $"No LTC: started at {recorder.StartTimecode}";
        return true;
    }

    void Fail(string message)
    {
        RecordingMessage = message;
        Console.WriteLine($"[Recorder] {message}");
    }

    public void StopRecording()
    {
        var r = _recorder;
        if (r is null) return;
        _recorder = null;
        DetachRecorderAudio();
        r.Dispose();   // closes the pipes and waits for ffmpeg to finalise the file
        IsRecording   = false;
        RecordingText = "";
        RecordingMessage = r.Error ?? (r.RepeatedFrames > 0
            ? $"Saved {Path.GetFileName(r.FilePath)} ({r.RepeatedFrames} late frames repeated)"
            : $"Saved {Path.GetFileName(r.FilePath)}");
        Console.WriteLine($"[Recorder] stopped: {RecordingMessage}");
        Console.WriteLine($"[Recorder] {r.FramesWritten} frames, {r.RepeatedFrames} repeated; {r.TimingSummary}");
    }

    /// <summary>
    /// Points the program-audio NDI sender at the recorder's mix bus. Called again after output
    /// changes, because editing an NDI output replaces its sender.
    /// </summary>
    void ReattachRecorderAudio()
    {
        if (_recorderMix is null) return;
        var id = _showFile.Settings.Recorder.AudioOutputId;
        var sender = _ndiSenders.TryGetValue(id, out var s) ? s : null;
        if (sender == _recorderAudioSender) return;
        if (_recorderAudioSender is not null) _recorderAudioSender.AudioTap = null;
        if (sender is not null) sender.AudioTap = _recorderMix;
        _recorderAudioSender = sender;
    }

    void DetachRecorderAudio()
    {
        if (_recorderAudioSender is not null) _recorderAudioSender.AudioTap = null;
        _recorderAudioSender = null;
        _recorderMix         = null;
    }

    /// <summary>Stops recording and LTC input; call when the app closes.</summary>
    public void Shutdown()
    {
        StopRecording();
        Ltc.Dispose();
    }
}
