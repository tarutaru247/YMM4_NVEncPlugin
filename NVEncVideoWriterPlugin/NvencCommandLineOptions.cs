using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace NVEncVideoWriterPlugin;

/// <summary>
/// Parses NVEncC-compatible command line options and maps them to native NVENC / MP4 muxer options.
/// </summary>
internal sealed class NvencCommandLineOptions
{
    public NvencCodec Codec { get; private set; }
    public int Preset { get; private set; }
    public int Tuning { get; private set; } = 1;
    public int RateControl { get; private set; }
    public int BitrateKbps { get; private set; }
    public int MaxBitrateKbps { get; private set; }
    public int VbvBufferSizeKbps { get; private set; }
    public int VbvInitialDelayKbps { get; private set; }
    public int QpI { get; private set; } = 20;
    public int QpP { get; private set; } = 20;
    public int QpB { get; private set; } = 20;
    public int GopLength { get; private set; } = -1;
    public int BFrames { get; private set; }
    public int LookaheadDepth { get; private set; }
    public int SpatialAq { get; private set; } = -1;
    public int TemporalAq { get; private set; } = -1;
    public int AqStrength { get; private set; } = -1;
    public int MultiPass { get; private set; }

    public bool Lossless { get; private set; }
    public int TargetQualityX256 { get; private set; } = -1;
    public bool EnableMinQp { get; private set; }
    public int MinQpI { get; private set; }
    public int MinQpP { get; private set; }
    public int MinQpB { get; private set; }
    public bool EnableMaxQp { get; private set; }
    public int MaxQpI { get; private set; }
    public int MaxQpP { get; private set; }
    public int MaxQpB { get; private set; }
    public bool EnableInitQp { get; private set; }
    public int InitQpI { get; private set; }
    public int InitQpP { get; private set; }
    public int InitQpB { get; private set; }
    public int StrictGop { get; private set; } = -1;
    public int NonRefP { get; private set; } = -1;
    public int LookaheadLevel { get; private set; } = -1;
    public int WeightedPred { get; private set; } = -1;
    public int MvPrecision { get; private set; } = -1;
    public int CbQpOffset { get; private set; } = -1000;
    public int CrQpOffset { get; private set; } = -1000;

    public int OutputDepth { get; private set; }
    public int OutputCsp { get; private set; }
    public int Profile { get; private set; }
    public int Level { get; private set; } = -1;
    public int Tier { get; private set; } = -1;
    public int RefFrames { get; private set; } = -1;
    public int BRefMode { get; private set; } = -1;
    public int TfLevel { get; private set; } = -1;
    public int Cabac { get; private set; } = -1;
    public int Deblock { get; private set; } = -1;
    public int OutputAud { get; private set; } = -1;
    public int OutputPicStruct { get; private set; } = -1;
    public int RepeatHeaders { get; private set; } = -1;
    public bool Bluray { get; private set; }
    public int CuMin { get; private set; } = -1;
    public int CuMax { get; private set; } = -1;
    public int PartSizeMin { get; private set; } = -1;
    public int PartSizeMax { get; private set; } = -1;
    public int Av1TileCols { get; private set; }
    public int Av1TileRows { get; private set; }
    public int SarWidth { get; private set; }
    public int SarHeight { get; private set; }

    public int ColorRange { get; private set; } = -1;
    public int ColorPrimaries { get; private set; } = -1;
    public int TransferChar { get; private set; } = -1;
    public int ColorMatrix { get; private set; } = -1;
    public int VideoFormat { get; private set; } = -1;
    public int ChromaLoc { get; private set; } = -1;
    public uint VideoTag { get; private set; }

    public bool HasMasteringDisplay { get; private set; }
    public int MdGx { get; private set; }
    public int MdGy { get; private set; }
    public int MdBx { get; private set; }
    public int MdBy { get; private set; }
    public int MdRx { get; private set; }
    public int MdRy { get; private set; }
    public int MdWpx { get; private set; }
    public int MdWpy { get; private set; }
    public uint MdMaxLuma { get; private set; }
    public uint MdMinLuma { get; private set; }

    public bool HasMaxCll { get; private set; }
    public int MaxCll { get; private set; }
    public int MaxFall { get; private set; }

    public bool AudioDisable { get; private set; }
    public int AudioBitrateKbps { get; private set; }

    public bool EnableTrueHdr { get; private set; }
    public int TrueHdrContrast { get; private set; } = 125;
    public int TrueHdrSaturation { get; private set; } = 100;
    public int TrueHdrMiddleGray { get; private set; } = 44;
    public int TrueHdrMaxLuminance { get; private set; } = 1000;

    private readonly HashSet<string> _specified = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex MasterDisplayRegex = new(
        @"G\(\s*(\d+)\s*,\s*(\d+)\s*\)\s*B\(\s*(\d+)\s*,\s*(\d+)\s*\)\s*R\(\s*(\d+)\s*,\s*(\d+)\s*\)\s*WP\(\s*(\d+)\s*,\s*(\d+)\s*\)\s*L\(\s*(\d+)\s*,\s*(\d+)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private NvencCommandLineOptions(NvencSettings settings, int bitrateKbps)
    {
        Codec = settings.Codec;
        Preset = settings.Quality switch
        {
            NvencQuality.Speed => 1,
            NvencQuality.Quality => 7,
            _ => 3,
        };
        RateControl = settings.RateControl == NvencRateControl.Variable ||
            settings.RateControl == NvencRateControl.YouTubeRecommended ? 1 : 2;
        BitrateKbps = bitrateKbps;
        MaxBitrateKbps = RateControl == 1
            ? Math.Clamp((int)(bitrateKbps * 1.2), 100, 500000)
            : bitrateKbps;
    }

    public NvencNativeMethods.NvencEncoderOptions ToNativeOptions()
    {
        return new NvencNativeMethods.NvencEncoderOptions
        {
            Version = 2,
            Size = Marshal.SizeOf<NvencNativeMethods.NvencEncoderOptions>(),
            Codec = Codec switch
            {
                NvencCodec.H265 => 1,
                NvencCodec.AV1 => 2,
                _ => 0,
            },
            Preset = Preset,
            Tuning = Tuning,
            RateControl = RateControl,
            BitrateKbps = BitrateKbps,
            MaxBitrateKbps = MaxBitrateKbps,
            VbvBufferSizeKbps = VbvBufferSizeKbps,
            QpI = QpI,
            QpP = QpP,
            QpB = QpB,
            GopLength = GopLength,
            BFrames = BFrames,
            LookaheadDepth = LookaheadDepth,
            SpatialAq = SpatialAq,
            TemporalAq = TemporalAq,
            AqStrength = AqStrength,
            MultiPass = MultiPass,

            Lossless = Lossless ? 1 : 0,
            TargetQualityX256 = TargetQualityX256,
            EnableMinQp = EnableMinQp ? 1 : 0,
            MinQpI = MinQpI,
            MinQpP = MinQpP,
            MinQpB = MinQpB,
            EnableMaxQp = EnableMaxQp ? 1 : 0,
            MaxQpI = MaxQpI,
            MaxQpP = MaxQpP,
            MaxQpB = MaxQpB,
            EnableInitQp = EnableInitQp ? 1 : 0,
            InitQpI = InitQpI,
            InitQpP = InitQpP,
            InitQpB = InitQpB,
            VbvInitialDelayKbps = VbvInitialDelayKbps,
            StrictGop = StrictGop,
            NonRefP = NonRefP,
            LookaheadLevel = LookaheadLevel,
            WeightedPred = WeightedPred,
            MvPrecision = MvPrecision,
            CbQpOffset = CbQpOffset,
            CrQpOffset = CrQpOffset,

            OutputDepth = OutputDepth,
            OutputCsp = OutputCsp,
            Profile = Profile,
            Level = Level,
            Tier = Tier,
            RefFrames = RefFrames,
            BRefMode = BRefMode,
            TfLevel = TfLevel,
            Cabac = Cabac,
            Deblock = Deblock,
            OutputAud = OutputAud,
            OutputPicStruct = OutputPicStruct,
            RepeatHeaders = RepeatHeaders,
            Bluray = Bluray ? 1 : 0,
            CuMin = CuMin,
            CuMax = CuMax,
            PartSizeMin = PartSizeMin,
            PartSizeMax = PartSizeMax,
            Av1TileCols = Av1TileCols,
            Av1TileRows = Av1TileRows,
            SarWidth = SarWidth,
            SarHeight = SarHeight,

            ColorRange = ColorRange,
            ColorPrimaries = ColorPrimaries,
            TransferChar = TransferChar,
            ColorMatrix = ColorMatrix,
            VideoFormat = VideoFormat,
            ChromaLoc = ChromaLoc,
            VideoTag = VideoTag,

            HasMasteringDisplay = HasMasteringDisplay ? 1 : 0,
            MdGx = MdGx,
            MdGy = MdGy,
            MdBx = MdBx,
            MdBy = MdBy,
            MdRx = MdRx,
            MdRy = MdRy,
            MdWpx = MdWpx,
            MdWpy = MdWpy,
            MdMaxLuma = MdMaxLuma,
            MdMinLuma = MdMinLuma,
            HasMaxCll = HasMaxCll ? 1 : 0,
            MaxCll = MaxCll,
            MaxFall = MaxFall,

            AudioDisable = AudioDisable ? 1 : 0,
            AudioBitrateKbps = AudioBitrateKbps,

            EnableTrueHdr = EnableTrueHdr ? 1 : 0,
            TrueHdrContrast = TrueHdrContrast,
            TrueHdrSaturation = TrueHdrSaturation,
            TrueHdrMiddleGray = TrueHdrMiddleGray,
            TrueHdrMaxLuminance = TrueHdrMaxLuminance,
        };
    }

    public static NvencCommandLineOptions Parse(string commandLine, NvencSettings settings, int bitrateKbps)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var result = new NvencCommandLineOptions(settings, bitrateKbps);
        var tokens = Tokenize(commandLine);

        string? profileRaw = null;
        string? levelRaw = null;
        string? tierRaw = null;

        for (var i = 0; i < tokens.Count; i++)
        {
            var rawName = tokens[i];
            if (!rawName.StartsWith('-'))
            {
                throw Error($"オプション名ではない値「{rawName}」があります。");
            }

            var separator = rawName.IndexOf('=');
            var name = (separator >= 0 ? rawName[..separator] : rawName).ToLowerInvariant();
            string? inlineValue = separator >= 0 ? rawName[(separator + 1)..] : null;

            string Value(bool allowNegative = false)
            {
                if (inlineValue is not null)
                {
                    if (inlineValue.Length == 0)
                    {
                        throw Error($"{name} の値が空です。");
                    }
                    return inlineValue;
                }
                if (++i >= tokens.Count)
                {
                    throw Error($"{name} の値がありません。");
                }
                var candidate = tokens[i];
                if (candidate.StartsWith('-') && !(allowNegative && candidate.Length > 1 && char.IsAsciiDigit(candidate[1])))
                {
                    throw Error($"{name} の値がありません。");
                }
                return candidate;
            }

            string? OptionalValue()
            {
                if (inlineValue is not null)
                {
                    return inlineValue;
                }
                if (i + 1 < tokens.Count && !tokens[i + 1].StartsWith('-'))
                {
                    return tokens[++i];
                }
                return null;
            }

            void Once(string key)
            {
                if (!result._specified.Add(key))
                {
                    throw Error($"{name} が重複しています。");
                }
            }

            switch (name)
            {
                case "-i":
                case "--input":
                case "-o":
                case "--output":
                    throw Error($"{name} は YMM4 側が管理するため指定できません。");

                // Input/decoder options from NVEncC that are not needed because YMM4 supplies GPU frames directly.
                case "--avhw":
                case "--avsw":
                    OptionalValue();
                    break;
                case "--avsync":
                case "--input-csp":
                case "--input-res":
                case "--fps":
                case "-d":
                case "--device":
                case "--output-buf":
                case "--output-thread":
                case "--log-level":
                case "--process-rt":
                case "--audio-source":
                case "--audio-copy":
                case "--audio-stream":
                case "--audio-samplerate":
                case "--audio-resampler":
                case "--audio-delay":
                case "--audio-filter":
                case "--chapter-copy":
                case "--sub-copy":
                case "--data-copy":
                case "--attachment-copy":
                case "--metadata":
                case "--video-metadata":
                case "--audio-metadata":
                case "--format":
                case "-f":
                    OptionalValue();
                    break;

                case "-c":
                case "--codec":
                    Once("codec");
                    result.Codec = Value().ToLowerInvariant() switch
                    {
                        "h264" or "avc" => NvencCodec.H264,
                        "h265" or "hevc" => NvencCodec.H265,
                        "av1" => NvencCodec.AV1,
                        var value => throw Error($"未対応のコーデック「{value}」です。h264、hevc、av1 を指定してください。"),
                    };
                    break;

                case "-u":
                case "--preset":
                    Once("preset");
                    result.Preset = ParsePreset(Value());
                    break;

                case "--tune":
                    Once("tune");
                    result.Tuning = Value().ToLowerInvariant() switch
                    {
                        "hq" or "high-quality" => 1,
                        "ll" or "low-latency" => 2,
                        "ull" or "ultra-low-latency" => 3,
                        "lossless" => 4,
                        "uhq" or "ultra-high-quality" => 5,
                        var value => throw Error($"未対応の tune「{value}」です。hq、uhq、ll、ull、lossless を指定してください。"),
                    };
                    if (result.Tuning == 4)
                    {
                        result.Lossless = true;
                    }
                    break;

                case "--lossless":
                    RejectInlineValue(name, inlineValue);
                    result.Lossless = true;
                    result.Tuning = 4;
                    break;

                case "--cbr":
                    result.SetRateControl(name, 2, ParseBitrateKbps(Value(), name));
                    break;

                case "--vbr":
                    result.SetRateControl(name, 1, ParseBitrateKbps(Value(), name));
                    break;

                case "--cbrhq":
                    result.SetRateControl(name, 2, ParseBitrateKbps(Value(), name));
                    if (result._specified.Add("multipass"))
                    {
                        result.MultiPass = 2;
                    }
                    break;

                case "--vbrhq":
                    result.SetRateControl(name, 1, ParseBitrateKbps(Value(), name));
                    if (result._specified.Add("multipass"))
                    {
                        result.MultiPass = 2;
                    }
                    break;

                case "--qvbr":
                    Once("rate-control");
                    result.RateControl = 1;
                    result.BitrateKbps = 0;
                    result.TargetQualityX256 = ParseQualityX256(Value(), name);
                    if (!result._specified.Contains("max-bitrate"))
                    {
                        result.MaxBitrateKbps = 0;
                    }
                    break;

                case "--vbr-quality":
                    Once("vbr-quality");
                    result.TargetQualityX256 = ParseQualityX256(Value(), name);
                    break;

                case "--cqp":
                    Once("rate-control");
                    result.RateControl = 0;
                    (result.QpI, result.QpP, result.QpB) = ParseQp(Value(), name);
                    break;

                case "--qp-min":
                    Once("qp-min");
                    result.EnableMinQp = true;
                    (result.MinQpI, result.MinQpP, result.MinQpB) = ParseQp(Value(), name);
                    break;

                case "--qp-max":
                    Once("qp-max");
                    result.EnableMaxQp = true;
                    (result.MaxQpI, result.MaxQpP, result.MaxQpB) = ParseQp(Value(), name);
                    break;

                case "--qp-init":
                    Once("qp-init");
                    result.EnableInitQp = true;
                    (result.InitQpI, result.InitQpP, result.InitQpB) = ParseQp(Value(), name);
                    break;

                case "--chroma-qp-offset":
                    Once("chroma-qp-offset");
                    (result.CbQpOffset, result.CrQpOffset) = ParseChromaQpOffset(Value(allowNegative: true));
                    break;

                case "--max-bitrate":
                    Once("max-bitrate");
                    result.MaxBitrateKbps = ParseBitrateKbps(Value(), name, allowZero: true);
                    break;

                case "--vbv-bufsize":
                    Once("vbv-bufsize");
                    result.VbvBufferSizeKbps = ParseBitrateKbps(Value(), name, allowZero: true);
                    break;

                case "--vbv-init":
                    Once("vbv-init");
                    result.VbvInitialDelayKbps = ParseBitrateKbps(Value(), name, allowZero: true);
                    break;

                case "--gop-len":
                    Once("gop-len");
                    {
                        var gopVal = Value().ToLowerInvariant();
                        result.GopLength = gopVal == "auto" ? -1 : ParseInt(gopVal, name, 0, 1_000_000);
                    }
                    break;

                case "-b":
                case "--bframes":
                    Once("bframes");
                    result.BFrames = ParseInt(Value(), name, 0, 7);
                    break;

                case "--bref-mode":
                    Once("bref-mode");
                    result.BRefMode = Value().ToLowerInvariant() switch
                    {
                        "disabled" or "none" or "0" => 0,
                        "each" or "1" => 1,
                        "middle" or "2" => 2,
                        var value => throw Error($"未対応の bref-mode「{value}」です。disabled、each、middle を指定してください。"),
                    };
                    break;

                case "--ref":
                    Once("ref");
                    {
                        var refVal = Value().ToLowerInvariant();
                        result.RefFrames = refVal == "auto" ? 0 : ParseInt(refVal, name, 0, 16);
                    }
                    break;

                case "--strict-gop":
                    RejectInlineValue(name, inlineValue);
                    result.StrictGop = 1;
                    break;

                case "--no-strict-gop":
                    RejectInlineValue(name, inlineValue);
                    result.StrictGop = 0;
                    break;

                case "--nonrefp":
                    RejectInlineValue(name, inlineValue);
                    result.NonRefP = 1;
                    break;

                case "--no-nonrefp":
                    RejectInlineValue(name, inlineValue);
                    result.NonRefP = 0;
                    break;

                case "--lookahead":
                    Once("lookahead");
                    result.LookaheadDepth = ParseInt(Value(), name, 0, 31);
                    break;

                case "--lookahead-level":
                    Once("lookahead-level");
                    {
                        var lv = Value().ToLowerInvariant();
                        result.LookaheadLevel = lv == "auto" ? 15 : ParseInt(lv, name, 0, 3);
                    }
                    break;

                case "--tf-level":
                    Once("tf-level");
                    result.TfLevel = Value().ToLowerInvariant() switch
                    {
                        "0" or "off" or "none" => 0,
                        "4" => 4,
                        var value => throw Error($"未対応の tf-level「{value}」です。0 または 4 を指定してください。"),
                    };
                    break;

                case "--weightp":
                    RejectInlineValue(name, inlineValue);
                    result.WeightedPred = 1;
                    break;

                case "--no-weightp":
                    RejectInlineValue(name, inlineValue);
                    result.WeightedPred = 0;
                    break;

                case "--mv-precision":
                    Once("mv-precision");
                    result.MvPrecision = Value().ToLowerInvariant() switch
                    {
                        "auto" => 0,
                        "full-pel" or "full" => 1,
                        "half-pel" or "half" => 2,
                        "q-pel" or "quarter-pel" or "quarter" => 3,
                        var value => throw Error($"未対応の mv-precision「{value}」です。auto、full-pel、half-pel、q-pel を指定してください。"),
                    };
                    break;

                case "--aq":
                    Once("aq");
                    RejectInlineValue(name, inlineValue);
                    result.SpatialAq = 1;
                    break;

                case "--no-aq":
                    Once("aq");
                    RejectInlineValue(name, inlineValue);
                    result.SpatialAq = 0;
                    break;

                case "--aq-temporal":
                    Once("aq-temporal");
                    RejectInlineValue(name, inlineValue);
                    result.TemporalAq = 1;
                    break;

                case "--no-aq-temporal":
                    Once("aq-temporal");
                    RejectInlineValue(name, inlineValue);
                    result.TemporalAq = 0;
                    break;

                case "--aq-strength":
                    Once("aq-strength");
                    result.AqStrength = ParseInt(Value(), name, 0, 15);
                    break;

                case "--multipass":
                    Once("multipass");
                    result.MultiPass = Value().ToLowerInvariant() switch
                    {
                        "none" or "1pass" => 0,
                        "2pass-quarter" => 1,
                        "2pass-full" => 2,
                        var value => throw Error($"未対応の multipass「{value}」です。none、2pass-quarter、2pass-full を指定してください。"),
                    };
                    break;

                case "--output-depth":
                    Once("output-depth");
                    result.OutputDepth = Value().ToLowerInvariant() switch
                    {
                        "8" => 8,
                        "10" => 10,
                        var value => throw Error($"未対応の output-depth「{value}」です。8 または 10 を指定してください。"),
                    };
                    break;

                case "--output-csp":
                    Once("output-csp");
                    {
                        var csp = Value().ToLowerInvariant();
                        switch (csp)
                        {
                            case "yuv420" or "nv12" or "yv12" or "iyuv":
                                result.OutputCsp = 0;
                                break;
                            case "p010" or "yuv420p10":
                                result.OutputCsp = 0;
                                if (result.OutputDepth == 0) result.OutputDepth = 10;
                                break;
                            case "yuv444":
                                result.OutputCsp = 1;
                                break;
                            case "yuv444p10" or "yuv444p16":
                                result.OutputCsp = 1;
                                if (result.OutputDepth == 0) result.OutputDepth = 10;
                                break;
                            default:
                                throw Error($"未対応の output-csp「{csp}」です。yuv420 または yuv444 を指定してください。");
                        }
                    }
                    break;

                case "--profile":
                    Once("profile");
                    profileRaw = Value().ToLowerInvariant();
                    break;

                case "--level":
                    Once("level");
                    levelRaw = Value().ToLowerInvariant();
                    break;

                case "--tier":
                    Once("tier");
                    tierRaw = Value().ToLowerInvariant();
                    break;

                case "--cabac":
                    RejectInlineValue(name, inlineValue);
                    result.Cabac = 1;
                    break;

                case "--cavlc":
                    RejectInlineValue(name, inlineValue);
                    result.Cabac = 0;
                    break;

                case "--deblock":
                    RejectInlineValue(name, inlineValue);
                    result.Deblock = 1;
                    break;

                case "--no-deblock":
                    RejectInlineValue(name, inlineValue);
                    result.Deblock = 0;
                    break;

                case "--aud":
                    RejectInlineValue(name, inlineValue);
                    result.OutputAud = 1;
                    break;

                case "--no-aud":
                    RejectInlineValue(name, inlineValue);
                    result.OutputAud = 0;
                    break;

                case "--pic-struct":
                    RejectInlineValue(name, inlineValue);
                    result.OutputPicStruct = 1;
                    break;

                case "--repeat-headers":
                    RejectInlineValue(name, inlineValue);
                    result.RepeatHeaders = 1;
                    break;

                case "--no-repeat-headers":
                    RejectInlineValue(name, inlineValue);
                    result.RepeatHeaders = 0;
                    break;

                case "--bluray":
                    RejectInlineValue(name, inlineValue);
                    result.Bluray = true;
                    break;

                case "--cu-min":
                    Once("cu-min");
                    result.CuMin = ParseCuSize(Value(), name);
                    break;

                case "--cu-max":
                    Once("cu-max");
                    result.CuMax = ParseCuSize(Value(), name);
                    break;

                case "--part-size-min":
                    Once("part-size-min");
                    result.PartSizeMin = ParseAv1PartSize(Value(), name);
                    break;

                case "--part-size-max":
                    Once("part-size-max");
                    result.PartSizeMax = ParseAv1PartSize(Value(), name);
                    break;

                case "--tiles":
                    Once("tiles");
                    (result.Av1TileCols, result.Av1TileRows) = ParseTiles(Value());
                    break;

                case "--sar":
                    Once("sar");
                    (result.SarWidth, result.SarHeight) = ParseRatio(Value(), name);
                    break;

                case "--colorrange":
                    Once("colorrange");
                    result.ColorRange = Value().ToLowerInvariant() switch
                    {
                        "auto" or "undef" => -1,
                        "limited" or "tv" or "mpeg" => 0,
                        "full" or "pc" or "jpeg" => 1,
                        var value => throw Error($"未対応の colorrange「{value}」です。limited、full、tv、pc、auto を指定してください。"),
                    };
                    break;

                case "--colorprim":
                    Once("colorprim");
                    result.ColorPrimaries = ParseColorPrimaries(Value());
                    break;

                case "--transfer":
                    Once("transfer");
                    result.TransferChar = ParseTransfer(Value());
                    break;

                case "--colormatrix":
                    Once("colormatrix");
                    result.ColorMatrix = ParseColorMatrix(Value());
                    break;

                case "--videoformat":
                    Once("videoformat");
                    result.VideoFormat = Value().ToLowerInvariant() switch
                    {
                        "component" => 0,
                        "pal" => 1,
                        "ntsc" => 2,
                        "secam" => 3,
                        "mac" => 4,
                        "undef" or "unspecified" or "auto" => 5,
                        var value => throw Error($"未対応の videoformat「{value}」です。"),
                    };
                    break;

                case "--chromaloc":
                    Once("chromaloc");
                    {
                        var loc = Value().ToLowerInvariant();
                        result.ChromaLoc = loc is "auto" or "undef" ? -1 : ParseInt(loc, name, 0, 5);
                    }
                    break;

                case "--video-tag":
                    Once("video-tag");
                    result.VideoTag = ParseFourCc(Value());
                    break;

                case "--master-display":
                    Once("master-display");
                    result.ParseMasterDisplay(Value());
                    break;

                case "--max-cll":
                    Once("max-cll");
                    result.ParseMaxCll(Value());
                    break;

                case "--audio-codec":
                    Once("audio-codec");
                    {
                        var ac = Value().ToLowerInvariant();
                        if (ac is "none" or "null")
                        {
                            result.AudioDisable = true;
                        }
                        else if (ac is "aac" or "copy" or "mp4a")
                        {
                            result.AudioDisable = false;
                        }
                        else
                        {
                            throw Error($"未対応の audio-codec「{ac}」です。aac または none を指定してください。");
                        }
                    }
                    break;

                case "--audio-bitrate":
                    Once("audio-bitrate");
                    result.AudioBitrateKbps = ParseBitrateKbps(Value(), name, min: 32, max: 1024);
                    break;

                case "--vpp-ngx-truehdr":
                    result.EnableTrueHdr = true;
                    {
                        var trueHdrArgs = OptionalValue();
                        if (!string.IsNullOrWhiteSpace(trueHdrArgs))
                        {
                            result.ParseTrueHdrParams(trueHdrArgs);
                        }
                    }
                    break;

                default:
                    throw Error($"未対応のオプション「{name}」です。");
            }
        }

        // Resolve codec-dependent options (profile, level, tier) after codec is finalized.
        if (profileRaw is not null)
        {
            result.Profile = ParseProfile(profileRaw, result.Codec, out var impliedDepth, out var impliedCsp);
            if (impliedDepth > 0 && result.OutputDepth == 0)
            {
                result.OutputDepth = impliedDepth;
            }
            if (impliedCsp > 0 && result.OutputCsp == 0)
            {
                result.OutputCsp = impliedCsp;
            }
        }

        if (levelRaw is not null)
        {
            result.Level = ParseLevel(levelRaw, result.Codec);
        }

        if (tierRaw is not null)
        {
            result.Tier = ParseTier(tierRaw, result.Codec);
        }

        // Auto-populate HDR10 defaults when --vpp-ngx-truehdr is enabled and not explicitly overridden.
        if (result.EnableTrueHdr)
        {
            if (result.Codec == NvencCodec.H264)
            {
                throw Error("--vpp-ngx-truehdr は HEVC または AV1（10bit HDR10）で指定してください。");
            }
            if (result.OutputDepth == 0)
            {
                result.OutputDepth = 10;
            }
            if (result.ColorPrimaries < 0) result.ColorPrimaries = 9; // BT.2020
            if (result.TransferChar < 0) result.TransferChar = 16;    // SMPTE 2084 (PQ)
            if (result.ColorMatrix < 0) result.ColorMatrix = 9;       // BT.2020nc
            if (result.ColorRange < 0) result.ColorRange = 0;         // Limited
            if (!result.HasMaxCll)
            {
                result.HasMaxCll = true;
                result.MaxCll = result.TrueHdrMaxLuminance;
                result.MaxFall = Math.Min(result.TrueHdrMaxLuminance, 400);
            }
            if (!result.HasMasteringDisplay)
            {
                // Standard BT.2020 D65 mastering display
                result.HasMasteringDisplay = true;
                result.MdGx = 8500; result.MdGy = 39850;
                result.MdBx = 6550; result.MdBy = 2300;
                result.MdRx = 35400; result.MdRy = 14600;
                result.MdWpx = 15635; result.MdWpy = 16450;
                result.MdMaxLuma = (uint)result.TrueHdrMaxLuminance * 10000u;
                result.MdMinLuma = 1u;
            }
        }

        // Final validation
        if (result.OutputDepth == 10 && result.Codec == NvencCodec.H264)
        {
            throw Error("NVENC の H.264 は 10bit 出力（--output-depth 10）に対応していません。hevc または av1 を指定してください。");
        }
        if (result.OutputCsp == 1 && result.Codec == NvencCodec.AV1)
        {
            throw Error("NVENC の AV1 は YUV444 出力に対応していません。");
        }
        if (!result.Lossless)
        {
            if (result.RateControl == 1 && result.BitrateKbps > 0 && result.MaxBitrateKbps > 0 && result.MaxBitrateKbps < result.BitrateKbps)
            {
                throw Error("--max-bitrate は --vbr の値以上にしてください。");
            }
            if (result.RateControl == 0 && result.VbvBufferSizeKbps > 0)
            {
                throw Error("--vbv-bufsize は --cbr または --vbr と一緒に指定してください。");
            }
        }
        if (result.Tuning == 5 && result.Codec == NvencCodec.H264)
        {
            throw Error("--tune uhq は HEVC または AV1 で指定してください。");
        }
        var maxQp = result.Codec == NvencCodec.AV1 ? 255 : 51;
        if (!result.Lossless && result.RateControl == 0 && (result.QpI > maxQp || result.QpP > maxQp || result.QpB > maxQp))
        {
            throw Error($"{result.Codec} の QP は 0～{maxQp} で指定してください。");
        }
        if (result._specified.Contains("aq-strength") && result.SpatialAq == 0)
        {
            throw Error("--aq-strength と --no-aq は同時に指定できません。");
        }
        if (result._specified.Contains("aq-strength") && result.SpatialAq < 0)
        {
            result.SpatialAq = 1;
        }

        return result;
    }

    private void SetRateControl(string name, int mode, int bitrate)
    {
        if (!_specified.Add("rate-control"))
        {
            throw Error($"{name} と別のレート制御指定が重複しています。");
        }
        RateControl = mode;
        BitrateKbps = bitrate;
        if (!_specified.Contains("max-bitrate"))
        {
            MaxBitrateKbps = mode == 1 ? Math.Clamp((int)(bitrate * 1.2), bitrate, 500000) : bitrate;
        }
    }

    private void ParseMasterDisplay(string value)
    {
        if (value.Equals("copy", StringComparison.OrdinalIgnoreCase) || value.Equals("undef", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var match = MasterDisplayRegex.Match(value);
        if (!match.Success)
        {
            throw Error("--master-display は G(x,y)B(x,y)R(x,y)WP(x,y)L(max,min) の形式で指定してください。");
        }
        HasMasteringDisplay = true;
        MdGx = ParseInt(match.Groups[1].Value, "--master-display", 0, 50000);
        MdGy = ParseInt(match.Groups[2].Value, "--master-display", 0, 50000);
        MdBx = ParseInt(match.Groups[3].Value, "--master-display", 0, 50000);
        MdBy = ParseInt(match.Groups[4].Value, "--master-display", 0, 50000);
        MdRx = ParseInt(match.Groups[5].Value, "--master-display", 0, 50000);
        MdRy = ParseInt(match.Groups[6].Value, "--master-display", 0, 50000);
        MdWpx = ParseInt(match.Groups[7].Value, "--master-display", 0, 50000);
        MdWpy = ParseInt(match.Groups[8].Value, "--master-display", 0, 50000);
        if (!uint.TryParse(match.Groups[9].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var maxLuma) ||
            !uint.TryParse(match.Groups[10].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minLuma))
        {
            throw Error("--master-display の輝度値が不正です。");
        }
        MdMaxLuma = maxLuma;
        MdMinLuma = minLuma;
    }

    private void ParseMaxCll(string value)
    {
        if (value.Equals("copy", StringComparison.OrdinalIgnoreCase) || value.Equals("undef", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var parts = value.Split([',', ':']);
        if (parts.Length != 2)
        {
            throw Error("--max-cll は MaxCLL,MaxFALL の形式で指定してください（例: 1000,400）。");
        }
        HasMaxCll = true;
        MaxCll = ParseInt(parts[0].Trim(), "--max-cll", 0, 65535);
        MaxFall = ParseInt(parts[1].Trim(), "--max-cll", 0, 65535);
    }

    private void ParseTrueHdrParams(string value)
    {
        foreach (var rawPart in value.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var part = rawPart.Trim();
            var eq = part.IndexOf('=');
            if (eq <= 0 || eq >= part.Length - 1)
            {
                throw Error($"--vpp-ngx-truehdr のパラメータ「{part}」が不正です。key=value 形式で指定してください。");
            }
            var k = part[..eq].Trim().ToLowerInvariant();
            var v = part[(eq + 1)..].Trim();
            switch (k)
            {
                case "contrast":
                    TrueHdrContrast = ParseInt(v, "--vpp-ngx-truehdr contrast", 0, 200);
                    break;
                case "saturation":
                    TrueHdrSaturation = ParseInt(v, "--vpp-ngx-truehdr saturation", 0, 200);
                    break;
                case "middlegray":
                    TrueHdrMiddleGray = ParseInt(v, "--vpp-ngx-truehdr middlegray", 10, 100);
                    break;
                case "maxluminance":
                    TrueHdrMaxLuminance = ParseInt(v, "--vpp-ngx-truehdr maxluminance", 400, 2000);
                    break;
                default:
                    throw Error($"未対応の --vpp-ngx-truehdr パラメータ「{k}」です。");
            }
        }
    }

    private static int ParsePreset(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "p1" or "performance" => 1,
            "p2" => 2,
            "p3" => 3,
            "p4" or "default" => 4,
            "p5" => 5,
            "p6" => 6,
            "p7" or "quality" => 7,
            _ => throw Error($"未対応の preset「{value}」です。p1～p7 を指定してください。"),
        };
    }

    private static int ParseProfile(string value, NvencCodec codec, out int impliedDepth, out int impliedCsp)
    {
        impliedDepth = 0;
        impliedCsp = 0;
        if (value == "auto") return 0;

        if (codec == NvencCodec.H264)
        {
            return value switch
            {
                "baseline" => 1,
                "main" => 2,
                "high" => 3,
                "high444" or "high444p" => SetCsp(4, out impliedCsp),
                _ => throw Error($"H.264 で未対応の profile「{value}」です。baseline、main、high、high444 を指定してください。"),
            };
        }
        if (codec == NvencCodec.H265)
        {
            return value switch
            {
                "main" => 1,
                "main10" => SetDepth(2, out impliedDepth),
                "main444" or "rext" or "frext" => SetCsp(3, out impliedCsp),
                _ => throw Error($"HEVC で未対応の profile「{value}」です。main、main10、main444 を指定してください。"),
            };
        }
        return value switch
        {
            "main" or "0" => 1,
            _ => throw Error($"AV1 で未対応の profile「{value}」です。main を指定してください。"),
        };

        static int SetDepth(int code, out int depth) { depth = 10; return code; }
        static int SetCsp(int code, out int csp) { csp = 1; return code; }
    }

    private static int ParseLevel(string value, NvencCodec codec)
    {
        if (value == "auto")
        {
            return codec == NvencCodec.AV1 ? 24 : 0; // NV_ENC_LEVEL_AV1_AUTOSELECT / NV_ENC_LEVEL_AUTOSELECT
        }
        if (codec == NvencCodec.H264)
        {
            return value switch
            {
                "1" or "1.0" => 10,
                "1b" => 9,
                "1.1" => 11,
                "1.2" => 12,
                "1.3" => 13,
                "2" or "2.0" => 20,
                "2.1" => 21,
                "2.2" => 22,
                "3" or "3.0" => 30,
                "3.1" => 31,
                "3.2" => 32,
                "4" or "4.0" => 40,
                "4.1" => 41,
                "4.2" => 42,
                "5" or "5.0" => 50,
                "5.1" => 51,
                "5.2" => 52,
                "6" or "6.0" => 60,
                "6.1" => 61,
                "6.2" => 62,
                _ => throw Error($"H.264 で未対応の level「{value}」です。"),
            };
        }
        if (codec == NvencCodec.H265)
        {
            return value switch
            {
                "1" or "1.0" => 30,
                "2" or "2.0" => 60,
                "2.1" => 63,
                "3" or "3.0" => 90,
                "3.1" => 93,
                "4" or "4.0" => 120,
                "4.1" => 123,
                "5" or "5.0" => 150,
                "5.1" => 153,
                "5.2" => 156,
                "6" or "6.0" => 180,
                "6.1" => 183,
                "6.2" => 186,
                _ => throw Error($"HEVC で未対応の level「{value}」です。"),
            };
        }
        return value switch
        {
            "2" or "2.0" => 0,
            "2.1" => 1,
            "2.2" => 2,
            "2.3" => 3,
            "3" or "3.0" => 4,
            "3.1" => 5,
            "3.2" => 6,
            "3.3" => 7,
            "4" or "4.0" => 8,
            "4.1" => 9,
            "4.2" => 10,
            "4.3" => 11,
            "5" or "5.0" => 12,
            "5.1" => 13,
            "5.2" => 14,
            "5.3" => 15,
            "6" or "6.0" => 16,
            "6.1" => 17,
            "6.2" => 18,
            "6.3" => 19,
            "7" or "7.0" => 20,
            "7.1" => 21,
            "7.2" => 22,
            "7.3" => 23,
            _ => throw Error($"AV1 で未対応の level「{value}」です。"),
        };
    }

    private static int ParseTier(string value, NvencCodec codec)
    {
        return value switch
        {
            "main" or "0" => 0,
            "high" or "1" => 1,
            _ => throw Error($"未対応の tier「{value}」です。main または high を指定してください。"),
        };
    }

    private static int ParseColorPrimaries(string value)
    {
        var v = value.ToLowerInvariant();
        if (v is "auto" or "copy") return -1;
        if (int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= 22) return n;
        return v switch
        {
            "bt709" => 1,
            "undef" or "unknown" => 2,
            "bt470m" => 4,
            "bt470bg" => 5,
            "smpte170m" => 6,
            "smpte240m" => 7,
            "film" => 8,
            "bt2020" => 9,
            "smpte428" or "smpte428-1" => 10,
            "smpte431" => 11,
            "smpte432" => 12,
            "ebu3213" or "jedec-p22" => 22,
            _ => throw Error($"未対応の colorprim「{value}」です。"),
        };
    }

    private static int ParseTransfer(string value)
    {
        var v = value.ToLowerInvariant();
        if (v is "auto" or "copy") return -1;
        if (int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= 18) return n;
        return v switch
        {
            "bt709" => 1,
            "undef" or "unknown" => 2,
            "bt470m" => 4,
            "bt470bg" => 5,
            "smpte170m" => 6,
            "smpte240m" => 7,
            "linear" => 8,
            "log100" => 9,
            "log316" => 10,
            "iec61966-2-4" => 11,
            "bt1361e" => 12,
            "iec61966-2-1" or "srgb" => 13,
            "bt2020-10" => 14,
            "bt2020-12" => 15,
            "smpte2084" or "pq" => 16,
            "smpte428" or "smpte428-1" => 17,
            "arib-std-b67" or "hlg" => 18,
            _ => throw Error($"未対応の transfer「{value}」です。"),
        };
    }

    private static int ParseColorMatrix(string value)
    {
        var v = value.ToLowerInvariant();
        if (v is "auto" or "copy") return -1;
        if (int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= 14) return n;
        return v switch
        {
            "gbr" or "rgb" => 0,
            "bt709" => 1,
            "undef" or "unknown" => 2,
            "fcc" => 4,
            "bt470bg" => 5,
            "smpte170m" => 6,
            "smpte240m" => 7,
            "ycgco" => 8,
            "bt2020nc" or "bt2020ncl" => 9,
            "bt2020c" or "bt2020cl" => 10,
            "smpte2085" => 11,
            "chroma-derived-nc" => 12,
            "chroma-derived-c" => 13,
            "ictcp" => 14,
            _ => throw Error($"未対応の colormatrix「{value}」です。"),
        };
    }

    private static uint ParseFourCc(string value)
    {
        if (value.Length != 4 || value.Any(ch => ch < 0x20 || ch > 0x7E))
        {
            throw Error($"--video-tag は 4 文字の ASCII タグで指定してください（例: hvc1, hev1, avc1, av01）。");
        }
        return ((uint)value[0] << 24) | ((uint)value[1] << 16) | ((uint)value[2] << 8) | value[3];
    }

    private static int ParseCuSize(string value, string name)
    {
        return value.ToLowerInvariant() switch
        {
            "auto" => -1,
            "8" => 0,
            "16" => 1,
            "32" => 2,
            _ => throw Error($"{name} は 8、16、32、auto のいずれかで指定してください。"),
        };
    }

    private static int ParseAv1PartSize(string value, string name)
    {
        return value.ToLowerInvariant() switch
        {
            "auto" => 0,
            "4" => 1,
            "8" => 2,
            "16" => 3,
            "32" => 4,
            "64" => 5,
            _ => throw Error($"{name} は 4、8、16、32、64、auto のいずれかで指定してください。"),
        };
    }

    private static (int Cols, int Rows) ParseTiles(string value)
    {
        var parts = value.Split(['x', 'X', ':', ',']);
        if (parts.Length != 2)
        {
            throw Error("--tiles は ColsxRows（例: 2x2）の形式で指定してください。");
        }
        return (ParseInt(parts[0], "--tiles", 0, 64), ParseInt(parts[1], "--tiles", 0, 64));
    }

    private static (int Num, int Den) ParseRatio(string value, string name)
    {
        var parts = value.Split([':', '/']);
        if (parts.Length != 2)
        {
            throw Error($"{name} は W:H の形式で指定してください（例: 1:1）。");
        }
        return (ParseInt(parts[0], name, 1, 65535), ParseInt(parts[1], name, 1, 65535));
    }

    private static (int I, int P, int B) ParseQp(string value, string name)
    {
        var parts = value.Split(':');
        if (parts.Length == 1)
        {
            var qp = ParseInt(parts[0], name, 0, 255);
            return (qp, qp, qp);
        }
        if (parts.Length != 3)
        {
            throw Error($"{name} は QP または I:P:B の形式で指定してください。");
        }
        return (
            ParseInt(parts[0], name, 0, 255),
            ParseInt(parts[1], name, 0, 255),
            ParseInt(parts[2], name, 0, 255));
    }

    private static (int Cb, int Cr) ParseChromaQpOffset(string value)
    {
        var parts = value.Split([':', ',']);
        if (parts.Length == 1)
        {
            var v = ParseSignedInt(parts[0], "--chroma-qp-offset", -12, 12);
            return (v, v);
        }
        if (parts.Length == 2)
        {
            return (
                ParseSignedInt(parts[0], "--chroma-qp-offset", -12, 12),
                ParseSignedInt(parts[1], "--chroma-qp-offset", -12, 12));
        }
        throw Error("--chroma-qp-offset は値または cb:cr の形式で指定してください。");
    }

    private static int ParseQualityX256(string value, string name)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var q) || q < 0.0 || q > 63.0)
        {
            throw Error($"{name} は 0～63 の数値で指定してください。");
        }
        return (int)Math.Round(q * 256.0);
    }

    private static int ParseBitrateKbps(string value, string name, bool allowZero = false, int min = 100, int max = 500000)
    {
        var cleaned = value.Trim().ToLowerInvariant();
        if (cleaned.EndsWith("kbps"))
        {
            cleaned = cleaned[..^4];
        }
        else if (cleaned.EndsWith('k'))
        {
            cleaned = cleaned[..^1];
        }
        var lower = allowZero ? 0 : min;
        return ParseInt(cleaned, name, lower, max);
    }

    private static int ParseInt(string value, string name, int min, int max)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < min || number > max)
        {
            throw Error($"{name} は {min}～{max} の整数で指定してください。");
        }
        return number;
    }

    private static int ParseSignedInt(string value, string name, int min, int max)
    {
        if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) || number < min || number > max)
        {
            throw Error($"{name} は {min}～{max} の整数で指定してください。");
        }
        return number;
    }

    private static void RejectInlineValue(string name, string? inlineValue)
    {
        if (inlineValue is not null)
        {
            throw Error($"{name} に値は指定できません。");
        }
    }

    private static List<string> Tokenize(string commandLine)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';
        for (var i = 0; i < commandLine.Length; i++)
        {
            var ch = commandLine[i];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                }
                else if (ch == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] == quote)
                {
                    current.Append(commandLine[++i]);
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch is '\'' or '"')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }
        if (quote != '\0')
        {
            throw Error("引用符が閉じられていません。");
        }
        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }
        return tokens;
    }

    private static FormatException Error(string message) => new($"NVEncC コマンドライン指定: {message}");
}
