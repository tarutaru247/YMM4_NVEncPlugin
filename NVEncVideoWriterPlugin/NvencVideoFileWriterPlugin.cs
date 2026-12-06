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

        var innerWriter = new NvencVideoFileWriter(path, videoInfo, snapshot);

        if (!snapshot.EnableParallelRender || videoInfo.Hz <= 0 || !ParallelRenderPlanner.HasEvenDimensions(videoInfo))
        {
            return innerWriter;
        }

        if (!YmmInternals.IsAvailable())
        {
            Log.Default.Write("[NVEncPlugin] 並列描画用の内部 API が利用できないため、通常方式で出力します。");
            return innerWriter;
        }

        try
        {
            if (!YmmInternals.TryLocateScene(videoInfo, out var scene, out var fromCommandLine, out var locateReason) || scene is null)
            {
                Log.Default.Write($"[NVEncPlugin] 対象シーンを取得できないため通常方式で出力します: {locateReason}");
                return innerWriter;
            }

            var (rangeStart, rangeEnd) = ResolveEncodeRange(scene, fromCommandLine);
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
                $"[NVEncPlugin] 高速モード（並列描画）開始: {scene.Width}x{scene.Height} {scene.FPS}fps frames={rangeStart}..{rangeEnd} workers={plan.Workers} window={plan.WindowSize} chunks={plan.Chunks.Count} staticSkip={(snapshot.EnableStaticFrameSkip ? "on" : "off")} itemCache={(snapshot.EnableItemRenderCache ? "on" : "off")}"
                + (plan.PluginLaneNames.Length > 0 ? $" pluginLane=[{string.Join(", ", plan.PluginLaneNames)}]" : string.Empty));
            return parallelWriter;
        }
        catch (Exception ex)
        {
            Log.Default.Write($"[NVEncPlugin] 並列描画の初期化に失敗したため通常方式へフォールバックします: {ex.Message}");
            return innerWriter;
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
