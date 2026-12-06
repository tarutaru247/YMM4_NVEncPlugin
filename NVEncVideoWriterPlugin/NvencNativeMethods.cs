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
        public int Reserved;
        public int LookaheadDepth;
        public int SpatialAq;
        public int TemporalAq;
        public int AqStrength;
        public int MultiPass;
    }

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
}
