using System.Diagnostics;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace NVEncVideoWriterPlugin.Parallel;

internal sealed class ParallelNvencVideoFileWriter : IVideoFileWriter
{
    private sealed class GpuRingSlot : IDisposable
    {
        public ID3D11Texture2D SharedTexture { get; }
        public nint SharedHandle { get; }
        public IDXGIKeyedMutex OutputMutex { get; }

        public GpuRingSlot(GraphicsDevices outputDevices, int width, int height)
        {
            var desc = new Texture2DDescription
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.SharedKeyedMutex
            };

            ID3D11Texture2D? sharedTexture = null;
            IDXGIKeyedMutex? outputMutex = null;
            try
            {
                sharedTexture = outputDevices.D3D.Device.CreateTexture2D(desc);
                using var resource = sharedTexture.QueryInterface<IDXGIResource>();
                var sharedHandle = resource.SharedHandle;
                outputMutex = sharedTexture.QueryInterface<IDXGIKeyedMutex>();

                SharedTexture = sharedTexture;
                SharedHandle = sharedHandle;
                OutputMutex = outputMutex;
            }
            catch
            {
                outputMutex?.Dispose();
                sharedTexture?.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            OutputMutex.Dispose();
            SharedTexture.Dispose();
        }
    }

    private const int MaxAudioLeadFrames = 30;

    private readonly NvencVideoFileWriter _innerWriter;
    private readonly Scene _scene;
    private readonly ParallelRenderPlanner.Plan _plan;
    private readonly PluginLaneDispatcher _lanes;
    private readonly StaticFrameDetector? _staticFrameDetector;
    private readonly bool _enableItemRenderCache;
    private readonly int _width;
    private readonly int _height;
    private readonly int _totalFrames;
    private readonly Vector2 _origin;
    private readonly GraphicsDevices _outputDevices;
    private readonly GpuRingSlot[] _gpuSlots;
    private readonly int[] _slotFrames;
    private readonly bool[] _slotDuplicate;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task[] _workerTasks;
    private readonly Task _encodeTask;
    private int _activeWorkers;
    private int _nextOutputFrame;
    private int _audioFramesReceived;
    private bool _aborted;
    private bool _fallbackSequential;
    private Exception? _workerError;
    private Exception? _encodeError;
    private IGraphicsDevicesAndContext? _fallbackContext;
    private ITimelineSource? _fallbackSource;
    private ID2D1Bitmap1? _fallbackTarget;
    private IDXGISurface? _fallbackSurface;
    private ID3D11Texture2D? _fallbackTexture;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private long _skippedFrames;
    private long _cacheHits;
    private long _cacheBakes;
    private bool _disposed;

    public VideoFileWriterSupportedStreams SupportedStreams => VideoFileWriterSupportedStreams.Audio;

    public ParallelNvencVideoFileWriter(
        NvencVideoFileWriter innerWriter,
        Scene scene,
        ParallelRenderPlanner.Plan plan,
        bool enableStaticFrameSkip,
        bool enableItemRenderCache)
    {
        _innerWriter = innerWriter;
        _scene = scene;
        _plan = plan;
        _lanes = new PluginLaneDispatcher(plan.PluginLaneFlags);
        _staticFrameDetector = enableStaticFrameSkip ? new StaticFrameDetector(scene) : null;
        _enableItemRenderCache = enableItemRenderCache;
        _width = scene.Width;
        _height = scene.Height;
        _totalFrames = plan.End - plan.Start;
        _origin = new Vector2(_width / 2f, _height / 2f);
        _nextOutputFrame = plan.Start;

        _slotFrames = new int[plan.WindowSize];
        _slotDuplicate = new bool[plan.WindowSize];
        Array.Fill(_slotFrames, -1);

        _outputDevices = new GraphicsDevices();
        try
        {
            _gpuSlots = CreateGpuSlots(_outputDevices, plan.WindowSize, _width, _height);
            _activeWorkers = plan.Workers;
            _workerTasks = new Task[plan.Workers];
            for (var i = 0; i < plan.Workers; i++)
            {
                var workerIndex = i;
                _workerTasks[i] = Task.Factory.StartNew(
                    () => RunWorker(workerIndex),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }

            _encodeTask = Task.Factory.StartNew(
                RunEncodeLoop,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
        catch
        {
            lock (_sync)
            {
                _aborted = true;
                _cancellation.Cancel();
                Monitor.PulseAll(_sync);
            }

            if (_workerTasks is not null)
            {
                var started = new List<Task>(_workerTasks.Length);
                foreach (var t in _workerTasks)
                {
                    if (t is not null)
                    {
                        started.Add(t);
                    }
                }
                if (started.Count > 0)
                {
                    try
                    {
                        Task.WaitAll(started.ToArray());
                    }
                    catch
                    {
                    }
                }
            }

            DisposeGpuSlots();
            _outputDevices.Dispose();
            _cancellation.Dispose();
            throw;
        }
    }

    public void WriteVideo(byte[] frame)
    {
        // Unused: SupportedStreams is Audio only.
    }

    public void WriteAudio(float[] samples)
    {
        var audioIndex = Interlocked.Increment(ref _audioFramesReceived);

        // Pace WriteAudio with actual video encoding progress so YMM4's progress bar
        // stays accurate and clicking Cancel immediately interrupts the export loop.
        lock (_sync)
        {
            while (audioIndex - (_nextOutputFrame - _plan.Start) > MaxAudioLeadFrames
                && _encodeError is null
                && !_aborted
                && !_cancellation.IsCancellationRequested)
            {
                Monitor.Wait(_sync);
            }

            if (_encodeError is not null)
            {
                throw new InvalidOperationException("並列 NVENC 出力でエラーが発生しました。", _encodeError);
            }
        }

        if (samples is { Length: > 0 })
        {
            _innerWriter.WriteAudio(samples);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            Exception? failure;
            bool cancelled;
            lock (_sync)
            {
                failure = _encodeError;
                cancelled = Volatile.Read(ref _audioFramesReceived) < _totalFrames;
                if (failure is not null || cancelled)
                {
                    _aborted = true;
                    _cancellation.Cancel();
                }

                Monitor.PulseAll(_sync);
            }

            if (failure is not null || cancelled)
            {
                try
                {
                    _encodeTask.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    failure ??= ex;
                }
            }
            else
            {
                try
                {
                    _encodeTask.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }

            lock (_sync)
            {
                failure ??= _encodeError;
            }

            StopWorkers();
            DisposeFallbackResources();

            if (failure is not null || cancelled)
            {
                _innerWriter.Abort();
                if (failure is not null)
                {
                    throw new InvalidOperationException("並列 NVENC 出力でエラーが発生しました。", failure);
                }
                return;
            }

            _innerWriter.Dispose();
            _stopwatch.Stop();
            var skipped = Interlocked.Read(ref _skippedFrames);
            var cacheHits = Interlocked.Read(ref _cacheHits);
            var cacheBakes = Interlocked.Read(ref _cacheBakes);
            var elapsedSec = _stopwatch.Elapsed.TotalSeconds;
            var effFps = elapsedSec > 0 ? _totalFrames / elapsedSec : 0;
            Log.Default.Write(
                $"[NVEncPlugin] 高速モード完了: frames={_totalFrames} skipped={skipped} cacheHits={cacheHits} cacheBakes={cacheBakes} time={elapsedSec:F2}s ({effFps:F1} fps)");
        }
        finally
        {
            StopWorkers();
            DisposeFallbackResources();
            _innerWriter.Abort();
            DisposeGpuSlots();
            _outputDevices.Dispose();
            _cancellation.Dispose();
        }
    }

    private void RunEncodeLoop()
    {
        try
        {
            while (true)
            {
                var frameToProcess = -1;
                var slotIndex = -1;
                var isDuplicate = false;
                var needSequential = false;

                lock (_sync)
                {
                    while (true)
                    {
                        if (_aborted)
                        {
                            return;
                        }

                        if (_nextOutputFrame >= _plan.End)
                        {
                            return;
                        }

                        if (!_fallbackSequential)
                        {
                            var candidateSlot = (_nextOutputFrame - _plan.Start) % _plan.WindowSize;
                            if (_slotFrames[candidateSlot] == _nextOutputFrame)
                            {
                                frameToProcess = _nextOutputFrame;
                                slotIndex = candidateSlot;
                                isDuplicate = _slotDuplicate[candidateSlot];
                                break;
                            }
                        }

                        if (_fallbackSequential || _workerError is not null || _activeWorkers <= 0)
                        {
                            if (!_fallbackSequential)
                            {
                                _fallbackSequential = true;
                                Array.Fill(_slotFrames, -1);
                                Log.Default.Write(
                                    $"[NVEncPlugin] 並列描画ワーカーが停止したためフレーム {_nextOutputFrame} から逐次描画に切り替えます。"
                                    + (_workerError is not null ? $" ({_workerError.Message})" : string.Empty));
                            }

                            frameToProcess = _nextOutputFrame;
                            needSequential = true;
                            break;
                        }

                        Monitor.Wait(_sync);
                    }
                }

                if (needSequential)
                {
                    StopWorkers();
                    RenderAndEncodeSequentialFrame(frameToProcess);
                    lock (_sync)
                    {
                        _nextOutputFrame++;
                        Monitor.PulseAll(_sync);
                    }
                    continue;
                }

                if (isDuplicate)
                {
                    _innerWriter.WriteVideoRepeat();
                }
                else
                {
                    var slot = _gpuSlots[slotIndex];
                    slot.OutputMutex.AcquireSync(1, -1);
                    try
                    {
                        _innerWriter.WriteVideoTexture(slot.SharedTexture);
                    }
                    finally
                    {
                        slot.OutputMutex.ReleaseSync(0);
                    }
                }

                lock (_sync)
                {
                    _slotFrames[slotIndex] = -1;
                    _slotDuplicate[slotIndex] = false;
                    _nextOutputFrame++;
                    Monitor.PulseAll(_sync);
                }
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                _encodeError = ex;
                _aborted = true;
                _cancellation.Cancel();
                Monitor.PulseAll(_sync);
            }
            throw;
        }
    }

    private void RunWorker(int workerIndex)
    {
        GraphicsDevices? devices = null;
        IGraphicsDevicesAndContext? context = null;
        ITimelineSource? ownedSource = null;
        ItemRenderCache? itemCache = null;
        ID2D1Bitmap1? target = null;
        IDXGISurface? targetSurface = null;
        ID3D11Texture2D? targetTexture = null;
        ID3D11Texture2D?[]? openedTextures = null;
        IDXGIKeyedMutex?[]? openedMutexes = null;

        try
        {
            var timelineVideoInfo = _scene.Timeline.VideoInfo;
            while (!_cancellation.IsCancellationRequested)
            {
                if (!_lanes.TryTake(workerIndex == 0, out var chunkIndex))
                {
                    break;
                }

                var (from, to) = _plan.Chunks[chunkIndex];

                for (var frame = from; frame < to; frame++)
                {
                    if (_cancellation.IsCancellationRequested)
                    {
                        return;
                    }

                    var slotIndex = (frame - _plan.Start) % _plan.WindowSize;

                    // Wait until this frame enters the active sliding window.
                    lock (_sync)
                    {
                        while (frame >= _nextOutputFrame + _plan.WindowSize
                            && !_aborted
                            && !_cancellation.IsCancellationRequested)
                        {
                            Monitor.Wait(_sync);
                        }

                        if (_aborted || _cancellation.IsCancellationRequested)
                        {
                            return;
                        }
                    }

                    // Cross-chunk static skip is safe when renderedSource is not needed (non-tachie frames),
                    // because RunEncodeLoop always submits frames to NVENC strictly in ascending frame order.
                    var isDuplicate = frame > _plan.Start
                        && _staticFrameDetector is not null
                        && _staticFrameDetector.CanSkipFrame(frame, frame > from ? ownedSource : null);

                    if (!isDuplicate)
                    {
                        if (ownedSource is null)
                        {
                            devices = new GraphicsDevices();
                            context = devices.CreateContext();
                            bool created;
                            lock (_lanes.SourceLock)
                            {
                                created = _scene.TryCreateVideoSource(context, out ownedSource);
                            }

                            if (!created || ownedSource is null)
                            {
                                throw new InvalidOperationException("並列描画用のタイムラインソースを作成できませんでした。");
                            }

                            itemCache = _enableItemRenderCache ? new ItemRenderCache(_width, _height) : null;

                            target = context.DeviceContext.CreateNotInitializedBitmap(_width, _height, BitmapOptions.Target | BitmapOptions.CannotDraw);
                            targetSurface = target.Surface;
                            targetTexture = targetSurface.QueryInterface<ID3D11Texture2D>();

                            openedTextures = new ID3D11Texture2D?[_gpuSlots.Length];
                            openedMutexes = new IDXGIKeyedMutex?[_gpuSlots.Length];
                            for (var s = 0; s < _gpuSlots.Length; s++)
                            {
                                var opened = devices.D3D.Device.OpenSharedResource<ID3D11Texture2D>(_gpuSlots[s].SharedHandle);
                                openedTextures[s] = opened;
                                openedMutexes[s] = opened.QueryInterface<IDXGIKeyedMutex>();
                            }
                        }

                        ownedSource.Update(timelineVideoInfo.GetTimeFrom(frame), TimelineSourceUsage.Exporting);
                        itemCache?.Attach(ownedSource);
                        ParallelRenderPlanner.Draw(context!.DeviceContext, target!, ownedSource, _origin);

                        var mutex = openedMutexes![slotIndex]!;
                        var sharedTex = openedTextures![slotIndex]!;
                        var d3dContext = devices!.D3D.Device.ImmediateContext;
                        mutex.AcquireSync(0, -1);
                        try
                        {
                            d3dContext.CopyResource(sharedTex, targetTexture!);
                            d3dContext.Flush();
                        }
                        finally
                        {
                            mutex.ReleaseSync(1);
                        }
                    }
                    else
                    {
                        Interlocked.Increment(ref _skippedFrames);
                    }

                    lock (_sync)
                    {
                        if (_aborted || _cancellation.IsCancellationRequested)
                        {
                            return;
                        }

                        _slotDuplicate[slotIndex] = isDuplicate;
                        _slotFrames[slotIndex] = frame;
                        Monitor.PulseAll(_sync);
                    }
                }
            }
        }
        catch (Exception ex) when (!_cancellation.IsCancellationRequested)
        {
            lock (_sync)
            {
                _workerError ??= ex;
                Monitor.PulseAll(_sync);
            }
        }
        finally
        {
            lock (_sync)
            {
                _activeWorkers--;
                Monitor.PulseAll(_sync);
            }

            if (openedMutexes is not null)
            {
                foreach (var m in openedMutexes)
                {
                    m?.Dispose();
                }
            }

            if (openedTextures is not null)
            {
                foreach (var t in openedTextures)
                {
                    t?.Dispose();
                }
            }

            targetTexture?.Dispose();
            targetSurface?.Dispose();
            target?.Dispose();
            if (itemCache is not null)
            {
                Interlocked.Add(ref _cacheHits, itemCache.Hits);
                Interlocked.Add(ref _cacheBakes, itemCache.Bakes);
                itemCache.Dispose();
            }

            if (ownedSource is not null)
            {
                lock (_lanes.SourceLock)
                {
                    ownedSource.Dispose();
                }
            }

            context?.Dispose();
            devices?.Dispose();
        }
    }

    private void RenderAndEncodeSequentialFrame(int frame)
    {
        if (_fallbackSource is null)
        {
            _fallbackContext = _outputDevices.CreateContext();
            if (!_scene.TryCreateVideoSource(_fallbackContext, out _fallbackSource) || _fallbackSource is null)
            {
                throw new InvalidOperationException("逐次描画フォールバック用のタイムラインソースを作成できませんでした。");
            }

            _fallbackTarget = _fallbackContext.DeviceContext.CreateNotInitializedBitmap(_width, _height, BitmapOptions.Target | BitmapOptions.CannotDraw);
            _fallbackSurface = _fallbackTarget.Surface;
            _fallbackTexture = _fallbackSurface.QueryInterface<ID3D11Texture2D>();
        }

        _fallbackSource.Update(_scene.Timeline.VideoInfo.GetTimeFrom(frame), TimelineSourceUsage.Exporting);
        ParallelRenderPlanner.Draw(_fallbackContext!.DeviceContext, _fallbackTarget!, _fallbackSource, _origin);
        _innerWriter.WriteVideoTexture(_fallbackTexture!);
    }

    private void StopWorkers()
    {
        lock (_sync)
        {
            _cancellation.Cancel();
            Monitor.PulseAll(_sync);
        }

        try
        {
            Task.WaitAll(_workerTasks);
        }
        catch (AggregateException)
        {
        }
    }

    private void DisposeFallbackResources()
    {
        _fallbackTexture?.Dispose();
        _fallbackTexture = null;
        _fallbackSurface?.Dispose();
        _fallbackSurface = null;
        _fallbackTarget?.Dispose();
        _fallbackTarget = null;
        _fallbackSource?.Dispose();
        _fallbackSource = null;
        _fallbackContext?.Dispose();
        _fallbackContext = null;
    }

    private void DisposeGpuSlots()
    {
        if (_gpuSlots is null)
        {
            return;
        }

        foreach (var slot in _gpuSlots)
        {
            slot?.Dispose();
        }
    }

    private static GpuRingSlot[] CreateGpuSlots(GraphicsDevices outputDevices, int count, int width, int height)
    {
        var slots = new GpuRingSlot[count];
        try
        {
            for (var i = 0; i < count; i++)
            {
                slots[i] = new GpuRingSlot(outputDevices, width, height);
            }

            return slots;
        }
        catch
        {
            foreach (var slot in slots)
            {
                slot?.Dispose();
            }

            throw;
        }
    }
}
