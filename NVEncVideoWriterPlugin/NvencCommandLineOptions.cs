using System.Globalization;
using System.Text;

namespace NVEncVideoWriterPlugin;

/// <summary>
/// Parses the encoder-related subset of NVEncC command line options.
/// File, input, output, audio and VPP options intentionally are not accepted because
/// YMM4 supplies frames/audio and this plug-in owns the MP4 output path.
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
    public int QpI { get; private set; } = 20;
    public int QpP { get; private set; } = 20;
    public int QpB { get; private set; } = 20;
    public int GopLength { get; private set; } = -1;
    public int LookaheadDepth { get; private set; }
    public int SpatialAq { get; private set; } = -1;
    public int TemporalAq { get; private set; } = -1;
    public int AqStrength { get; private set; } = -1;
    public int MultiPass { get; private set; }

    private readonly HashSet<string> _specified = new(StringComparer.OrdinalIgnoreCase);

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
            ? Math.Clamp((int)(bitrateKbps * 1.2), 100, 300000)
            : bitrateKbps;
    }

    public static NvencCommandLineOptions Parse(string commandLine, NvencSettings settings, int bitrateKbps)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var result = new NvencCommandLineOptions(settings, bitrateKbps);
        var tokens = Tokenize(commandLine);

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

            string Value()
            {
                if (inlineValue is not null)
                {
                    if (inlineValue.Length == 0)
                    {
                        throw Error($"{name} の値が空です。");
                    }
                    return inlineValue;
                }
                if (++i >= tokens.Count || tokens[i].StartsWith('-'))
                {
                    throw Error($"{name} の値がありません。");
                }
                return tokens[i];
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
                    break;
                case "--cbr":
                    result.SetRateControl(name, 2, ParseInt(Value(), name, 100, 300000));
                    break;
                case "--vbr":
                    result.SetRateControl(name, 1, ParseInt(Value(), name, 100, 300000));
                    break;
                case "--cbrhq":
                    result.SetRateControl(name, 2, ParseInt(Value(), name, 100, 300000));
                    Once("multipass");
                    result.MultiPass = 2;
                    break;
                case "--vbrhq":
                    result.SetRateControl(name, 1, ParseInt(Value(), name, 100, 300000));
                    Once("multipass");
                    result.MultiPass = 2;
                    break;
                case "--cqp":
                    Once("rate-control");
                    result.RateControl = 0;
                    (result.QpI, result.QpP, result.QpB) = ParseQp(Value());
                    break;
                case "--max-bitrate":
                    Once("max-bitrate");
                    result.MaxBitrateKbps = ParseInt(Value(), name, 100, 300000);
                    break;
                case "--vbv-bufsize":
                    Once("vbv-bufsize");
                    result.VbvBufferSizeKbps = ParseInt(Value(), name, 0, 300000);
                    break;
                case "--gop-len":
                    Once("gop-len");
                    result.GopLength = ParseInt(Value(), name, 1, 1_000_000);
                    break;
                case "--bframes":
                    throw Error("--bframes は現在の MP4 出力では安全に扱えないため未対応です。");
                case "--lookahead":
                    Once("lookahead");
                    result.LookaheadDepth = ParseInt(Value(), name, 0, 31);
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
                default:
                    throw Error($"未対応のオプション「{name}」です。入力・出力・音声・VPP オプションは指定できません。");
            }
        }

        if (result.RateControl == 1 && result.MaxBitrateKbps < result.BitrateKbps)
        {
            throw Error("--max-bitrate は --vbr の値以上にしてください。");
        }
        if (result.RateControl != 1 && result._specified.Contains("max-bitrate"))
        {
            throw Error("--max-bitrate は --vbr と一緒に指定してください。");
        }
        if (result.RateControl == 0 && result.VbvBufferSizeKbps > 0)
        {
            throw Error("--vbv-bufsize は --cbr または --vbr と一緒に指定してください。");
        }
        if (result.Tuning == 5 && result.Codec == NvencCodec.H264)
        {
            throw Error("--tune uhq は HEVC または AV1 で指定してください。");
        }
        var maxQp = result.Codec == NvencCodec.AV1 ? 255 : 51;
        if (result.RateControl == 0 && (result.QpI > maxQp || result.QpP > maxQp || result.QpB > maxQp))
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
            MaxBitrateKbps = mode == 1 ? Math.Clamp((int)(bitrate * 1.2), bitrate, 300000) : bitrate;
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

    private static (int I, int P, int B) ParseQp(string value)
    {
        var parts = value.Split(':');
        if (parts.Length == 1)
        {
            var qp = ParseInt(parts[0], "--cqp", 0, 255);
            return (qp, qp, qp);
        }
        if (parts.Length != 3)
        {
            throw Error("--cqp は QP または I:P:B の形式で指定してください。");
        }
        return (
            ParseInt(parts[0], "--cqp", 0, 255),
            ParseInt(parts[1], "--cqp", 0, 255),
            ParseInt(parts[2], "--cqp", 0, 255));
    }

    private static int ParseInt(string value, string name, int min, int max)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < min || number > max)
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
