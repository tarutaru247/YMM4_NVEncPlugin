using YukkuriMovieMaker.Plugin;

namespace NVEncVideoWriterPlugin;

public sealed class NvencPluginSettings : SettingsBase<NvencPluginSettings>
{
    public override SettingsCategory Category => SettingsCategory.VideoFileWriter;

    public override string Name => "NVENC プラグイン出力";

    public override bool HasSettingView => false;

    public override object? SettingView => null;

    public NvencCodec Codec
    {
        get => _codec;
        set => Set(ref _codec, value);
    }
    private NvencCodec _codec = NvencCodec.H264;

    public int BitrateKbps
    {
        get => _bitrateKbps;
        set => Set(ref _bitrateKbps, Math.Clamp(value, 100, 200000));
    }
    private int _bitrateKbps = 12000;

    public NvencQuality Quality
    {
        get => _quality;
        set => Set(ref _quality, value);
    }
    private NvencQuality _quality = NvencQuality.Balanced;

    public NvencRateControl RateControl
    {
        get => _rateControl;
        set => Set(ref _rateControl, value);
    }
    private NvencRateControl _rateControl = NvencRateControl.YouTubeRecommended;

    public bool HevcAsync
    {
        get => _hevcAsync;
        set => Set(ref _hevcAsync, value);
    }
    private bool _hevcAsync = true;

    public bool EnableParallelRender
    {
        get => _enableParallelRender;
        set => Set(ref _enableParallelRender, value);
    }
    private bool _enableParallelRender = true;

    public bool EnableStaticFrameSkip
    {
        get => _enableStaticFrameSkip;
        set => Set(ref _enableStaticFrameSkip, value);
    }
    private bool _enableStaticFrameSkip = true;

    public bool EnableItemRenderCache
    {
        get => _enableItemRenderCache;
        set => Set(ref _enableItemRenderCache, value);
    }
    private bool _enableItemRenderCache;

    public bool EnableDebugLog
    {
        get => _enableDebugLog;
        set => Set(ref _enableDebugLog, value);
    }
    private bool _enableDebugLog;

    public bool UseCommandLine
    {
        get => _useCommandLine;
        set => Set(ref _useCommandLine, value);
    }
    private bool _useCommandLine;

    public string CommandLine
    {
        get => _commandLine;
        set => Set(ref _commandLine, value ?? string.Empty);
    }
    private string _commandLine = string.Empty;

    public override void Initialize()
    {
    }

    internal NvencSettings CreateSnapshot() => new()
    {
        Codec = Codec,
        BitrateKbps = BitrateKbps,
        Quality = Quality,
        RateControl = RateControl,
        HevcAsync = HevcAsync,
        EnableParallelRender = EnableParallelRender,
        EnableStaticFrameSkip = EnableStaticFrameSkip,
        EnableItemRenderCache = EnableItemRenderCache,
        EnableDebugLog = EnableDebugLog,
        UseCommandLine = UseCommandLine,
        CommandLine = CommandLine,
    };
}

internal sealed class NvencSettings
{
    public NvencCodec Codec { get; set; } = NvencCodec.H264;
    public int BitrateKbps { get; set; } = 12000;
    public NvencQuality Quality { get; set; } = NvencQuality.Balanced;
    public NvencRateControl RateControl { get; set; } = NvencRateControl.YouTubeRecommended;
    public bool HevcAsync { get; set; } = true;
    public bool EnableParallelRender { get; set; } = true;
    public bool EnableStaticFrameSkip { get; set; } = true;
    public bool EnableItemRenderCache { get; set; }
    public bool EnableDebugLog { get; set; }
    public bool UseCommandLine { get; set; }
    public string CommandLine { get; set; } = string.Empty;
}

public enum NvencCodec
{
    H264,
    H265,
    AV1,
}

public enum NvencQuality
{
    Speed,
    Balanced,
    Quality,
}

public enum NvencRateControl
{
    Fixed,
    Variable,
    YouTubeRecommended,
}
