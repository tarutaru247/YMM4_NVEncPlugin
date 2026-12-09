using System.Runtime.InteropServices;

namespace NVEncVideoWriterPlugin;

internal static class NvencNativeMethods
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct NvencEncoderOptions
    {
        public int Version;
        public int Size;
        public int Codec;
        public int Preset;
        public int Tuning;
        public int RateControl;
        public int BitrateKbps;
        public int MaxBitrateKbps;
        public int VbvBufferSizeKbps;
        public int QpI;
        public int QpP;
        public int QpB;
        public int GopLength;
        public int BFrames;
        public int LookaheadDepth;
        public int SpatialAq;
        public int TemporalAq;
        public int AqStrength;
        public int MultiPass;

        // v2 extended options
        public int Lossless;
        public int TargetQualityX256;
        public int EnableMinQp;
        public int MinQpI;
        public int MinQpP;
        public int MinQpB;
        public int EnableMaxQp;
        public int MaxQpI;
        public int MaxQpP;
        public int MaxQpB;
        public int EnableInitQp;
        public int InitQpI;
        public int InitQpP;
        public int InitQpB;
        public int VbvInitialDelayKbps;
        public int StrictGop;
        public int NonRefP;
        public int LookaheadLevel;
        public int WeightedPred;
        public int MvPrecision;
        public int CbQpOffset;
        public int CrQpOffset;

        public int OutputDepth;
        public int OutputCsp;
        public int Profile;
        public int Level;
        public int Tier;
        public int RefFrames;
        public int BRefMode;
        public int TfLevel;
        public int Cabac;
        public int Deblock;
        public int OutputAud;
        public int OutputPicStruct;
        public int RepeatHeaders;
        public int Bluray;
        public int CuMin;
        public int CuMax;
        public int PartSizeMin;
        public int PartSizeMax;
        public int Av1TileCols;
        public int Av1TileRows;
        public int SarWidth;
        public int SarHeight;

        // Color / VUI / Container
        public int ColorRange;
        public int ColorPrimaries;
        public int TransferChar;
        public int ColorMatrix;
        public int VideoFormat;
        public int ChromaLoc;
        public uint VideoTag;

        // HDR10 metadata
        public int HasMasteringDisplay;
        public int MdGx;
        public int MdGy;
        public int MdBx;
        public int MdBy;
        public int MdRx;
        public int MdRy;
        public int MdWpx;
        public int MdWpy;
        public uint MdMaxLuma;
        public uint MdMinLuma;
        public int HasMaxCll;
        public int MaxCll;
        public int MaxFall;

        // Audio
        public int AudioDisable;
        public int AudioBitrateKbps;

        // TrueHDR VPP
        public int EnableTrueHdr;
        public int TrueHdrContrast;
        public int TrueHdrSaturation;
        public int TrueHdrMiddleGray;
        public int TrueHdrMaxLuminance;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void NvencPacketCallback(
        IntPtr userData,
        ulong frameIndex,
        int isKeyframe,
        IntPtr data,
        uint size);

    [DllImport("NvencNative.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr NvencCreate(
        IntPtr device,
        int width,
        int height,
        int fps,
        int bitrateKbps,
        int codec,
        int quality,
        int fastPreset,
        int rateControlMode,
        int maxBitrateKbps,
        int bufferFormat,
        int hevcAsync,
        int enableDebugLog,
        string outputPath);

    [DllImport("NvencNative.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr NvencCreateWithOptions(
        IntPtr device,
        int width,
        int height,
        int fps,
        int bufferFormat,
        int hevcAsync,
        int enableDebugLog,
        string outputPath,
        ref NvencEncoderOptions options);

    [DllImport("NvencNative.dll")]
    public static extern int NvencEncode(IntPtr handle, IntPtr texture);

    [DllImport("NvencNative.dll")]
    public static extern int NvencEncodeRepeat(IntPtr handle);

    [DllImport("NvencNative.dll")]
    public static extern int NvencWriteAudio(IntPtr handle, float[] samples, int sampleCount, int sampleRate, int channels);

    [DllImport("NvencNative.dll")]
    public static extern int NvencFinalize(IntPtr handle);

    [DllImport("NvencNative.dll")]
    public static extern void NvencDestroy(IntPtr handle);

    [DllImport("NvencNative.dll")]
    public static extern IntPtr NvencGetLastError(IntPtr handle);

    [DllImport("NvencNative.dll")]
    public static extern IntPtr NvencPacketEncoderCreate(
        IntPtr device,
        int width,
        int height,
        int fps,
        int bitrateKbps,
        int codec,
        int quality,
        int fastPreset,
        int rateControlMode,
        int maxBitrateKbps,
        int bufferFormat,
        int hevcAsync,
        int enableDebugLog,
        NvencPacketCallback callback,
        IntPtr userData);

    [DllImport("NvencNative.dll")]
    public static extern IntPtr NvencPacketEncoderCreateWithOptions(
        IntPtr device,
        int width,
        int height,
        int fps,
        int bufferFormat,
        int hevcAsync,
        int enableDebugLog,
        ref NvencEncoderOptions options,
        NvencPacketCallback callback,
        IntPtr userData);

    [DllImport("NvencNative.dll")]
    public static extern int NvencPacketEncoderBeginChunk(IntPtr handle, ulong startFrameIndex);

    [DllImport("NvencNative.dll")]
    public static extern int NvencPacketEncoderFlushChunk(IntPtr handle);

    [DllImport("NvencNative.dll")]
    public static extern int NvencPacketEncoderGetCodecPrivate(IntPtr handle, byte[] buffer, uint capacity, out uint outSize);

    [DllImport("NvencNative.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr NvencMp4MuxerCreate(
        int width,
        int height,
        int fps,
        int codec,
        int enableDebugLog,
        string outputPath);

    [DllImport("NvencNative.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr NvencMp4MuxerCreateWithOptions(
        int width,
        int height,
        int fps,
        int codec,
        int enableDebugLog,
        string outputPath,
        ref NvencEncoderOptions options);

    [DllImport("NvencNative.dll")]
    public static extern int NvencMp4MuxerSetCodecPrivate(IntPtr handle, byte[] data, uint size);

    [DllImport("NvencNative.dll")]
    public static extern int NvencMp4MuxerWriteVideoPacket(IntPtr handle, byte[] data, uint size, int isKeyframe);

    [DllImport("NvencNative.dll")]
    public static extern int NvencMp4MuxerWriteVideoPacketWithPts(IntPtr handle, byte[] data, uint size, int isKeyframe, long ptsFrameIndex);

    [DllImport("NvencNative.dll")]
    public static extern int NvencMp4MuxerFinalize(IntPtr handle);
}
