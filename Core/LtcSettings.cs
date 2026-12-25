namespace ShowCast.Core;

public enum LtcSourceType { None, Ndi, Asio }

/// <summary>Where incoming LTC is read from. Stored in <see cref="AppSettings"/>.</summary>
public class LtcSettings
{
    public LtcSourceType SourceType    { get; set; } = LtcSourceType.None;

    /// <summary>Full NDI source name, e.g. "MACHINE (Stream)".</summary>
    public string        NdiSourceName { get; set; } = "";

    public string        AsioDriver    { get; set; } = "";

    /// <summary>Zero-based audio channel that carries LTC on the chosen source.</summary>
    public int           Channel       { get; set; } = 0;
}
