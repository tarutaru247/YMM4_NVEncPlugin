#include "NvencNative.h"

#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <dxgi.h>
#include <d3dcompiler.h>
#include <string>
#include <vector>
#include <algorithm>
#include <deque>
#include <mutex>
#include <condition_variable>
#include <thread>
#include <atomic>

#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <mftransform.h>

#include "nvEncodeAPI.h"

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mfuuid.lib")
#pragma comment(lib, "mf.lib")

namespace
{
    constexpr int kCodecH264 = 0;
    constexpr int kCodecHevc = 1;
    constexpr int kCodecAv1 = 2;

    struct FileWriter
    {
        static constexpr size_t kBufferCapacity = 1024 * 1024;
        HANDLE handle = INVALID_HANDLE_VALUE;
        uint64_t position = 0;
        std::vector<uint8_t> buffer;

        bool Open(const std::wstring& path)
        {
            handle = CreateFileW(
                path.c_str(),
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ,
                nullptr,
                CREATE_ALWAYS,
                FILE_ATTRIBUTE_NORMAL,
                nullptr);
            if (handle == INVALID_HANDLE_VALUE)
            {
                return false;
            }
            position = 0;
            buffer.clear();
            buffer.reserve(kBufferCapacity);
            return true;
        }

        bool IsOpen() const
        {
            return handle != INVALID_HANDLE_VALUE;
        }

        bool WriteRaw(const void* data, size_t size)
        {
            const uint8_t* ptr = static_cast<const uint8_t*>(data);
            size_t remaining = size;
            while (remaining > 0)
            {
                DWORD chunk = static_cast<DWORD>(std::min<size_t>(remaining, 0x40000000u));
                DWORD written = 0;
                if (!WriteFile(handle, ptr, chunk, &written, nullptr) || written != chunk)
                {
                    return false;
                }
                ptr += written;
                remaining -= written;
            }
            return true;
        }

        bool Flush()
        {
            if (!IsOpen() || buffer.empty())
            {
                return IsOpen();
            }
            if (!WriteRaw(buffer.data(), buffer.size()))
            {
                return false;
            }
            buffer.clear();
            return true;
        }

        bool Write(const void* data, size_t size)
        {
            if (!IsOpen())
            {
                return false;
            }
            if (size == 0)
            {
                return true;
            }
            if (size >= kBufferCapacity)
            {
                if (!Flush() || !WriteRaw(data, size))
                {
                    return false;
                }
                position += size;
                return true;
            }
            if (buffer.size() + size > kBufferCapacity)
            {
                if (!Flush())
                {
                    return false;
                }
            }
            const uint8_t* bytes = static_cast<const uint8_t*>(data);
            buffer.insert(buffer.end(), bytes, bytes + size);
            position += size;
            return true;
        }

        bool Seek(uint64_t pos)
        {
            if (!IsOpen())
            {
                return false;
            }
            if (!Flush())
            {
                return false;
            }
            LARGE_INTEGER li{};
            li.QuadPart = static_cast<LONGLONG>(pos);
            if (!SetFilePointerEx(handle, li, nullptr, FILE_BEGIN))
            {
                return false;
            }
            position = pos;
            return true;
        }

        uint64_t Tell() const
        {
            return position;
        }

        void Close()
        {
            if (IsOpen())
            {
                Flush();
                CloseHandle(handle);
                handle = INVALID_HANDLE_VALUE;
                buffer.clear();
            }
        }
    };

    struct Mp4Buffer
    {
        std::vector<uint8_t> data;

        void WriteU8(uint8_t value) { data.push_back(value); }

        void WriteU16(uint16_t value)
        {
            data.push_back(static_cast<uint8_t>((value >> 8) & 0xFF));
            data.push_back(static_cast<uint8_t>(value & 0xFF));
        }

        void WriteU32(uint32_t value)
        {
            data.push_back(static_cast<uint8_t>((value >> 24) & 0xFF));
            data.push_back(static_cast<uint8_t>((value >> 16) & 0xFF));
            data.push_back(static_cast<uint8_t>((value >> 8) & 0xFF));
            data.push_back(static_cast<uint8_t>(value & 0xFF));
        }

        void WriteU24(uint32_t value)
        {
            data.push_back(static_cast<uint8_t>((value >> 16) & 0xFF));
            data.push_back(static_cast<uint8_t>((value >> 8) & 0xFF));
            data.push_back(static_cast<uint8_t>(value & 0xFF));
        }

        void WriteU64(uint64_t value)
        {
            for (int i = 7; i >= 0; --i)
            {
                data.push_back(static_cast<uint8_t>((value >> (i * 8)) & 0xFF));
            }
        }

        void WriteString4(const char* value)
        {
            data.push_back(static_cast<uint8_t>(value[0]));
            data.push_back(static_cast<uint8_t>(value[1]));
            data.push_back(static_cast<uint8_t>(value[2]));
            data.push_back(static_cast<uint8_t>(value[3]));
        }

        void WriteBytes(const std::vector<uint8_t>& bytes)
        {
            data.insert(data.end(), bytes.begin(), bytes.end());
        }

        size_t BeginBox(const char* type)
        {
            size_t start = data.size();
            WriteU32(0);
            WriteString4(type);
            return start;
        }

        void EndBox(size_t start)
        {
            uint32_t size = static_cast<uint32_t>(data.size() - start);
            data[start + 0] = static_cast<uint8_t>((size >> 24) & 0xFF);
            data[start + 1] = static_cast<uint8_t>((size >> 16) & 0xFF);
            data[start + 2] = static_cast<uint8_t>((size >> 8) & 0xFF);
            data[start + 3] = static_cast<uint8_t>(size & 0xFF);
        }
    };

    struct EncoderState
    {
        HMODULE nvencModule = nullptr;
        NVENCSTATUS(NVENCAPI* createInstance)(NV_ENCODE_API_FUNCTION_LIST*) = nullptr;
        NV_ENCODE_API_FUNCTION_LIST funcs{};
        void* session = nullptr;
        NV_ENC_INITIALIZE_PARAMS initParams{};
        NV_ENC_CONFIG config{};
        NV_ENC_OUTPUT_PTR bitstream = nullptr;
        std::vector<NV_ENC_OUTPUT_PTR> asyncBitstreams;
        std::vector<HANDLE> asyncEvents;
        std::vector<bool> asyncPending;
        std::vector<NV_ENC_INPUT_PTR> asyncMappedInputs;
        uint32_t asyncDepth = 0;
        size_t asyncIndex = 0;
        bool asyncEnabled = false;
        NV_ENC_BUFFER_FORMAT bufferFormat = NV_ENC_BUFFER_FORMAT_ARGB;
        NV_ENC_BUFFER_FORMAT originalBufferFormat = NV_ENC_BUFFER_FORMAT_ARGB;
        int fastPreset = 0;
        ID3D11Device* device = nullptr;
        ID3D11DeviceContext* deviceContext = nullptr;
        ID3D11VideoDevice* videoDevice = nullptr;
        ID3D11VideoContext* videoContext = nullptr;
        ID3D11VideoProcessorEnumerator* videoEnumerator = nullptr;
        ID3D11VideoProcessor* videoProcessor = nullptr;
        ID3D11Texture2D* nv12Texture = nullptr;
        ID3D11VideoProcessorOutputView* vpOutputView = nullptr;
        NV_ENC_REGISTERED_PTR registeredNv12 = nullptr;
        std::vector<ID3D11Texture2D*> rgbTextures;
        std::vector<NV_ENC_REGISTERED_PTR> registeredRgbs;
        size_t lastEncodedRgbSlot = 0;
        bool hasLastEncodedRgb = false;
        bool enableTrueHdr = false;
        int trueHdrContrast = 125;
        int trueHdrSaturation = 100;
        int trueHdrMiddleGray = 44;
        int trueHdrMaxLuminance = 1000;
        HMODULE d3dCompilerModule = nullptr;
        ID3D11ComputeShader* trueHdrShader = nullptr;
        ID3D11Buffer* trueHdrCBuffer = nullptr;
        std::vector<ID3D11Texture2D*> trueHdrTextures;
        std::vector<ID3D11UnorderedAccessView*> trueHdrUavs;
        std::vector<NV_ENC_REGISTERED_PTR> registeredTrueHdrs;
        size_t lastEncodedTrueHdrSlot = 0;
        bool hasLastEncodedTrueHdr = false;
        NV_ENC_REGISTERED_PTR lastEncodedRegistered = nullptr;
        NV_ENC_BUFFER_FORMAT lastEncodedBufferFormat = NV_ENC_BUFFER_FORMAT_ARGB;
        std::mutex fileMutex;
        std::mutex logMutex;
        std::mutex errorMutex;
        std::mutex writerMutex;
        std::condition_variable writerCv;
        std::condition_variable writerSpaceCv;
        size_t sampleQueueBytes = 0;
        static constexpr size_t kMaxSampleQueueBytes = 256u * 1024u * 1024u;
        std::thread writerThread;
        std::atomic_bool writerStarted = false;
        bool writerStop = false;
        std::atomic_bool writerError = false;
        struct EncodedSample
        {
            std::vector<uint8_t> data;
            bool keyframe = false;
            bool isAudio = false;
            uint32_t audioDuration = 0;
            int64_t pts = -1;
        };
        std::deque<EncodedSample> sampleQueue;
        int width = 0;
        int height = 0;
        int fps = 30;
        uint64_t frameIndex = 0;
        bool writerInitialized = false;
        bool mp4Finalized = false;
        bool packetMode = false;
        bool forceNextIdr = false;
        NvencPacketCallback packetCallback = nullptr;
        void* packetUserData = nullptr;
        int codec = kCodecH264;
        FileWriter file;
        uint64_t mdatHeaderOffset = 0;
        uint64_t mdatLargeSizeOffset = 0;
        uint64_t mdatDataOffset = 0;
        std::vector<uint32_t> sampleSizes;
        std::vector<uint64_t> sampleOffsets;
        std::vector<int64_t> samplePts;
        std::vector<uint32_t> syncSamples;
        std::vector<uint8_t> codecPrivate;
        uint32_t videoTag = 0;
        int colorRange = -1;
        int colorPrimaries = -1;
        int transferChar = -1;
        int colorMatrix = -1;
        bool hasMasteringDisplay = false;
        MASTERING_DISPLAY_INFO masteringDisplay{};
        bool hasMaxCll = false;
        CONTENT_LIGHT_LEVEL maxCll{};
        bool mfStarted = false;
        bool comInitialized = false;
        bool audioInitialized = false;
        bool audioDisable = false;
        int audioSampleRate = 0;
        int audioChannels = 0;
        uint32_t audioBitrate = 192000;
        uint64_t audioSampleTotal = 0;
        uint64_t audioFrameIndex = 0;
        std::vector<int16_t> audioPcmBuffer;
        size_t audioPcmRead = 0;
        std::vector<uint32_t> audioSampleSizes;
        std::vector<uint64_t> audioSampleOffsets;
        std::vector<uint32_t> audioSampleDurations;
        std::vector<uint8_t> audioSpecificConfig;
        IMFTransform* aacEncoder = nullptr;
        std::wstring outputPath;
        std::wstring lastError;
        bool logEnabled = false;
        HANDLE logFile = INVALID_HANDLE_VALUE;
    };

    bool IsHevc(const EncoderState* state)
    {
        return state && state->codec == kCodecHevc;
    }

    bool IsAv1(const EncoderState* state)
    {
        return state && state->codec == kCodecAv1;
    }

    struct Av1SequenceHeaderInfo;
    bool ExtractAv1SequenceHeaderObu(const uint8_t* data, size_t size, std::vector<uint8_t>& outObu, Av1SequenceHeaderInfo& info);
    std::vector<uint8_t> BuildAv1CFromSequenceObu(const std::vector<uint8_t>& seqObu, const Av1SequenceHeaderInfo& info);

    std::vector<uint8_t> BuildAacSpecificConfig(int sampleRate, int channels);
    bool InitializeMp4Writer(EncoderState* state, int codec, const std::vector<uint8_t>& codecPrivate);
    bool ProcessEncodedBitstream(EncoderState* state, const uint8_t* data, size_t size, NV_ENC_PIC_TYPE picType, uint64_t outputTimeStamp);
    bool ConsumeAsyncBitstream(EncoderState* state, size_t index);
    bool InitializeAsyncResources(EncoderState* state, uint32_t depth);
    void ReleaseAsyncResources(EncoderState* state);
    bool DrainAsyncBitstreams(EncoderState* state);
    void OpenLog(EncoderState* state);
    void CloseLog(EncoderState* state);
    void LogLine(EncoderState* state, const std::wstring& line);
    bool ProcessAudioOutput(EncoderState* state);
    bool EncodeAudioFrame(EncoderState* state, const int16_t* pcm, uint32_t frameSamplesPerChannel);
    bool FlushAudio(EncoderState* state);
    bool EnsureRgbResource(EncoderState* state, ID3D11Texture2D* texture, size_t slot);
    bool EnsureTrueHdrResources(EncoderState* state, size_t slot);
    bool RunTrueHdr(EncoderState* state, ID3D11Texture2D* srcTexture, size_t slot);
    bool EnsureVideoProcessor(EncoderState* state);
    ID3D11Texture2D* ConvertToNv12(EncoderState* state, ID3D11Texture2D* texture);
    void StartWriterThread(EncoderState* state);
    void StopWriterThread(EncoderState* state);
    bool EnqueueSample(EncoderState* state, std::vector<uint8_t>&& payload, bool keyframe, bool isAudio, uint32_t audioDuration, int64_t pts = -1);

    void SetError(EncoderState* state, const std::wstring& message)
    {
        if (state)
        {
            {
                std::lock_guard<std::mutex> lock(state->errorMutex);
                state->lastError = message;
            }
            LogLine(state, L"[error] " + message);
        }
    }

    bool CheckStatus(EncoderState* state, NVENCSTATUS status, const wchar_t* message)
    {
        if (status == NV_ENC_SUCCESS)
        {
            return true;
        }

        std::wstring error = message;
        error += L" (";
        error += std::to_wstring(static_cast<int>(status));
        error += L")";
        SetError(state, error);
        return false;
    }

    void OpenLog(EncoderState* state)
    {
        if (!state || !state->logEnabled || state->logFile != INVALID_HANDLE_VALUE || state->outputPath.empty())
        {
            return;
        }

        std::wstring path = state->outputPath + L".nvenc_log.txt";
        state->logFile = CreateFileW(
            path.c_str(),
            FILE_APPEND_DATA,
            FILE_SHARE_READ,
            nullptr,
            OPEN_ALWAYS,
            FILE_ATTRIBUTE_NORMAL,
            nullptr);
    }

    void CloseLog(EncoderState* state)
    {
        if (!state || state->logFile == INVALID_HANDLE_VALUE)
        {
            return;
        }
        CloseHandle(state->logFile);
        state->logFile = INVALID_HANDLE_VALUE;
    }

    void LogLine(EncoderState* state, const std::wstring& line)
    {
        if (!state || !state->logEnabled)
        {
            return;
        }
        if (state->logFile == INVALID_HANDLE_VALUE)
        {
            OpenLog(state);
        }
        if (state->logFile == INVALID_HANDLE_VALUE)
        {
            return;
        }

        SYSTEMTIME st{};
        GetLocalTime(&st);
        wchar_t prefix[64]{};
        swprintf_s(prefix, L"%04u-%02u-%02u %02u:%02u:%02u.%03u [t%lu] ",
            st.wYear, st.wMonth, st.wDay,
            st.wHour, st.wMinute, st.wSecond, st.wMilliseconds,
            GetCurrentThreadId());

        std::wstring full = prefix + line + L"\r\n";
        int bytesNeeded = WideCharToMultiByte(CP_UTF8, 0, full.c_str(), static_cast<int>(full.size()), nullptr, 0, nullptr, nullptr);
        if (bytesNeeded <= 0)
        {
            return;
        }

        std::string utf8(bytesNeeded, '\0');
        WideCharToMultiByte(CP_UTF8, 0, full.c_str(), static_cast<int>(full.size()), &utf8[0], bytesNeeded, nullptr, nullptr);

        std::lock_guard<std::mutex> lock(state->logMutex);
        DWORD written = 0;
        WriteFile(state->logFile, utf8.data(), static_cast<DWORD>(utf8.size()), &written, nullptr);
    }

    int ClampInt(int value, int minValue, int maxValue)
    {
        if (value < minValue) return minValue;
        if (value > maxValue) return maxValue;
        return value;
    }

    float ClampFloat(float value, float minValue, float maxValue)
    {
        if (value < minValue) return minValue;
        if (value > maxValue) return maxValue;
        return value;
    }

    uint64_t MaxU64(uint64_t a, uint64_t b)
    {
        return a > b ? a : b;
    }

    bool WriteU32BE(FileWriter& file, uint32_t value)
    {
        uint8_t bytes[4] = {
            static_cast<uint8_t>((value >> 24) & 0xFF),
            static_cast<uint8_t>((value >> 16) & 0xFF),
            static_cast<uint8_t>((value >> 8) & 0xFF),
            static_cast<uint8_t>(value & 0xFF)
        };
        return file.Write(bytes, sizeof(bytes));
    }

    bool WriteU64BE(FileWriter& file, uint64_t value)
    {
        uint8_t bytes[8];
        for (int i = 7; i >= 0; --i)
        {
            bytes[7 - i] = static_cast<uint8_t>((value >> (i * 8)) & 0xFF);
        }
        return file.Write(bytes, sizeof(bytes));
    }

    bool WriteString4(FileWriter& file, const char* value)
    {
        return file.Write(value, 4);
    }

    void ApplyMuxerOptions(EncoderState* state, const NvencEncoderOptions* options)
    {
        if (!state || !options)
        {
            return;
        }
        state->videoTag = options->videoTag;
        state->colorRange = options->colorRange;
        state->colorPrimaries = options->colorPrimaries;
        state->transferChar = options->transferChar;
        state->colorMatrix = options->colorMatrix;
        state->hasMasteringDisplay = options->hasMasteringDisplay != 0;
        if (state->hasMasteringDisplay)
        {
            state->masteringDisplay.g.x = static_cast<uint16_t>(options->mdGx);
            state->masteringDisplay.g.y = static_cast<uint16_t>(options->mdGy);
            state->masteringDisplay.b.x = static_cast<uint16_t>(options->mdBx);
            state->masteringDisplay.b.y = static_cast<uint16_t>(options->mdBy);
            state->masteringDisplay.r.x = static_cast<uint16_t>(options->mdRx);
            state->masteringDisplay.r.y = static_cast<uint16_t>(options->mdRy);
            state->masteringDisplay.whitePoint.x = static_cast<uint16_t>(options->mdWpx);
            state->masteringDisplay.whitePoint.y = static_cast<uint16_t>(options->mdWpy);
            state->masteringDisplay.maxLuma = options->mdMaxLuma;
            state->masteringDisplay.minLuma = options->mdMinLuma;
        }
        state->hasMaxCll = options->hasMaxCll != 0;
        if (state->hasMaxCll)
        {
            state->maxCll.maxContentLightLevel = static_cast<uint16_t>(options->maxCll);
            state->maxCll.maxPicAverageLightLevel = static_cast<uint16_t>(options->maxFall);
        }
        state->audioDisable = options->audioDisable != 0;
        if (options->audioBitrateKbps > 0)
        {
            state->audioBitrate = static_cast<uint32_t>(options->audioBitrateKbps) * 1000u;
        }
    }

    bool WriteFtyp(FileWriter& file, int codec, uint32_t videoTag = 0)
    {
        char tagBuf[5]{};
        const char* brand = "avc1";
        if (videoTag != 0)
        {
            tagBuf[0] = static_cast<char>((videoTag >> 24) & 0xFF);
            tagBuf[1] = static_cast<char>((videoTag >> 16) & 0xFF);
            tagBuf[2] = static_cast<char>((videoTag >> 8) & 0xFF);
            tagBuf[3] = static_cast<char>(videoTag & 0xFF);
            brand = tagBuf;
        }
        else if (codec == kCodecHevc)
        {
            brand = "hvc1";
        }
        else if (codec == kCodecAv1)
        {
            brand = "av01";
        }
        const uint32_t boxSize = 32;
        return WriteU32BE(file, boxSize)
            && WriteString4(file, "ftyp")
            && WriteString4(file, "isom")
            && WriteU32BE(file, 0x00000200)
            && WriteString4(file, "isom")
            && WriteString4(file, "iso2")
            && WriteString4(file, brand)
            && WriteString4(file, "mp41");
    }

    bool InitializeMp4Writer(EncoderState* state, int codec, const std::vector<uint8_t>& codecPrivate)
    {
        if (state->writerInitialized)
        {
            if (!codecPrivate.empty() && state->codecPrivate.empty())
            {
                state->codecPrivate = codecPrivate;
            }
            return true;
        }

        if (!state->file.Open(state->outputPath))
        {
            SetError(state, L"Failed to open output file.");
            return false;
        }

        state->codec = codec;
        if (!codecPrivate.empty())
        {
            state->codecPrivate = codecPrivate;
        }

        if (!WriteFtyp(state->file, codec, state->videoTag))
        {
            SetError(state, L"Failed to write ftyp.");
            return false;
        }

        state->mdatHeaderOffset = state->file.Tell();
        if (!WriteU32BE(state->file, 1) || !WriteString4(state->file, "mdat"))
        {
            SetError(state, L"Failed to write mdat header.");
            return false;
        }

        state->mdatLargeSizeOffset = state->file.Tell();
        if (!WriteU64BE(state->file, 0))
        {
            SetError(state, L"Failed to write mdat size.");
            return false;
        }

        state->mdatDataOffset = state->file.Tell();
        state->writerInitialized = true;
        return true;
    }

    bool InitializeAudioEncoder(EncoderState* state, int sampleRate, int channels)
    {
        if (!state)
        {
            return false;
        }

        if (state->audioInitialized)
        {
            if (state->audioSampleRate != sampleRate || state->audioChannels != channels)
            {
                SetError(state, L"Audio format mismatch.");
                return false;
            }
            return true;
        }

        HRESULT hr = MFStartup(MF_VERSION);
        if (FAILED(hr))
        {
            SetError(state, L"MFStartup failed.");
            return false;
        }
        state->mfStarted = true;

        HRESULT coHr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        if (SUCCEEDED(coHr))
        {
            state->comInitialized = true;
        }

        MFT_REGISTER_TYPE_INFO inputType = { MFMediaType_Audio, MFAudioFormat_PCM };
        MFT_REGISTER_TYPE_INFO outputType = { MFMediaType_Audio, MFAudioFormat_AAC };
        IMFActivate** activates = nullptr;
        UINT32 count = 0;
        hr = MFTEnumEx(
            MFT_CATEGORY_AUDIO_ENCODER,
            MFT_ENUM_FLAG_ALL,
            &inputType,
            &outputType,
            &activates,
            &count);

        if (FAILED(hr) || count == 0)
        {
            if (activates)
            {
                CoTaskMemFree(activates);
            }
            SetError(state, L"AAC encoder not found.");
            return false;
        }

        hr = activates[0]->ActivateObject(IID_PPV_ARGS(&state->aacEncoder));
        for (UINT32 i = 0; i < count; ++i)
        {
            activates[i]->Release();
        }
        CoTaskMemFree(activates);

        if (FAILED(hr))
        {
            SetError(state, L"Failed to activate AAC encoder.");
            return false;
        }

        IMFMediaType* inType = nullptr;
        hr = MFCreateMediaType(&inType);
        if (FAILED(hr))
        {
            SetError(state, L"MFCreateMediaType failed.");
            return false;
        }
        inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
        inType->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM);
        inType->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, sampleRate);
        inType->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, channels);
        inType->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
        inType->SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, static_cast<UINT32>(channels * 2));
        inType->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, static_cast<UINT32>(sampleRate * channels * 2));

        hr = state->aacEncoder->SetInputType(0, inType, 0);
        inType->Release();
        if (FAILED(hr))
        {
            SetError(state, L"AAC SetInputType failed.");
            return false;
        }

        auto trySetAudioOutput = [&](uint32_t bitrateBps) -> HRESULT
        {
            IMFMediaType* outType = nullptr;
            HRESULT localHr = MFCreateMediaType(&outType);
            if (FAILED(localHr))
            {
                return localHr;
            }
            outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
            outType->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_AAC);
            outType->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, sampleRate);
            outType->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, channels);
            outType->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
            outType->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, bitrateBps / 8);
            outType->SetUINT32(MF_MT_AAC_PAYLOAD_TYPE, 0);
            outType->SetUINT32(MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29);

            localHr = state->aacEncoder->SetOutputType(0, outType, 0);
            outType->Release();
            return localHr;
        };

        hr = trySetAudioOutput(state->audioBitrate);
        if (FAILED(hr))
        {
            // Windows Media Foundation AAC encoder typically supports 96/128/160/192 kbps.
            static constexpr uint32_t kFallbackBitrates[] = { 192000u, 160000u, 128000u, 96000u };
            for (uint32_t candidate : kFallbackBitrates)
            {
                if (candidate == state->audioBitrate)
                {
                    continue;
                }
                if (candidate > state->audioBitrate && state->audioBitrate >= 96000u)
                {
                    continue;
                }
                hr = trySetAudioOutput(candidate);
                if (SUCCEEDED(hr))
                {
                    LogLine(state, L"AAC bitrate fallback: requested=" + std::to_wstring(state->audioBitrate)
                        + L" -> actual=" + std::to_wstring(candidate));
                    state->audioBitrate = candidate;
                    break;
                }
            }
        }
        if (FAILED(hr))
        {
            SetError(state, L"AAC SetOutputType failed.");
            return false;
        }

        state->audioSpecificConfig = BuildAacSpecificConfig(sampleRate, channels);

        state->aacEncoder->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        state->aacEncoder->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);

        state->audioSampleRate = sampleRate;
        state->audioChannels = channels;
        state->audioInitialized = true;
        return true;
    }

    bool ProcessAudioOutput(EncoderState* state)
    {
        if (!state || !state->aacEncoder)
        {
            return false;
        }

        MFT_OUTPUT_STREAM_INFO info{};
        HRESULT hr = state->aacEncoder->GetOutputStreamInfo(0, &info);
        if (FAILED(hr))
        {
            SetError(state, L"AAC GetOutputStreamInfo failed.");
            return false;
        }
        if (info.cbSize == 0)
        {
            info.cbSize = 4096;
        }

        while (true)
        {
            IMFSample* outSample = nullptr;
            IMFMediaBuffer* buffer = nullptr;

            hr = MFCreateSample(&outSample);
            if (FAILED(hr))
            {
                SetError(state, L"MFCreateSample failed.");
                return false;
            }

            hr = MFCreateMemoryBuffer(info.cbSize, &buffer);
            if (FAILED(hr))
            {
                outSample->Release();
                SetError(state, L"MFCreateMemoryBuffer failed.");
                return false;
            }
            outSample->AddBuffer(buffer);
            buffer->Release();

            MFT_OUTPUT_DATA_BUFFER output{};
            output.pSample = outSample;
            DWORD status = 0;
            hr = state->aacEncoder->ProcessOutput(0, 1, &output, &status);
            if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
            {
                IMFMediaType* newType = nullptr;
                if (SUCCEEDED(state->aacEncoder->GetOutputAvailableType(0, 0, &newType)))
                {
                    state->aacEncoder->SetOutputType(0, newType, 0);
                    newType->Release();
                }
                outSample->Release();
                continue;
            }
            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
            {
                outSample->Release();
                LogLine(state, L"audio output need more input");
                break;
            }
            if (FAILED(hr))
            {
                outSample->Release();
                SetError(state, L"AAC ProcessOutput failed.");
                return false;
            }

            IMFMediaBuffer* outBuffer = nullptr;
            hr = outSample->GetBufferByIndex(0, &outBuffer);
            if (FAILED(hr))
            {
                outSample->Release();
                SetError(state, L"AAC GetBuffer failed.");
                return false;
            }

            BYTE* data = nullptr;
            DWORD maxLen = 0;
            DWORD curLen = 0;
            hr = outBuffer->Lock(&data, &maxLen, &curLen);
            if (FAILED(hr))
            {
                outBuffer->Release();
                outSample->Release();
                SetError(state, L"AAC buffer lock failed.");
                return false;
            }

            if (curLen > 0)
            {
                if (!state->writerStarted)
                {
                    StartWriterThread(state);
                }
                if (state->writerError)
                {
                    outBuffer->Unlock();
                    outBuffer->Release();
                    outSample->Release();
                    SetError(state, L"Writer thread error.");
                    return false;
                }

                std::vector<uint8_t> payload(data, data + curLen);
                if (!EnqueueSample(state, std::move(payload), false, true, 1024))
                {
                    outBuffer->Unlock();
                    outBuffer->Release();
                    outSample->Release();
                    return false;
                }
            }

            outBuffer->Unlock();
            outBuffer->Release();
            outSample->Release();
        }

        return true;
    }

    bool EncodeAudioFrame(EncoderState* state, const int16_t* pcm, uint32_t frameSamplesPerChannel)
    {
        if (!state || !state->aacEncoder)
        {
            return false;
        }

        const uint32_t channels = static_cast<uint32_t>(state->audioChannels);
        const uint32_t sampleCount = frameSamplesPerChannel * channels;
        const uint32_t byteCount = sampleCount * 2;

        IMFSample* sample = nullptr;
        IMFMediaBuffer* buffer = nullptr;
        HRESULT hr = MFCreateSample(&sample);
        if (FAILED(hr))
        {
            SetError(state, L"MFCreateSample failed.");
            return false;
        }

        hr = MFCreateMemoryBuffer(byteCount, &buffer);
        if (FAILED(hr))
        {
            sample->Release();
            SetError(state, L"MFCreateMemoryBuffer failed.");
            return false;
        }

        BYTE* dest = nullptr;
        DWORD maxLen = 0;
        DWORD curLen = 0;
        hr = buffer->Lock(&dest, &maxLen, &curLen);
        if (FAILED(hr))
        {
            buffer->Release();
            sample->Release();
            SetError(state, L"Audio buffer lock failed.");
            return false;
        }

        memcpy(dest, pcm, byteCount);
        buffer->Unlock();
        buffer->SetCurrentLength(byteCount);
        sample->AddBuffer(buffer);
        buffer->Release();

        const LONGLONG duration = static_cast<LONGLONG>(frameSamplesPerChannel) * 10000000LL / state->audioSampleRate;
        const LONGLONG time = static_cast<LONGLONG>(state->audioFrameIndex) * duration;
        sample->SetSampleTime(time);
        sample->SetSampleDuration(duration);
        state->audioFrameIndex++;

        hr = state->aacEncoder->ProcessInput(0, sample, 0);
        if (hr == MF_E_NOTACCEPTING)
        {
            if (!ProcessAudioOutput(state))
            {
                sample->Release();
                return false;
            }
            hr = state->aacEncoder->ProcessInput(0, sample, 0);
        }
        sample->Release();

        if (FAILED(hr))
        {
            SetError(state, L"AAC ProcessInput failed.");
            return false;
        }

        if (!ProcessAudioOutput(state))
        {
            return false;
        }

        return true;
    }

    bool FlushAudio(EncoderState* state)
    {
        if (!state || !state->audioInitialized || !state->aacEncoder)
        {
            return true;
        }

        LogLine(state, L"flush audio start");
        const uint32_t frameSamples = 1024;
        const uint32_t channels = static_cast<uint32_t>(state->audioChannels);
        const uint32_t frameCount = frameSamples * channels;

        if (state->audioPcmBuffer.size() > state->audioPcmRead)
        {
            size_t remain = state->audioPcmBuffer.size() - state->audioPcmRead;
            std::vector<int16_t> frame(frameCount, 0);
            size_t toCopy = std::min<size_t>(remain, frameCount);
            memcpy(frame.data(), state->audioPcmBuffer.data() + state->audioPcmRead, toCopy * sizeof(int16_t));
            if (!EncodeAudioFrame(state, frame.data(), frameSamples))
            {
                return false;
            }
            state->audioPcmRead += toCopy;
        }

        state->aacEncoder->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0);
        if (!ProcessAudioOutput(state))
        {
            return false;
        }

        LogLine(state, L"flush audio done");
        return true;
    }

    void WriteMatrix(Mp4Buffer& buffer)
    {
        buffer.WriteU32(0x00010000);
        buffer.WriteU32(0);
        buffer.WriteU32(0);
        buffer.WriteU32(0);
        buffer.WriteU32(0x00010000);
        buffer.WriteU32(0);
        buffer.WriteU32(0);
        buffer.WriteU32(0);
        buffer.WriteU32(0x40000000);
    }

    void WriteDescriptorSize(Mp4Buffer& buffer, size_t size)
    {
        uint8_t bytes[4] = {};
        int count = 0;
        do
        {
            bytes[count++] = static_cast<uint8_t>(size & 0x7F);
            size >>= 7;
        } while (size > 0 && count < 4);

        for (int i = count - 1; i >= 0; --i)
        {
            uint8_t value = bytes[i];
            if (i != 0)
            {
                value |= 0x80;
            }
            buffer.WriteU8(value);
        }
    }

    void WriteDescriptor(Mp4Buffer& buffer, uint8_t tag, const std::vector<uint8_t>& payload)
    {
        buffer.WriteU8(tag);
        WriteDescriptorSize(buffer, payload.size());
        buffer.WriteBytes(payload);
    }

    std::vector<uint8_t> BuildAacSpecificConfig(int sampleRate, int channels)
    {
        int sampleRateIndex = 3;
        struct RateMap { int rate; int index; };
        const RateMap rates[] = {
            { 96000, 0 }, { 88200, 1 }, { 64000, 2 }, { 48000, 3 }, { 44100, 4 }, { 32000, 5 },
            { 24000, 6 }, { 22050, 7 }, { 16000, 8 }, { 12000, 9 }, { 11025, 10 }, { 8000, 11 }, { 7350, 12 }
        };
        for (const auto& r : rates)
        {
            if (r.rate == sampleRate)
            {
                sampleRateIndex = r.index;
                break;
            }
        }

        const uint8_t audioObjectType = 2; // AAC LC
        const uint8_t channelConfig = static_cast<uint8_t>(ClampInt(channels, 1, 7));

        std::vector<uint8_t> asc;
        asc.resize(2);
        asc[0] = static_cast<uint8_t>((audioObjectType << 3) | ((sampleRateIndex & 0x0E) >> 1));
        asc[1] = static_cast<uint8_t>(((sampleRateIndex & 0x01) << 7) | (channelConfig << 3));
        return asc;
    }

    std::vector<uint8_t> BuildEsds(const std::vector<uint8_t>& asc, uint32_t bitrate)
    {
        Mp4Buffer esds;
        esds.WriteU32(0);

        Mp4Buffer decSpecific;
        decSpecific.WriteBytes(asc);

        Mp4Buffer decConfig;
        decConfig.WriteU8(0x40); // objectTypeIndication
        decConfig.WriteU8(0x15); // streamType audio
        decConfig.WriteU24(0);   // bufferSizeDB
        decConfig.WriteU32(bitrate);
        decConfig.WriteU32(bitrate);
        WriteDescriptor(decConfig, 0x05, decSpecific.data);

        Mp4Buffer slConfig;
        slConfig.WriteU8(0x02);

        Mp4Buffer esDesc;
        esDesc.WriteU16(1);
        esDesc.WriteU8(0);
        WriteDescriptor(esDesc, 0x04, decConfig.data);
        WriteDescriptor(esDesc, 0x06, slConfig.data);

        WriteDescriptor(esds, 0x03, esDesc.data);
        return esds.data;
    }

    void WriteStts(Mp4Buffer& buffer, const std::vector<uint32_t>& durations)
    {
        size_t sttsStart = buffer.BeginBox("stts");
        buffer.WriteU32(0);
        if (durations.empty())
        {
            buffer.WriteU32(0);
            buffer.EndBox(sttsStart);
            return;
        }

        struct Entry { uint32_t count; uint32_t duration; };
        std::vector<Entry> entries;
        for (uint32_t d : durations)
        {
            if (entries.empty() || entries.back().duration != d)
            {
                entries.push_back({ 1, d });
            }
            else
            {
                entries.back().count++;
            }
        }

        buffer.WriteU32(static_cast<uint32_t>(entries.size()));
        for (const auto& e : entries)
        {
            buffer.WriteU32(e.count);
            buffer.WriteU32(e.duration);
        }
        buffer.EndBox(sttsStart);
    }

    void AppendAudioTrak(Mp4Buffer& moov, const EncoderState* state, uint32_t trackId)
    {
        const uint32_t timescale = static_cast<uint32_t>(state->audioSampleRate);
        const uint64_t duration = state->audioSampleTotal;
        const uint32_t sampleCount = static_cast<uint32_t>(state->audioSampleSizes.size());
        const uint32_t channels = static_cast<uint32_t>(state->audioChannels);

        size_t trakStart = moov.BeginBox("trak");

        size_t tkhdStart = moov.BeginBox("tkhd");
        moov.WriteU32(0x00000007);
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU32(trackId);
        moov.WriteU32(0);
        moov.WriteU32(static_cast<uint32_t>(duration));
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU16(0);
        moov.WriteU16(0);
        moov.WriteU16(0x0100);
        moov.WriteU16(0);
        WriteMatrix(moov);
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.EndBox(tkhdStart);

        size_t mdiaStart = moov.BeginBox("mdia");

        size_t mdhdStart = moov.BeginBox("mdhd");
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU32(timescale);
        moov.WriteU32(static_cast<uint32_t>(duration));
        moov.WriteU16(0);
        moov.WriteU16(0);
        moov.EndBox(mdhdStart);

        size_t hdlrStart = moov.BeginBox("hdlr");
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteString4("soun");
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU32(0);
        const char handlerName[] = "SoundHandler";
        moov.data.insert(moov.data.end(), handlerName, handlerName + sizeof(handlerName));
        moov.EndBox(hdlrStart);

        size_t minfStart = moov.BeginBox("minf");

        size_t smhdStart = moov.BeginBox("smhd");
        moov.WriteU32(0);
        moov.WriteU16(0);
        moov.WriteU16(0);
        moov.EndBox(smhdStart);

        size_t dinfStart = moov.BeginBox("dinf");
        size_t drefStart = moov.BeginBox("dref");
        moov.WriteU32(0);
        moov.WriteU32(1);
        size_t urlStart = moov.BeginBox("url ");
        moov.WriteU32(0x00000001);
        moov.EndBox(urlStart);
        moov.EndBox(drefStart);
        moov.EndBox(dinfStart);

        size_t stblStart = moov.BeginBox("stbl");

        size_t stsdStart = moov.BeginBox("stsd");
        moov.WriteU32(0);
        moov.WriteU32(1);
        size_t mp4aStart = moov.BeginBox("mp4a");
        for (int i = 0; i < 6; ++i) moov.WriteU8(0);
        moov.WriteU16(1);
        moov.WriteU16(0);
        moov.WriteU16(0);
        moov.WriteU32(0);
        moov.WriteU16(static_cast<uint16_t>(channels));
        moov.WriteU16(16);
        moov.WriteU16(0);
        moov.WriteU16(0);
        moov.WriteU32(static_cast<uint32_t>(timescale) << 16);

        auto esds = BuildEsds(state->audioSpecificConfig, state->audioBitrate);
        size_t esdsStart = moov.BeginBox("esds");
        moov.WriteBytes(esds);
        moov.EndBox(esdsStart);

        moov.EndBox(mp4aStart);
        moov.EndBox(stsdStart);

        WriteStts(moov, state->audioSampleDurations);

        size_t stscStart = moov.BeginBox("stsc");
        moov.WriteU32(0);
        moov.WriteU32(1);
        moov.WriteU32(1);
        moov.WriteU32(1);
        moov.WriteU32(1);
        moov.EndBox(stscStart);

        size_t stszStart = moov.BeginBox("stsz");
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU32(sampleCount);
        for (uint32_t size : state->audioSampleSizes)
        {
            moov.WriteU32(size);
        }
        moov.EndBox(stszStart);

        bool useCo64 = false;
        for (uint64_t offset : state->audioSampleOffsets)
        {
            if (offset > 0xFFFFFFFFu)
            {
                useCo64 = true;
                break;
            }
        }
        size_t stcoStart = moov.BeginBox(useCo64 ? "co64" : "stco");
        moov.WriteU32(0);
        moov.WriteU32(sampleCount);
        if (useCo64)
        {
            for (uint64_t offset : state->audioSampleOffsets)
            {
                moov.WriteU64(offset);
            }
        }
        else
        {
            for (uint64_t offset : state->audioSampleOffsets)
            {
                moov.WriteU32(static_cast<uint32_t>(offset));
            }
        }
        moov.EndBox(stcoStart);

        moov.EndBox(stblStart);
        moov.EndBox(minfStart);
        moov.EndBox(mdiaStart);
        moov.EndBox(trakStart);
    }

    std::vector<uint8_t> BuildMoov(const EncoderState* state)
    {
        Mp4Buffer moov;

        const uint32_t timescale = 90000;
        const uint32_t fps = state->fps > 0 ? static_cast<uint32_t>(state->fps) : 30;
        const uint32_t frameDuration = timescale / fps;
        const uint32_t sampleCount = static_cast<uint32_t>(state->sampleSizes.size());
        const uint64_t videoDuration = static_cast<uint64_t>(frameDuration) * sampleCount;
        uint64_t audioDuration = 0;
        if (state->audioSampleRate > 0)
        {
            audioDuration = state->audioSampleTotal * timescale / static_cast<uint64_t>(state->audioSampleRate);
        }
        const uint64_t duration = MaxU64(videoDuration, audioDuration);

        size_t moovStart = moov.BeginBox("moov");

        size_t mvhdStart = moov.BeginBox("mvhd");
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU32(timescale);
        moov.WriteU32(static_cast<uint32_t>(duration));
        moov.WriteU32(0x00010000);
        moov.WriteU16(0);
        moov.WriteU16(0);
        moov.WriteU32(0);
        moov.WriteU32(0);
        WriteMatrix(moov);
        for (int i = 0; i < 6; ++i)
        {
            moov.WriteU32(0);
        }
        uint32_t nextTrackId = state->audioSampleSizes.empty() ? 2 : 3;
        moov.WriteU32(nextTrackId);
        moov.EndBox(mvhdStart);

        size_t trakStart = moov.BeginBox("trak");

        size_t tkhdStart = moov.BeginBox("tkhd");
        moov.WriteU32(0x00000007);
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU32(1);
        moov.WriteU32(0);
        moov.WriteU32(static_cast<uint32_t>(duration));
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU16(0);
        moov.WriteU16(0);
        moov.WriteU16(0);
        moov.WriteU16(0);
        WriteMatrix(moov);
        moov.WriteU32(static_cast<uint32_t>(state->width) << 16);
        moov.WriteU32(static_cast<uint32_t>(state->height) << 16);
        moov.EndBox(tkhdStart);

        size_t mdiaStart = moov.BeginBox("mdia");

        size_t mdhdStart = moov.BeginBox("mdhd");
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU32(timescale);
        moov.WriteU32(static_cast<uint32_t>(duration));
        moov.WriteU16(0);
        moov.WriteU16(0);
        moov.EndBox(mdhdStart);

        size_t hdlrStart = moov.BeginBox("hdlr");
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteString4("vide");
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU32(0);
        const char handlerName[] = "VideoHandler";
        moov.data.insert(moov.data.end(), handlerName, handlerName + sizeof(handlerName));
        moov.EndBox(hdlrStart);

        size_t minfStart = moov.BeginBox("minf");

        size_t vmhdStart = moov.BeginBox("vmhd");
        moov.WriteU32(0x00000001);
        moov.WriteU16(0);
        moov.WriteU16(0);
        moov.WriteU16(0);
        moov.WriteU16(0);
        moov.EndBox(vmhdStart);

        size_t dinfStart = moov.BeginBox("dinf");
        size_t drefStart = moov.BeginBox("dref");
        moov.WriteU32(0);
        moov.WriteU32(1);
        size_t urlStart = moov.BeginBox("url ");
        moov.WriteU32(0x00000001);
        moov.EndBox(urlStart);
        moov.EndBox(drefStart);
        moov.EndBox(dinfStart);

        size_t stblStart = moov.BeginBox("stbl");

        size_t stsdStart = moov.BeginBox("stsd");
        moov.WriteU32(0);
        moov.WriteU32(1);
        const char* sampleType = "avc1";
        const char* codecBox = "avcC";
        char customTagBuf[5]{};
        if (IsHevc(state))
        {
            sampleType = "hvc1";
            codecBox = "hvcC";
        }
        else if (IsAv1(state))
        {
            sampleType = "av01";
            codecBox = "av1C";
        }
        if (state->videoTag != 0)
        {
            customTagBuf[0] = static_cast<char>((state->videoTag >> 24) & 0xFF);
            customTagBuf[1] = static_cast<char>((state->videoTag >> 16) & 0xFF);
            customTagBuf[2] = static_cast<char>((state->videoTag >> 8) & 0xFF);
            customTagBuf[3] = static_cast<char>(state->videoTag & 0xFF);
            sampleType = customTagBuf;
        }
        size_t sampleEntryStart = moov.BeginBox(sampleType);
        for (int i = 0; i < 6; ++i) moov.WriteU8(0);
        moov.WriteU16(1);
        moov.WriteU16(0);
        moov.WriteU16(0);
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU16(static_cast<uint16_t>(state->width));
        moov.WriteU16(static_cast<uint16_t>(state->height));
        moov.WriteU32(0x00480000);
        moov.WriteU32(0x00480000);
        moov.WriteU32(0);
        moov.WriteU16(1);
        moov.WriteU8(0);
        for (int i = 0; i < 31; ++i) moov.WriteU8(0);
        moov.WriteU16(0x0018);
        moov.WriteU16(0xFFFF);

        size_t codecBoxStart = moov.BeginBox(codecBox);
        moov.WriteBytes(state->codecPrivate);
        moov.EndBox(codecBoxStart);

        if (state->colorPrimaries >= 0 || state->transferChar >= 0 || state->colorMatrix >= 0 || state->colorRange >= 0)
        {
            size_t colrStart = moov.BeginBox("colr");
            moov.WriteString4("nclx");
            moov.WriteU16(static_cast<uint16_t>(state->colorPrimaries >= 0 ? state->colorPrimaries : 2));
            moov.WriteU16(static_cast<uint16_t>(state->transferChar >= 0 ? state->transferChar : 2));
            moov.WriteU16(static_cast<uint16_t>(state->colorMatrix >= 0 ? state->colorMatrix : 2));
            moov.WriteU8(state->colorRange == 1 ? 0x80 : 0x00);
            moov.EndBox(colrStart);
        }

        if (state->hasMasteringDisplay)
        {
            size_t mdcvStart = moov.BeginBox("mdcv");
            moov.WriteU16(state->masteringDisplay.g.x);
            moov.WriteU16(state->masteringDisplay.g.y);
            moov.WriteU16(state->masteringDisplay.b.x);
            moov.WriteU16(state->masteringDisplay.b.y);
            moov.WriteU16(state->masteringDisplay.r.x);
            moov.WriteU16(state->masteringDisplay.r.y);
            moov.WriteU16(state->masteringDisplay.whitePoint.x);
            moov.WriteU16(state->masteringDisplay.whitePoint.y);
            moov.WriteU32(state->masteringDisplay.maxLuma);
            moov.WriteU32(state->masteringDisplay.minLuma);
            moov.EndBox(mdcvStart);
        }

        if (state->hasMaxCll)
        {
            size_t clliStart = moov.BeginBox("clli");
            moov.WriteU16(state->maxCll.maxContentLightLevel);
            moov.WriteU16(state->maxCll.maxPicAverageLightLevel);
            moov.EndBox(clliStart);
        }

        moov.EndBox(sampleEntryStart);
        moov.EndBox(stsdStart);

        size_t sttsStart = moov.BeginBox("stts");
        moov.WriteU32(0);
        moov.WriteU32(1);
        moov.WriteU32(sampleCount);
        moov.WriteU32(frameDuration);
        moov.EndBox(sttsStart);

        if (state->samplePts.size() == sampleCount && sampleCount > 0)
        {
            bool hasNonZeroOffset = false;
            int64_t basePts = state->samplePts[0];
            for (uint32_t i = 0; i < sampleCount; ++i)
            {
                if (state->samplePts[i] < basePts)
                {
                    basePts = state->samplePts[i];
                }
            }
            std::vector<int32_t> offsets(sampleCount, 0);
            for (uint32_t i = 0; i < sampleCount; ++i)
            {
                int64_t deltaFrames = (state->samplePts[i] - basePts) - static_cast<int64_t>(i);
                int32_t offset = static_cast<int32_t>(deltaFrames * static_cast<int64_t>(frameDuration));
                offsets[i] = offset;
                if (offset != 0)
                {
                    hasNonZeroOffset = true;
                }
            }
            if (hasNonZeroOffset)
            {
                struct CttsEntry { uint32_t count; int32_t offset; };
                std::vector<CttsEntry> cttsEntries;
                for (int32_t off : offsets)
                {
                    if (!cttsEntries.empty() && cttsEntries.back().offset == off)
                    {
                        cttsEntries.back().count++;
                    }
                    else
                    {
                        cttsEntries.push_back({ 1, off });
                    }
                }
                size_t cttsStart = moov.BeginBox("ctts");
                moov.WriteU32(0x01000000); // version=1 (signed offsets)
                moov.WriteU32(static_cast<uint32_t>(cttsEntries.size()));
                for (const auto& entry : cttsEntries)
                {
                    moov.WriteU32(entry.count);
                    moov.WriteU32(static_cast<uint32_t>(entry.offset));
                }
                moov.EndBox(cttsStart);
            }
        }

        size_t stscStart = moov.BeginBox("stsc");
        moov.WriteU32(0);
        moov.WriteU32(1);
        moov.WriteU32(1);
        moov.WriteU32(1);
        moov.WriteU32(1);
        moov.EndBox(stscStart);

        size_t stszStart = moov.BeginBox("stsz");
        moov.WriteU32(0);
        moov.WriteU32(0);
        moov.WriteU32(sampleCount);
        for (uint32_t size : state->sampleSizes)
        {
            moov.WriteU32(size);
        }
        moov.EndBox(stszStart);

        bool useCo64 = false;
        for (uint64_t offset : state->sampleOffsets)
        {
            if (offset > 0xFFFFFFFFu)
            {
                useCo64 = true;
                break;
            }
        }

        size_t stcoStart = moov.BeginBox(useCo64 ? "co64" : "stco");
        moov.WriteU32(0);
        moov.WriteU32(sampleCount);
        if (useCo64)
        {
            for (uint64_t offset : state->sampleOffsets)
            {
                moov.WriteU64(offset);
            }
        }
        else
        {
            for (uint64_t offset : state->sampleOffsets)
            {
                moov.WriteU32(static_cast<uint32_t>(offset));
            }
        }
        moov.EndBox(stcoStart);

        if (!state->syncSamples.empty())
        {
            size_t stssStart = moov.BeginBox("stss");
            moov.WriteU32(0);
            moov.WriteU32(static_cast<uint32_t>(state->syncSamples.size()));
            for (uint32_t sampleIndex : state->syncSamples)
            {
                moov.WriteU32(sampleIndex);
            }
            moov.EndBox(stssStart);
        }

        moov.EndBox(stblStart);
        moov.EndBox(minfStart);
        moov.EndBox(mdiaStart);
        moov.EndBox(trakStart);

        if (!state->audioSampleSizes.empty() && !state->audioSpecificConfig.empty())
        {
            AppendAudioTrak(moov, state, 2);
        }
        moov.EndBox(moovStart);

        return moov.data;
    }

    bool FinalizeMp4(EncoderState* state)
    {
        if (!state->writerInitialized || state->mp4Finalized)
        {
            return true;
        }

        LogLine(state, L"finalize mp4 start");
        if (!FlushAudio(state))
        {
            return false;
        }
        StopWriterThread(state);
        if (state->writerError)
        {
            if (state->lastError.empty())
            {
                SetError(state, L"Writer thread error.");
            }
            return false;
        }

        if (state->codecPrivate.empty())
        {
            SetError(state, L"Video codec header not found.");
            return false;
        }

        uint64_t dataEnd = state->file.Tell();

        auto moov = BuildMoov(state);
        if (!state->file.Write(moov.data(), moov.size()))
        {
            SetError(state, L"Failed to write moov.");
            return false;
        }

        uint64_t fileSize = state->file.Tell();
        uint64_t mdatSize = dataEnd - state->mdatHeaderOffset;
        if (!state->file.Seek(state->mdatLargeSizeOffset) || !WriteU64BE(state->file, mdatSize))
        {
            SetError(state, L"Failed to update mdat size.");
            return false;
        }

        if (!state->file.Flush() || !state->file.Seek(fileSize))
        {
            SetError(state, L"Failed to flush final MP4 data.");
            return false;
        }
        state->file.Close();
        state->mp4Finalized = true;
        LogLine(state, L"finalize mp4 done");
        return true;
    }

    struct NalUnit
    {
        const uint8_t* data = nullptr;
        size_t size = 0;
        uint8_t type = 0;
    };

    std::vector<NalUnit> ParseAnnexB(const uint8_t* data, size_t size, bool hevc)
    {
        std::vector<NalUnit> units;
        size_t i = 0;
        auto findStart = [&](size_t from) -> size_t
        {
            for (size_t j = from; j + 3 < size; ++j)
            {
                if (data[j] == 0 && data[j + 1] == 0)
                {
                    if (data[j + 2] == 1)
                    {
                        return j;
                    }
                    if (j + 3 < size && data[j + 2] == 0 && data[j + 3] == 1)
                    {
                        return j;
                    }
                }
            }
            return size;
        };

        while (i < size)
        {
            size_t start = findStart(i);
            if (start >= size)
            {
                break;
            }
            size_t scSize = (data[start + 2] == 1) ? 3 : 4;
            size_t nalStart = start + scSize;
            size_t next = findStart(nalStart);
            size_t nalEnd = (next < size) ? next : size;
            if (nalEnd > nalStart)
            {
                uint8_t type = 0;
                if (hevc)
                {
                    type = (data[nalStart] >> 1) & 0x3F;
                }
                else
                {
                    type = data[nalStart] & 0x1F;
                }
                units.push_back({ data + nalStart, nalEnd - nalStart, type });
            }
            i = nalEnd;
        }
        return units;
    }

    std::vector<uint8_t> BuildAvcC(const std::vector<uint8_t>& sps, const std::vector<uint8_t>& pps)
    {
        if (sps.size() < 4)
        {
            return {};
        }
        std::vector<uint8_t> avcc;
        avcc.push_back(1);
        avcc.push_back(sps[1]);
        avcc.push_back(sps[2]);
        avcc.push_back(sps[3]);
        avcc.push_back(0xFF); // lengthSizeMinusOne=3
        avcc.push_back(0xE1); // numOfSPS=1
        avcc.push_back(static_cast<uint8_t>((sps.size() >> 8) & 0xFF));
        avcc.push_back(static_cast<uint8_t>(sps.size() & 0xFF));
        avcc.insert(avcc.end(), sps.begin(), sps.end());
        avcc.push_back(1); // numOfPPS=1
        avcc.push_back(static_cast<uint8_t>((pps.size() >> 8) & 0xFF));
        avcc.push_back(static_cast<uint8_t>(pps.size() & 0xFF));
        avcc.insert(avcc.end(), pps.begin(), pps.end());
        return avcc;
    }

    struct HevcSpsInfo
    {
        uint8_t profileSpaceTierIdc = 1; // Main
        uint8_t profileCompatibility[4]{};
        uint8_t constraintIndicator[6]{};
        uint8_t levelIdc = 120; // 4.0
        uint8_t chromaFormat = 1; // 4:2:0
        uint8_t bitDepthLumaMinus8 = 0;
        uint8_t bitDepthChromaMinus8 = 0;
        uint8_t maxSubLayersMinus1 = 0;
        uint8_t temporalIdNested = 0;
    };

    bool ParseHevcSps(const std::vector<uint8_t>& sps, HevcSpsInfo& info)
    {
        if (sps.size() < 16)
        {
            return false;
        }
        // Strip emulation prevention bytes after 2-byte HEVC NAL header.
        std::vector<uint8_t> rbsp;
        rbsp.reserve(sps.size());
        for (size_t i = 2; i < sps.size(); ++i)
        {
            if (i + 2 < sps.size() && sps[i] == 0x00 && sps[i + 1] == 0x00 && sps[i + 2] == 0x03)
            {
                rbsp.push_back(0x00);
                rbsp.push_back(0x00);
                i += 2;
            }
            else
            {
                rbsp.push_back(sps[i]);
            }
        }
        if (rbsp.size() < 13)
        {
            return false;
        }

        size_t bitPos = 0;
        const size_t totalBits = rbsp.size() * 8;
        auto readBits = [&](uint32_t n, uint32_t& out) -> bool
        {
            if (n > 32 || bitPos + n > totalBits)
            {
                return false;
            }
            uint32_t v = 0;
            for (uint32_t k = 0; k < n; ++k)
            {
                uint8_t b = (rbsp[bitPos >> 3] >> (7 - (bitPos & 7))) & 1u;
                v = (v << 1) | b;
                ++bitPos;
            }
            out = v;
            return true;
        };
        auto readUe = [&](uint32_t& out) -> bool
        {
            uint32_t zeros = 0;
            uint32_t bit = 0;
            while (true)
            {
                if (!readBits(1, bit)) return false;
                if (bit != 0) break;
                ++zeros;
                if (zeros > 31) return false;
            }
            uint32_t suffix = 0;
            if (zeros > 0 && !readBits(zeros, suffix)) return false;
            out = ((1u << zeros) - 1u) + suffix;
            return true;
        };

        uint32_t vpsId = 0, maxSubLayersMinus1 = 0, temporalIdNested = 0;
        if (!readBits(4, vpsId) || !readBits(3, maxSubLayersMinus1) || !readBits(1, temporalIdNested))
        {
            return false;
        }
        info.maxSubLayersMinus1 = static_cast<uint8_t>(maxSubLayersMinus1 & 0x07);
        info.temporalIdNested = static_cast<uint8_t>(temporalIdNested & 0x01);

        // profile_tier_level starts at byte 1 of rbsp.
        info.profileSpaceTierIdc = rbsp[1];
        memcpy(info.profileCompatibility, &rbsp[2], 4);
        memcpy(info.constraintIndicator, &rbsp[6], 6);
        info.levelIdc = rbsp[12];
        bitPos = 13 * 8;

        if (maxSubLayersMinus1 > 0)
        {
            uint8_t subProf[8]{};
            uint8_t subLvl[8]{};
            for (uint32_t i = 0; i < maxSubLayersMinus1; ++i)
            {
                uint32_t p = 0, l = 0;
                if (!readBits(1, p) || !readBits(1, l)) return true;
                subProf[i] = static_cast<uint8_t>(p);
                subLvl[i] = static_cast<uint8_t>(l);
            }
            for (uint32_t i = maxSubLayersMinus1; i < 8; ++i)
            {
                uint32_t dummy = 0;
                if (!readBits(2, dummy)) return true;
            }
            for (uint32_t i = 0; i < maxSubLayersMinus1; ++i)
            {
                uint32_t dummy = 0;
                if (subProf[i])
                {
                    for (int k = 0; k < 11; ++k)
                    {
                        if (!readBits(8, dummy)) return true;
                    }
                }
                if (subLvl[i])
                {
                    if (!readBits(8, dummy)) return true;
                }
            }
        }

        uint32_t spsId = 0, chromaFormat = 1, w = 0, h = 0, confWin = 0;
        if (!readUe(spsId) || !readUe(chromaFormat)) return true;
        info.chromaFormat = static_cast<uint8_t>(chromaFormat & 0x03);
        if (chromaFormat == 3)
        {
            uint32_t sep = 0;
            if (!readBits(1, sep)) return true;
        }
        if (!readUe(w) || !readUe(h) || !readBits(1, confWin)) return true;
        if (confWin)
        {
            uint32_t dummy = 0;
            if (!readUe(dummy) || !readUe(dummy) || !readUe(dummy) || !readUe(dummy)) return true;
        }
        uint32_t bdLuma = 0, bdChroma = 0;
        if (readUe(bdLuma) && readUe(bdChroma))
        {
            info.bitDepthLumaMinus8 = static_cast<uint8_t>(bdLuma & 0x07);
            info.bitDepthChromaMinus8 = static_cast<uint8_t>(bdChroma & 0x07);
        }
        return true;
    }

    std::vector<uint8_t> BuildHvcC(const std::vector<uint8_t>& vps, const std::vector<uint8_t>& sps, const std::vector<uint8_t>& pps)
    {
        HevcSpsInfo info{};
        ParseHevcSps(sps, info);

        std::vector<uint8_t> hvcc;
        hvcc.reserve(64 + vps.size() + sps.size() + pps.size());

        hvcc.push_back(1); // configurationVersion
        hvcc.push_back(info.profileSpaceTierIdc);
        hvcc.insert(hvcc.end(), info.profileCompatibility, info.profileCompatibility + 4);
        hvcc.insert(hvcc.end(), info.constraintIndicator, info.constraintIndicator + 6);
        hvcc.push_back(info.levelIdc);
        hvcc.push_back(0xF0); // min_spatial_segmentation_idc (upper 4 bits set)
        hvcc.push_back(0);
        hvcc.push_back(0xFC); // parallelismType
        hvcc.push_back(static_cast<uint8_t>(0xFC | (info.chromaFormat & 0x03)));
        hvcc.push_back(static_cast<uint8_t>(0xF8 | (info.bitDepthLumaMinus8 & 0x07)));
        hvcc.push_back(static_cast<uint8_t>(0xF8 | (info.bitDepthChromaMinus8 & 0x07)));
        hvcc.push_back(0); // avgFrameRate
        hvcc.push_back(0);
        uint8_t numTemporalLayers = static_cast<uint8_t>((info.maxSubLayersMinus1 + 1) & 0x07);
        hvcc.push_back(static_cast<uint8_t>((numTemporalLayers << 3) | ((info.temporalIdNested & 0x01) << 2) | 0x03));

        uint8_t numArrays = 0;
        if (!vps.empty()) numArrays++;
        if (!sps.empty()) numArrays++;
        if (!pps.empty()) numArrays++;
        hvcc.push_back(numArrays);

        auto appendArray = [&](uint8_t nalType, const std::vector<uint8_t>& data)
        {
            hvcc.push_back(0x80 | nalType); // array_completeness=1
            hvcc.push_back(0); // numNalus (hi)
            hvcc.push_back(1); // numNalus (lo)
            hvcc.push_back(static_cast<uint8_t>((data.size() >> 8) & 0xFF));
            hvcc.push_back(static_cast<uint8_t>(data.size() & 0xFF));
            hvcc.insert(hvcc.end(), data.begin(), data.end());
        };

        if (!vps.empty()) appendArray(32, vps);
        if (!sps.empty()) appendArray(33, sps);
        if (!pps.empty()) appendArray(34, pps);

        return hvcc;
    }

    struct Av1SequenceHeaderInfo
    {
        uint8_t seqProfile = 0;
        uint8_t seqLevelIdx0 = 0;
        uint8_t seqTier0 = 0;
        uint8_t highBitdepth = 0;
        uint8_t twelveBit = 0;
        uint8_t monoChrome = 0;
        uint8_t subsamplingX = 1;
        uint8_t subsamplingY = 1;
        uint8_t chromaSamplePosition = 0;
        uint8_t initialDelayPresent = 0;
        uint8_t initialDelayMinusOne = 0;
    };

    struct BitReader
    {
        const uint8_t* data = nullptr;
        size_t size = 0;
        size_t bitPos = 0;

        bool ReadBits(uint32_t& value, uint32_t bits)
        {
            if (bits == 0 || bits > 32)
            {
                return false;
            }
            if (bitPos + bits > size * 8)
            {
                return false;
            }
            uint32_t v = 0;
            for (uint32_t i = 0; i < bits; ++i)
            {
                size_t byteIndex = (bitPos + i) / 8;
                size_t bitIndex = 7 - ((bitPos + i) % 8);
                uint8_t bit = (data[byteIndex] >> bitIndex) & 0x1;
                v = (v << 1) | bit;
            }
            bitPos += bits;
            value = v;
            return true;
        }

        bool ReadBit(uint8_t& value)
        {
            uint32_t v = 0;
            if (!ReadBits(v, 1))
            {
                return false;
            }
            value = static_cast<uint8_t>(v);
            return true;
        }

        bool ReadUvlc(uint32_t& value)
        {
            uint32_t leadingZero = 0;
            uint8_t bit = 0;
            while (true)
            {
                if (!ReadBit(bit))
                {
                    return false;
                }
                if (bit == 1)
                {
                    break;
                }
                leadingZero++;
                if (leadingZero >= 32)
                {
                    value = 0xFFFFFFFFu;
                    return true;
                }
            }
            if (leadingZero == 0)
            {
                value = 0;
                return true;
            }
            uint32_t suffix = 0;
            if (!ReadBits(suffix, leadingZero))
            {
                return false;
            }
            value = ((1u << leadingZero) - 1u) + suffix;
            return true;
        }
    };

    bool ParseTimingInfo(BitReader& reader)
    {
        uint32_t ignored = 0;
        if (!reader.ReadBits(ignored, 32)) return false;
        if (!reader.ReadBits(ignored, 32)) return false;
        uint8_t equalPictureInterval = 0;
        if (!reader.ReadBit(equalPictureInterval)) return false;
        if (equalPictureInterval)
        {
            if (!reader.ReadUvlc(ignored)) return false;
        }
        return true;
    }

    bool ParseDecoderModelInfo(BitReader& reader, uint8_t& bufferDelayLengthMinus1)
    {
        uint32_t temp = 0;
        if (!reader.ReadBits(temp, 5)) return false;
        bufferDelayLengthMinus1 = static_cast<uint8_t>(temp);
        if (!reader.ReadBits(temp, 32)) return false;
        if (!reader.ReadBits(temp, 5)) return false;
        if (!reader.ReadBits(temp, 5)) return false;
        return true;
    }

    bool ParseOperatingParametersInfo(BitReader& reader, uint8_t bufferDelayLengthMinus1)
    {
        uint32_t temp = 0;
        uint32_t bits = static_cast<uint32_t>(bufferDelayLengthMinus1) + 1;
        if (!reader.ReadBits(temp, bits)) return false;
        if (!reader.ReadBits(temp, bits)) return false;
        uint8_t ignored = 0;
        if (!reader.ReadBit(ignored)) return false;
        return true;
    }

    bool ParseColorConfig(BitReader& reader, uint8_t seqProfile, Av1SequenceHeaderInfo& info)
    {
        uint8_t highBitdepth = 0;
        if (!reader.ReadBit(highBitdepth)) return false;
        uint8_t twelveBit = 0;
        uint8_t bitDepth = highBitdepth ? 10 : 8;
        if (seqProfile == 2 && highBitdepth)
        {
            if (!reader.ReadBit(twelveBit)) return false;
            bitDepth = twelveBit ? 12 : 10;
        }
        uint8_t monoChrome = 0;
        if (seqProfile == 1)
        {
            monoChrome = 0;
        }
        else
        {
            if (!reader.ReadBit(monoChrome)) return false;
        }

        uint8_t colorDescriptionPresent = 0;
        if (!reader.ReadBit(colorDescriptionPresent)) return false;
        uint32_t colorPrimaries = 2;          // CP_UNSPECIFIED
        uint32_t transferCharacteristics = 2; // TC_UNSPECIFIED
        uint32_t matrixCoefficients = 2;      // MC_UNSPECIFIED
        if (colorDescriptionPresent)
        {
            if (!reader.ReadBits(colorPrimaries, 8)) return false;
            if (!reader.ReadBits(transferCharacteristics, 8)) return false;
            if (!reader.ReadBits(matrixCoefficients, 8)) return false;
        }

        uint8_t subsamplingX = 1;
        uint8_t subsamplingY = 1;
        uint8_t chromaSamplePosition = 0;
        if (monoChrome)
        {
            uint8_t colorRange = 0;
            if (!reader.ReadBit(colorRange)) return false;
            subsamplingX = 1;
            subsamplingY = 1;
            chromaSamplePosition = 0;
            info.highBitdepth = highBitdepth;
            info.twelveBit = twelveBit;
            info.monoChrome = monoChrome;
            info.subsamplingX = subsamplingX;
            info.subsamplingY = subsamplingY;
            info.chromaSamplePosition = chromaSamplePosition;
            return true;
        }
        else if (colorPrimaries == 1 && transferCharacteristics == 13 && matrixCoefficients == 0)
        {
            // CP_BT_709, TC_SRGB, MC_IDENTITY (sRGB)
            subsamplingX = 0;
            subsamplingY = 0;
            chromaSamplePosition = 0;
        }
        else
        {
            uint8_t colorRange = 0;
            if (!reader.ReadBit(colorRange)) return false;
            if (seqProfile == 0)
            {
                subsamplingX = 1;
                subsamplingY = 1;
            }
            else if (seqProfile == 1)
            {
                subsamplingX = 0;
                subsamplingY = 0;
            }
            else
            {
                if (bitDepth == 12)
                {
                    if (!reader.ReadBit(subsamplingX)) return false;
                    if (subsamplingX)
                    {
                        if (!reader.ReadBit(subsamplingY)) return false;
                    }
                    else
                    {
                        subsamplingY = 0;
                    }
                }
                else
                {
                    subsamplingX = 1;
                    subsamplingY = 0;
                }
            }

            if (subsamplingX && subsamplingY)
            {
                uint32_t tmp = 0;
                if (!reader.ReadBits(tmp, 2)) return false;
                chromaSamplePosition = static_cast<uint8_t>(tmp);
            }
            else
            {
                chromaSamplePosition = 0;
            }
        }

        uint8_t separateUvDeltaQ = 0;
        if (!reader.ReadBit(separateUvDeltaQ)) return false;

        info.highBitdepth = highBitdepth;
        info.twelveBit = twelveBit;
        info.monoChrome = monoChrome;
        info.subsamplingX = subsamplingX;
        info.subsamplingY = subsamplingY;
        info.chromaSamplePosition = chromaSamplePosition;
        return true;
    }

    bool ParseAv1SequenceHeader(const uint8_t* data, size_t size, Av1SequenceHeaderInfo& info)
    {
        BitReader reader{ data, size, 0 };
        uint32_t seqProfile = 0;
        if (!reader.ReadBits(seqProfile, 3)) return false;
        info.seqProfile = static_cast<uint8_t>(seqProfile);

        uint8_t stillPicture = 0;
        if (!reader.ReadBit(stillPicture)) return false;
        uint8_t reducedStillPictureHeader = 0;
        if (!reader.ReadBit(reducedStillPictureHeader)) return false;

        uint8_t timingInfoPresent = 0;
        uint8_t decoderModelInfoPresent = 0;
        uint8_t initialDisplayDelayPresent = 0;
        uint8_t bufferDelayLengthMinus1 = 0;

        uint32_t operatingPointsCntMinus1 = 0;
        uint32_t seqLevelIdx0 = 0;
        uint8_t seqTier0 = 0;
        uint8_t initialDelayMinusOne0 = 0;

        if (reducedStillPictureHeader)
        {
            if (!reader.ReadBits(seqLevelIdx0, 5)) return false;
            seqTier0 = 0;
            initialDisplayDelayPresent = 0;
        }
        else
        {
            if (!reader.ReadBit(timingInfoPresent)) return false;
            if (timingInfoPresent)
            {
                if (!ParseTimingInfo(reader)) return false;
                if (!reader.ReadBit(decoderModelInfoPresent)) return false;
                if (decoderModelInfoPresent)
                {
                    if (!ParseDecoderModelInfo(reader, bufferDelayLengthMinus1)) return false;
                }
            }
            else
            {
                decoderModelInfoPresent = 0;
            }
            if (!reader.ReadBit(initialDisplayDelayPresent)) return false;

            if (!reader.ReadBits(operatingPointsCntMinus1, 5)) return false;
            for (uint32_t i = 0; i <= operatingPointsCntMinus1; ++i)
            {
                uint32_t opIdc = 0;
                if (!reader.ReadBits(opIdc, 12)) return false;
                uint32_t levelIdx = 0;
                if (!reader.ReadBits(levelIdx, 5)) return false;
                uint8_t tier = 0;
                if (levelIdx > 7)
                {
                    if (!reader.ReadBit(tier)) return false;
                }
                if (decoderModelInfoPresent)
                {
                    uint8_t decoderModelPresent = 0;
                    if (!reader.ReadBit(decoderModelPresent)) return false;
                    if (decoderModelPresent)
                    {
                        if (!ParseOperatingParametersInfo(reader, bufferDelayLengthMinus1)) return false;
                    }
                }
                uint8_t initialDelayPresentForOp = 0;
                uint8_t initialDelayMinusOne = 0;
                if (initialDisplayDelayPresent)
                {
                    if (!reader.ReadBit(initialDelayPresentForOp)) return false;
                    if (initialDelayPresentForOp)
                    {
                        uint32_t tmp = 0;
                        if (!reader.ReadBits(tmp, 4)) return false;
                        initialDelayMinusOne = static_cast<uint8_t>(tmp);
                    }
                }
                if (i == 0)
                {
                    seqLevelIdx0 = levelIdx;
                    seqTier0 = tier;
                    info.initialDelayPresent = initialDelayPresentForOp;
                    info.initialDelayMinusOne = initialDelayMinusOne;
                }
            }
        }

        info.seqLevelIdx0 = static_cast<uint8_t>(seqLevelIdx0 & 0x1F);
        info.seqTier0 = seqTier0;

        uint32_t temp = 0;
        if (!reader.ReadBits(temp, 4)) return false;
        uint32_t frameWidthBitsMinus1 = temp;
        if (!reader.ReadBits(temp, 4)) return false;
        uint32_t frameHeightBitsMinus1 = temp;
        if (!reader.ReadBits(temp, frameWidthBitsMinus1 + 1)) return false;
        if (!reader.ReadBits(temp, frameHeightBitsMinus1 + 1)) return false;

        uint8_t frameIdNumbersPresent = 0;
        if (!reducedStillPictureHeader)
        {
            if (!reader.ReadBit(frameIdNumbersPresent)) return false;
            if (frameIdNumbersPresent)
            {
                if (!reader.ReadBits(temp, 4)) return false;
                if (!reader.ReadBits(temp, 3)) return false;
            }
        }

        uint8_t use128x128Superblock = 0;
        if (!reader.ReadBit(use128x128Superblock)) return false;
        uint8_t enableFilterIntra = 0;
        if (!reader.ReadBit(enableFilterIntra)) return false;
        uint8_t enableIntraEdgeFilter = 0;
        if (!reader.ReadBit(enableIntraEdgeFilter)) return false;

        if (reducedStillPictureHeader)
        {
            // skip defaults for reduced header
        }
        else
        {
            uint8_t enableInterintraCompound = 0;
            if (!reader.ReadBit(enableInterintraCompound)) return false;
            uint8_t enableMaskedCompound = 0;
            if (!reader.ReadBit(enableMaskedCompound)) return false;
            uint8_t enableWarpedMotion = 0;
            if (!reader.ReadBit(enableWarpedMotion)) return false;
            uint8_t enableDualFilter = 0;
            if (!reader.ReadBit(enableDualFilter)) return false;
            uint8_t enableOrderHint = 0;
            if (!reader.ReadBit(enableOrderHint)) return false;
            if (enableOrderHint)
            {
                uint8_t enableJntComp = 0;
                if (!reader.ReadBit(enableJntComp)) return false;
                uint8_t enableRefFrameMvs = 0;
                if (!reader.ReadBit(enableRefFrameMvs)) return false;
            }
            uint8_t seqChooseScreenContentTools = 0;
            if (!reader.ReadBit(seqChooseScreenContentTools)) return false;
            uint8_t seqForceScreenContentTools = 0;
            if (seqChooseScreenContentTools)
            {
                seqForceScreenContentTools = 2; // SELECT_SCREEN_CONTENT_TOOLS
            }
            else
            {
                if (!reader.ReadBit(seqForceScreenContentTools)) return false;
            }
            if (seqForceScreenContentTools > 0)
            {
                uint8_t seqChooseIntegerMv = 0;
                if (!reader.ReadBit(seqChooseIntegerMv)) return false;
                if (!seqChooseIntegerMv)
                {
                    uint8_t seqForceIntegerMv = 0;
                    if (!reader.ReadBit(seqForceIntegerMv)) return false;
                }
            }
            if (enableOrderHint)
            {
                if (!reader.ReadBits(temp, 3)) return false;
            }
        }

        uint8_t enableSuperres = 0;
        if (!reader.ReadBit(enableSuperres)) return false;
        uint8_t enableCdef = 0;
        if (!reader.ReadBit(enableCdef)) return false;
        uint8_t enableRestoration = 0;
        if (!reader.ReadBit(enableRestoration)) return false;

        if (!ParseColorConfig(reader, info.seqProfile, info)) return false;

        uint8_t filmGrainParamsPresent = 0;
        if (!reader.ReadBit(filmGrainParamsPresent)) return false;

        return true;
    }

    struct Av1ObuHeader
    {
        uint8_t type = 0;
        bool hasSizeField = false;
        bool extensionFlag = false;
        uint8_t headerByte = 0;
        uint8_t extensionByte = 0;
        size_t headerSize = 0;
        size_t sizeFieldBytes = 0;
        size_t payloadSize = 0;
        size_t totalSize = 0;
        const uint8_t* payload = nullptr;
    };

    bool ReadLeb128(const uint8_t* data, size_t size, size_t& offset, uint64_t& value)
    {
        value = 0;
        uint32_t shift = 0;
        while (offset < size && shift < 56)
        {
            uint8_t byte = data[offset++];
            value |= static_cast<uint64_t>(byte & 0x7F) << shift;
            if ((byte & 0x80) == 0)
            {
                return true;
            }
            shift += 7;
        }
        return false;
    }

    bool WriteLeb128(std::vector<uint8_t>& out, uint64_t value)
    {
        do
        {
            uint8_t byte = static_cast<uint8_t>(value & 0x7F);
            value >>= 7;
            if (value != 0)
            {
                byte |= 0x80;
            }
            out.push_back(byte);
        } while (value != 0);
        return true;
    }

    bool ParseAv1Obu(const uint8_t* data, size_t size, size_t offset, Av1ObuHeader& obu)
    {
        if (offset >= size)
        {
            return false;
        }
        uint8_t header = data[offset];
        if (header & 0x80)
        {
            return false;
        }
        obu.headerByte = header;
        obu.type = (header >> 3) & 0x0F;
        obu.extensionFlag = ((header >> 2) & 0x01) != 0;
        obu.hasSizeField = ((header >> 1) & 0x01) != 0;
        obu.headerSize = 1 + (obu.extensionFlag ? 1 : 0);
        size_t cursor = offset + 1;
        if (obu.extensionFlag)
        {
            if (cursor >= size)
            {
                return false;
            }
            obu.extensionByte = data[cursor++];
        }
        if (!obu.hasSizeField)
        {
            obu.sizeFieldBytes = 0;
            obu.payloadSize = size - cursor;
            obu.totalSize = size - offset;
            obu.payload = data + cursor;
            return true;
        }
        uint64_t payloadSize = 0;
        size_t sizeFieldStart = cursor;
        if (!ReadLeb128(data, size, cursor, payloadSize))
        {
            return false;
        }
        obu.sizeFieldBytes = cursor - sizeFieldStart;
        obu.payloadSize = static_cast<size_t>(payloadSize);
        obu.totalSize = obu.headerSize + obu.sizeFieldBytes + obu.payloadSize;
        if (offset + obu.totalSize > size)
        {
            return false;
        }
        obu.payload = data + offset + obu.headerSize + obu.sizeFieldBytes;
        return true;
    }

    bool ExtractAv1SequenceHeaderObu(const uint8_t* data, size_t size, std::vector<uint8_t>& outObu, Av1SequenceHeaderInfo& info)
    {
        if (!data || size == 0)
        {
            return false;
        }

        size_t offset = 0;
        while (offset < size)
        {
            Av1ObuHeader obu{};
            if (!ParseAv1Obu(data, size, offset, obu))
            {
                return false;
            }
            if (obu.type == 1)
            {
                if (!ParseAv1SequenceHeader(obu.payload, obu.payloadSize, info))
                {
                    return false;
                }
                if (obu.hasSizeField)
                {
                    outObu.assign(data + offset, data + offset + obu.totalSize);
                }
                else
                {
                    outObu.clear();
                    uint8_t header = static_cast<uint8_t>((obu.headerByte | 0x02) & 0xFE);
                    outObu.push_back(header);
                    if (obu.extensionFlag)
                    {
                        outObu.push_back(obu.extensionByte);
                    }
                    WriteLeb128(outObu, obu.payloadSize);
                    outObu.insert(outObu.end(), obu.payload, obu.payload + obu.payloadSize);
                }
                return true;
            }
            offset += obu.totalSize;
        }
        return false;
    }

    std::vector<uint8_t> BuildAv1CFromSequenceObu(const std::vector<uint8_t>& seqObu, const Av1SequenceHeaderInfo& info)
    {
        std::vector<uint8_t> av1c;
        av1c.reserve(4 + seqObu.size());
        av1c.push_back(0x80 | 0x01); // marker=1, version=1
        av1c.push_back(static_cast<uint8_t>(((info.seqProfile & 0x07) << 5) | (info.seqLevelIdx0 & 0x1F)));
        av1c.push_back(static_cast<uint8_t>(((info.seqTier0 & 0x01) << 7)
            | ((info.highBitdepth & 0x01) << 6)
            | ((info.twelveBit & 0x01) << 5)
            | ((info.monoChrome & 0x01) << 4)
            | ((info.subsamplingX & 0x01) << 3)
            | ((info.subsamplingY & 0x01) << 2)
            | (info.chromaSamplePosition & 0x03)));
        av1c.push_back(static_cast<uint8_t>(((info.initialDelayPresent & 0x01) << 4)
            | (info.initialDelayMinusOne & 0x0F)));
        av1c.insert(av1c.end(), seqObu.begin(), seqObu.end());
        return av1c;
    }

    bool BuildAv1CFromBitstream(const std::vector<uint8_t>& bitstream, std::vector<uint8_t>& out)
    {
        if (bitstream.empty())
        {
            return false;
        }
        std::vector<uint8_t> seqObu;
        Av1SequenceHeaderInfo info{};
        if (!ExtractAv1SequenceHeaderObu(bitstream.data(), bitstream.size(), seqObu, info))
        {
            return false;
        }
        out = BuildAv1CFromSequenceObu(seqObu, info);
        return !out.empty();
    }

    std::vector<uint8_t> ConvertToLengthPrefixed(const std::vector<NalUnit>& units, bool keepParameterSets)
    {
        std::vector<uint8_t> output;
        for (const auto& unit : units)
        {
            if (!keepParameterSets)
            {
                if (unit.type == 7 || unit.type == 8 || unit.type == 32 || unit.type == 33 || unit.type == 34)
                {
                    continue;
                }
            }
            uint32_t len = static_cast<uint32_t>(unit.size);
            output.push_back(static_cast<uint8_t>((len >> 24) & 0xFF));
            output.push_back(static_cast<uint8_t>((len >> 16) & 0xFF));
            output.push_back(static_cast<uint8_t>((len >> 8) & 0xFF));
            output.push_back(static_cast<uint8_t>(len & 0xFF));
            output.insert(output.end(), unit.data, unit.data + unit.size);
        }
        return output;
    }

    bool ProcessEncodedBitstream(EncoderState* state, const uint8_t* data, size_t size, NV_ENC_PIC_TYPE picType, uint64_t outputTimeStamp)
    {
        if (!state || !data || size == 0)
        {
            return true;
        }

        std::vector<uint8_t> buffer(data, data + size);
        const bool hevc = IsHevc(state);
        const bool av1 = IsAv1(state);
        if (av1)
        {
            // AV1 uses OBU bitstream; do not parse as Annex B.
            bool isKeyframe = picType == NV_ENC_PIC_TYPE_IDR
                || picType == NV_ENC_PIC_TYPE_I
                || picType == NV_ENC_PIC_TYPE_SWITCH;

            if (state->codecPrivate.empty())
            {
                std::vector<uint8_t> codecPrivate;
                if (BuildAv1CFromBitstream(buffer, codecPrivate))
                {
                    state->codecPrivate = codecPrivate;
                }
            }

            if (state->packetMode)
            {
                if (state->packetCallback)
                {
                    state->packetCallback(state->packetUserData, outputTimeStamp, isKeyframe ? 1 : 0, buffer.data(), static_cast<uint32_t>(buffer.size()));
                }
                return true;
            }

            if (!state->writerInitialized)
            {
                if (!InitializeMp4Writer(state, state->codec, state->codecPrivate))
                {
                    return false;
                }
            }

            if (!state->writerStarted)
            {
                StartWriterThread(state);
            }
            if (state->writerError)
            {
                return false;
            }
            return EnqueueSample(state, std::move(buffer), isKeyframe, false, 0, static_cast<int64_t>(outputTimeStamp));
        }

        auto units = ParseAnnexB(buffer.data(), buffer.size(), hevc);

        std::vector<uint8_t> sps;
        std::vector<uint8_t> pps;
        std::vector<uint8_t> vps;
        bool isKeyframe = false;
        for (const auto& unit : units)
        {
            if (!hevc)
            {
                if (unit.type == 7 && sps.empty())
                {
                    sps.assign(unit.data, unit.data + unit.size);
                }
                else if (unit.type == 8 && pps.empty())
                {
                    pps.assign(unit.data, unit.data + unit.size);
                }
                else if (unit.type == 5)
                {
                    isKeyframe = true;
                }
            }
            else
            {
                if (unit.type == 32 && vps.empty())
                {
                    vps.assign(unit.data, unit.data + unit.size);
                }
                else if (unit.type == 33 && sps.empty())
                {
                    sps.assign(unit.data, unit.data + unit.size);
                }
                else if (unit.type == 34 && pps.empty())
                {
                    pps.assign(unit.data, unit.data + unit.size);
                }
                else if (unit.type == 19 || unit.type == 20)
                {
                    isKeyframe = true;
                }
            }
        }

        if (state->packetMode)
        {
            if (state->codecPrivate.empty())
            {
                std::vector<uint8_t> codecPrivate = hevc ? BuildHvcC(vps, sps, pps) : BuildAvcC(sps, pps);
                if (!codecPrivate.empty())
                {
                    state->codecPrivate = std::move(codecPrivate);
                }
            }
            auto sampleData = ConvertToLengthPrefixed(units, false);
            if (sampleData.empty())
            {
                return true;
            }
            if (state->packetCallback)
            {
                state->packetCallback(state->packetUserData, outputTimeStamp, isKeyframe ? 1 : 0, sampleData.data(), static_cast<uint32_t>(sampleData.size()));
            }
            return true;
        }

        if (!state->writerInitialized)
        {
            std::vector<uint8_t> codecPrivate = hevc ? BuildHvcC(vps, sps, pps) : BuildAvcC(sps, pps);
            if (codecPrivate.empty())
            {
                return true;
            }
            if (!InitializeMp4Writer(state, state->codec, codecPrivate))
            {
                return false;
            }
        }
        else if (state->codecPrivate.empty())
        {
            std::vector<uint8_t> codecPrivate = hevc ? BuildHvcC(vps, sps, pps) : BuildAvcC(sps, pps);
            if (!codecPrivate.empty())
            {
                state->codecPrivate = codecPrivate;
            }
        }

        auto sampleData = ConvertToLengthPrefixed(units, false);
        if (sampleData.empty())
        {
            return true;
        }

        if (!state->writerStarted)
        {
            StartWriterThread(state);
        }
        if (state->writerError)
        {
            return false;
        }
        return EnqueueSample(state, std::move(sampleData), isKeyframe, false, 0, static_cast<int64_t>(outputTimeStamp));
    }

    bool ConsumeAsyncBitstream(EncoderState* state, size_t index)
    {
        if (!state || !state->asyncEnabled || index >= state->asyncBitstreams.size())
        {
            return false;
        }

        HANDLE eventHandle = state->asyncEvents[index];
        if (eventHandle)
        {
            DWORD result = WaitForSingleObject(eventHandle, 5000);
            if (result == WAIT_OBJECT_0)
            {
                LogLine(state, L"async event signaled slot=" + std::to_wstring(index));
            }
            else if (result != WAIT_TIMEOUT)
            {
                SetError(state, L"nvEnc async wait failed.");
                return false;
            }
            else
            {
                LogLine(state, L"async wait timeout slot=" + std::to_wstring(index));
            }
        }

        const DWORD maxWaitMs = 5000;
        DWORD waited = 0;
        LogLine(state, L"async lock start slot=" + std::to_wstring(index));
        while (waited < maxWaitMs)
        {
            NV_ENC_LOCK_BITSTREAM lockBitstream{};
            lockBitstream.version = NV_ENC_LOCK_BITSTREAM_VER;
            lockBitstream.outputBitstream = state->asyncBitstreams[index];
            lockBitstream.doNotWait = 1;
            auto status = state->funcs.nvEncLockBitstream(state->session, &lockBitstream);
            if (status == NV_ENC_SUCCESS)
            {
                LogLine(state, L"async bitstream lock ok slot=" + std::to_wstring(index));
                bool ok = true;
                if (lockBitstream.bitstreamSizeInBytes > 0)
                {
                    ok = ProcessEncodedBitstream(state,
                        static_cast<uint8_t*>(lockBitstream.bitstreamBufferPtr),
                        lockBitstream.bitstreamSizeInBytes,
                        lockBitstream.pictureType,
                        lockBitstream.outputTimeStamp);
                }

                auto unlockStatus = state->funcs.nvEncUnlockBitstream(state->session, state->asyncBitstreams[index]);
                if (!CheckStatus(state, unlockStatus, L"nvEncUnlockBitstream failed"))
                {
                    return false;
                }

                if (index < state->asyncMappedInputs.size() && state->asyncMappedInputs[index])
                {
                    state->funcs.nvEncUnmapInputResource(state->session, state->asyncMappedInputs[index]);
                    state->asyncMappedInputs[index] = nullptr;
                }
                state->asyncPending[index] = false;
                return ok;
            }
            if (status != NV_ENC_ERR_LOCK_BUSY)
            {
                CheckStatus(state, status, L"nvEncLockBitstream failed");
                return false;
            }

            if (waited < 4)
            {
                SwitchToThread();
                waited += 1;
            }
            else
            {
                Sleep(1);
                waited += 1;
            }
        }

        LogLine(state, L"async lock timeout slot=" + std::to_wstring(index));
        SetError(state, L"nvEnc async timeout.");
        return false;
    }

    bool InitializeAsyncResources(EncoderState* state, uint32_t depth)
    {
        if (!state || !state->session || depth < 2)
        {
            return false;
        }

        state->asyncBitstreams.clear();
        state->asyncEvents.clear();
        state->asyncPending.clear();
        state->asyncMappedInputs.clear();
        state->asyncBitstreams.resize(depth, nullptr);
        state->asyncEvents.resize(depth, nullptr);
        state->asyncPending.resize(depth, false);
        state->asyncMappedInputs.resize(depth, nullptr);

        for (uint32_t i = 0; i < depth; ++i)
        {
            NV_ENC_CREATE_BITSTREAM_BUFFER createBitstream{};
            createBitstream.version = NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
            auto status = state->funcs.nvEncCreateBitstreamBuffer(state->session, &createBitstream);
            if (!CheckStatus(state, status, L"nvEncCreateBitstreamBuffer failed"))
            {
                ReleaseAsyncResources(state);
                return false;
            }
            state->asyncBitstreams[i] = createBitstream.bitstreamBuffer;

            HANDLE evt = CreateEventW(nullptr, FALSE, FALSE, nullptr);
            if (!evt)
            {
                SetError(state, L"Failed to create async event.");
                ReleaseAsyncResources(state);
                return false;
            }

            NV_ENC_EVENT_PARAMS eventParams{};
            eventParams.version = NV_ENC_EVENT_PARAMS_VER;
            eventParams.completionEvent = evt;
            status = state->funcs.nvEncRegisterAsyncEvent(state->session, &eventParams);
            if (!CheckStatus(state, status, L"nvEncRegisterAsyncEvent failed"))
            {
                CloseHandle(evt);
                ReleaseAsyncResources(state);
                return false;
            }

            state->asyncEvents[i] = evt;
        }

        state->asyncDepth = depth;
        state->asyncIndex = 0;
        state->asyncEnabled = true;
        LogLine(state, L"async initialized");
        return true;
    }

    void ReleaseAsyncResources(EncoderState* state)
    {
        if (!state)
        {
            return;
        }

        for (size_t i = 0; i < state->asyncMappedInputs.size(); ++i)
        {
            if (state->asyncMappedInputs[i])
            {
                state->funcs.nvEncUnmapInputResource(state->session, state->asyncMappedInputs[i]);
                state->asyncMappedInputs[i] = nullptr;
            }
        }
        state->asyncMappedInputs.clear();

        for (size_t i = 0; i < state->asyncBitstreams.size(); ++i)
        {
            if (state->asyncBitstreams[i])
            {
                state->funcs.nvEncDestroyBitstreamBuffer(state->session, state->asyncBitstreams[i]);
                state->asyncBitstreams[i] = nullptr;
            }
            if (state->asyncEvents[i])
            {
                NV_ENC_EVENT_PARAMS eventParams{};
                eventParams.version = NV_ENC_EVENT_PARAMS_VER;
                eventParams.completionEvent = state->asyncEvents[i];
                state->funcs.nvEncUnregisterAsyncEvent(state->session, &eventParams);
                CloseHandle(state->asyncEvents[i]);
                state->asyncEvents[i] = nullptr;
            }
        }

        state->asyncBitstreams.clear();
        state->asyncEvents.clear();
        state->asyncPending.clear();
        state->asyncDepth = 0;
        state->asyncIndex = 0;
        state->asyncEnabled = false;
    }

    bool DrainAsyncBitstreams(EncoderState* state)
    {
        if (!state || !state->asyncEnabled)
        {
            return true;
        }

        LogLine(state, L"drain async bitstreams");
        const size_t depth = state->asyncPending.size();
        const size_t start = depth > 0 ? state->asyncIndex % depth : 0;
        for (size_t offset = 0; offset < depth; ++offset)
        {
            const size_t i = (start + offset) % depth;
            if (state->asyncPending[i])
            {
                LogLine(state, L"drain slot start=" + std::to_wstring(i));
                if (!ConsumeAsyncBitstream(state, i))
                {
                    return false;
                }
                LogLine(state, L"drain slot done=" + std::to_wstring(i));
            }
        }
        state->asyncIndex = start;
        return true;
    }

    bool WaitForAsyncEvent(EncoderState* state, HANDLE eventHandle, const wchar_t* context)
    {
        if (!eventHandle)
        {
            return true;
        }

        LogLine(state, std::wstring(context) + L" start");
        DWORD result = WaitForSingleObject(eventHandle, 5000);
        if (result == WAIT_OBJECT_0)
        {
            LogLine(state, std::wstring(context) + L" done");
            return true;
        }
        if (result == WAIT_TIMEOUT)
        {
            SetError(state, std::wstring(context) + L" timed out.");
            return false;
        }

        SetError(state, std::wstring(context) + L" failed.");
        return false;
    }

    bool TryInitAv1CodecPrivate(EncoderState* state)
    {
        if (!state || !IsAv1(state) || !state->codecPrivate.empty() || !state->funcs.nvEncGetSequenceParams)
        {
            return true;
        }

        std::vector<uint8_t> buffer(NV_MAX_SEQ_HDR_LEN);
        uint32_t outSize = 0;
        NV_ENC_SEQUENCE_PARAM_PAYLOAD payload{};
        payload.version = NV_ENC_SEQUENCE_PARAM_PAYLOAD_VER;
        payload.inBufferSize = static_cast<uint32_t>(buffer.size());
        payload.spsId = 0;
        payload.ppsId = 0;
        payload.spsppsBuffer = buffer.data();
        payload.outSPSPPSPayloadSize = &outSize;

        auto status = state->funcs.nvEncGetSequenceParams(state->session, &payload);
        if (status != NV_ENC_SUCCESS)
        {
            LogLine(state, L"nvEncGetSequenceParams failed for AV1");
            return true;
        }
        if (outSize == 0 || outSize > buffer.size())
        {
            return true;
        }

        std::vector<uint8_t> seqObu;
        Av1SequenceHeaderInfo info{};
        if (!ExtractAv1SequenceHeaderObu(buffer.data(), outSize, seqObu, info))
        {
            LogLine(state, L"ExtractAv1SequenceHeaderObu failed in TryInitAv1CodecPrivate");
            return true;
        }

        auto av1c = BuildAv1CFromSequenceObu(seqObu, info);
        if (!av1c.empty())
        {
            state->codecPrivate = std::move(av1c);
        }
        return true;
    }


    bool InitializeEncoder(EncoderState* state, ID3D11Device* device, int width, int height, int fps, int bitrateKbps, int codec, int quality, int fastPreset, int rateControlMode, int maxBitrateKbps, NV_ENC_BUFFER_FORMAT bufferFormat, int hevcAsync, const NvencEncoderOptions* advancedOptions)
    {
        state->width = width;
        state->height = height;
        state->fps = fps;
        state->fastPreset = fastPreset;
        state->originalBufferFormat = bufferFormat;
        state->bufferFormat = bufferFormat;
        state->codec = codec;
        state->device = device;
        if (state->device)
        {
            state->device->AddRef();
        }

        if (advancedOptions)
        {
            ApplyMuxerOptions(state, advancedOptions);
            state->enableTrueHdr = advancedOptions->enableTrueHdr != 0;
            if (state->enableTrueHdr)
            {
                state->trueHdrContrast = ClampInt(advancedOptions->trueHdrContrast > 0 ? advancedOptions->trueHdrContrast : 125, 0, 200);
                state->trueHdrSaturation = ClampInt(advancedOptions->trueHdrSaturation > 0 ? advancedOptions->trueHdrSaturation : 100, 0, 200);
                state->trueHdrMiddleGray = ClampInt(advancedOptions->trueHdrMiddleGray > 0 ? advancedOptions->trueHdrMiddleGray : 44, 10, 100);
                state->trueHdrMaxLuminance = ClampInt(advancedOptions->trueHdrMaxLuminance > 0 ? advancedOptions->trueHdrMaxLuminance : 1000, 400, 2000);
                // TrueHDR outputs 10-bit R10G10B10A2_UNORM (ABGR10).
                state->bufferFormat = NV_ENC_BUFFER_FORMAT_ABGR10;
            }
        }

        const bool hevcAsyncOptIn = (codec == kCodecHevc && hevcAsync != 0);

        if (state->fastPreset != 0 && !state->enableTrueHdr)
        {
            if (EnsureVideoProcessor(state))
            {
                state->bufferFormat = NV_ENC_BUFFER_FORMAT_NV12;
            }
            else
            {
                state->fastPreset = 0;
                state->bufferFormat = state->originalBufferFormat;
            }
        }

        // Load only from System32 to avoid DLL hijacking via current/plugin directories.
        state->nvencModule = LoadLibraryExW(L"nvEncodeAPI64.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!state->nvencModule)
        {
            SetError(state, L"nvEncodeAPI64.dll not found. Check NVIDIA driver.");
            return false;
        }

        state->createInstance = reinterpret_cast<decltype(state->createInstance)>(
            GetProcAddress(state->nvencModule, "NvEncodeAPICreateInstance"));
        if (!state->createInstance)
        {
            SetError(state, L"Failed to get NvEncodeAPICreateInstance.");
            return false;
        }

        state->funcs.version = NV_ENCODE_API_FUNCTION_LIST_VER;
        auto status = state->createInstance(&state->funcs);
        if (!CheckStatus(state, status, L"NvEncodeAPICreateInstance failed"))
        {
            return false;
        }

        NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS openParams{};
        openParams.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
        openParams.deviceType = NV_ENC_DEVICE_TYPE_DIRECTX;
        openParams.device = device;
        openParams.apiVersion = NVENCAPI_VERSION;

        status = state->funcs.nvEncOpenEncodeSessionEx(&openParams, &state->session);
        if (!CheckStatus(state, status, L"nvEncOpenEncodeSessionEx failed"))
        {
            return false;
        }

        state->initParams.version = NV_ENC_INITIALIZE_PARAMS_VER;
        state->config.version = NV_ENC_CONFIG_VER;

        GUID encodeGuid = NV_ENC_CODEC_H264_GUID;
        if (codec == kCodecHevc)
        {
            encodeGuid = NV_ENC_CODEC_HEVC_GUID;
        }
        else if (codec == kCodecAv1)
        {
            encodeGuid = NV_ENC_CODEC_AV1_GUID;
        }
        GUID presetGuid = (state->fastPreset != 0)
            ? NV_ENC_PRESET_P1_GUID
            : (quality <= 0 ? NV_ENC_PRESET_P1_GUID : (quality == 2 ? NV_ENC_PRESET_P7_GUID : NV_ENC_PRESET_P3_GUID));
        NV_ENC_TUNING_INFO tuningInfo = (state->fastPreset != 0)
            ? NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY
            : NV_ENC_TUNING_INFO_HIGH_QUALITY;
        if (advancedOptions)
        {
            switch (advancedOptions->preset)
            {
            case 1: presetGuid = NV_ENC_PRESET_P1_GUID; break;
            case 2: presetGuid = NV_ENC_PRESET_P2_GUID; break;
            case 3: presetGuid = NV_ENC_PRESET_P3_GUID; break;
            case 4: presetGuid = NV_ENC_PRESET_P4_GUID; break;
            case 5: presetGuid = NV_ENC_PRESET_P5_GUID; break;
            case 6: presetGuid = NV_ENC_PRESET_P6_GUID; break;
            case 7: presetGuid = NV_ENC_PRESET_P7_GUID; break;
            default:
                SetError(state, L"NVEncC option: preset must be p1-p7.");
                return false;
            }
            tuningInfo = static_cast<NV_ENC_TUNING_INFO>(advancedOptions->tuning);
            if (advancedOptions->lossless != 0)
            {
                tuningInfo = NV_ENC_TUNING_INFO_LOSSLESS;
            }
        }

        NV_ENC_PRESET_CONFIG presetConfig{};
        presetConfig.version = NV_ENC_PRESET_CONFIG_VER;
        presetConfig.presetCfg.version = NV_ENC_CONFIG_VER;
        status = state->funcs.nvEncGetEncodePresetConfigEx(state->session, encodeGuid, presetGuid, tuningInfo, &presetConfig);
        if (!CheckStatus(state, status, L"nvEncGetEncodePresetConfigEx failed"))
        {
            return false;
        }

        state->config = presetConfig.presetCfg;

        state->initParams.encodeGUID = encodeGuid;
        state->initParams.presetGUID = presetGuid;
        state->initParams.tuningInfo = tuningInfo;
        state->initParams.encodeWidth = width;
        state->initParams.encodeHeight = height;
        state->initParams.maxEncodeWidth = width;
        state->initParams.maxEncodeHeight = height;
        state->initParams.darWidth = width;
        state->initParams.darHeight = height;
        if (advancedOptions && advancedOptions->sarWidth > 0 && advancedOptions->sarHeight > 0)
        {
            uint64_t darW = static_cast<uint64_t>(width) * static_cast<uint64_t>(advancedOptions->sarWidth);
            uint64_t darH = static_cast<uint64_t>(height) * static_cast<uint64_t>(advancedOptions->sarHeight);
            uint64_t a = darW, b = darH;
            while (b != 0) { uint64_t t = a % b; a = b; b = t; }
            if (a > 0) { darW /= a; darH /= a; }
            state->initParams.darWidth = static_cast<uint32_t>(darW);
            state->initParams.darHeight = static_cast<uint32_t>(darH);
        }
        state->initParams.frameRateNum = fps;
        state->initParams.frameRateDen = 1;
        state->initParams.enablePTD = 1;
        state->initParams.reportSliceOffsets = 0;
        state->initParams.enableSubFrameWrite = 0;
        const bool allowAsync = (codec == kCodecH264) || (codec == kCodecAv1) || (codec == kCodecHevc && hevcAsyncOptIn);
        const bool isLossless = advancedOptions && (advancedOptions->lossless != 0 || tuningInfo == NV_ENC_TUNING_INFO_LOSSLESS);
        if (!allowAsync && advancedOptions && !isLossless && (advancedOptions->lookaheadDepth > 0 || advancedOptions->bFrames > 0))
        {
            SetError(state, L"Sync mode (H.265 stability) does not support --lookahead or --bframes. Enable H.265 async mode.");
            return false;
        }
        state->initParams.enableEncodeAsync = allowAsync ? 1 : 0;
        state->initParams.encodeConfig = &state->config;

        if (advancedOptions)
        {
            if (isLossless)
            {
                state->config.rcParams.rateControlMode = NV_ENC_PARAMS_RC_CONSTQP;
                state->config.rcParams.constQP.qpIntra = 0;
                state->config.rcParams.constQP.qpInterP = 0;
                state->config.rcParams.constQP.qpInterB = 0;
                state->config.rcParams.multiPass = NV_ENC_MULTI_PASS_DISABLED;
                state->config.rcParams.enableLookahead = 0;
                state->config.rcParams.lookaheadDepth = 0;
                state->config.rcParams.enableAQ = 0;
                state->config.rcParams.enableTemporalAQ = 0;
                state->config.frameIntervalP = 1;
            }
            else
            {
                state->config.rcParams.rateControlMode = static_cast<NV_ENC_PARAMS_RC_MODE>(advancedOptions->rateControl);
                state->config.rcParams.averageBitRate = static_cast<uint32_t>(advancedOptions->bitrateKbps) * 1000;
                state->config.rcParams.maxBitRate = static_cast<uint32_t>(advancedOptions->maxBitrateKbps) * 1000;
                state->config.rcParams.vbvBufferSize = static_cast<uint32_t>(advancedOptions->vbvBufferSizeKbps) * 1000;
                if (advancedOptions->vbvInitialDelayKbps > 0)
                {
                    state->config.rcParams.vbvInitialDelay = static_cast<uint32_t>(advancedOptions->vbvInitialDelayKbps) * 1000;
                }
                state->config.rcParams.constQP.qpIntra = static_cast<uint32_t>(advancedOptions->qpI);
                state->config.rcParams.constQP.qpInterP = static_cast<uint32_t>(advancedOptions->qpP);
                state->config.rcParams.constQP.qpInterB = static_cast<uint32_t>(advancedOptions->qpB);
                if (advancedOptions->targetQualityX256 >= 0)
                {
                    state->config.rcParams.targetQuality = static_cast<uint8_t>(advancedOptions->targetQualityX256 >> 8);
                    state->config.rcParams.targetQualityLSB = static_cast<uint8_t>(advancedOptions->targetQualityX256 & 0xFF);
                }
                if (advancedOptions->enableMinQp != 0)
                {
                    state->config.rcParams.enableMinQP = 1;
                    state->config.rcParams.minQP.qpIntra = static_cast<uint32_t>(advancedOptions->minQpI);
                    state->config.rcParams.minQP.qpInterP = static_cast<uint32_t>(advancedOptions->minQpP);
                    state->config.rcParams.minQP.qpInterB = static_cast<uint32_t>(advancedOptions->minQpB);
                }
                if (advancedOptions->enableMaxQp != 0)
                {
                    state->config.rcParams.enableMaxQP = 1;
                    state->config.rcParams.maxQP.qpIntra = static_cast<uint32_t>(advancedOptions->maxQpI);
                    state->config.rcParams.maxQP.qpInterP = static_cast<uint32_t>(advancedOptions->maxQpP);
                    state->config.rcParams.maxQP.qpInterB = static_cast<uint32_t>(advancedOptions->maxQpB);
                }
                if (advancedOptions->enableInitQp != 0)
                {
                    state->config.rcParams.enableInitialRCQP = 1;
                    state->config.rcParams.initialRCQP.qpIntra = static_cast<uint32_t>(advancedOptions->initQpI);
                    state->config.rcParams.initialRCQP.qpInterP = static_cast<uint32_t>(advancedOptions->initQpP);
                    state->config.rcParams.initialRCQP.qpInterB = static_cast<uint32_t>(advancedOptions->initQpB);
                }
                state->config.rcParams.multiPass = static_cast<NV_ENC_MULTI_PASS>(advancedOptions->multiPass);
                int bFrames = ClampInt(advancedOptions->bFrames, 0, 7);
                state->config.frameIntervalP = static_cast<int32_t>(bFrames + 1);
                int maxLookahead = std::max(0, 31 - bFrames);
                int clampedLookahead = ClampInt(advancedOptions->lookaheadDepth, 0, maxLookahead);
                state->config.rcParams.enableLookahead = clampedLookahead > 0 ? 1 : 0;
                state->config.rcParams.lookaheadDepth = static_cast<uint16_t>(clampedLookahead);
                if (advancedOptions->lookaheadLevel >= 0)
                {
                    state->config.rcParams.lookaheadLevel = static_cast<NV_ENC_LOOKAHEAD_LEVEL>(advancedOptions->lookaheadLevel);
                }
                if (advancedOptions->spatialAq >= 0)
                {
                    state->config.rcParams.enableAQ = advancedOptions->spatialAq != 0 ? 1 : 0;
                }
                if (advancedOptions->temporalAq >= 0)
                {
                    state->config.rcParams.enableTemporalAQ = advancedOptions->temporalAq != 0 ? 1 : 0;
                }
                if (advancedOptions->aqStrength >= 0)
                {
                    state->config.rcParams.aqStrength = static_cast<uint32_t>(advancedOptions->aqStrength);
                }
                if (advancedOptions->strictGop >= 0)
                {
                    state->config.rcParams.strictGOPTarget = advancedOptions->strictGop != 0 ? 1 : 0;
                }
                if (advancedOptions->nonRefP >= 0)
                {
                    state->config.rcParams.enableNonRefP = advancedOptions->nonRefP != 0 ? 1 : 0;
                }
                if (advancedOptions->weightedPred >= 0 && bFrames == 0)
                {
                    state->initParams.enableWeightedPrediction = advancedOptions->weightedPred != 0 ? 1 : 0;
                }
            }

            state->config.gopLength = advancedOptions->gopLength > 0
                ? static_cast<uint32_t>(advancedOptions->gopLength)
                : static_cast<uint32_t>(state->fps * 2);
            if (advancedOptions->mvPrecision >= 0)
            {
                state->config.mvPrecision = static_cast<NV_ENC_MV_PRECISION>(advancedOptions->mvPrecision);
            }
            if (advancedOptions->cbQpOffset > -1000)
            {
                state->config.rcParams.cbQPIndexOffset = static_cast<int8_t>(ClampInt(advancedOptions->cbQpOffset, -12, 12));
            }
            if (advancedOptions->crQpOffset > -1000)
            {
                state->config.rcParams.crQPIndexOffset = static_cast<int8_t>(ClampInt(advancedOptions->crQpOffset, -12, 12));
            }
        }
        else
        {
            state->config.rcParams.rateControlMode = (rateControlMode == 1) ? NV_ENC_PARAMS_RC_VBR : NV_ENC_PARAMS_RC_CBR;
            state->config.rcParams.averageBitRate = static_cast<uint32_t>(bitrateKbps) * 1000;
            state->config.rcParams.maxBitRate = (rateControlMode == 1 && maxBitrateKbps > 0)
                ? static_cast<uint32_t>(maxBitrateKbps) * 1000
                : state->config.rcParams.averageBitRate;
            state->config.gopLength = state->fps * 2;
            state->config.frameIntervalP = 1;
            state->config.rcParams.enableLookahead = 0;
            state->config.rcParams.lookaheadDepth = 0;
        }
        if (state->fastPreset != 0)
        {
            state->initParams.enableSubFrameWrite = 1;
        }
        if (state->fastPreset != 0)
        {
            state->config.gopLength = state->fps * 4;
            state->config.rcParams.enableAQ = 0;
            state->config.rcParams.enableTemporalAQ = 0;
            state->config.rcParams.enableLookahead = 0;
            state->config.rcParams.lookaheadDepth = 0;
        }

        if (codec == kCodecHevc)
        {
            auto& hevc = state->config.encodeCodecConfig.hevcConfig;
            hevc.repeatSPSPPS = 1;
            hevc.idrPeriod = state->config.gopLength;
            if (advancedOptions)
            {
                const bool use10Bit = (advancedOptions->outputDepth == 10) || state->enableTrueHdr || (advancedOptions->profile == 2);
                const bool use444 = (advancedOptions->outputCsp == 1) || (advancedOptions->profile == 3);
                hevc.chromaFormatIDC = use444 ? 3 : 1;
                hevc.outputBitDepth = use10Bit ? NV_ENC_BIT_DEPTH_10 : NV_ENC_BIT_DEPTH_8;
                hevc.inputBitDepth = state->enableTrueHdr ? NV_ENC_BIT_DEPTH_10 : NV_ENC_BIT_DEPTH_8;
                if (use444)
                {
                    state->config.profileGUID = NV_ENC_HEVC_PROFILE_FREXT_GUID;
                }
                else if (use10Bit)
                {
                    state->config.profileGUID = NV_ENC_HEVC_PROFILE_MAIN10_GUID;
                }
                else if (advancedOptions->profile == 1)
                {
                    state->config.profileGUID = NV_ENC_HEVC_PROFILE_MAIN_GUID;
                }
                if (advancedOptions->level >= 0) hevc.level = static_cast<uint32_t>(advancedOptions->level);
                if (advancedOptions->tier >= 0) hevc.tier = static_cast<uint32_t>(advancedOptions->tier);
                if (advancedOptions->refFrames >= 0) hevc.maxNumRefFramesInDPB = static_cast<uint32_t>(advancedOptions->refFrames);
                if (advancedOptions->bRefMode >= 0 && !isLossless) hevc.useBFramesAsRef = static_cast<NV_ENC_BFRAME_REF_MODE>(advancedOptions->bRefMode);
                if (advancedOptions->tfLevel >= 0 && !isLossless && state->config.frameIntervalP >= 5) hevc.tfLevel = static_cast<NV_ENC_TEMPORAL_FILTER_LEVEL>(advancedOptions->tfLevel);
                if (advancedOptions->deblock >= 0) hevc.disableDeblockingFilterIDC = (advancedOptions->deblock == 0) ? 1 : 0;
                if (advancedOptions->outputAud >= 0) hevc.outputAUD = advancedOptions->outputAud != 0 ? 1 : 0;
                if (advancedOptions->outputPicStruct >= 0) hevc.outputPictureTimingSEI = advancedOptions->outputPicStruct != 0 ? 1 : 0;
                if (advancedOptions->repeatHeaders >= 0) hevc.repeatSPSPPS = advancedOptions->repeatHeaders != 0 ? 1 : 0;
                if (advancedOptions->cuMin >= 0) hevc.minCUSize = static_cast<NV_ENC_HEVC_CUSIZE>(advancedOptions->cuMin);
                if (advancedOptions->cuMax >= 0) hevc.maxCUSize = static_cast<NV_ENC_HEVC_CUSIZE>(advancedOptions->cuMax);

                auto& vui = hevc.hevcVUIParameters;
                if (advancedOptions->colorRange >= 0 || advancedOptions->videoFormat >= 0
                    || advancedOptions->colorPrimaries >= 0 || advancedOptions->transferChar >= 0 || advancedOptions->colorMatrix >= 0)
                {
                    vui.videoSignalTypePresentFlag = 1;
                    vui.videoFormat = static_cast<NV_ENC_VUI_VIDEO_FORMAT>(advancedOptions->videoFormat >= 0 ? advancedOptions->videoFormat : 5);
                    vui.videoFullRangeFlag = (advancedOptions->colorRange == 1) ? 1 : 0;
                    if (advancedOptions->colorPrimaries >= 0 || advancedOptions->transferChar >= 0 || advancedOptions->colorMatrix >= 0)
                    {
                        vui.colourDescriptionPresentFlag = 1;
                        vui.colourPrimaries = static_cast<NV_ENC_VUI_COLOR_PRIMARIES>(advancedOptions->colorPrimaries >= 0 ? advancedOptions->colorPrimaries : 2);
                        vui.transferCharacteristics = static_cast<NV_ENC_VUI_TRANSFER_CHARACTERISTIC>(advancedOptions->transferChar >= 0 ? advancedOptions->transferChar : 2);
                        vui.colourMatrix = static_cast<NV_ENC_VUI_MATRIX_COEFFS>(advancedOptions->colorMatrix >= 0 ? advancedOptions->colorMatrix : 2);
                    }
                }
                if (advancedOptions->chromaLoc >= 0)
                {
                    vui.chromaSampleLocationFlag = 1;
                    vui.chromaSampleLocationTop = static_cast<uint32_t>(advancedOptions->chromaLoc);
                    vui.chromaSampleLocationBot = static_cast<uint32_t>(advancedOptions->chromaLoc);
                }
                if (state->hasMasteringDisplay)
                {
                    hevc.outputMasteringDisplay = 1;
                }
                if (state->hasMaxCll)
                {
                    hevc.outputMaxCll = 1;
                }
            }
        }
        else if (codec == kCodecAv1)
        {
            auto& av1 = state->config.encodeCodecConfig.av1Config;
            av1.repeatSeqHdr = 1;
            av1.outputAnnexBFormat = 0;
            av1.idrPeriod = state->config.gopLength;
            if (av1.chromaFormatIDC == 0)
            {
                av1.chromaFormatIDC = 1;
            }
            if (av1.outputBitDepth == 0)
            {
                av1.outputBitDepth = NV_ENC_BIT_DEPTH_8;
            }
            if (av1.inputBitDepth == 0)
            {
                av1.inputBitDepth = NV_ENC_BIT_DEPTH_8;
            }
            if (advancedOptions)
            {
                const bool use10Bit = (advancedOptions->outputDepth == 10) || state->enableTrueHdr;
                av1.outputBitDepth = use10Bit ? NV_ENC_BIT_DEPTH_10 : NV_ENC_BIT_DEPTH_8;
                av1.inputBitDepth = state->enableTrueHdr ? NV_ENC_BIT_DEPTH_10 : NV_ENC_BIT_DEPTH_8;
                if (advancedOptions->profile == 1) state->config.profileGUID = NV_ENC_AV1_PROFILE_MAIN_GUID;
                if (advancedOptions->level >= 0) av1.level = static_cast<uint32_t>(advancedOptions->level);
                if (advancedOptions->tier >= 0) av1.tier = static_cast<uint32_t>(advancedOptions->tier);
                if (advancedOptions->refFrames >= 0) av1.maxNumRefFramesInDPB = static_cast<uint32_t>(advancedOptions->refFrames);
                if (advancedOptions->bRefMode >= 0 && !isLossless) av1.useBFramesAsRef = static_cast<NV_ENC_BFRAME_REF_MODE>(advancedOptions->bRefMode);
                if (advancedOptions->tfLevel >= 0 && !isLossless && state->config.frameIntervalP >= 5) av1.tfLevel = static_cast<NV_ENC_TEMPORAL_FILTER_LEVEL>(advancedOptions->tfLevel);
                if (advancedOptions->repeatHeaders >= 0) av1.repeatSeqHdr = advancedOptions->repeatHeaders != 0 ? 1 : 0;
                if (advancedOptions->partSizeMin >= 0) av1.minPartSize = static_cast<NV_ENC_AV1_PART_SIZE>(advancedOptions->partSizeMin);
                if (advancedOptions->partSizeMax >= 0) av1.maxPartSize = static_cast<NV_ENC_AV1_PART_SIZE>(advancedOptions->partSizeMax);
                if (advancedOptions->av1TileCols > 0) av1.numTileColumns = static_cast<uint32_t>(advancedOptions->av1TileCols);
                if (advancedOptions->av1TileRows > 0) av1.numTileRows = static_cast<uint32_t>(advancedOptions->av1TileRows);
                if (advancedOptions->colorPrimaries >= 0) av1.colorPrimaries = static_cast<NV_ENC_VUI_COLOR_PRIMARIES>(advancedOptions->colorPrimaries);
                if (advancedOptions->transferChar >= 0) av1.transferCharacteristics = static_cast<NV_ENC_VUI_TRANSFER_CHARACTERISTIC>(advancedOptions->transferChar);
                if (advancedOptions->colorMatrix >= 0) av1.matrixCoefficients = static_cast<NV_ENC_VUI_MATRIX_COEFFS>(advancedOptions->colorMatrix);
                if (advancedOptions->colorRange >= 0) av1.colorRange = (advancedOptions->colorRange == 1) ? 1 : 0;
                if (advancedOptions->chromaLoc >= 0) av1.chromaSamplePosition = static_cast<uint32_t>(ClampInt(advancedOptions->chromaLoc, 0, 2));
                if (state->hasMasteringDisplay)
                {
                    av1.outputMasteringDisplay = 1;
                }
                if (state->hasMaxCll)
                {
                    av1.outputMaxCll = 1;
                }
            }
        }
        else
        {
            auto& h264 = state->config.encodeCodecConfig.h264Config;
            h264.repeatSPSPPS = 1;
            h264.idrPeriod = state->config.gopLength;
            if (advancedOptions)
            {
                const bool use444 = (advancedOptions->outputCsp == 1) || (advancedOptions->profile == 4);
                h264.chromaFormatIDC = use444 ? 3 : 1;
                if (isLossless)
                {
                    h264.qpPrimeYZeroTransformBypassFlag = 1;
                }
                if (use444)
                {
                    state->config.profileGUID = NV_ENC_H264_PROFILE_HIGH_444_GUID;
                }
                else if (advancedOptions->profile == 1)
                {
                    state->config.profileGUID = NV_ENC_H264_PROFILE_BASELINE_GUID;
                }
                else if (advancedOptions->profile == 2)
                {
                    state->config.profileGUID = NV_ENC_H264_PROFILE_MAIN_GUID;
                }
                else if (advancedOptions->profile == 3)
                {
                    state->config.profileGUID = NV_ENC_H264_PROFILE_HIGH_GUID;
                }
                if (advancedOptions->level >= 0) h264.level = static_cast<uint32_t>(advancedOptions->level);
                if (advancedOptions->refFrames >= 0) h264.maxNumRefFrames = static_cast<uint32_t>(advancedOptions->refFrames);
                if (advancedOptions->bRefMode >= 0 && !isLossless) h264.useBFramesAsRef = static_cast<NV_ENC_BFRAME_REF_MODE>(advancedOptions->bRefMode);
                if (advancedOptions->tfLevel >= 0 && !isLossless && state->config.frameIntervalP >= 5) h264.tfLevel = static_cast<NV_ENC_TEMPORAL_FILTER_LEVEL>(advancedOptions->tfLevel);
                if (advancedOptions->cabac >= 0) h264.entropyCodingMode = (advancedOptions->cabac != 0) ? NV_ENC_H264_ENTROPY_CODING_MODE_CABAC : NV_ENC_H264_ENTROPY_CODING_MODE_CAVLC;
                if (advancedOptions->deblock >= 0) h264.disableDeblockingFilterIDC = (advancedOptions->deblock == 0) ? 1 : 0;
                if (advancedOptions->outputAud >= 0) h264.outputAUD = advancedOptions->outputAud != 0 ? 1 : 0;
                if (advancedOptions->outputPicStruct >= 0) h264.outputPictureTimingSEI = advancedOptions->outputPicStruct != 0 ? 1 : 0;
                if (advancedOptions->repeatHeaders >= 0) h264.repeatSPSPPS = advancedOptions->repeatHeaders != 0 ? 1 : 0;
                if (advancedOptions->bluray != 0)
                {
                    h264.outputAUD = 1;
                    h264.outputBufferingPeriodSEI = 1;
                    h264.outputPictureTimingSEI = 1;
                    h264.repeatSPSPPS = 1;
                }

                auto& vui = h264.h264VUIParameters;
                if (advancedOptions->colorRange >= 0 || advancedOptions->videoFormat >= 0
                    || advancedOptions->colorPrimaries >= 0 || advancedOptions->transferChar >= 0 || advancedOptions->colorMatrix >= 0)
                {
                    vui.videoSignalTypePresentFlag = 1;
                    vui.videoFormat = static_cast<NV_ENC_VUI_VIDEO_FORMAT>(advancedOptions->videoFormat >= 0 ? advancedOptions->videoFormat : 5);
                    vui.videoFullRangeFlag = (advancedOptions->colorRange == 1) ? 1 : 0;
                    if (advancedOptions->colorPrimaries >= 0 || advancedOptions->transferChar >= 0 || advancedOptions->colorMatrix >= 0)
                    {
                        vui.colourDescriptionPresentFlag = 1;
                        vui.colourPrimaries = static_cast<NV_ENC_VUI_COLOR_PRIMARIES>(advancedOptions->colorPrimaries >= 0 ? advancedOptions->colorPrimaries : 2);
                        vui.transferCharacteristics = static_cast<NV_ENC_VUI_TRANSFER_CHARACTERISTIC>(advancedOptions->transferChar >= 0 ? advancedOptions->transferChar : 2);
                        vui.colourMatrix = static_cast<NV_ENC_VUI_MATRIX_COEFFS>(advancedOptions->colorMatrix >= 0 ? advancedOptions->colorMatrix : 2);
                    }
                }
                if (advancedOptions->chromaLoc >= 0)
                {
                    vui.chromaSampleLocationFlag = 1;
                    vui.chromaSampleLocationTop = static_cast<uint32_t>(advancedOptions->chromaLoc);
                    vui.chromaSampleLocationBot = static_cast<uint32_t>(advancedOptions->chromaLoc);
                }
            }
        }

        status = state->funcs.nvEncInitializeEncoder(state->session, &state->initParams);
        if (!CheckStatus(state, status, L"nvEncInitializeEncoder failed"))
        {
            return false;
        }

        if (!TryInitAv1CodecPrivate(state))
        {
            return false;
        }

        if (!allowAsync)
        {
            state->initParams.enableEncodeAsync = 0;
            state->asyncEnabled = false;
            if (codec == kCodecHevc)
            {
                LogLine(state, L"HEVC async disabled (sync mode)");
            }
            NV_ENC_CREATE_BITSTREAM_BUFFER createBitstream{};
            createBitstream.version = NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
            status = state->funcs.nvEncCreateBitstreamBuffer(state->session, &createBitstream);
            if (!CheckStatus(state, status, L"nvEncCreateBitstreamBuffer failed"))
            {
                return false;
            }
            state->bitstream = createBitstream.bitstreamBuffer;
        }
        else
        {
            uint32_t asyncDepth = 8;
            uint32_t reorderDelay = state->config.frameIntervalP > 1 ? static_cast<uint32_t>(state->config.frameIntervalP - 1) : 0;
            uint32_t lookahead = (state->config.rcParams.enableLookahead && state->config.rcParams.lookaheadDepth > 0)
                ? static_cast<uint32_t>(state->config.rcParams.lookaheadDepth)
                : 0;
            asyncDepth = std::max<uint32_t>(asyncDepth, lookahead + reorderDelay + 4);
            asyncDepth = std::min<uint32_t>(asyncDepth, 32);
            LogLine(state, L"async depth=" + std::to_wstring(asyncDepth)
                + L" lookahead=" + std::to_wstring(state->config.rcParams.enableLookahead)
                + L" depth=" + std::to_wstring(state->config.rcParams.lookaheadDepth));

            if (!InitializeAsyncResources(state, asyncDepth))
            {
                state->initParams.enableEncodeAsync = 0;
                state->asyncEnabled = false;
            if (codec == kCodecHevc)
            {
                LogLine(state, L"HEVC async failed, fallback to sync");
            }
                NV_ENC_CREATE_BITSTREAM_BUFFER createBitstream{};
                createBitstream.version = NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
                status = state->funcs.nvEncCreateBitstreamBuffer(state->session, &createBitstream);
                if (!CheckStatus(state, status, L"nvEncCreateBitstreamBuffer failed"))
                {
                    return false;
                }
                state->bitstream = createBitstream.bitstreamBuffer;
            }
        }
        return true;
    }

    bool SubmitRegisteredResource(EncoderState* state, NV_ENC_REGISTERED_PTR registered, NV_ENC_BUFFER_FORMAT usedBufferFormat, size_t asyncSlot);

    bool AcquireNextAsyncSlot(EncoderState* state, size_t& outSlot)
    {
        outSlot = 0;
        if (!state->asyncEnabled || state->asyncBitstreams.empty())
        {
            return true;
        }
        outSlot = state->asyncIndex % state->asyncBitstreams.size();
        if (state->asyncPending[outSlot])
        {
            // Wait for and unmap this slot BEFORE touching rgbTextures[outSlot].
            if (!ConsumeAsyncBitstream(state, outSlot))
            {
                return false;
            }
        }
        return true;
    }

    bool EncodeTexture(EncoderState* state, ID3D11Texture2D* texture)
    {
        if (!state || !texture)
        {
            return false;
        }

        size_t slot = 0;
        if (!AcquireNextAsyncSlot(state, slot))
        {
            return false;
        }

        NV_ENC_REGISTERED_PTR registered = nullptr;
        NV_ENC_BUFFER_FORMAT usedBufferFormat = state->bufferFormat;
        if (state->fastPreset != 0)
        {
            auto* converted = ConvertToNv12(state, texture);
            if (!converted)
            {
                // Fall back to RGB path when NV12 conversion is unavailable.
                state->fastPreset = 0;
                state->bufferFormat = state->originalBufferFormat;
            }
            else
            {
                texture = converted;

                if (!state->registeredNv12)
                {
                    NV_ENC_REGISTER_RESOURCE registerRes{};
                    registerRes.version = NV_ENC_REGISTER_RESOURCE_VER;
                    registerRes.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_DIRECTX;
                    registerRes.resourceToRegister = texture;
                    registerRes.width = state->width;
                    registerRes.height = state->height;
                    registerRes.bufferFormat = state->bufferFormat;
                    registerRes.bufferUsage = NV_ENC_INPUT_IMAGE;
                    auto status = state->funcs.nvEncRegisterResource(state->session, &registerRes);
                    if (!CheckStatus(state, status, L"nvEncRegisterResource failed"))
                    {
                        return false;
                    }
                    state->registeredNv12 = registerRes.registeredResource;
                }
                registered = state->registeredNv12;
                usedBufferFormat = state->bufferFormat;
                state->hasLastEncodedRgb = false;
            }
        }

        if (state->enableTrueHdr)
        {
            if (!RunTrueHdr(state, texture, slot))
            {
                return false;
            }
            registered = state->registeredTrueHdrs[slot];
            usedBufferFormat = NV_ENC_BUFFER_FORMAT_ABGR10;
            state->lastEncodedTrueHdrSlot = slot;
            state->hasLastEncodedTrueHdr = true;
            state->hasLastEncodedRgb = false;
        }
        else if (!registered)
        {
            if (!EnsureRgbResource(state, texture, slot))
            {
                SetError(state, L"Failed to prepare RGB input resource.");
                return false;
            }

            state->deviceContext->CopyResource(state->rgbTextures[slot], texture);
            state->deviceContext->Flush();
            registered = state->registeredRgbs[slot];
            usedBufferFormat = state->bufferFormat;
            state->lastEncodedRgbSlot = slot;
            state->hasLastEncodedRgb = true;
            state->hasLastEncodedTrueHdr = false;
        }

        state->lastEncodedRegistered = registered;
        state->lastEncodedBufferFormat = usedBufferFormat;
        return SubmitRegisteredResource(state, registered, usedBufferFormat, slot);
    }

    bool EncodeRepeatFrame(EncoderState* state)
    {
        if (!state || !state->lastEncodedRegistered)
        {
            SetError(state, L"No previous frame available to repeat.");
            return false;
        }

        size_t slot = 0;
        if (!AcquireNextAsyncSlot(state, slot))
        {
            return false;
        }

        NV_ENC_REGISTERED_PTR registered = state->lastEncodedRegistered;
        NV_ENC_BUFFER_FORMAT usedBufferFormat = state->lastEncodedBufferFormat;
        if (state->asyncEnabled && state->hasLastEncodedTrueHdr
            && state->lastEncodedTrueHdrSlot < state->trueHdrTextures.size()
            && state->trueHdrTextures[state->lastEncodedTrueHdrSlot])
        {
            ID3D11Texture2D* prevTex = state->trueHdrTextures[state->lastEncodedTrueHdrSlot];
            if (slot != state->lastEncodedTrueHdrSlot)
            {
                if (!EnsureTrueHdrResources(state, slot))
                {
                    SetError(state, L"Failed to prepare TrueHDR repeat resource.");
                    return false;
                }
                state->deviceContext->CopyResource(state->trueHdrTextures[slot], prevTex);
                state->deviceContext->Flush();
            }
            registered = state->registeredTrueHdrs[slot];
            usedBufferFormat = NV_ENC_BUFFER_FORMAT_ABGR10;
            state->lastEncodedTrueHdrSlot = slot;
            state->lastEncodedRegistered = registered;
            state->lastEncodedBufferFormat = usedBufferFormat;
        }
        else if (state->asyncEnabled && state->hasLastEncodedRgb
            && state->lastEncodedRgbSlot < state->rgbTextures.size()
            && state->rgbTextures[state->lastEncodedRgbSlot])
        {
            // Copy into this slot's dedicated RGB texture so each in-flight async encode owns its own mapped resource.
            ID3D11Texture2D* prevTex = state->rgbTextures[state->lastEncodedRgbSlot];
            if (slot != state->lastEncodedRgbSlot)
            {
                if (!EnsureRgbResource(state, prevTex, slot))
                {
                    SetError(state, L"Failed to prepare RGB repeat resource.");
                    return false;
                }
                state->deviceContext->CopyResource(state->rgbTextures[slot], prevTex);
                state->deviceContext->Flush();
            }
            registered = state->registeredRgbs[slot];
            usedBufferFormat = state->bufferFormat;
            state->lastEncodedRgbSlot = slot;
            state->lastEncodedRegistered = registered;
            state->lastEncodedBufferFormat = usedBufferFormat;
        }

        return SubmitRegisteredResource(state, registered, usedBufferFormat, slot);
    }

    bool SubmitRegisteredResource(EncoderState* state, NV_ENC_REGISTERED_PTR registered, NV_ENC_BUFFER_FORMAT usedBufferFormat, size_t asyncSlot)
    {
        if (!state || !registered)
        {
            return false;
        }

        NV_ENC_MAP_INPUT_RESOURCE map{};
        map.version = NV_ENC_MAP_INPUT_RESOURCE_VER;
        map.registeredResource = registered;
        auto status = state->funcs.nvEncMapInputResource(state->session, &map);
        if (!CheckStatus(state, status, L"nvEncMapInputResource failed"))
        {
            return false;
        }

        NV_ENC_PIC_PARAMS pic{};
        pic.version = NV_ENC_PIC_PARAMS_VER;
        pic.inputBuffer = map.mappedResource;
        pic.bufferFmt = usedBufferFormat;
        pic.inputWidth = state->width;
        pic.inputHeight = state->height;
        if (state->asyncEnabled)
        {
            pic.outputBitstream = state->asyncBitstreams[asyncSlot];
            pic.completionEvent = state->asyncEvents[asyncSlot];
        }
        else
        {
            pic.outputBitstream = state->bitstream;
        }
        pic.pictureStruct = NV_ENC_PIC_STRUCT_FRAME;
        pic.inputTimeStamp = state->frameIndex++;
        pic.inputDuration = 1;
        if (state->forceNextIdr)
        {
            pic.encodePicFlags = NV_ENC_PIC_FLAG_FORCEIDR | NV_ENC_PIC_FLAG_OUTPUT_SPSPPS;
            state->forceNextIdr = false;
        }
        if (state->codec == kCodecHevc)
        {
            if (state->hasMasteringDisplay)
            {
                pic.codecPicParams.hevcPicParams.pMasteringDisplay = &state->masteringDisplay;
            }
            if (state->hasMaxCll)
            {
                pic.codecPicParams.hevcPicParams.pMaxCll = &state->maxCll;
            }
        }
        else if (state->codec == kCodecAv1)
        {
            if (state->hasMasteringDisplay)
            {
                pic.codecPicParams.av1PicParams.pMasteringDisplay = &state->masteringDisplay;
            }
            if (state->hasMaxCll)
            {
                pic.codecPicParams.av1PicParams.pMaxCll = &state->maxCll;
            }
        }

        status = state->funcs.nvEncEncodePicture(state->session, &pic);
        if (status == NV_ENC_ERR_NEED_MORE_INPUT)
        {
            LogLine(state, L"encode needs more input");
            if (state->asyncEnabled)
            {
                state->asyncMappedInputs[asyncSlot] = map.mappedResource;
                state->asyncPending[asyncSlot] = true;
                state->asyncIndex = (asyncSlot + 1) % state->asyncBitstreams.size();
            }
            else
            {
                state->funcs.nvEncUnmapInputResource(state->session, map.mappedResource);
            }
            return true;
        }
        if (!CheckStatus(state, status, L"nvEncEncodePicture failed"))
        {
            state->funcs.nvEncUnmapInputResource(state->session, map.mappedResource);
            return false;
        }

        if (state->asyncEnabled)
        {
            state->asyncMappedInputs[asyncSlot] = map.mappedResource;
            state->asyncPending[asyncSlot] = true;
            state->asyncIndex = (asyncSlot + 1) % state->asyncBitstreams.size();
            return true;
        }

        NV_ENC_LOCK_BITSTREAM lockBitstream{};
        lockBitstream.version = NV_ENC_LOCK_BITSTREAM_VER;
        lockBitstream.outputBitstream = state->bitstream;
        status = state->funcs.nvEncLockBitstream(state->session, &lockBitstream);
        if (!CheckStatus(state, status, L"nvEncLockBitstream failed"))
        {
            state->funcs.nvEncUnmapInputResource(state->session, map.mappedResource);
            return false;
        }

        bool ok = ProcessEncodedBitstream(state,
            static_cast<uint8_t*>(lockBitstream.bitstreamBufferPtr),
            lockBitstream.bitstreamSizeInBytes,
            lockBitstream.pictureType,
            lockBitstream.outputTimeStamp);

        status = state->funcs.nvEncUnlockBitstream(state->session, state->bitstream);
        state->funcs.nvEncUnmapInputResource(state->session, map.mappedResource);
        if (!CheckStatus(state, status, L"nvEncUnlockBitstream failed"))
        {
            return false;
        }

        return ok;
    }

    bool EnsureRgbResource(EncoderState* state, ID3D11Texture2D* texture, size_t slot)
    {
        if (!state || !state->device || !texture)
        {
            return false;
        }

        if (!state->deviceContext)
        {
            state->device->GetImmediateContext(&state->deviceContext);
            if (!state->deviceContext)
            {
                return false;
            }
        }

        if (state->rgbTextures.size() <= slot)
        {
            state->rgbTextures.resize(slot + 1, nullptr);
            state->registeredRgbs.resize(slot + 1, nullptr);
        }

        D3D11_TEXTURE2D_DESC srcDesc{};
        texture->GetDesc(&srcDesc);

        bool recreate = false;
        if (!state->rgbTextures[slot])
        {
            recreate = true;
        }
        else
        {
            D3D11_TEXTURE2D_DESC dstDesc{};
            state->rgbTextures[slot]->GetDesc(&dstDesc);
            if (dstDesc.Width != srcDesc.Width || dstDesc.Height != srcDesc.Height || dstDesc.Format != srcDesc.Format)
            {
                recreate = true;
            }
        }

        if (recreate)
        {
            if (state->registeredRgbs[slot])
            {
                if (state->lastEncodedRegistered == state->registeredRgbs[slot])
                {
                    state->lastEncodedRegistered = nullptr;
                }
                state->funcs.nvEncUnregisterResource(state->session, state->registeredRgbs[slot]);
                state->registeredRgbs[slot] = nullptr;
            }
            if (state->rgbTextures[slot])
            {
                state->rgbTextures[slot]->Release();
                state->rgbTextures[slot] = nullptr;
            }

            D3D11_TEXTURE2D_DESC desc = srcDesc;
            desc.MipLevels = 1;
            desc.ArraySize = 1;
            desc.SampleDesc.Count = 1;
            desc.SampleDesc.Quality = 0;
            desc.Usage = D3D11_USAGE_DEFAULT;
            desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            desc.CPUAccessFlags = 0;
            desc.MiscFlags = 0;

            if (FAILED(state->device->CreateTexture2D(&desc, nullptr, &state->rgbTextures[slot])) || !state->rgbTextures[slot])
            {
                return false;
            }
        }

        if (!state->registeredRgbs[slot])
        {
            NV_ENC_REGISTER_RESOURCE registerRes{};
            registerRes.version = NV_ENC_REGISTER_RESOURCE_VER;
            registerRes.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_DIRECTX;
            registerRes.resourceToRegister = state->rgbTextures[slot];
            registerRes.width = state->width;
            registerRes.height = state->height;
            registerRes.bufferFormat = state->bufferFormat;
            registerRes.bufferUsage = NV_ENC_INPUT_IMAGE;

            auto status = state->funcs.nvEncRegisterResource(state->session, &registerRes);
            if (!CheckStatus(state, status, L"nvEncRegisterResource failed"))
            {
                return false;
            }
            state->registeredRgbs[slot] = registerRes.registeredResource;
        }

        return true;
    }

    struct TrueHdrCBufferData
    {
        uint32_t width;
        uint32_t height;
        float contrast;
        float saturation;
        float middleGray;
        float maxLuminance;
        float pad0;
        float pad1;
    };

    bool EnsureTrueHdrResources(EncoderState* state, size_t slot)
    {
        if (!state || !state->device)
        {
            return false;
        }
        if (!state->deviceContext)
        {
            state->device->GetImmediateContext(&state->deviceContext);
            if (!state->deviceContext)
            {
                return false;
            }
        }

        if (!state->trueHdrShader)
        {
            if (!state->d3dCompilerModule)
            {
                state->d3dCompilerModule = LoadLibraryExW(L"d3dcompiler_47.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
                if (!state->d3dCompilerModule)
                {
                    SetError(state, L"TrueHDR: d3dcompiler_47.dll not found.");
                    return false;
                }
            }
            using PfnD3DCompile = HRESULT(WINAPI*)(LPCVOID, SIZE_T, LPCSTR, const D3D_SHADER_MACRO*, ID3DInclude*, LPCSTR, LPCSTR, UINT, UINT, ID3DBlob**, ID3DBlob**);
            auto compileFn = reinterpret_cast<PfnD3DCompile>(GetProcAddress(state->d3dCompilerModule, "D3DCompile"));
            if (!compileFn)
            {
                SetError(state, L"TrueHDR: D3DCompile entry point not found.");
                return false;
            }

            static const char kTrueHdrHlsl[] = R"(
cbuffer Params : register(b0)
{
    uint Width;
    uint Height;
    float Contrast;
    float Saturation;
    float MiddleGray;
    float MaxLuminance;
    float Pad0;
    float Pad1;
};

Texture2D<float4> SrcTex : register(t0);
RWTexture2D<unorm float4> DstTex : register(u0);

float3 SrgbToLinear(float3 c)
{
    float3 lo = c / 12.92;
    float3 hi = pow(max((c + 0.055) / 1.055, 0.0), 2.4);
    return lerp(lo, hi, step(0.04045, c));
}

float3 LinearToPQ(float3 nits)
{
    float3 y = saturate(nits / 10000.0);
    const float m1 = 0.1593017578125;
    const float m2 = 78.84375;
    const float c1 = 0.8359375;
    const float c2 = 18.8515625;
    const float c3 = 18.6875;
    float3 ym1 = pow(max(y, 0.0), m1);
    return pow(saturate((c1 + c2 * ym1) / (1.0 + c3 * ym1)), m2);
}

[numthreads(16, 16, 1)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= Width || dtid.y >= Height) return;
    float3 srgb = saturate(SrcTex.Load(int3(dtid.xy, 0)).rgb);
    float3 lin709 = SrgbToLinear(srgb);

    float luma = max(dot(lin709, float3(0.2126, 0.7152, 0.0722)), 1e-6);
    float pivot = clamp(MiddleGray * 0.41, 0.05, 0.5);
    float targetLuma = pow(luma / pivot, Contrast) * pivot;
    float3 graded = lin709 * (targetLuma / luma);
    float gradedLuma = max(dot(graded, float3(0.2126, 0.7152, 0.0722)), 1e-6);
    graded = max(lerp(gradedLuma.xxx, graded, Saturation), 0.0);

    float sdrWhite = 203.0 * clamp(MiddleGray / 0.44, 0.5, 2.0);
    float peak = max(MaxLuminance, sdrWhite);
    float boost = (peak / sdrWhite) - 1.0;
    float hlWeight = smoothstep(0.35, 1.0, saturate(gradedLuma)) * pow(saturate(gradedLuma), 1.5);
    float hdrLumaNits = min(sdrWhite * gradedLuma * (1.0 + boost * hlWeight), peak);
    float3 nits709 = graded * (hdrLumaNits / max(gradedLuma, 1e-6));

    // Rec.709 -> Rec.2020 (ITU-R BT.2087)
    float3 nits2020;
    nits2020.r = 0.6274040 * nits709.r + 0.3292820 * nits709.g + 0.0433136 * nits709.b;
    nits2020.g = 0.0690970 * nits709.r + 0.9195400 * nits709.g + 0.0113612 * nits709.b;
    nits2020.b = 0.0163916 * nits709.r + 0.0880132 * nits709.g + 0.8955950 * nits709.b;
    nits2020 = max(nits2020, 0.0);

    float3 pq = LinearToPQ(nits2020);
    DstTex[dtid.xy] = float4(saturate(pq), 1.0);
}
)";
            ID3DBlob* shaderBlob = nullptr;
            ID3DBlob* errorBlob = nullptr;
            HRESULT hr = compileFn(kTrueHdrHlsl, sizeof(kTrueHdrHlsl) - 1, "TrueHdrCS", nullptr, nullptr, "main", "cs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &shaderBlob, &errorBlob);
            if (errorBlob) errorBlob->Release();
            if (FAILED(hr) || !shaderBlob)
            {
                if (shaderBlob) shaderBlob->Release();
                SetError(state, L"TrueHDR: failed to compile HLSL compute shader.");
                return false;
            }
            hr = state->device->CreateComputeShader(shaderBlob->GetBufferPointer(), shaderBlob->GetBufferSize(), nullptr, &state->trueHdrShader);
            shaderBlob->Release();
            if (FAILED(hr) || !state->trueHdrShader)
            {
                SetError(state, L"TrueHDR: CreateComputeShader failed.");
                return false;
            }
        }

        if (!state->trueHdrCBuffer)
        {
            D3D11_BUFFER_DESC cbDesc{};
            cbDesc.ByteWidth = sizeof(TrueHdrCBufferData);
            cbDesc.Usage = D3D11_USAGE_DEFAULT;
            cbDesc.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
            TrueHdrCBufferData initData{};
            initData.width = static_cast<uint32_t>(state->width);
            initData.height = static_cast<uint32_t>(state->height);
            initData.contrast = static_cast<float>(state->trueHdrContrast) / 100.0f;
            initData.saturation = static_cast<float>(state->trueHdrSaturation) / 100.0f;
            initData.middleGray = static_cast<float>(state->trueHdrMiddleGray) / 100.0f;
            initData.maxLuminance = static_cast<float>(state->trueHdrMaxLuminance);
            D3D11_SUBRESOURCE_DATA sub{ &initData, 0, 0 };
            if (FAILED(state->device->CreateBuffer(&cbDesc, &sub, &state->trueHdrCBuffer)) || !state->trueHdrCBuffer)
            {
                SetError(state, L"TrueHDR: CreateBuffer failed.");
                return false;
            }
        }

        if (state->trueHdrTextures.size() <= slot)
        {
            state->trueHdrTextures.resize(slot + 1, nullptr);
            state->trueHdrUavs.resize(slot + 1, nullptr);
            state->registeredTrueHdrs.resize(slot + 1, nullptr);
        }

        if (!state->trueHdrTextures[slot])
        {
            D3D11_TEXTURE2D_DESC desc{};
            desc.Width = static_cast<UINT>(state->width);
            desc.Height = static_cast<UINT>(state->height);
            desc.MipLevels = 1;
            desc.ArraySize = 1;
            desc.Format = DXGI_FORMAT_R10G10B10A2_UNORM;
            desc.SampleDesc.Count = 1;
            desc.Usage = D3D11_USAGE_DEFAULT;
            desc.BindFlags = D3D11_BIND_UNORDERED_ACCESS | D3D11_BIND_SHADER_RESOURCE;
            if (FAILED(state->device->CreateTexture2D(&desc, nullptr, &state->trueHdrTextures[slot])) || !state->trueHdrTextures[slot])
            {
                SetError(state, L"TrueHDR: CreateTexture2D (R10G10B10A2_UNORM) failed.");
                return false;
            }
            if (FAILED(state->device->CreateUnorderedAccessView(state->trueHdrTextures[slot], nullptr, &state->trueHdrUavs[slot])) || !state->trueHdrUavs[slot])
            {
                SetError(state, L"TrueHDR: CreateUnorderedAccessView failed.");
                return false;
            }
        }

        if (!state->registeredTrueHdrs[slot])
        {
            NV_ENC_REGISTER_RESOURCE registerRes{};
            registerRes.version = NV_ENC_REGISTER_RESOURCE_VER;
            registerRes.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_DIRECTX;
            registerRes.resourceToRegister = state->trueHdrTextures[slot];
            registerRes.width = state->width;
            registerRes.height = state->height;
            registerRes.bufferFormat = NV_ENC_BUFFER_FORMAT_ABGR10;
            registerRes.bufferUsage = NV_ENC_INPUT_IMAGE;
            auto status = state->funcs.nvEncRegisterResource(state->session, &registerRes);
            if (!CheckStatus(state, status, L"nvEncRegisterResource (TrueHDR ABGR10) failed"))
            {
                return false;
            }
            state->registeredTrueHdrs[slot] = registerRes.registeredResource;
        }
        return true;
    }

    bool RunTrueHdr(EncoderState* state, ID3D11Texture2D* srcTexture, size_t slot)
    {
        if (!EnsureTrueHdrResources(state, slot))
        {
            return false;
        }
        ID3D11ShaderResourceView* srv = nullptr;
        D3D11_TEXTURE2D_DESC srcDesc{};
        srcTexture->GetDesc(&srcDesc);
        ID3D11Texture2D* srvSource = srcTexture;
        if ((srcDesc.BindFlags & D3D11_BIND_SHADER_RESOURCE) == 0)
        {
            if (!EnsureRgbResource(state, srcTexture, slot))
            {
                SetError(state, L"TrueHDR: failed to prepare SRV copy texture.");
                return false;
            }
            state->deviceContext->CopyResource(state->rgbTextures[slot], srcTexture);
            srvSource = state->rgbTextures[slot];
        }
        if (FAILED(state->device->CreateShaderResourceView(srvSource, nullptr, &srv)) || !srv)
        {
            SetError(state, L"TrueHDR: CreateShaderResourceView failed.");
            return false;
        }

        ID3D11UnorderedAccessView* uav = state->trueHdrUavs[slot];
        ID3D11Buffer* cb = state->trueHdrCBuffer;
        state->deviceContext->CSSetShader(state->trueHdrShader, nullptr, 0);
        state->deviceContext->CSSetConstantBuffers(0, 1, &cb);
        state->deviceContext->CSSetShaderResources(0, 1, &srv);
        state->deviceContext->CSSetUnorderedAccessViews(0, 1, &uav, nullptr);
        state->deviceContext->Dispatch(static_cast<UINT>((state->width + 15) / 16), static_cast<UINT>((state->height + 15) / 16), 1);

        ID3D11ShaderResourceView* nullSrv = nullptr;
        ID3D11UnorderedAccessView* nullUav = nullptr;
        state->deviceContext->CSSetShaderResources(0, 1, &nullSrv);
        state->deviceContext->CSSetUnorderedAccessViews(0, 1, &nullUav, nullptr);
        state->deviceContext->Flush();
        srv->Release();
        return true;
    }

    bool EnsureVideoProcessor(EncoderState* state)
    {
        if (!state || !state->device)
        {
            return false;
        }
        if (state->videoProcessor && state->videoDevice && state->videoContext && state->videoEnumerator && state->nv12Texture && state->vpOutputView)
        {
            return true;
        }

        state->device->QueryInterface(__uuidof(ID3D11VideoDevice), reinterpret_cast<void**>(&state->videoDevice));
        if (!state->videoDevice)
        {
            return false;
        }

        ID3D11DeviceContext* context = nullptr;
        state->device->GetImmediateContext(&context);
        if (context)
        {
            context->QueryInterface(__uuidof(ID3D11VideoContext), reinterpret_cast<void**>(&state->videoContext));
            context->Release();
        }
        if (!state->videoContext)
        {
            return false;
        }

        D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
        desc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        desc.InputWidth = static_cast<UINT>(state->width);
        desc.InputHeight = static_cast<UINT>(state->height);
        desc.OutputWidth = static_cast<UINT>(state->width);
        desc.OutputHeight = static_cast<UINT>(state->height);
        desc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;

        if (FAILED(state->videoDevice->CreateVideoProcessorEnumerator(&desc, &state->videoEnumerator)) || !state->videoEnumerator)
        {
            return false;
        }

        if (FAILED(state->videoDevice->CreateVideoProcessor(state->videoEnumerator, 0, &state->videoProcessor)) || !state->videoProcessor)
        {
            return false;
        }

        D3D11_TEXTURE2D_DESC texDesc{};
        texDesc.Width = static_cast<UINT>(state->width);
        texDesc.Height = static_cast<UINT>(state->height);
        texDesc.MipLevels = 1;
        texDesc.ArraySize = 1;
        texDesc.Format = DXGI_FORMAT_NV12;
        texDesc.SampleDesc.Count = 1;
        texDesc.Usage = D3D11_USAGE_DEFAULT;
        texDesc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        if (FAILED(state->device->CreateTexture2D(&texDesc, nullptr, &state->nv12Texture)) || !state->nv12Texture)
        {
            return false;
        }

        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC outDesc{};
        outDesc.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        outDesc.Texture2D.MipSlice = 0;
        if (FAILED(state->videoDevice->CreateVideoProcessorOutputView(state->nv12Texture, state->videoEnumerator, &outDesc, &state->vpOutputView)) || !state->vpOutputView)
        {
            return false;
        }

        return true;
    }

    ID3D11Texture2D* ConvertToNv12(EncoderState* state, ID3D11Texture2D* texture)
    {
        if (!state || !texture)
        {
            return nullptr;
        }
        if (!EnsureVideoProcessor(state))
        {
            return nullptr;
        }

        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC inDesc{};
        inDesc.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        inDesc.Texture2D.MipSlice = 0;
        inDesc.Texture2D.ArraySlice = 0;

        ID3D11VideoProcessorInputView* inputView = nullptr;
        if (FAILED(state->videoDevice->CreateVideoProcessorInputView(texture, state->videoEnumerator, &inDesc, &inputView)) || !inputView)
        {
            return nullptr;
        }

        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE;
        stream.pInputSurface = inputView;
        state->videoContext->VideoProcessorBlt(state->videoProcessor, state->vpOutputView, 0, 1, &stream);
        inputView->Release();

        return state->nv12Texture;
    }

    void StartWriterThread(EncoderState* state)
    {
        if (!state || state->writerStarted.load(std::memory_order_acquire))
        {
            return;
        }
        std::lock_guard<std::mutex> startLock(state->writerMutex);
        if (state->writerStarted.load(std::memory_order_relaxed))
        {
            return;
        }
        LogLine(state, L"writer thread start");
        state->writerStop = false;
        state->writerError = false;
        state->writerStarted.store(true, std::memory_order_release);
        state->writerThread = std::thread([state]()
        {
            for (;;)
            {
                EncoderState::EncodedSample sample;
                {
                    std::unique_lock<std::mutex> lock(state->writerMutex);
                    state->writerCv.wait(lock, [state]()
                    {
                        return state->writerStop || !state->sampleQueue.empty();
                    });
                    if (state->writerStop && state->sampleQueue.empty())
                    {
                        break;
                    }
                    sample = std::move(state->sampleQueue.front());
                    state->sampleQueue.pop_front();
                    if (state->sampleQueueBytes >= sample.data.size())
                    {
                        state->sampleQueueBytes -= sample.data.size();
                    }
                    else
                    {
                        state->sampleQueueBytes = 0;
                    }
                }
                state->writerSpaceCv.notify_all();

                if (sample.data.empty())
                {
                    continue;
                }

                std::lock_guard<std::mutex> fileLock(state->fileMutex);
                uint64_t offset = state->file.Tell();
                if (!state->file.Write(sample.data.data(), sample.data.size()))
                {
                    SetError(state, L"Failed to write sample data.");
                    state->writerError = true;
                    state->writerSpaceCv.notify_all();
                    break;
                }
                if (sample.isAudio)
                {
                    state->audioSampleOffsets.push_back(offset);
                    state->audioSampleSizes.push_back(static_cast<uint32_t>(sample.data.size()));
                    state->audioSampleDurations.push_back(sample.audioDuration);
                    state->audioSampleTotal += sample.audioDuration;
                }
                else
                {
                    state->sampleOffsets.push_back(offset);
                    state->sampleSizes.push_back(static_cast<uint32_t>(sample.data.size()));
                    if (sample.pts >= 0)
                    {
                        state->samplePts.push_back(sample.pts);
                    }
                    else
                    {
                        state->samplePts.push_back(static_cast<int64_t>(state->sampleSizes.size() - 1));
                    }
                    if (sample.keyframe)
                    {
                        state->syncSamples.push_back(static_cast<uint32_t>(state->sampleSizes.size()));
                    }
                }
            }
            LogLine(state, L"writer thread exit");
        });
    }

    void StopWriterThread(EncoderState* state)
    {
        if (!state || !state->writerStarted.load(std::memory_order_acquire))
        {
            return;
        }
        LogLine(state, L"writer thread stop request");
        {
            std::lock_guard<std::mutex> lock(state->writerMutex);
            state->writerStop = true;
        }
        state->writerCv.notify_all();
        state->writerSpaceCv.notify_all();
        if (state->writerThread.joinable())
        {
            state->writerThread.join();
        }
        state->writerStarted.store(false, std::memory_order_release);
        LogLine(state, L"writer thread stopped");
    }

    bool EnqueueSample(EncoderState* state, std::vector<uint8_t>&& payload, bool keyframe, bool isAudio, uint32_t audioDuration, int64_t pts)
    {
        if (!state || payload.empty())
        {
            return true;
        }
        if (state->writerError)
        {
            return false;
        }
        const size_t sz = payload.size();
        {
            std::unique_lock<std::mutex> lock(state->writerMutex);
            state->writerSpaceCv.wait(lock, [state, sz]()
            {
                return state->writerStop || state->writerError || state->sampleQueue.empty() || (state->sampleQueueBytes + sz <= EncoderState::kMaxSampleQueueBytes);
            });
            if (state->writerStop || state->writerError)
            {
                return false;
            }
            state->sampleQueueBytes += sz;
            state->sampleQueue.push_back({ std::move(payload), keyframe, isAudio, audioDuration, pts });
        }
        state->writerCv.notify_one();
        return true;
    }
}

void* NvencCreate(ID3D11Device* device, int width, int height, int fps, int bitrateKbps, int codec, int quality, int fastPreset, int rateControlMode, int maxBitrateKbps, int bufferFormat, int hevcAsync, int enableDebugLog, const wchar_t* outputPath)
{
    if (!device || !outputPath)
    {
        return nullptr;
    }

    auto* state = new EncoderState();
    state->outputPath = outputPath;
    state->logEnabled = enableDebugLog != 0;
    OpenLog(state);
    LogLine(state, L"create encoder");

    if (!InitializeEncoder(state, device, width, height, fps, bitrateKbps, codec, quality, fastPreset, rateControlMode, maxBitrateKbps, static_cast<NV_ENC_BUFFER_FORMAT>(bufferFormat), hevcAsync, nullptr))
    {
        return state;
    }

    std::vector<uint8_t> empty;
    if (!InitializeMp4Writer(state, codec, empty))
    {
        return state;
    }

    LogLine(state, L"encoder initialized");
    return state;
}

void* NvencCreateWithOptions(ID3D11Device* device, int width, int height, int fps, int bufferFormat, int hevcAsync, int enableDebugLog, const wchar_t* outputPath, const NvencEncoderOptions* options)
{
    if (!device || !outputPath || !options)
    {
        return nullptr;
    }

    auto* state = new EncoderState();
    state->outputPath = outputPath;
    state->logEnabled = enableDebugLog != 0;
    OpenLog(state);
    LogLine(state, L"create encoder (NVEncC command line mode)");

    if (options->version != 2 || options->size < static_cast<int>(sizeof(NvencEncoderOptions)))
    {
        SetError(state, L"NVEncC option structure version mismatch. Reinstall the plug-in.");
        return state;
    }

    if (!InitializeEncoder(state, device, width, height, fps,
        options->bitrateKbps, options->codec, 1, 0,
        options->rateControl == NV_ENC_PARAMS_RC_VBR ? 1 : 0,
        options->maxBitrateKbps, static_cast<NV_ENC_BUFFER_FORMAT>(bufferFormat),
        hevcAsync, options))
    {
        return state;
    }

    std::vector<uint8_t> empty;
    if (!InitializeMp4Writer(state, options->codec, empty))
    {
        return state;
    }

    LogLine(state, L"encoder initialized (NVEncC command line mode)");
    return state;
}

int NvencEncode(void* handle, ID3D11Texture2D* texture)
{
    auto* state = reinterpret_cast<EncoderState*>(handle);
    if (!state || !texture)
    {
        return 0;
    }

    if (!EncodeTexture(state, texture))
    {
        return 0;
    }

    return 1;
}

int NvencEncodeRepeat(void* handle)
{
    auto* state = reinterpret_cast<EncoderState*>(handle);
    if (!state)
    {
        return 0;
    }

    if (!EncodeRepeatFrame(state))
    {
        return 0;
    }

    return 1;
}

int NvencWriteAudio(void* handle, const float* samples, int sampleCount, int sampleRate, int channels)
{
    auto* state = reinterpret_cast<EncoderState*>(handle);
    if (!state || !samples || sampleCount <= 0 || state->audioDisable)
    {
        return 1;
    }

    if (!InitializeAudioEncoder(state, sampleRate, channels))
    {
        return 0;
    }

    const uint32_t frameSamples = 1024;
    state->audioPcmBuffer.reserve(state->audioPcmBuffer.size() + static_cast<size_t>(sampleCount));
    for (int i = 0; i < sampleCount; ++i)
    {
        float v = samples[i];
        v = ClampFloat(v, -1.0f, 1.0f);
        int16_t s = static_cast<int16_t>(v * 32767.0f);
        state->audioPcmBuffer.push_back(s);
    }

    const uint32_t channelsCount = static_cast<uint32_t>(channels);
    const size_t frameCount = static_cast<size_t>(frameSamples) * channelsCount;
    while (state->audioPcmBuffer.size() - state->audioPcmRead >= frameCount)
    {
        const int16_t* frame = state->audioPcmBuffer.data() + state->audioPcmRead;
        if (!EncodeAudioFrame(state, frame, frameSamples))
        {
            return 0;
        }
        state->audioPcmRead += frameCount;
    }

    if (state->audioPcmRead > 0 && state->audioPcmRead > 8192)
    {
        state->audioPcmBuffer.erase(state->audioPcmBuffer.begin(), state->audioPcmBuffer.begin() + static_cast<long long>(state->audioPcmRead));
        state->audioPcmRead = 0;
    }

    return 1;
}

int NvencFinalize(void* handle)
{
    auto* state = reinterpret_cast<EncoderState*>(handle);
    if (!state)
    {
        return 0;
    }

    NV_ENC_PIC_PARAMS pic{};
    pic.version = NV_ENC_PIC_PARAMS_VER;
    pic.encodePicFlags = NV_ENC_PIC_FLAG_EOS;
    if (state->asyncEnabled)
    {
        if (state->asyncBitstreams.empty())
        {
            SetError(state, L"NVENC async resources are unavailable.");
            return 0;
        }

        const size_t asyncSlot = state->asyncIndex % state->asyncBitstreams.size();
        if (state->asyncPending[asyncSlot] && !ConsumeAsyncBitstream(state, asyncSlot))
        {
            return 0;
        }

        pic.outputBitstream = state->asyncBitstreams[asyncSlot];
        pic.completionEvent = state->asyncEvents[asyncSlot];
        auto status = state->funcs.nvEncEncodePicture(state->session, &pic);
        if (status != NV_ENC_SUCCESS)
        {
            SetError(state, L"nvEncEncodePicture (EOS) failed");
            return 0;
        }

        state->asyncIndex = (asyncSlot + 1) % state->asyncBitstreams.size();
        LogLine(state, L"encode EOS submitted (async)");
        state->asyncPending[asyncSlot] = false;
        if (!WaitForAsyncEvent(state, state->asyncEvents[asyncSlot], L"nvEnc async EOS wait"))
        {
            return 0;
        }
        if (!DrainAsyncBitstreams(state))
        {
            return 0;
        }
    }
    else
    {
        pic.outputBitstream = state->bitstream;
        auto status = state->funcs.nvEncEncodePicture(state->session, &pic);
        if (status != NV_ENC_SUCCESS)
        {
            SetError(state, L"nvEncEncodePicture (EOS) failed");
            return 0;
        }
        LogLine(state, L"encode EOS submitted");
    }

    if (!FinalizeMp4(state))
    {
        return 0;
    }

    return 1;
}

void NvencDestroy(void* handle)
{
    auto* state = reinterpret_cast<EncoderState*>(handle);
    if (!state)
    {
        return;
    }

    LogLine(state, L"destroy");
    StopWriterThread(state);

    if (state->session)
    {
        ReleaseAsyncResources(state);
        for (auto& reg : state->registeredRgbs)
        {
            if (reg)
            {
                state->funcs.nvEncUnregisterResource(state->session, reg);
                reg = nullptr;
            }
        }
        state->registeredRgbs.clear();
        for (auto& reg : state->registeredTrueHdrs)
        {
            if (reg)
            {
                state->funcs.nvEncUnregisterResource(state->session, reg);
                reg = nullptr;
            }
        }
        state->registeredTrueHdrs.clear();
        state->lastEncodedRegistered = nullptr;
        if (state->registeredNv12)
        {
            state->funcs.nvEncUnregisterResource(state->session, state->registeredNv12);
            state->registeredNv12 = nullptr;
        }
        if (state->bitstream)
        {
            state->funcs.nvEncDestroyBitstreamBuffer(state->session, state->bitstream);
            state->bitstream = nullptr;
        }
        state->funcs.nvEncDestroyEncoder(state->session);
        state->session = nullptr;
    }

    if (state->aacEncoder)
    {
        state->aacEncoder->Release();
        state->aacEncoder = nullptr;
    }

    if (state->mfStarted)
    {
        MFShutdown();
        state->mfStarted = false;
    }

    if (state->comInitialized)
    {
        CoUninitialize();
        state->comInitialized = false;
    }

    if (state->nvencModule)
    {
        FreeLibrary(state->nvencModule);
        state->nvencModule = nullptr;
    }

    if (state->vpOutputView)
    {
        state->vpOutputView->Release();
        state->vpOutputView = nullptr;
    }
    for (auto& tex : state->rgbTextures)
    {
        if (tex)
        {
            tex->Release();
            tex = nullptr;
        }
    }
    state->rgbTextures.clear();
    for (auto& uav : state->trueHdrUavs)
    {
        if (uav)
        {
            uav->Release();
            uav = nullptr;
        }
    }
    state->trueHdrUavs.clear();
    for (auto& tex : state->trueHdrTextures)
    {
        if (tex)
        {
            tex->Release();
            tex = nullptr;
        }
    }
    state->trueHdrTextures.clear();
    if (state->trueHdrCBuffer)
    {
        state->trueHdrCBuffer->Release();
        state->trueHdrCBuffer = nullptr;
    }
    if (state->trueHdrShader)
    {
        state->trueHdrShader->Release();
        state->trueHdrShader = nullptr;
    }
    if (state->d3dCompilerModule)
    {
        FreeLibrary(state->d3dCompilerModule);
        state->d3dCompilerModule = nullptr;
    }
    if (state->nv12Texture)
    {
        state->nv12Texture->Release();
        state->nv12Texture = nullptr;
    }
    if (state->videoProcessor)
    {
        state->videoProcessor->Release();
        state->videoProcessor = nullptr;
    }
    if (state->videoEnumerator)
    {
        state->videoEnumerator->Release();
        state->videoEnumerator = nullptr;
    }
    if (state->videoContext)
    {
        state->videoContext->Release();
        state->videoContext = nullptr;
    }
    if (state->videoDevice)
    {
        state->videoDevice->Release();
        state->videoDevice = nullptr;
    }
    if (state->deviceContext)
    {
        state->deviceContext->Release();
        state->deviceContext = nullptr;
    }
    if (state->device)
    {
        state->device->Release();
        state->device = nullptr;
    }

    StopWriterThread(state);
    // Ensure output file handle is released even if finalize failed or was skipped.
    state->file.Close();

    CloseLog(state);
    delete state;
}

const wchar_t* NvencGetLastError(void* handle)
{
    auto* state = reinterpret_cast<EncoderState*>(handle);
    if (!state)
    {
        return L"";
    }
    std::lock_guard<std::mutex> lock(state->errorMutex);
    return state->lastError.c_str();
}

void* NvencPacketEncoderCreate(ID3D11Device* device, int width, int height, int fps, int bitrateKbps, int codec, int quality, int fastPreset, int rateControlMode, int maxBitrateKbps, int bufferFormat, int hevcAsync, int enableDebugLog, NvencPacketCallback callback, void* userData)
{
    if (!device || !callback)
    {
        return nullptr;
    }

    auto* state = new EncoderState();
    state->packetMode = true;
    state->packetCallback = callback;
    state->packetUserData = userData;
    state->logEnabled = enableDebugLog != 0;
    state->mp4Finalized = true;

    if (!InitializeEncoder(state, device, width, height, fps, bitrateKbps, codec, quality, fastPreset, rateControlMode, maxBitrateKbps, static_cast<NV_ENC_BUFFER_FORMAT>(bufferFormat), hevcAsync, nullptr))
    {
        return state;
    }

    return state;
}

void* NvencPacketEncoderCreateWithOptions(ID3D11Device* device, int width, int height, int fps, int bufferFormat, int hevcAsync, int enableDebugLog, const NvencEncoderOptions* options, NvencPacketCallback callback, void* userData)
{
    if (!device || !options || !callback)
    {
        return nullptr;
    }

    auto* state = new EncoderState();
    state->packetMode = true;
    state->packetCallback = callback;
    state->packetUserData = userData;
    state->logEnabled = enableDebugLog != 0;
    state->mp4Finalized = true;

    if (options->version != 2 || options->size < static_cast<int>(sizeof(NvencEncoderOptions)))
    {
        SetError(state, L"NVEncC option structure version mismatch. Reinstall the plug-in.");
        return state;
    }

    if (!InitializeEncoder(state, device, width, height, fps,
        options->bitrateKbps, options->codec, 1, 0,
        options->rateControl == NV_ENC_PARAMS_RC_VBR ? 1 : 0,
        options->maxBitrateKbps, static_cast<NV_ENC_BUFFER_FORMAT>(bufferFormat),
        hevcAsync, options))
    {
        return state;
    }

    return state;
}

int NvencPacketEncoderBeginChunk(void* handle, uint64_t startFrameIndex)
{
    auto* state = reinterpret_cast<EncoderState*>(handle);
    if (!state || !state->packetMode)
    {
        return 0;
    }
    state->frameIndex = startFrameIndex;
    state->forceNextIdr = true;
    return 1;
}

int NvencPacketEncoderFlushChunk(void* handle)
{
    auto* state = reinterpret_cast<EncoderState*>(handle);
    if (!state || !state->packetMode)
    {
        return 0;
    }
    if (state->asyncEnabled)
    {
        return DrainAsyncBitstreams(state) ? 1 : 0;
    }
    return 1;
}

int NvencPacketEncoderGetCodecPrivate(void* handle, uint8_t* buffer, uint32_t capacity, uint32_t* outSize)
{
    auto* state = reinterpret_cast<EncoderState*>(handle);
    if (!state || !outSize)
    {
        return 0;
    }
    *outSize = static_cast<uint32_t>(state->codecPrivate.size());
    if (state->codecPrivate.empty())
    {
        return 0;
    }
    if (buffer && capacity >= state->codecPrivate.size())
    {
        memcpy(buffer, state->codecPrivate.data(), state->codecPrivate.size());
        return 1;
    }
    return 0;
}

void* NvencMp4MuxerCreate(int width, int height, int fps, int codec, int enableDebugLog, const wchar_t* outputPath)
{
    return NvencMp4MuxerCreateWithOptions(width, height, fps, codec, enableDebugLog, outputPath, nullptr);
}

void* NvencMp4MuxerCreateWithOptions(int width, int height, int fps, int codec, int enableDebugLog, const wchar_t* outputPath, const NvencEncoderOptions* options)
{
    if (!outputPath)
    {
        return nullptr;
    }

    auto* state = new EncoderState();
    state->width = width;
    state->height = height;
    state->fps = fps;
    state->codec = codec;
    state->outputPath = outputPath;
    state->logEnabled = enableDebugLog != 0;
    OpenLog(state);
    LogLine(state, L"create mp4 muxer (multi-session)");

    if (options)
    {
        if (options->version != 2 || options->size < static_cast<int>(sizeof(NvencEncoderOptions)))
        {
            SetError(state, L"NVEncC option structure version mismatch. Reinstall the plug-in.");
            return state;
        }
        ApplyMuxerOptions(state, options);
    }

    std::vector<uint8_t> empty;
    if (!InitializeMp4Writer(state, codec, empty))
    {
        return state;
    }

    return state;
}

int NvencMp4MuxerSetCodecPrivate(void* handle, const uint8_t* data, uint32_t size)
{
    auto* state = reinterpret_cast<EncoderState*>(handle);
    if (!state || !data || size == 0)
    {
        return 0;
    }
    if (state->codecPrivate.empty())
    {
        state->codecPrivate.assign(data, data + size);
    }
    return 1;
}

int NvencMp4MuxerWriteVideoPacket(void* handle, const uint8_t* data, uint32_t size, int isKeyframe)
{
    return NvencMp4MuxerWriteVideoPacketWithPts(handle, data, size, isKeyframe, -1);
}

int NvencMp4MuxerWriteVideoPacketWithPts(void* handle, const uint8_t* data, uint32_t size, int isKeyframe, int64_t ptsFrameIndex)
{
    auto* state = reinterpret_cast<EncoderState*>(handle);
    if (!state || !data || size == 0)
    {
        return 0;
    }
    if (!state->writerStarted.load(std::memory_order_acquire))
    {
        StartWriterThread(state);
    }
    if (state->writerError)
    {
        return 0;
    }
    std::vector<uint8_t> payload(data, data + size);
    return EnqueueSample(state, std::move(payload), isKeyframe != 0, false, 0, ptsFrameIndex) ? 1 : 0;
}

int NvencMp4MuxerFinalize(void* handle)
{
    auto* state = reinterpret_cast<EncoderState*>(handle);
    if (!state)
    {
        return 0;
    }
    return FinalizeMp4(state) ? 1 : 0;
}
