using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace NVEncVideoWriterPlugin.Parallel;

internal sealed class MultiSessionNvencVideoFileWriter : IVideoFileWriter
{
    private readonly record struct EncodedPacket(ulong FrameIndex, bool IsKeyframe, byte[] Data);

    private sealed class WorkerEncoderContext : IDisposable
    {
        public GraphicsDevices Devices { get; }
        public IGraphicsDevicesAndContext Context { get; }
        public ID2D1Bitmap1 Target { get; }
        public IDXGISurface TargetSurface { get; }
        public ID3D11Texture2D TargetTexture { get; }
        public IntPtr EncoderHandle { get; private set; }
        // Keep delegate alive for the lifetime of the native encoder.
        private readonly NvencNativeMethods.NvencPacketCallback _callback;
        private bool _disposed;

        public WorkerEncoderContext(
            VideoInfo videoInfo,
            NvencSettings settings,
            int width,
            int height,
            Action<EncodedPacket> onPacket)
        {
            Devices = new GraphicsDevices();
            try
            {
                Context = Devices.CreateContext();
                Target = Context.DeviceContext.CreateNotInitializedBitmap(width, height, BitmapOptions.Target | BitmapOptions.CannotDraw);
                TargetSurface = Target.Surface;
                TargetTexture = TargetSurface.QueryInterface<ID3D11Texture2D>();

                _callback = (_, frameIndex, isKeyframe, dataPtr, size) =>
                {
                    var bytes = size > 0 && dataPtr != IntPtr.Zero ? new byte[size] : [];
                    if (size > 0 && dataPtr != IntPtr.Zero)
                    {
                        Marshal.Copy(dataPtr, bytes, 0, (int)size);
                    }
                    onPacket(new EncodedPacket(frameIndex, isKeyframe != 0, bytes));
                };

                EncoderHandle = CreateNativePacketEncoder(Devices.D3D.Device, TargetTexture, videoInfo, settings, _callback);
                if (EncoderHandle == IntPtr.Zero)
                {
                    throw new InvalidOperationException("マルチセッション NVENC エンコーダの初期化に失敗しました。");
                }

                var error = GetNativeError(EncoderHandle);
                if (!string.IsNullOrWhiteSpace(error))
                {
                    NvencNativeMethods.NvencDestroy(EncoderHandle);
                    EncoderHandle = IntPtr.Zero;
                    throw new InvalidOperationException(error);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public byte[]? TryGetCodecPrivate()
        {
            if (EncoderHandle == IntPtr.Zero)
            {
                return null;
            }

            var buf = new byte[4096];
            if (NvencNativeMethods.NvencPacketEncoderGetCodecPrivate(EncoderHandle, buf, (uint)buf.Length, out var outSize) != 0 && outSize > 0)
            {
                return buf[..(int)outSize];
            }

            return null;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (EncoderHandle != IntPtr.Zero)
            {
                NvencNativeMethods.NvencDestroy(EncoderHandle);
                EncoderHandle = IntPtr.Zero;
            }

            TargetTexture?.Dispose();
            TargetSurface?.Dispose();
            Target?.Dispose();
            Context?.Dispose();
            Devices.Dispose();
        }
    }

    private const long MaxPendingPacketBytes = 256L * 1024 * 1024;
    private const int MaxAudioLeadFrames = 30;

    private readonly string _outputPath;
    private readonly VideoInfo _videoInfo;
    private readonly NvencSettings _settings;
    private readonly Scene _scene;
    private readonly ParallelRenderPlanner.MultiSessionPlan _plan;
    private readonly PluginLaneDispatcher _lanes;
    private readonly StaticFrameDetector? _staticFrameDetector;
    private readonly bool _enableItemRenderCache;
    private readonly int _width;
    private readonly int _height;
    private readonly int _totalFrames;
    private readonly int _audioChannels;
    private readonly Vector2 _origin;
    private readonly WorkerEncoderContext[] _workers;
    private readonly Dictionary<ulong, EncodedPacket> _pendingPackets = [];
    private readonly object _sync = new();
    private readonly object _audioLock = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task[] _workerTasks;
    private readonly Task _muxTask;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private IntPtr _muxerHandle;
    private int _codecPrivateSet;
    private int _nextOutputFrame;
    private int _completedFrames;
    private int _audioWaiting;
    private int _activeWorkers;
    private int _audioFramesReceived;
    private long _pendingPacketBytes;
    private long _skippedFrames;
    private long _cacheHits;
    private long _cacheBakes;
    private bool _aborted;
    private Exception? _workerError;
    private Exception? _muxError;
    private bool _disposed;

    public VideoFileWriterSupportedStreams SupportedStreams => VideoFileWriterSupportedStreams.Audio;

    public int ActiveSessionCount => _workers.Length;

    public MultiSessionNvencVideoFileWriter(
        string outputPath,
        VideoInfo videoInfo,
        NvencSettings settings,
        Scene scene,
        ParallelRenderPlanner.MultiSessionPlan plan)
    {
        _outputPath = outputPath;
        _videoInfo = videoInfo;
        _settings = settings;
        _scene = scene;
        _plan = plan;
        _lanes = new PluginLaneDispatcher(plan.BatchPluginLaneFlags);
        _staticFrameDetector = settings.EnableStaticFrameSkip ? new StaticFrameDetector(scene) : null;
        _enableItemRenderCache = settings.EnableItemRenderCache;
        _width = scene.Width;
        _height = scene.Height;
        _totalFrames = plan.End - plan.Start;
        _audioChannels = ResolveAudioChannels(videoInfo);
        _origin = new Vector2(_width / 2f, _height / 2f);

        var codecInt = ResolveCodecInt(settings, videoInfo);
        _muxerHandle = NvencNativeMethods.NvencMp4MuxerCreate(
            _width,
            _height,
            Math.Max(1, videoInfo.FPS),
            codecInt,
            settings.EnableDebugLog ? 1 : 0,
            outputPath);
        if (_muxerHandle == IntPtr.Zero)
        {
            throw new InvalidOperationException("MP4 Muxer の初期化に失敗しました。");
        }

        var muxErr = GetNativeError(_muxerHandle);
        if (!string.IsNullOrWhiteSpace(muxErr))
        {
            NvencNativeMethods.NvencDestroy(_muxerHandle);
            _muxerHandle = IntPtr.Zero;
            throw new InvalidOperationException(muxErr);
        }

        var createdWorkers = new List<WorkerEncoderContext>(plan.SessionCount);
        try
        {
            // Create sessions sequentially so hitting the GPU driver's concurrent NVENC session limit
            // gracefully caps the worker count instead of failing the export.
            for (var i = 0; i < plan.SessionCount; i++)
            {
                try
                {
                    var worker = new WorkerEncoderContext(videoInfo, settings, _width, _height, OnWorkerPacket);
                    createdWorkers.Add(worker);
                }
                catch (Exception ex) when (createdWorkers.Count >= 2)
                {
                    Log.Default.Write($"[NVEncPlugin] NVENC 同時セッション上限に到達したため {createdWorkers.Count} セッションで実行します ({ex.Message})");
                    break;
                }
            }

            if (createdWorkers.Count < 2)
            {
                throw new InvalidOperationException("マルチセッション NVENC を 2 セッション以上確保できませんでした。");
            }

            _workers = [.. createdWorkers];
            _activeWorkers = _workers.Length;
            _workerTasks = new Task[_workers.Length];
            for (var i = 0; i < _workers.Length; i++)
            {
                var idx = i;
                _workerTasks[i] = Task.Factory.StartNew(
                    () => RunWorker(idx),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }

            _muxTask = Task.Factory.StartNew(
                RunMuxLoop,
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

            foreach (var w in createdWorkers)
            {
                w.Dispose();
            }
            if (_muxerHandle != IntPtr.Zero)
            {
                NvencNativeMethods.NvencDestroy(_muxerHandle);
                _muxerHandle = IntPtr.Zero;
            }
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

        // Pace WriteAudio with total completed frames across all workers so YMM4's progress bar
        // and ETA reflect true parallel throughput while keeping Cancel responsive.
        lock (_sync)
        {
            Interlocked.Increment(ref _audioWaiting);
            try
            {
                while (audioIndex - Volatile.Read(ref _completedFrames) > MaxAudioLeadFrames
                    && _muxError is null
                    && _workerError is null
                    && _activeWorkers > 0
                    && !_aborted
                    && !_cancellation.IsCancellationRequested)
                {
                    Monitor.Wait(_sync);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _audioWaiting);
            }

            if (_muxError is not null)
            {
                throw new InvalidOperationException("マルチセッション NVENC 出力でエラーが発生しました。", _muxError);
            }
            if (_workerError is not null)
            {
                throw new InvalidOperationException("マルチセッション NVENC ワーカーでエラーが発生しました。", _workerError);
            }
        }

        if (samples is not { Length: > 0 })
        {
            return;
        }

        lock (_audioLock)
        {
            if (_muxerHandle == IntPtr.Zero)
            {
                return;
            }

            var sampleRate = Math.Max(8000, _videoInfo.Hz);
            var res = NvencNativeMethods.NvencWriteAudio(_muxerHandle, samples, samples.Length, sampleRate, _audioChannels);
            if (res == 0)
            {
                throw new InvalidOperationException(GetNativeError(_muxerHandle));
            }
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
                failure = _muxError ?? _workerError;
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
                    _muxTask.GetAwaiter().GetResult();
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
                    _muxTask.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }

            StopWorkers();
            DisposeWorkers();

            lock (_sync)
            {
                failure ??= _muxError ?? _workerError;
            }

            var shouldAbort = failure is not null || cancelled;

            if (_muxerHandle != IntPtr.Zero)
            {
                int finalizeResult = 1;
                string finalizeError = string.Empty;
                lock (_audioLock)
                {
                    if (!shouldAbort)
                    {
                        finalizeResult = NvencNativeMethods.NvencMp4MuxerFinalize(_muxerHandle);
                        if (finalizeResult == 0)
                        {
                            finalizeError = GetNativeError(_muxerHandle);
                        }
                    }

                    NvencNativeMethods.NvencDestroy(_muxerHandle);
                    _muxerHandle = IntPtr.Zero;
                }

                if (!shouldAbort && finalizeResult == 0)
                {
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(finalizeError)
                        ? "マルチセッション NVENC の MP4 終了処理に失敗しました。"
                        : finalizeError);
                }
            }

            if (failure is not null)
            {
                throw new InvalidOperationException("マルチセッション NVENC 出力でエラーが発生しました。", failure);
            }

            _stopwatch.Stop();
            if (!cancelled)
            {
                var elapsedSec = _stopwatch.Elapsed.TotalSeconds;
                var effFps = elapsedSec > 0 ? _totalFrames / elapsedSec : 0;
                var skipped = Interlocked.Read(ref _skippedFrames);
                var cacheHits = Interlocked.Read(ref _cacheHits);
                var cacheBakes = Interlocked.Read(ref _cacheBakes);
                Log.Default.Write(
                    $"[NVEncPlugin] マルチセッション完了 (x{_workers.Length}): frames={_totalFrames} skipped={skipped} cacheHits={cacheHits} cacheBakes={cacheBakes} time={elapsedSec:F2}s ({effFps:F1} fps)");
            }
        }
        finally
        {
            StopWorkers();
            DisposeWorkers();
            lock (_audioLock)
            {
                if (_muxerHandle != IntPtr.Zero)
                {
                    NvencNativeMethods.NvencDestroy(_muxerHandle);
                    _muxerHandle = IntPtr.Zero;
                }
            }
            _cancellation.Dispose();
        }
    }

    private void OnWorkerPacket(EncodedPacket packet)
    {
        lock (_sync)
        {
            _pendingPackets[packet.FrameIndex] = packet;
            _pendingPacketBytes += packet.Data.Length;
            Monitor.PulseAll(_sync);
        }
    }

    private void RunMuxLoop()
    {
        try
        {
            while (true)
            {
                EncodedPacket packet;
                lock (_sync)
                {
                    while (true)
                    {
                        if (_aborted)
                        {
                            return;
                        }

                        if (_nextOutputFrame >= _totalFrames)
                        {
                            return;
                        }

                        if (_pendingPackets.Remove((ulong)_nextOutputFrame, out packet))
                        {
                            _pendingPacketBytes -= packet.Data.Length;
                            _nextOutputFrame++;
                            Monitor.PulseAll(_sync);
                            break;
                        }

                        if (_workerError is not null)
                        {
                            throw new InvalidOperationException("マルチセッションエンコードワーカーでエラーが発生しました。", _workerError);
                        }

                        if (_activeWorkers <= 0)
                        {
                            throw new InvalidOperationException($"フレーム {_nextOutputFrame} のエンコード結果が揃う前に全ワーカーが終了しました。");
                        }

                        Monitor.Wait(_sync);
                    }
                }

                if (packet.Data.Length > 0)
                {
                    var res = NvencNativeMethods.NvencMp4MuxerWriteVideoPacket(
                        _muxerHandle,
                        packet.Data,
                        (uint)packet.Data.Length,
                        packet.IsKeyframe ? 1 : 0);
                    if (res == 0)
                    {
                        throw new InvalidOperationException(GetNativeError(_muxerHandle));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                _muxError = ex;
                _aborted = true;
                _cancellation.Cancel();
                Monitor.PulseAll(_sync);
            }
            throw;
        }
    }

    private void RunWorker(int workerIndex)
    {
        var worker = _workers[workerIndex];
        ITimelineSource? ownedSource = null;
        ItemRenderCache? itemCache = null;

        try
        {
            var timelineVideoInfo = _scene.Timeline.VideoInfo;
            while (!_cancellation.IsCancellationRequested)
            {
                if (!_lanes.TryTake(workerIndex == 0, out var batchIndex))
                {
                    break;
                }

                if (ownedSource is null)
                {
                    bool created;
                    lock (_lanes.SourceLock)
                    {
                        created = _scene.TryCreateVideoSource(worker.Context, out ownedSource);
                    }

                    if (!created || ownedSource is null)
                    {
                        throw new InvalidOperationException("マルチセッション描画用のタイムラインソースを作成できませんでした。");
                    }

                    itemCache = _enableItemRenderCache ? new ItemRenderCache(_width, _height) : null;
                }

                var (batchStart, batchEnd) = _plan.ChunkBatches[batchIndex];
                for (var chunkIndex = batchStart; chunkIndex < batchEnd; chunkIndex++)
                {
                    if (_cancellation.IsCancellationRequested)
                    {
                        return;
                    }

                    var (from, to) = _plan.Chunks[chunkIndex];
                    var relativeStart = from - _plan.Start;

                    // Backpressure: pause workers that are far ahead when buffered packets exceed limit.
                    lock (_sync)
                    {
                        while (_pendingPacketBytes >= MaxPendingPacketBytes
                            && relativeStart > _nextOutputFrame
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

                    if (NvencNativeMethods.NvencPacketEncoderBeginChunk(worker.EncoderHandle, (ulong)relativeStart) == 0)
                    {
                        throw new InvalidOperationException(GetNativeError(worker.EncoderHandle));
                    }

                    var deviceContext = worker.Context.DeviceContext;
                    for (var frame = from; frame < to; frame++)
                    {
                        if (_cancellation.IsCancellationRequested)
                        {
                            return;
                        }

                        var isDuplicate = frame > from
                            && _staticFrameDetector is not null
                            && _staticFrameDetector.CanSkipFrame(frame, ownedSource);

                        if (!isDuplicate)
                        {
                            ownedSource.Update(timelineVideoInfo.GetTimeFrom(frame), TimelineSourceUsage.Exporting);
                            itemCache?.Attach(ownedSource);
                            ParallelRenderPlanner.Draw(deviceContext, worker.Target, ownedSource, _origin);

                            if (NvencNativeMethods.NvencEncode(worker.EncoderHandle, worker.TargetTexture.NativePointer) == 0)
                            {
                                throw new InvalidOperationException(GetNativeError(worker.EncoderHandle));
                            }
                        }
                        else
                        {
                            Interlocked.Increment(ref _skippedFrames);
                            if (NvencNativeMethods.NvencEncodeRepeat(worker.EncoderHandle) == 0)
                            {
                                throw new InvalidOperationException(GetNativeError(worker.EncoderHandle));
                            }
                        }

                        Interlocked.Increment(ref _completedFrames);
                        if (Volatile.Read(ref _audioWaiting) > 0)
                        {
                            lock (_sync)
                            {
                                Monitor.PulseAll(_sync);
                            }
                        }
                    }

                    if (NvencNativeMethods.NvencPacketEncoderFlushChunk(worker.EncoderHandle) == 0)
                    {
                        throw new InvalidOperationException(GetNativeError(worker.EncoderHandle));
                    }

                    if (Volatile.Read(ref _codecPrivateSet) == 0)
                    {
                        var codecPrivate = worker.TryGetCodecPrivate();
                        if (codecPrivate is { Length: > 0 } && Interlocked.CompareExchange(ref _codecPrivateSet, 1, 0) == 0)
                        {
                            NvencNativeMethods.NvencMp4MuxerSetCodecPrivate(_muxerHandle, codecPrivate, (uint)codecPrivate.Length);
                        }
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
        }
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

    private void DisposeWorkers()
    {
        for (var i = 0; i < _workers.Length; i++)
        {
            _workers[i]?.Dispose();
        }
    }

    private static IntPtr CreateNativePacketEncoder(
        ID3D11Device device,
        ID3D11Texture2D texture,
        VideoInfo videoInfo,
        NvencSettings settings,
        NvencNativeMethods.NvencPacketCallback callback)
    {
        var fps = Math.Max(1, videoInfo.FPS);
        var bitrate = GetTargetBitrateKbps(settings, videoInfo);
        var codec = settings.Codec switch
        {
            NvencCodec.H265 => 1,
            NvencCodec.AV1 => 2,
            _ => 0,
        };
        var quality = (int)settings.Quality;
        var rateControl = settings.RateControl == NvencRateControl.Variable || settings.RateControl == NvencRateControl.YouTubeRecommended ? 1 : 0;
        var maxBitrate = rateControl == 1 ? Math.Clamp((int)(bitrate * 1.2), 100, 300000) : bitrate;
        var bufferFormat = texture.Description.Format switch
        {
            Format.R8G8B8A8_UNorm or Format.R8G8B8A8_UNorm_SRgb => 0x10000000,
            _ => 0x01000000,
        };

        if (settings.UseCommandLine)
        {
            var commandLine = NvencCommandLineOptions.Parse(settings.CommandLine, settings, bitrate);
            var options = new NvencNativeMethods.NvencEncoderOptions
            {
                Version = 1,
                Size = Marshal.SizeOf<NvencNativeMethods.NvencEncoderOptions>(),
                Codec = commandLine.Codec switch
                {
                    NvencCodec.H265 => 1,
                    NvencCodec.AV1 => 2,
                    _ => 0,
                },
                Preset = commandLine.Preset,
                Tuning = commandLine.Tuning,
                RateControl = commandLine.RateControl,
                BitrateKbps = commandLine.BitrateKbps,
                MaxBitrateKbps = commandLine.MaxBitrateKbps,
                VbvBufferSizeKbps = commandLine.VbvBufferSizeKbps,
                QpI = commandLine.QpI,
                QpP = commandLine.QpP,
                QpB = commandLine.QpB,
                GopLength = commandLine.GopLength,
                Reserved = 0,
                LookaheadDepth = commandLine.LookaheadDepth,
                SpatialAq = commandLine.SpatialAq,
                TemporalAq = commandLine.TemporalAq,
                AqStrength = commandLine.AqStrength,
                MultiPass = commandLine.MultiPass,
            };

            return NvencNativeMethods.NvencPacketEncoderCreateWithOptions(
                device.NativePointer,
                videoInfo.Width,
                videoInfo.Height,
                fps,
                bufferFormat,
                settings.HevcAsync && commandLine.Codec == NvencCodec.H265 ? 1 : 0,
                settings.EnableDebugLog ? 1 : 0,
                ref options,
                callback,
                IntPtr.Zero);
        }

        return NvencNativeMethods.NvencPacketEncoderCreate(
            device.NativePointer,
            videoInfo.Width,
            videoInfo.Height,
            fps,
            bitrate,
            codec,
            quality,
            0,
            rateControl,
            maxBitrate,
            bufferFormat,
            settings.HevcAsync && settings.Codec == NvencCodec.H265 ? 1 : 0,
            settings.EnableDebugLog ? 1 : 0,
            callback,
            IntPtr.Zero);
    }

    private static int ResolveCodecInt(NvencSettings settings, VideoInfo videoInfo)
    {
        var codec = settings.Codec;
        if (settings.UseCommandLine)
        {
            var parsed = NvencCommandLineOptions.Parse(settings.CommandLine, settings, GetTargetBitrateKbps(settings, videoInfo));
            codec = parsed.Codec;
        }

        return codec switch
        {
            NvencCodec.H265 => 1,
            NvencCodec.AV1 => 2,
            _ => 0,
        };
    }

    private static int GetTargetBitrateKbps(NvencSettings settings, VideoInfo videoInfo)
    {
        if (settings.RateControl != NvencRateControl.YouTubeRecommended)
        {
            return Math.Clamp(settings.BitrateKbps, 100, 200000);
        }

        var height = Math.Max(1, videoInfo.Height);
        var highFps = videoInfo.FPS >= 48;
        return height switch
        {
            >= 2160 => (highFps ? 60 : 40) * 1000,
            >= 1440 => (highFps ? 24 : 16) * 1000,
            >= 1080 => (highFps ? 12 : 8) * 1000,
            >= 720 => highFps ? 7500 : 5000,
            _ => (highFps ? 4 : 3) * 1000,
        };
    }

    private static int ResolveAudioChannels(VideoInfo videoInfo)
    {
        const int fallback = 2;
        var type = videoInfo.GetType();
        var prop = type.GetProperty("Channels")
            ?? type.GetProperty("ChannelCount")
            ?? type.GetProperty("AudioChannels")
            ?? type.GetProperty("AudioChannelCount");
        if (prop?.GetValue(videoInfo) is int value && value > 0)
        {
            return value;
        }
        return fallback;
    }

    private static string GetNativeError(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return string.Empty;
        }
        var ptr = NvencNativeMethods.NvencGetLastError(handle);
        return ptr == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUni(ptr) ?? string.Empty;
    }
}
