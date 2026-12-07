using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Effects;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace NVEncVideoWriterPlugin.Parallel;

internal sealed class ItemRenderCache(int frameWidth, int frameHeight) : IDisposable
{
    private const long MaxWorkerCacheBytes = 64L * 1024 * 1024;
    private const int MaxBitmapDimension = 4096;

    private readonly Dictionary<ISourceOutput, CachingDrawingEffect> _wrappers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ISourceOutput> _activeOutputs = new(ReferenceEqualityComparer.Instance);
    private readonly long _maxSingleBitmapBytes = Math.Min(16L * 1024 * 1024, (long)frameWidth * frameHeight * 4L * 3L / 2L);
    private long _cachedBytes;
    private long _hits;
    private long _bakes;
    private bool _disabled;
    private bool _disposed;

    public long Hits => Volatile.Read(ref _hits);

    public long Bakes => Volatile.Read(ref _bakes);

    public void Attach(ITimelineSource timelineSource)
    {
        if (_disabled || _disposed)
        {
            return;
        }

        try
        {
            _activeOutputs.Clear();
            var seenWrapped = 0;
            foreach (var entry in YmmInternals.EnumerateTimelineResources(timelineSource))
            {
                if (!IsCacheableItem(entry.Item, entry.ParentEffectCount))
                {
                    continue;
                }

                foreach (var output in entry.Source.Outputs)
                {
                    if (_wrappers.ContainsKey(output))
                    {
                        if (_activeOutputs.Add(output))
                        {
                            seenWrapped++;
                        }
                        continue;
                    }

                    var originalEffect = output.DrawingEffect;
                    if (originalEffect is CachingDrawingEffect)
                    {
                        _activeOutputs.Add(output);
                        continue;
                    }

                    if (originalEffect is not DrawingEffect)
                    {
                        continue;
                    }

                    var wrapper = new CachingDrawingEffect(
                        this,
                        entry.Devices,
                        entry.Item,
                        entry.Source,
                        entry.EffectedItemSource,
                        originalEffect);
                    if (YmmInternals.TryReplaceSourceOutputDrawingEffect(output, wrapper))
                    {
                        _wrappers[output] = wrapper;
                        if (_activeOutputs.Add(output))
                        {
                            seenWrapped++;
                        }
                    }
                    else
                    {
                        wrapper.Dispose();
                    }
                }
            }

            if (seenWrapped < _wrappers.Count)
            {
                PruneInactiveWrappers();
            }
        }
        catch (Exception ex)
        {
            _disabled = true;
            DetachAllWrappers();
            Log.Default.Write($"[NVEncPlugin] アイテム描画キャッシュを無効化して続行します: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DetachAllWrappers();
    }

    private static bool IsCacheableItem(IVideoItem item, int parentEffectCount)
    {
        if (parentEffectCount > 0)
        {
            return false;
        }

        var supportedType = item switch
        {
            ImageItem => true,
            TextItem => true,
            VoiceItem => true,
            ShapeItem { ShapeParameter: GeometryShapeParameterBase geometry } =>
                geometry is not Animatable brushAnim || StaticFrameDetector.HasOnlyDeterministicBrushes(brushAnim),
            TachieItem => true,
            _ => false
        };
        if (!supportedType)
        {
            return false;
        }

        foreach (var effect in item.VideoEffects)
        {
            if (effect.IsEnabled && !StaticFrameDetector.IsDeterministicEffect(effect))
            {
                return false;
            }
        }

        return true;
    }

    private void DetachAllWrappers()
    {
        foreach (var (output, wrapper) in _wrappers)
        {
            if (ReferenceEquals(output.DrawingEffect, wrapper))
            {
                YmmInternals.TryReplaceSourceOutputDrawingEffect(output, wrapper.OriginalEffect);
            }
            wrapper.DetachAndDispose();
        }

        _wrappers.Clear();
        _activeOutputs.Clear();
    }

    private void PruneInactiveWrappers()
    {
        List<ISourceOutput>? stale = null;
        foreach (var key in _wrappers.Keys)
        {
            if (!_activeOutputs.Contains(key))
            {
                (stale ??= []).Add(key);
            }
        }

        if (stale is null)
        {
            return;
        }

        foreach (var key in stale)
        {
            if (!_wrappers.Remove(key, out var wrapper))
            {
                continue;
            }

            if (ReferenceEquals(key.DrawingEffect, wrapper))
            {
                YmmInternals.TryReplaceSourceOutputDrawingEffect(key, wrapper.OriginalEffect);
            }
            wrapper.DetachAndDispose();
        }
    }

    private bool TryReserveBytes(long bytes)
    {
        if (bytes <= 0 || bytes > _maxSingleBitmapBytes)
        {
            return false;
        }

        while (true)
        {
            var current = Volatile.Read(ref _cachedBytes);
            if (current + bytes > MaxWorkerCacheBytes)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _cachedBytes, current + bytes, current) == current)
            {
                return true;
            }
        }
    }

    private void ReleaseBytes(long bytes)
    {
        if (bytes > 0)
        {
            Interlocked.Add(ref _cachedBytes, -bytes);
        }
    }

    private void RecordHit() => Interlocked.Increment(ref _hits);

    private void RecordBake() => Interlocked.Increment(ref _bakes);

    private sealed class CachingDrawingEffect : DrawingEffect
    {
        private readonly ItemRenderCache _owner;
        private readonly IGraphicsDevicesAndContext _devices;
        private readonly IVideoItem _item;
        private readonly ISource _source;
        private readonly object _effectedItemSource;
        private readonly ID2D1Image? _baseOutput;
        private ID2D1Bitmap1? _bakedBitmap;
        private ID2D1CommandList? _cachedCommandList;
        private long _bakedBytes;
        private long _previousHash;
        private long _cachedHash;
        private bool _hasPreviousHash;
        private bool _hasCachedBitmap;
        private bool _detached;

        public IVideoEffectProcessor OriginalEffect { get; }

        public CachingDrawingEffect(
            ItemRenderCache owner,
            IGraphicsDevicesAndContext devices,
            IVideoItem item,
            ISource source,
            object effectedItemSource,
            IVideoEffectProcessor originalEffect)
            : base(devices)
        {
            _owner = owner;
            _devices = devices;
            _item = item;
            _source = source;
            _effectedItemSource = effectedItemSource;
            OriginalEffect = originalEffect;
            _baseOutput = effectOutput;
        }

        public override DrawDescription Update(EffectDescription effectDescription)
        {
            if (_detached || !TryComputeStateHash(effectDescription, out var stateHash))
            {
                InvalidateCache();
                _hasPreviousHash = false;
                effectOutput = _baseOutput;
                return base.Update(effectDescription);
            }

            if (_hasCachedBitmap && stateHash == _cachedHash && _cachedCommandList is not null)
            {
                effectOutput = _cachedCommandList;
                _owner.RecordHit();
                return effectDescription.DrawDescription;
            }

            effectOutput = _baseOutput;
            var result = base.Update(effectDescription);
            if (IsEmptyDraw(effectDescription.DrawDescription))
            {
                InvalidateCache();
                _previousHash = stateHash;
                _hasPreviousHash = true;
                return result;
            }

            if (_hasPreviousHash && stateHash == _previousHash && _baseOutput is not null && TryBake(_baseOutput, stateHash))
            {
                effectOutput = _cachedCommandList;
                _owner.RecordBake();
                return result;
            }

            InvalidateCache();
            _previousHash = stateHash;
            _hasPreviousHash = true;
            return result;
        }

        public void DetachAndDispose()
        {
            _detached = true;
            ClearInput();
            Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _detached = true;
                InvalidateCache();
                effectOutput = _baseOutput;
            }

            base.Dispose(disposing);
        }

        private bool TryComputeStateHash(EffectDescription desc, out long hashValue)
        {
            hashValue = 0;
            if (input is null || YmmInternals.GetParentEffectCount(_effectedItemSource) > 0)
            {
                return false;
            }

            var hash = new HashCode();
            if (_item is TachieItem)
            {
                if (!YmmInternals.TryGetTachieStateHash(_source, out var tachieHash))
                {
                    return false;
                }
                hash.Add(tachieHash);
            }
            else
            {
                hash.Add(input.NativePointer);
            }

            var d = desc.DrawDescription;
            hash.Add(d.Draw);
            hash.Add(d.CenterPoint);
            hash.Add(d.Zoom);
            hash.Add(d.Rotation);
            hash.Add(d.Camera);
            hash.Add(d.ZoomInterpolationMode);
            hash.Add(d.Opacity);
            hash.Add(d.Invert);

            var frame = desc.ItemPosition.Frame;
            var length = Math.Max(1, desc.ItemDuration.Frame);
            var fps = Math.Max(1, desc.FPS);

            if (_item is ShapeItem { ShapeParameter: GeometryShapeParameterBase shapeParam })
            {
                hash.Add(shapeParam.ToParameterHashCode(frame, length, fps).ToHashCode());
            }

            foreach (var effect in _item.VideoEffects)
            {
                if (!effect.IsEnabled)
                {
                    continue;
                }

                if (!StaticFrameDetector.IsDeterministicEffect(effect))
                {
                    return false;
                }

                hash.Add(effect.GetType().TypeHandle);
                if (effect is Animatable animatable)
                {
                    AddAnimatableValues(ref hash, animatable, frame, length, fps);
                }
            }

            hashValue = ((long)hash.ToHashCode() << 32) ^ (uint)HashCode.Combine(
                d.Draw.X, d.Draw.Y, d.Zoom.X, d.Zoom.Y, d.Rotation.Z, d.Opacity, desc.InputIndex, desc.InputCount);
            return true;
        }

        private static void AddAnimatableValues(ref HashCode hash, Animatable animatable, int frame, int length, int fps)
        {
            foreach (var child in YmmInternals.GetAnimatables(animatable))
            {
                switch (child)
                {
                    case Animation animation:
                        hash.Add(animation.GetValue(frame, length, fps));
                        break;
                    case Animatable nested:
                        AddAnimatableValues(ref hash, nested, frame, length, fps);
                        break;
                }
            }
        }

        private bool TryBake(ID2D1Image sourceImage, long stateHash)
        {
            var dc = _devices.DeviceContext;
            var bounds = dc.GetImageLocalBounds(sourceImage);
            if (!float.IsFinite(bounds.Left) || !float.IsFinite(bounds.Top)
                || !float.IsFinite(bounds.Right) || !float.IsFinite(bounds.Bottom))
            {
                return false;
            }

            var left = (int)MathF.Floor(bounds.Left);
            var top = (int)MathF.Floor(bounds.Top);
            var right = (int)MathF.Ceiling(bounds.Right);
            var bottom = (int)MathF.Ceiling(bounds.Bottom);
            var width = right - left;
            var height = bottom - top;
            if (width <= 0 || height <= 0 || width > MaxBitmapDimension || height > MaxBitmapDimension)
            {
                return false;
            }

            var bytes = (long)width * height * 4L;
            InvalidateCache();
            if (!_owner.TryReserveBytes(bytes))
            {
                return false;
            }

            ID2D1Bitmap1? bitmap = null;
            ID2D1CommandList? commandList = null;
            try
            {
                bitmap = dc.CreateNotInitializedBitmap(width, height);
                dc.Target = bitmap;
                try
                {
                    dc.BeginDraw();
                    try
                    {
                        dc.Clear(new Color4(0, 0, 0, 0));
                        dc.DrawImage(sourceImage, new Vector2(-left, -top));
                    }
                    finally
                    {
                        dc.EndDraw().CheckError();
                    }
                }
                finally
                {
                    dc.Target = null;
                }

                commandList = dc.CreateCommandList();
                dc.Target = commandList;
                try
                {
                    dc.BeginDraw();
                    try
                    {
                        dc.DrawImage(bitmap, new Vector2(left, top));
                    }
                    finally
                    {
                        dc.EndDraw().CheckError();
                    }
                }
                finally
                {
                    dc.Target = null;
                }

                commandList.Close();
                _bakedBitmap = bitmap;
                _cachedCommandList = commandList;
                _bakedBytes = bytes;
                _cachedHash = stateHash;
                _hasCachedBitmap = true;
                return true;
            }
            catch
            {
                commandList?.Dispose();
                bitmap?.Dispose();
                _owner.ReleaseBytes(bytes);
                return false;
            }
        }

        private void InvalidateCache()
        {
            if (_cachedCommandList is not null)
            {
                _cachedCommandList.Dispose();
                _cachedCommandList = null;
            }

            if (_bakedBitmap is not null)
            {
                _bakedBitmap.Dispose();
                _bakedBitmap = null;
            }

            if (_bakedBytes > 0)
            {
                _owner.ReleaseBytes(_bakedBytes);
                _bakedBytes = 0;
            }

            _hasCachedBitmap = false;
        }

        private static bool IsEmptyDraw(DrawDescription d)
            => d.Zoom.X == 0f || d.Zoom.Y == 0f || d.Opacity == 0.0;
    }
}
