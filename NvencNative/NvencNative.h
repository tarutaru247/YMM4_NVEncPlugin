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
    int reserved;
    int lookaheadDepth;
    int spatialAq;
    int temporalAq;
    int aqStrength;
    int multiPass;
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

    __declspec(dllexport) int NvencMp4MuxerSetCodecPrivate(void* handle, const uint8_t* data, uint32_t size);

    __declspec(dllexport) int NvencMp4MuxerWriteVideoPacket(void* handle, const uint8_t* data, uint32_t size, int isKeyframe);

    __declspec(dllexport) int NvencMp4MuxerFinalize(void* handle);
}
