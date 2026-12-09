#pragma once

#include <stdint.h>

struct ID3D11Device;
struct ID3D11Texture2D;

struct NvencEncoderOptions
{
    int version;
    int size;
    int codec;
    int preset;
    int tuning;
    int rateControl;
    int bitrateKbps;
    int maxBitrateKbps;
    int vbvBufferSizeKbps;
    int qpI;
    int qpP;
    int qpB;
    int gopLength;
    int bFrames;
    int lookaheadDepth;
    int spatialAq;
    int temporalAq;
    int aqStrength;
    int multiPass;

    // v2 extended options
    int lossless;
    int targetQualityX256; // -1 = unset, otherwise 8.8 fixed point (e.g. 23.5 -> 6016)
    int enableMinQp;
    int minQpI;
    int minQpP;
    int minQpB;
    int enableMaxQp;
    int maxQpI;
    int maxQpP;
    int maxQpB;
    int enableInitQp;
    int initQpI;
    int initQpP;
    int initQpB;
    int vbvInitialDelayKbps;
    int strictGop;       // -1 = unset, 0/1
    int nonRefP;         // -1 = unset, 0/1
    int lookaheadLevel;  // -1 = unset, 0..3
    int weightedPred;    // -1 = unset, 0/1
    int mvPrecision;     // -1 = unset, 0..3
    int cbQpOffset;      // -1000 = unset
    int crQpOffset;      // -1000 = unset

    int outputDepth;     // 0 = auto (8), 8, 10
    int outputCsp;       // 0 = yuv420, 1 = yuv444
    int profile;         // 0 = auto, H264: 1=baseline,2=main,3=high,4=high444; HEVC: 1=main,2=main10,3=main444; AV1: 1=main
    int level;           // -1 = auto, NV_ENC_LEVEL_* enum value
    int tier;            // -1 = auto, 0 = main/0, 1 = high/1
    int refFrames;       // -1 = auto, 0..16
    int bRefMode;        // -1 = auto, 0=disabled, 1=each, 2=middle
    int tfLevel;         // -1 = auto, 0, 4
    int cabac;           // -1 = auto, 0=cavlc, 1=cabac
    int deblock;         // -1 = auto, 0=disable, 1=enable
    int outputAud;       // -1 = auto, 0/1
    int outputPicStruct; // -1 = auto, 0/1
    int repeatHeaders;   // -1 = auto, 0/1
    int bluray;          // 0/1
    int cuMin;           // -1 = auto, 0=8,1=16,2=32
    int cuMax;           // -1 = auto, 0=8,1=16,2=32
    int partSizeMin;     // -1 = auto, 0..4
    int partSizeMax;     // -1 = auto, 0..4
    int av1TileCols;     // 0 = auto
    int av1TileRows;     // 0 = auto
    int sarWidth;        // 0 = 1:1
    int sarHeight;       // 0 = 1:1

    // Color / VUI / Container
    int colorRange;      // -1 = auto, 0 = limited/tv, 1 = full/pc
    int colorPrimaries;  // -1 = auto, ITU-T H.273 value
    int transferChar;    // -1 = auto, ITU-T H.273 value
    int colorMatrix;     // -1 = auto, ITU-T H.273 value
    int videoFormat;     // -1 = auto, 0..5
    int chromaLoc;       // -1 = auto, 0..5
    uint32_t videoTag;   // 0 = auto, 4CC big-endian (e.g. 'hvc1')

    // HDR10 metadata
    int hasMasteringDisplay;
    int mdGx;
    int mdGy;
    int mdBx;
    int mdBy;
    int mdRx;
    int mdRy;
    int mdWpx;
    int mdWpy;
    uint32_t mdMaxLuma;
    uint32_t mdMinLuma;
    int hasMaxCll;
    int maxCll;
    int maxFall;

    // Audio
    int audioDisable;     // 0/1
    int audioBitrateKbps; // 0 = default (192)

    // TrueHDR VPP (--vpp-ngx-truehdr)
    int enableTrueHdr;
    int trueHdrContrast;     // default 125
    int trueHdrSaturation;   // default 100
    int trueHdrMiddleGray;   // default 44
    int trueHdrMaxLuminance; // default 1000
};

extern "C" {
    typedef void (__cdecl* NvencPacketCallback)(
        void* userData,
        uint64_t frameIndex,
        int isKeyframe,
        const uint8_t* data,
        uint32_t size);

    __declspec(dllexport) void* NvencCreate(
        ID3D11Device* device,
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
        const wchar_t* outputPath);

    __declspec(dllexport) void* NvencCreateWithOptions(
        ID3D11Device* device,
        int width,
        int height,
        int fps,
        int bufferFormat,
        int hevcAsync,
        int enableDebugLog,
        const wchar_t* outputPath,
        const NvencEncoderOptions* options);

    __declspec(dllexport) int NvencEncode(void* handle, ID3D11Texture2D* texture);

    __declspec(dllexport) int NvencEncodeRepeat(void* handle);

    __declspec(dllexport) int NvencWriteAudio(void* handle, const float* samples, int sampleCount, int sampleRate, int channels);

    __declspec(dllexport) int NvencFinalize(void* handle);

    __declspec(dllexport) void NvencDestroy(void* handle);

    __declspec(dllexport) const wchar_t* NvencGetLastError(void* handle);

    __declspec(dllexport) void* NvencPacketEncoderCreate(
        ID3D11Device* device,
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
        void* userData);

    __declspec(dllexport) void* NvencPacketEncoderCreateWithOptions(
        ID3D11Device* device,
        int width,
        int height,
        int fps,
        int bufferFormat,
        int hevcAsync,
        int enableDebugLog,
        const NvencEncoderOptions* options,
        NvencPacketCallback callback,
        void* userData);

    __declspec(dllexport) int NvencPacketEncoderBeginChunk(void* handle, uint64_t startFrameIndex);

    __declspec(dllexport) int NvencPacketEncoderFlushChunk(void* handle);

    __declspec(dllexport) int NvencPacketEncoderGetCodecPrivate(void* handle, uint8_t* buffer, uint32_t capacity, uint32_t* outSize);

    __declspec(dllexport) void* NvencMp4MuxerCreate(
        int width,
        int height,
        int fps,
        int codec,
        int enableDebugLog,
        const wchar_t* outputPath);

    __declspec(dllexport) void* NvencMp4MuxerCreateWithOptions(
        int width,
        int height,
        int fps,
        int codec,
        int enableDebugLog,
        const wchar_t* outputPath,
        const NvencEncoderOptions* options);

    __declspec(dllexport) int NvencMp4MuxerSetCodecPrivate(void* handle, const uint8_t* data, uint32_t size);

    __declspec(dllexport) int NvencMp4MuxerWriteVideoPacket(void* handle, const uint8_t* data, uint32_t size, int isKeyframe);

    __declspec(dllexport) int NvencMp4MuxerWriteVideoPacketWithPts(void* handle, const uint8_t* data, uint32_t size, int isKeyframe, int64_t ptsFrameIndex);

    __declspec(dllexport) int NvencMp4MuxerFinalize(void* handle);
}
