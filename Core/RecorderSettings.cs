using System;

namespace ShowCast.Core;

public enum RecordContainer  { Mov, Mp4 }
public enum RecordVideoCodec { H264, H264Nvenc, Hevc, HevcNvenc, ProRes422, ProRes422HQ }
public enum RecordAudioCodec { Pcm, Aac }

/// <summary>Local recorder options. Stored in <see cref="AppSettings"/>.</summary>
public class RecorderSettings
{
    /// <summary>Output to record. <see cref="Guid.Empty"/> = the currently selected output.</summary>
    public Guid             OutputId          { get; set; } = Guid.Empty;

    public string           Folder            { get; set; } = "";

    /// <summary>Tokens: {output} {date} {time} {tc}.</summary>
    public string           FileNamePattern   { get; set; } = "{output}_{date}_{time}";

    public RecordContainer  Container         { get; set; } = RecordContainer.Mov;
    public RecordVideoCodec VideoCodec        { get; set; } = RecordVideoCodec.H264;

    /// <summary>Target bitrate for H.264/HEVC. ProRes ignores it.</summary>
    public int              VideoBitrateMbps  { get; set; } = 25;

    /// <summary>NDI output whose program audio is recorded. <see cref="Guid.Empty"/> = no program audio.</summary>
    public Guid             AudioOutputId     { get; set; } = Guid.Empty;

    public RecordAudioCodec AudioCodec        { get; set; } = RecordAudioCodec.Pcm;
    public int              AudioBitrateKbps  { get; set; } = 320;

    /// <summary>Adds a mono audio track carrying LTC that matches the file's timecode track.</summary>
    public bool             LtcAudioTrack     { get; set; } = true;

    /// <summary>Start timecode when no LTC is present: time of day (true) or 00:00:00:00 (false).</summary>
    public bool             TimeOfDayFallback { get; set; } = true;

    /// <summary>Path to ffmpeg.exe. Empty = look next to ShowCast.exe, then on PATH.</summary>
    public string           FfmpegPath        { get; set; } = "";

    public string ResolveFolder() =>
        string.IsNullOrWhiteSpace(Folder)
            ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                                     "ShowCast Recordings")
            : Folder;
}
