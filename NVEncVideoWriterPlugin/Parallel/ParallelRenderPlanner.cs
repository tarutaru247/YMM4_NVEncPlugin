using System.Numerics;
using System.Reflection;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Brush;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace NVEncVideoWriterPlugin.Parallel;

internal static class ParallelRenderPlanner
{
    internal sealed record Plan(
        int Start,
        int End,
        int Workers,
        int WindowSize,
        IReadOnlyList<(int Start, int End)> Chunks,
        bool[] PluginLaneFlags,
        string[] PluginLaneNames,
        string? SkipReason = null);

    private const int MinParallelFrames = 30;
    private const int MinGpuSlotsPerWorker = 4;
    private const int MaxGpuRingSlots = 64;
    private const int GpuSaturatedEffectThreshold = 24;

    public static bool HasEvenDimensions(VideoInfo videoInfo)
        => videoInfo is { Width: > 0, Height: > 0 } && (videoInfo.Width & 1) == 0 && (videoInfo.Height & 1) == 0;

    public static Plan CreatePlan(Scene scene, int start, int end, bool enableStaticFrameSkip)
    {
        var frameCount = end - start;
        if (frameCount < MinParallelFrames)
        {
            return new Plan(start, end, 1, 1, [(start, end)], [false], [], "short_range");
        }

        if (!HasEvenDimensions(scene.Timeline.VideoInfo))
        {
            return new Plan(start, end, 1, 1, [(start, end)], [false], [], "odd_dimensions");
        }

        var (hasVideoItems, videoBoundaries, maxConcurrentEffects) = AnalyzeTimeline(scene.Timeline, start, end);
        if (maxConcurrentEffects >= GpuSaturatedEffectThreshold)
        {
            return new Plan(start, end, 1, 1, [(start, end)], [false], [], "gpu_saturated_effects");
        }

        // Video-only timelines with very light effects don't benefit from multi-worker D3D11 video decoding,
        // unless static frame skip can still accelerate non-video segments.
        if (hasVideoItems && maxConcurrentEffects < 2 && !enableStaticFrameSkip)
        {
            return new Plan(start, end, 1, 1, [(start, end)], [false], [], "video_light_effects");
        }

        var cpuLimit = Math.Min(4, Math.Min(frameCount, Math.Max(1, Environment.ProcessorCount / 2)));
        if (cpuLimit < 2)
        {
            return new Plan(start, end, 1, 1, [(start, end)], [false], [], "cpu_cores");
        }

        var availableVram = QueryAvailableVramBytes();
        var frameBytes = (ulong)scene.Width * (ulong)scene.Height * 4UL;
        var workerReserveBytes = Math.Max(128UL * 1024 * 1024, frameBytes * 8UL);
        var vramWorkers = availableVram > workerReserveBytes
            ? (int)Math.Clamp(availableVram / 2UL / workerReserveBytes, 1UL, (ulong)cpuLimit)
            : 1;
        if (vramWorkers < 2)
        {
            return new Plan(start, end, 1, 1, [(start, end)], [false], [], "vram");
        }

        var gpuRingBudget = availableVram / 5UL;
        var maxGpuWindow = frameBytes > 0
            ? (int)Math.Min(MaxGpuRingSlots, gpuRingBudget / frameBytes)
            : 0;

        var workers = vramWorkers;
        int windowSize;
        int chunkFrames;

        if (hasVideoItems)
        {
            if (maxConcurrentEffects < 2)
            {
                // Light video timeline: use 1 worker with GPU ring only if static skip might help; otherwise fall back.
                return new Plan(start, end, 1, 1, [(start, end)], [false], [], "video_light_effects");
            }

            if (maxGpuWindow < workers * MinGpuSlotsPerWorker)
            {
                return new Plan(start, end, 1, 1, [(start, end)], [false], [], "vram_ring");
            }

            windowSize = Math.Min(frameCount, maxGpuWindow);
            chunkFrames = Math.Max(16, windowSize / workers);
        }
        else
        {
            if (maxGpuWindow < workers * MinGpuSlotsPerWorker)
            {
                return new Plan(start, end, 1, 1, [(start, end)], [false], [], "vram_ring");
            }

            // Keep chunk size <= windowSize / workers so all workers run concurrently without waiting on the sliding window.
            var maxChunk = Math.Clamp(maxGpuWindow / workers, MinGpuSlotsPerWorker, 30);
            windowSize = Math.Min(frameCount, Math.Max(workers * MinGpuSlotsPerWorker, Math.Min(maxGpuWindow, workers * maxChunk)));
            chunkFrames = Math.Clamp(windowSize / workers, MinGpuSlotsPerWorker, maxChunk);
        }

        var chunks = CreateChunks(start, end, chunkFrames, videoBoundaries);
        workers = Math.Min(workers, chunks.Count);
        if (workers < 2)
        {
            return new Plan(start, end, 1, 1, [(start, end)], [false], [], "few_chunks");
        }

        var (laneFlags, lanePlugins) = FindPluginLaneRanges(scene, chunks);
        return new Plan(start, end, workers, windowSize, chunks, laneFlags, lanePlugins);
    }

    internal sealed record MultiSessionPlan(
        int Start,
        int End,
        int SessionCount,
        IReadOnlyList<(int Start, int End)> Chunks,
        IReadOnlyList<(int StartChunk, int EndChunk)> ChunkBatches,
        bool[] BatchPluginLaneFlags,
        string[] PluginLaneNames,
        string? SkipReason = null);

    public static MultiSessionPlan CreateMultiSessionPlan(Scene scene, int start, int end)
    {
        var frameCount = end - start;
        if (frameCount < 120)
        {
            return new MultiSessionPlan(start, end, 1, [(start, end)], [(0, 1)], [false], [], "short_range");
        }

        if (!HasEvenDimensions(scene.Timeline.VideoInfo))
        {
            return new MultiSessionPlan(start, end, 1, [(start, end)], [(0, 1)], [false], [], "odd_dimensions");
        }

        var (hasVideoItems, videoBoundaries, maxConcurrentEffects) = AnalyzeTimeline(scene.Timeline, start, end);
        if (maxConcurrentEffects >= GpuSaturatedEffectThreshold)
        {
            return new MultiSessionPlan(start, end, 1, [(start, end)], [(0, 1)], [false], [], "gpu_saturated_effects");
        }

        var maxGop = Math.Clamp(scene.FPS * 2, 30, 120);
        // Scale up to 8 sessions so Dual/Triple/Quad NVENC GPUs are fully saturated.
        var cpuCap = Math.Clamp(Environment.ProcessorCount / 3, 2, 8);
        var lengthCap = frameCount >= 1200 ? cpuCap : Math.Min(4, cpuCap);
        var availableVram = QueryAvailableVramBytes();
        const ulong bytesPerSession = 220UL * 1024 * 1024;
        var vramCap = availableVram > bytesPerSession * 2
            ? (int)Math.Clamp(availableVram / 3UL / bytesPerSession, 1UL, (ulong)lengthCap)
            : 1;
        var sessionCount = Math.Min(lengthCap, vramCap);
        if (sessionCount < 2)
        {
            return new MultiSessionPlan(start, end, 1, [(start, end)], [(0, 1)], [false], [], "vram_or_cpu");
        }

        var chunkFrames = frameCount >= sessionCount * maxGop
            ? maxGop
            : Math.Clamp(frameCount / (sessionCount * 2), 30, maxGop);
        var chunks = CreateFixedChunks(start, end, chunkFrames, videoBoundaries);
        sessionCount = Math.Min(sessionCount, chunks.Count);
        if (sessionCount < 2)
        {
            return new MultiSessionPlan(start, end, 1, chunks, [(0, chunks.Count)], [false], [], "few_chunks");
        }

        // For pure video without effects on short ranges, still allow multi-session when long enough (>= 600 frames)
        // because multi-NVENC accelerates encoding itself beyond single-session throughput.
        if (hasVideoItems && maxConcurrentEffects == 0 && frameCount < 600)
        {
            return new MultiSessionPlan(start, end, 1, chunks, [(0, chunks.Count)], [false], [], "short_video_only");
        }

        var batches = CreateChunkBatches(chunks, videoBoundaries, sessionCount);
        sessionCount = Math.Min(sessionCount, batches.Count);
        if (sessionCount < 2)
        {
            return new MultiSessionPlan(start, end, 1, chunks, [(0, chunks.Count)], [false], [], "few_batches");
        }

        var batchRanges = new List<(int Start, int End)>(batches.Count);
        foreach (var (firstChunk, endChunk) in batches)
        {
            batchRanges.Add((chunks[firstChunk].Start, chunks[endChunk - 1].End));
        }

        var (laneFlags, lanePlugins) = FindPluginLaneRanges(scene, batchRanges);
        return new MultiSessionPlan(start, end, sessionCount, chunks, batches, laneFlags, lanePlugins);
    }

    private static List<(int Start, int End)> CreateFixedChunks(int start, int end, int chunkFrames, IReadOnlyList<int> boundaries)
    {
        var segments = new List<(int Start, int End)>();
        var cursor = start;
        foreach (var boundary in boundaries)
        {
            if (boundary <= cursor || boundary >= end)
            {
                continue;
            }

            segments.Add((cursor, boundary));
            cursor = boundary;
        }

        if (cursor < end)
        {
            segments.Add((cursor, end));
        }

        var chunks = new List<(int Start, int End)>();
        foreach (var (segStart, segEnd) in segments)
        {
            for (var from = segStart; from < segEnd; from += chunkFrames)
            {
                var to = Math.Min(segEnd, from + chunkFrames);
                chunks.Add((from, to));
            }
        }

        return chunks;
    }

    private static List<(int StartChunk, int EndChunk)> CreateChunkBatches(
        IReadOnlyList<(int Start, int End)> chunks,
        IReadOnlyList<int> videoBoundaries,
        int workerCount)
    {
        if (chunks.Count == 0)
        {
            return [];
        }

        if (workerCount <= 1 || chunks.Count <= workerCount)
        {
            var single = new List<(int StartChunk, int EndChunk)>(chunks.Count);
            for (var i = 0; i < chunks.Count; i++)
            {
                single.Add((i, i + 1));
            }
            return single;
        }

        var boundarySet = videoBoundaries.Count > 0 ? new HashSet<int>(videoBoundaries) : null;
        var maxBatchChunks = Math.Clamp(chunks.Count / Math.Max(2, workerCount * 2), 4, 12);
        var batches = new List<(int StartChunk, int EndChunk)>();
        var segStart = 0;
        for (var i = 1; i <= chunks.Count; i++)
        {
            var isSegmentEnd = i == chunks.Count
                || chunks[i].Start != chunks[i - 1].End
                || (boundarySet is not null && boundarySet.Contains(chunks[i].Start));
            if (!isSegmentEnd)
            {
                continue;
            }

            var segLen = i - segStart;
            if (segLen <= maxBatchChunks)
            {
                batches.Add((segStart, i));
            }
            else
            {
                var subCount = (segLen + maxBatchChunks - 1) / maxBatchChunks;
                var baseSize = segLen / subCount;
                var rem = segLen % subCount;
                var cursor = segStart;
                for (var s = 0; s < subCount; s++)
                {
                    var len = baseSize + (s < rem ? 1 : 0);
                    batches.Add((cursor, cursor + len));
                    cursor += len;
                }
            }

            segStart = i;
        }

        return batches;
    }

    public static void Draw(ID2D1DeviceContext device, ID2D1Bitmap1 target, ITimelineSource source, Vector2 origin)
    {
        device.Target = target;
        try
        {
            device.BeginDraw();
            try
            {
                device.Clear(new Color4(0, 0, 0, 0));
                device.DrawImage(source.Output, origin);
            }
            finally
            {
                device.EndDraw().CheckError();
            }
        }
        finally
        {
            device.Target = null;
        }
    }

    private static List<(int Start, int End)> CreateChunks(int start, int end, int chunkFrames, IReadOnlyList<int> boundaries)
    {
        var segments = new List<(int Start, int End)>();
        var cursor = start;
        foreach (var boundary in boundaries)
        {
            if (boundary <= cursor || boundary >= end)
            {
                continue;
            }

            segments.Add((cursor, boundary));
            cursor = boundary;
        }

        if (cursor < end)
        {
            segments.Add((cursor, end));
        }

        var chunks = new List<(int Start, int End)>();
        foreach (var (segStart, segEnd) in segments)
        {
            var length = segEnd - segStart;
            var count = Math.Max(1, (length + chunkFrames - 1) / chunkFrames);
            var baseSize = length / count;
            var remainder = length % count;
            var from = segStart;
            for (var i = 0; i < count; i++)
            {
                var size = baseSize + (i < remainder ? 1 : 0);
                chunks.Add((from, from + size));
                from += size;
            }
        }

        return chunks;
    }

    private static ulong QueryAvailableVramBytes()
    {
        using var devices = new GraphicsDevices();
        using var adapter = devices.DXGI.Adapter.QueryInterfaceOrNull<IDXGIAdapter3>();
        if (adapter is null)
        {
            return 0;
        }

        var memory = adapter.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
        return memory.Budget > memory.CurrentUsage ? memory.Budget - memory.CurrentUsage : 0;
    }

    private static (bool HasVideoItems, int[] VideoBoundaries, int MaxConcurrentEffects) AnalyzeTimeline(Timeline timeline, int start, int end)
    {
        var hasVideo = false;
        var boundaries = new SortedSet<int>();
        var effectDeltas = new SortedDictionary<int, int>();

        foreach (var item in timeline.Items)
        {
            if (item.IsHidden || (item.Layer >= 0 && !timeline.LayerSettings.IsVisibles[item.Layer]))
            {
                continue;
            }

            var itemStart = Math.Max(start, item.Frame);
            var itemEnd = Math.Min(end, item.Frame + Math.Max(1, item.Length));
            if (itemEnd <= itemStart)
            {
                continue;
            }

            if (item is not IVideoItem videoItem)
            {
                continue;
            }

            var effectCount = videoItem.VideoEffects.Count(x => x.IsEnabled);
            if (effectCount > 0)
            {
                effectDeltas[itemStart] = effectDeltas.GetValueOrDefault(itemStart) + effectCount;
                effectDeltas[itemEnd] = effectDeltas.GetValueOrDefault(itemEnd) - effectCount;
            }

            if (videoItem is not VideoItem)
            {
                continue;
            }

            hasVideo = true;
            if (itemStart > start && itemStart < end)
            {
                boundaries.Add(itemStart);
            }

            if (itemEnd > start && itemEnd < end)
            {
                boundaries.Add(itemEnd);
            }
        }

        var current = 0;
        var maxConcurrent = 0;
        foreach (var delta in effectDeltas.Values)
        {
            current += delta;
            if (current > maxConcurrent)
            {
                maxConcurrent = current;
            }
        }

        return (hasVideo, [.. boundaries], maxConcurrent);
    }

    private static (bool[] LaneFlags, string[] LanePlugins) FindPluginLaneRanges(Scene scene, IReadOnlyList<(int Start, int End)> ranges)
    {
        var flags = new bool[ranges.Count];
        var lanePlugins = new SortedSet<string>(StringComparer.Ordinal);
        var timeline = scene.Timeline;

        foreach (var item in timeline.Items)
        {
            if (item.IsHidden || (item.Layer >= 0 && !timeline.LayerSettings.IsVisibles[item.Layer]))
            {
                continue;
            }

            var external = new HashSet<string>(StringComparer.Ordinal);
            CollectExternalAssemblies(item, external);
            if (external.Count == 0)
            {
                continue;
            }

            var itemStart = item.Frame;
            var itemEnd = item.Frame + Math.Max(1, item.Length);
            var overlaps = false;
            for (var i = 0; i < ranges.Count; i++)
            {
                if (itemEnd <= ranges[i].Start || itemStart >= ranges[i].End)
                {
                    continue;
                }

                flags[i] = true;
                overlaps = true;
            }

            if (overlaps)
            {
                lanePlugins.UnionWith(external);
            }
        }

        return (flags, [.. lanePlugins]);
    }

    private static void CollectExternalAssemblies(IItem item, HashSet<string> names)
    {
        AddIfExternal(item, names);
        switch (item)
        {
            case ShapeItem shape:
                AddIfExternal(shape.ShapeParameter, names);
                if (shape.ShapeParameter is Animatable shapeAnim)
                {
                    CollectExternalBrushes(shapeAnim, names);
                }
                break;

            case EffectItem effectItem:
                AddIfExternal(effectItem.ShapeParameter, names);
                if (effectItem.ShapeParameter is Animatable effectShapeAnim)
                {
                    CollectExternalBrushes(effectShapeAnim, names);
                }
                break;

            case TachieItem tachie:
                AddIfExternal(tachie.TachieItemParameter, names);
                AddIfExternal(tachie.Character?.TachieCharacterParameter, names);
                break;

            case TachieFaceItem face:
                AddIfExternal(face.TachieFaceParameter, names);
                CollectExternalEffects(face.TachieFaceEffects, names);
                break;

            case SceneItem:
                // Child scenes can contain arbitrary items/plugins/effects not visible on the parent timeline.
                names.Add("SceneItem");
                break;

            case VoiceItem voice:
                AddIfExternal(voice.TachieFaceParameter, names);
                CollectExternalEffects(voice.JimakuVideoEffects, names);
                CollectExternalEffects(voice.TachieFaceEffects, names);
                break;
        }

        if (item is IVideoItem videoItem)
        {
            CollectExternalEffects(videoItem.VideoEffects, names);
        }
    }

    private static void CollectExternalEffects(IEnumerable<IVideoEffect> effects, HashSet<string> names)
    {
        foreach (var effect in effects)
        {
            if (!effect.IsEnabled)
            {
                continue;
            }

            AddIfExternal(effect, names);
            if (effect is Animatable animatable)
            {
                CollectExternalBrushes(animatable, names);
            }
        }
    }

    private static void CollectExternalBrushes(Animatable animatable, HashSet<string> names)
    {
        foreach (var child in YmmInternals.GetAnimatables(animatable))
        {
            switch (child)
            {
                case Brush brush:
                    AddIfExternal(brush.Parameter, names);
                    break;
                case IBrushParameter brushParam:
                    AddIfExternal(brushParam, names);
                    break;
                case Animatable nested:
                    CollectExternalBrushes(nested, names);
                    break;
            }
        }
    }

    private static void AddIfExternal(object? value, HashSet<string> names)
    {
        if (value is null)
        {
            return;
        }

        var assembly = value.GetType().Assembly;
        if (!IsBuiltInAssembly(assembly))
        {
            names.Add(assembly.GetName().Name ?? "unknown");
        }
    }

    private static bool IsBuiltInAssembly(Assembly assembly)
    {
        var name = assembly.GetName().Name;
        return name is not null
            && (name.Equals("YukkuriMovieMaker", StringComparison.Ordinal)
                || name.StartsWith("YukkuriMovieMaker.", StringComparison.Ordinal));
    }
}

internal sealed class PluginLaneDispatcher
{
    private readonly bool[] _laneFlags;
    private readonly bool[] _taken;
    private readonly object _lock = new();
    private int _nextRegular;
    private int _nextLane;

    public object SourceLock { get; } = new();

    public PluginLaneDispatcher(bool[] laneFlags)
    {
        _laneFlags = laneFlags;
        _taken = new bool[laneFlags.Length];
    }

    public bool TryTake(bool isPluginWorker, out int index)
    {
        lock (_lock)
        {
            if (isPluginWorker)
            {
                while (_nextLane < _laneFlags.Length)
                {
                    var candidate = _nextLane++;
                    if (_laneFlags[candidate] && !_taken[candidate])
                    {
                        _taken[candidate] = true;
                        index = candidate;
                        return true;
                    }
                }
            }

            while (_nextRegular < _laneFlags.Length)
            {
                var candidate = _nextRegular++;
                if (!_laneFlags[candidate] && !_taken[candidate])
                {
                    _taken[candidate] = true;
                    index = candidate;
                    return true;
                }
            }
        }

        index = -1;
        return false;
    }
}
