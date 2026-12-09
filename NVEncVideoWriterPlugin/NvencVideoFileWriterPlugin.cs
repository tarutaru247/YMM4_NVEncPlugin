using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Plugin.Update;
using YukkuriMovieMaker.VideoFileWriter;
using NVEncVideoWriterPlugin.Parallel;

namespace NVEncVideoWriterPlugin;

public sealed class NvencVideoFileWriterPlugin : IVideoFileWriterPlugin
{
    private readonly PluginDetailsAttribute _details = new()
    {
        AuthorName = "NVEncC GUI Plugin",
        ContentId = "NVEncVideoFileWriterPlugin",
    };

    public string Name => "NVENC プラグイン出力";

    public PluginDetailsAttribute Details => _details;

    public IPluginUpdater? Updater => null;

    public VideoFileWriterOutputPath OutputPathMode => VideoFileWriterOutputPath.File;

    public IVideoFileWriter CreateVideoFileWriter(string path, VideoInfo videoInfo)
    {
        var snapshot = NvencPluginSettings.Default.CreateSnapshot();

        if (!snapshot.EnableParallelRender || videoInfo.Hz <= 0 || !ParallelRenderPlanner.HasEvenDimensions(videoInfo))
        {
            return new NvencVideoFileWriter(path, videoInfo, snapshot);
        }

        try
        {
            if (!YmmInternals.IsAvailable())
            {
                Log.Default.Write("[NVEncPlugin] 並列描画用の内部 API が利用できないため、通常方式で出力します。");
                return new NvencVideoFileWriter(path, videoInfo, snapshot);
            }

            if (!YmmInternals.TryLocateScene(videoInfo, out var scene, out var fromCommandLine, out var locateReason) || scene is null)
            {
                Log.Default.Write($"[NVEncPlugin] 対象シーンを取得できないため通常方式で出力します: {locateReason}");
                return new NvencVideoFileWriter(path, videoInfo, snapshot);
            }

            var (rangeStart, rangeEnd) = ResolveEncodeRange(scene, fromCommandLine);

            // 1) Prefer multi-session parallel NVENC (saturates Dual/Triple/Quad NVENC GPUs with zero GPU-to-GPU copy).
            if (CanUseMultiSession(snapshot, videoInfo))
            {
                var multiPlan = ParallelRenderPlanner.CreateMultiSessionPlan(scene, rangeStart, rangeEnd);
                if (multiPlan.SessionCount >= 2)
                {
                    try
                    {
                        var multiWriter = new MultiSessionNvencVideoFileWriter(path, videoInfo, snapshot, scene, multiPlan);
                        Log.Default.Write(
                            $"[NVEncPlugin] マルチセッション並列 NVENC 開始: {scene.Width}x{scene.Height} {scene.FPS}fps frames={rangeStart}..{rangeEnd} sessions={multiWriter.ActiveSessionCount}/{multiPlan.SessionCount} chunks={multiPlan.Chunks.Count} batches={multiPlan.ChunkBatches.Count} staticSkip={(snapshot.EnableStaticFrameSkip ? "on" : "off")} itemCache={(snapshot.EnableItemRenderCache ? "on" : "off")}"
                            + (multiPlan.PluginLaneNames.Length > 0 ? $" pluginLane=[{string.Join(", ", multiPlan.PluginLaneNames)}]" : string.Empty));
                        return multiWriter;
                    }
                    catch (Exception ex)
                    {
                        Log.Default.Write($"[NVEncPlugin] マルチセッション NVENC の初期化に失敗したため単一セッション並列描画へフォールバックします: {ex.Message}");
                    }
                }
            }

            // 2) Fallback to single-session NVENC with parallel rendering.
            var innerWriter = new NvencVideoFileWriter(path, videoInfo, snapshot);
            var plan = ParallelRenderPlanner.CreatePlan(scene, rangeStart, rangeEnd, snapshot.EnableStaticFrameSkip);
            if (plan.Workers < 2)
            {
                Log.Default.Write($"[NVEncPlugin] 並列描画の対象外（{plan.SkipReason ?? "single_worker"}）のため通常方式で出力します。");
                return innerWriter;
            }

            var parallelWriter = new ParallelNvencVideoFileWriter(
                innerWriter,
                scene,
                plan,
                snapshot.EnableStaticFrameSkip,
                snapshot.EnableItemRenderCache);
            Log.Default.Write(
                $"[NVEncPlugin] 高速モード（単一セッション並列描画）開始: {scene.Width}x{scene.Height} {scene.FPS}fps frames={rangeStart}..{rangeEnd} workers={plan.Workers} window={plan.WindowSize} chunks={plan.Chunks.Count} staticSkip={(snapshot.EnableStaticFrameSkip ? "on" : "off")} itemCache={(snapshot.EnableItemRenderCache ? "on" : "off")}"
                + (plan.PluginLaneNames.Length > 0 ? $" pluginLane=[{string.Join(", ", plan.PluginLaneNames)}]" : string.Empty));
            return parallelWriter;
        }
        catch (Exception ex)
        {
            Log.Default.Write($"[NVEncPlugin] 並列描画の初期化に失敗したため通常方式へフォールバックします: {ex.Message}");
            return new NvencVideoFileWriter(path, videoInfo, snapshot);
        }
    }

    private static bool CanUseMultiSession(NvencSettings settings, VideoInfo videoInfo)
    {
        if (!settings.UseCommandLine)
        {
            return true;
        }

        try
        {
            var bitrate = settings.RateControl == NvencRateControl.YouTubeRecommended ? 12000 : Math.Clamp(settings.BitrateKbps, 100, 200000);
            var parsed = NvencCommandLineOptions.Parse(settings.CommandLine, settings, bitrate);
            // Multi-session chunk flush assumes no multi-frame lookahead or B-frame reorder delay across chunk boundaries.
            return parsed.LookaheadDepth <= 0 && parsed.BFrames <= 0;
        }
        catch
        {
            // Let standard path surface command-line validation errors cleanly.
            return false;
        }
    }

    public string GetFileExtention()
    {
        return ".mp4";
    }

    public System.Windows.UIElement GetVideoConfigView(string projectName, VideoInfo videoInfo, int length)
    {
        return new NvencConfigView(NvencPluginSettings.Default);
    }

    public bool NeedDownloadResources()
    {
        return false;
    }

    public Task DownloadResources(ProgressMessage progress, CancellationToken token)
    {
        return Task.CompletedTask;
    }

    private static (int Start, int End) ResolveEncodeRange(Scene scene, bool fromCommandLine)
    {
        var length = scene.Timeline.Length;
        if (length <= 0)
        {
            return (0, 0);
        }

        if (fromCommandLine)
        {
            return (0, length);
        }

        var settings = SettingsBase<VideoFileWriterSettings>.Default;
        var start = Math.Max(0, Math.Min(Math.Min(settings.EncodeFrom, settings.EncodeTo), length - 1));
        var end = Math.Min(length, Math.Max(settings.EncodeFrom, settings.EncodeTo));
        return end > start ? (start, end) : (start, start);
    }
}
