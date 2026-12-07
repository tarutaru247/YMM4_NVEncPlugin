using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace NVEncVideoWriterPlugin;

internal sealed class NvencVideoFileWriter : IVideoFileWriter2, IDisposable
{
    private readonly string _outputPath;
    private readonly VideoInfo _videoInfo;
    private readonly NvencSettings _settings;
    private readonly int _audioChannels;
    private IntPtr _encoderHandle = IntPtr.Zero;
    private bool _disposed;
    // Always acquire _videoLock before _audioLock when both are needed to prevent deadlocks.
    private readonly object _videoLock = new();
    private readonly object _audioLock = new();
    private readonly List<float> _pendingAudio = new();

    public NvencVideoFileWriter(string outputPath, VideoInfo videoInfo, NvencSettings settings)
    {
        _outputPath = outputPath;
        _videoInfo = videoInfo;
        _settings = settings;
        _audioChannels = ResolveAudioChannels(videoInfo);
    }

    public VideoFileWriterSupportedStreams SupportedStreams => VideoFileWriterSupportedStreams.Audio | VideoFileWriterSupportedStreams.Video;

    public void WriteAudio(float[] samples)
    {
        EnsureNotDisposed();
        if (samples == null || samples.Length == 0)
        {
            return;
        }

        lock (_audioLock)
        {
            var handle = Volatile.Read(ref _encoderHandle);
            if (handle == IntPtr.Zero)
            {
                _pendingAudio.AddRange(samples);
                return;
            }

            WriteAudioInternal(handle, samples);
        }
    }

    public void WriteVideo(byte[] frame)
    {
        // Not used in IVideoFileWriter2 mode.
    }

    public void WriteVideo(ID2D1Bitmap1 frame)
    {
        EnsureNotDisposed();

        if (_videoInfo.HasErrors || _videoInfo.Width <= 0 || _videoInfo.Height <= 0)
        {
            return;
        }

        using var surface = frame.Surface;
        using var texture = surface.QueryInterface<ID3D11Texture2D>();
        if (texture is null)
        {
            throw new InvalidOperationException("D3D11 テクスチャを取得できませんでした。");
        }

        WriteVideoTexture(texture);
    }

    internal void WriteVideoTexture(ID3D11Texture2D texture)
    {
        EnsureNotDisposed();

        if (_videoInfo.HasErrors || _videoInfo.Width <= 0 || _videoInfo.Height <= 0)
        {
            return;
        }

        lock (_videoLock)
        {
            var handle = Volatile.Read(ref _encoderHandle);
            if (handle == IntPtr.Zero)
            {
                lock (_audioLock)
                {
                    handle = Volatile.Read(ref _encoderHandle);
                    if (handle == IntPtr.Zero)
                    {
                        InitializeEncoderLocked(texture);
                        handle = _encoderHandle;
                    }
                }
            }

            var result = NvencNativeMethods.NvencEncode(handle, texture.NativePointer);
            if (result == 0)
            {
                throw new InvalidOperationException(GetNativeError(handle));
            }
        }
    }

    internal void WriteVideoRepeat()
    {
        EnsureNotDisposed();

        if (_videoInfo.HasErrors || _videoInfo.Width <= 0 || _videoInfo.Height <= 0)
        {
            return;
        }

        lock (_videoLock)
        {
            var handle = Volatile.Read(ref _encoderHandle);
            if (handle == IntPtr.Zero)
            {
                throw new InvalidOperationException("直前フレームがエンコードされていないため、静止フレームの再利用ができません。");
            }

            var result = NvencNativeMethods.NvencEncodeRepeat(handle);
            if (result == 0)
            {
                throw new InvalidOperationException(GetNativeError(handle));
            }
        }
    }

    internal void Abort()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        lock (_videoLock)
        {
            lock (_audioLock)
            {
                var handle = _encoderHandle;
                if (handle != IntPtr.Zero)
                {
                    NvencNativeMethods.NvencDestroy(handle);
                    Volatile.Write(ref _encoderHandle, IntPtr.Zero);
                }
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

        lock (_videoLock)
        {
            lock (_audioLock)
            {
                var handle = _encoderHandle;
                if (handle != IntPtr.Zero)
                {
                    var finalizeResult = NvencNativeMethods.NvencFinalize(handle);
                    var finalizeError = finalizeResult == 0 ? GetNativeError(handle) : string.Empty;
                    NvencNativeMethods.NvencDestroy(handle);
                    Volatile.Write(ref _encoderHandle, IntPtr.Zero);
                    if (finalizeResult == 0)
                    {
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(finalizeError)
                            ? "NVENC 出力の終了処理に失敗しました。"
                            : finalizeError);
                    }
                }
            }
        }
    }

    private void InitializeEncoderLocked(ID3D11Texture2D texture)
    {
        using var device = texture.Device;
        if (device is null)
        {
            throw new InvalidOperationException("D3D11 デバイスを取得できませんでした。");
        }

        if ((_videoInfo.Width & 1) != 0 || (_videoInfo.Height & 1) != 0)
        {
            throw new InvalidOperationException("NVENC は偶数サイズの解像度が必要です。");
        }

        var fps = Math.Max(1, _videoInfo.FPS);
        var bitrate = GetTargetBitrateKbps();
        var codec = _settings.Codec switch
        {
            NvencCodec.H265 => 1,
            NvencCodec.AV1 => 2,
            _ => 0,
        };
        var quality = (int)_settings.Quality;
        var rateControl = _settings.RateControl == NvencRateControl.Variable ? 1 : 0;
        if (_settings.RateControl == NvencRateControl.YouTubeRecommended)
        {
            rateControl = 1;
        }
        var maxBitrate = rateControl == 1
            ? Math.Clamp((int)(bitrate * 1.2), 100, 300000)
            : bitrate;
        var bufferFormat = ResolveBufferFormat(texture);

        IntPtr createdHandle;
        if (_settings.UseCommandLine)
        {
            var commandLine = NvencCommandLineOptions.Parse(_settings.CommandLine, _settings, bitrate);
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
            try
            {
                createdHandle = NvencNativeMethods.NvencCreateWithOptions(
                    device.NativePointer,
                    _videoInfo.Width,
                    _videoInfo.Height,
                    fps,
                    bufferFormat,
                    _settings.HevcAsync && commandLine.Codec == NvencCodec.H265 ? 1 : 0,
                    _settings.EnableDebugLog ? 1 : 0,
                    _outputPath,
                    ref options);
            }
            catch (EntryPointNotFoundException exception)
            {
                throw new InvalidOperationException(
                    "コマンドライン指定モードに対応する NvencNative.dll が見つかりません。プラグインを上書きインストールしてください。",
                    exception);
            }
        }
        else
        {
            createdHandle = NvencNativeMethods.NvencCreate(
                device.NativePointer,
                _videoInfo.Width,
                _videoInfo.Height,
                fps,
                bitrate,
                codec,
                quality,
                0,
                rateControl,
                maxBitrate,
                bufferFormat,
                _settings.HevcAsync && _settings.Codec == NvencCodec.H265 ? 1 : 0,
                _settings.EnableDebugLog ? 1 : 0,
                _outputPath);
        }

        if (createdHandle == IntPtr.Zero)
        {
            throw new InvalidOperationException("NVENC 初期化に失敗しました。");
        }

        var error = GetNativeError(createdHandle);
        if (!string.IsNullOrWhiteSpace(error))
        {
            NvencNativeMethods.NvencDestroy(createdHandle);
            throw new InvalidOperationException(error);
        }

        Volatile.Write(ref _encoderHandle, createdHandle);

        if (_pendingAudio.Count > 0)
        {
            var buffer = _pendingAudio.ToArray();
            _pendingAudio.Clear();
            WriteAudioInternal(createdHandle, buffer);
        }
    }

    private void WriteAudioInternal(IntPtr handle, float[] samples)
    {
        var sampleRate = Math.Max(8000, _videoInfo.Hz);
        var result = NvencNativeMethods.NvencWriteAudio(handle, samples, samples.Length, sampleRate, _audioChannels);
        if (result == 0)
        {
            throw new InvalidOperationException(GetNativeError(handle));
        }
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

    private static int ResolveBufferFormat(ID3D11Texture2D texture)
    {
        var format = texture.Description.Format;
        return format switch
        {
            Format.B8G8R8A8_UNorm => NvencBufferFormat.ARGB,
            Format.B8G8R8A8_UNorm_SRgb => NvencBufferFormat.ARGB,
            Format.R8G8B8A8_UNorm => NvencBufferFormat.ABGR,
            Format.R8G8B8A8_UNorm_SRgb => NvencBufferFormat.ABGR,
            _ => NvencBufferFormat.ARGB,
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

    private int GetTargetBitrateKbps()
    {
        if (_settings.RateControl != NvencRateControl.YouTubeRecommended)
        {
            return Math.Clamp(_settings.BitrateKbps, 100, 200000);
        }

        var height = Math.Max(1, _videoInfo.Height);
        var highFps = _videoInfo.FPS >= 48;
        return height switch
        {
            >= 2160 => (highFps ? 60 : 40) * 1000,
            >= 1440 => (highFps ? 24 : 16) * 1000,
            >= 1080 => (highFps ? 12 : 8) * 1000,
            >= 720 => highFps ? 7500 : 5000,
            _ => (highFps ? 4 : 3) * 1000,
        };
    }

    private void EnsureNotDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(NvencVideoFileWriter));
        }
    }

    private static class NvencBufferFormat
    {
        public const int ARGB = 0x01000000;
        public const int ABGR = 0x10000000;
    }
}
