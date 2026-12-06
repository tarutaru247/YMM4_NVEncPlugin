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
}
