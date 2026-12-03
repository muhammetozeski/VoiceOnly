#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <unknwn.h>
#include <objbase.h>
#include <mmreg.h>
#include <propsys.h>
#include <cstdio>
#include <cstring>
#include <cmath>
#include <new>

// {D4A8E671-92F3-4C5B-B81E-67C32984A501}
static const GUID CLSID_VoiceOnlyProcessor =
    { 0xd4a8e671, 0x92f3, 0x4c5b, { 0xb8, 0x1e, 0x67, 0xc3, 0x29, 0x84, 0xa5, 0x01 } };

// {FD7F2B29-24D0-4B5C-B177-592C39F9CA10}
static const GUID IID_AudioProcessor =
    { 0xfd7f2b29, 0x24d0, 0x4b5c, { 0xb1, 0x77, 0x59, 0x2c, 0x39, 0xf9, 0xca, 0x10 } };

// {9E1D6A6D-DDBC-4E95-A4C7-AD64BA37846C}
static const GUID IID_AudioProcessorRealTime =
    { 0x9e1d6a6d, 0xddbc, 0x4e95, { 0xa4, 0xc7, 0xad, 0x64, 0xba, 0x37, 0x84, 0x6c } };

// {0E5ED805-ABA6-49C3-8F9A-2B8C889C4FA8}
static const GUID IID_AudioProcessorConfig =
    { 0x0e5ed805, 0xaba6, 0x49c3, { 0x8f, 0x9a, 0x2b, 0x8c, 0x88, 0x9c, 0x4f, 0xa8 } };

// {5FA00F27-ADD6-499A-8A9D-6B98521FA75B}
static const GUID IID_AudioSystemEffectMarker =
    { 0x5fa00f27, 0xadd6, 0x499a, { 0x8a, 0x9d, 0x6b, 0x98, 0x52, 0x1f, 0xa7, 0x5b } };

// {00000003-0000-0010-8000-00AA00389B71} IEEE Float
static const GUID SubtypeIeeeFloat =
    { 0x00000003, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71 } };

// PKEY_AudioEndpoint_GUID: {1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E}, 4
static const PROPERTYKEY EndpointGuidPropertyKey =
    { { 0x1da5d803, 0xd492, 0x4edd, { 0x8c, 0x23, 0xe0, 0xc0, 0xff, 0xee, 0x7f, 0x0e } }, 4 };

enum BufferValidationFlags : UINT32
{
    BufferInvalid = 0,
    BufferValid   = 1,
    BufferSilent  = 2
};

struct UncompressedAudioFormat
{
    GUID  FormatType;
    DWORD SamplesPerFrame;
    DWORD BytesPerSampleContainer;
    DWORD ValidBitsPerSample;
    FLOAT FramesPerSecond;
    DWORD ChannelMask;
};

MIDL_INTERFACE("4E997F73-B71F-4798-873B-ED7DFCF15B4D")
IAudioMediaTypeInfo : public IUnknown
{
    virtual HRESULT STDMETHODCALLTYPE IsCompressedFormat(BOOL* pfCompressed) = 0;
    virtual HRESULT STDMETHODCALLTYPE IsEqual(IAudioMediaTypeInfo* pOther, DWORD* pdwFlags) = 0;
    virtual const WAVEFORMATEX* STDMETHODCALLTYPE GetAudioFormat() = 0;
    virtual HRESULT STDMETHODCALLTYPE GetUncompressedAudioFormat(UncompressedAudioFormat* pFormat) = 0;
};

extern "C" HRESULT __stdcall CreateAudioMediaTypeFromUncompressedAudioFormat(
    const UncompressedAudioFormat* pUncompressedAudioFormat,
    IAudioMediaTypeInfo** ppIAudioMediaType);

struct AudioConnectionDescriptor
{
    UINT32               BufferType;
    UINT_PTR             BufferPointer;
    UINT32               MaxFrameCount;
    IAudioMediaTypeInfo* Format;
    UINT32               Signature;
};

struct AudioConnectionProperty
{
    UINT_PTR              BufferPointer;
    UINT32                ValidFrameCount;
    BufferValidationFlags BufferFlags;
    UINT32                Signature;
};

struct ProcessorRegistrationProperties
{
    CLSID  Clsid;
    UINT32 Flags;
    WCHAR  FriendlyName[256];
    WCHAR  CopyrightInfo[256];
    UINT32 MajorVersion;
    UINT32 MinorVersion;
    UINT32 MinInputConnections;
    UINT32 MaxInputConnections;
    UINT32 MinOutputConnections;
    UINT32 MaxOutputConnections;
    UINT32 MaxInstances;
    UINT32 NumInterfaces;
    IID    InterfaceList[1];
};

struct SystemEffectsInitHeader
{
    UINT32          StructSize;
    CLSID           ProcessorClsid;
    IPropertyStore* EndpointProperties;
    IPropertyStore* SystemEffectsProperties;
    void*           Reserved;
    IUnknown*       DeviceCollection;
};

MIDL_INTERFACE("FD7F2B29-24D0-4B5C-B177-592C39F9CA10")
IAudioProcessorCore : public IUnknown
{
    virtual HRESULT STDMETHODCALLTYPE Reset() = 0;
    virtual HRESULT STDMETHODCALLTYPE GetLatency(LONGLONG* pTime) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetRegistrationProperties(ProcessorRegistrationProperties** ppRegProps) = 0;
    virtual HRESULT STDMETHODCALLTYPE Initialize(UINT32 cbDataSize, BYTE* pbyData) = 0;
    virtual HRESULT STDMETHODCALLTYPE IsInputFormatSupported(IAudioMediaTypeInfo* pOpposite, IAudioMediaTypeInfo* pRequested, IAudioMediaTypeInfo** ppSupported) = 0;
    virtual HRESULT STDMETHODCALLTYPE IsOutputFormatSupported(IAudioMediaTypeInfo* pOpposite, IAudioMediaTypeInfo* pRequested, IAudioMediaTypeInfo** ppSupported) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetInputChannelCount(UINT32* pu32ChannelCount) = 0;
};

MIDL_INTERFACE("9E1D6A6D-DDBC-4E95-A4C7-AD64BA37846C")
IAudioProcessorRealTime : public IUnknown
{
    virtual void STDMETHODCALLTYPE ProcessFrames(UINT32 numIn, AudioConnectionProperty** ppIn, UINT32 numOut, AudioConnectionProperty** ppOut) = 0;
    virtual UINT32 STDMETHODCALLTYPE CalcInputFrames(UINT32 outFrameCount) = 0;
    virtual UINT32 STDMETHODCALLTYPE CalcOutputFrames(UINT32 inFrameCount) = 0;
};

MIDL_INTERFACE("0E5ED805-ABA6-49C3-8F9A-2B8C889C4FA8")
IAudioProcessorConfiguration : public IUnknown
{
    virtual HRESULT STDMETHODCALLTYPE LockForProcess(UINT32 numIn, AudioConnectionDescriptor** ppIn, UINT32 numOut, AudioConnectionDescriptor** ppOut) = 0;
    virtual HRESULT STDMETHODCALLTYPE UnlockForProcess() = 0;
};

MIDL_INTERFACE("5FA00F27-ADD6-499A-8A9D-6B98521FA75B")
IAudioSystemEffectMarker : public IUnknown
{
};

class INonDelegatingUnknown
{
public:
    virtual HRESULT STDMETHODCALLTYPE NonDelegatingQueryInterface(const IID& iid, void** ppv) = 0;
    virtual ULONG   STDMETHODCALLTYPE NonDelegatingAddRef() = 0;
    virtual ULONG   STDMETHODCALLTYPE NonDelegatingRelease() = 0;
};

static constexpr UINT32 RingCapacityFrames = 16384;
static constexpr UINT32 RingMask = RingCapacityFrames - 1;
static const wchar_t* SharedBridgeFilePath = L"C:\\ProgramData\\VoiceOnly\\AudioBridge.bin";
static const wchar_t* HookTraceFilePath    = L"C:\\ProgramData\\VoiceOnly\\HookDiag.log";

#pragma pack(push, 8)
struct SharedAudioBridge
{
    volatile LONG     Magic;               // 0x564F4E4C ('VONL')
    volatile LONG     ProtocolVersion;     // 2
    volatile LONG     SampleRate;          // e.g. 48000
    volatile LONG     Channels;            // e.g. 2
    volatile LONG     IsFilterActive;      // 1 = filter active, 0 = bypass
    volatile LONG     SessionId;           // Incremented by client on start
    volatile LONG     HookAckSessionId;    // Matched by hook on reset
    volatile LONG     HookCallbackCount;   // Incremented every audio callback
    volatile LONGLONG ClientHeartbeatQpc;  // Updated by client every ~10 ms
    volatile LONGLONG QpcFrequency;        // QueryPerformanceFrequency
    volatile LONG     InWritePos;          // Monotonic frame counter
    volatile LONG     InReadPos;           // Monotonic frame counter
    volatile LONG     OutWritePos;         // Monotonic frame counter
    volatile LONG     OutReadPos;          // Monotonic frame counter
    volatile LONG     Primed;              // 1 once initial cushion reached
    volatile LONG     HookInitCount;       // Incremented on Initialize/LockForProcess
    float             InStereo[RingCapacityFrames * 2];
    float             OutStereo[RingCapacityFrames * 2];
};
#pragma pack(pop)

static volatile LONG g_instanceCount = 0;
static volatile LONG g_serverLocks   = 0;

static void WriteDiagLine(const char* message)
{
    HANDLE hFile = CreateFileW(
        HookTraceFilePath,
        FILE_APPEND_DATA,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (hFile == INVALID_HANDLE_VALUE)
        return;

    SYSTEMTIME st{};
    GetLocalTime(&st);
    char buf[512]{};
    int len = snprintf(buf, sizeof(buf), "[%02u:%02u:%02u.%03u PID=%lu] %s\r\n",
        st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, GetCurrentProcessId(), message);
    if (len > 0)
    {
        DWORD written = 0;
        WriteFile(hFile, buf, static_cast<DWORD>(len), &written, nullptr);
    }
    CloseHandle(hFile);
}

class VoiceOnlyAudioProcessor final :
    public IAudioProcessorCore,
    public IAudioProcessorRealTime,
    public IAudioProcessorConfiguration,
    public IAudioSystemEffectMarker,
    public INonDelegatingUnknown
{
public:
    explicit VoiceOnlyAudioProcessor(IUnknown* pUnkOuter)
        : m_refCount(1),
          m_isLocked(false),
          m_inChannels(2),
          m_outChannels(2),
          m_sampleRate(48000),
          m_qpcFreq(10000000),
          m_hBridgeFile(INVALID_HANDLE_VALUE),
          m_hMapFile(nullptr),
          m_pBridge(nullptr),
          m_childCore(nullptr),
          m_childRt(nullptr),
          m_childCfg(nullptr)
    {
        m_pUnkOuter = (pUnkOuter != nullptr)
            ? pUnkOuter
            : reinterpret_cast<IUnknown*>(static_cast<INonDelegatingUnknown*>(this));

        LARGE_INTEGER freq{};
        if (QueryPerformanceFrequency(&freq) && freq.QuadPart > 0)
            m_qpcFreq = freq.QuadPart;

        InterlockedIncrement(&g_instanceCount);
    }

    ~VoiceOnlyAudioProcessor()
    {
        ResetChild();
        CloseSharedBridge();
        InterlockedDecrement(&g_instanceCount);
    }

    // Delegating IUnknown
    HRESULT STDMETHODCALLTYPE QueryInterface(const IID& iid, void** ppv) override { return m_pUnkOuter->QueryInterface(iid, ppv); }
    ULONG   STDMETHODCALLTYPE AddRef() override { return m_pUnkOuter->AddRef(); }
    ULONG   STDMETHODCALLTYPE Release() override { return m_pUnkOuter->Release(); }

    // Non-delegating IUnknown
    HRESULT STDMETHODCALLTYPE NonDelegatingQueryInterface(const IID& iid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (iid == IID_IUnknown)
            *ppv = static_cast<INonDelegatingUnknown*>(this);
        else if (iid == IID_AudioProcessor)
            *ppv = static_cast<IAudioProcessorCore*>(this);
        else if (iid == IID_AudioProcessorRealTime)
            *ppv = static_cast<IAudioProcessorRealTime*>(this);
        else if (iid == IID_AudioProcessorConfig)
            *ppv = static_cast<IAudioProcessorConfiguration*>(this);
        else if (iid == IID_AudioSystemEffectMarker)
            *ppv = static_cast<IAudioSystemEffectMarker*>(this);
        else
        {
            *ppv = nullptr;
            char msg[160]{};
            snprintf(msg, sizeof(msg), "QI E_NOINTERFACE for {%08lX-%04X-%04X-%02X%02X-%02X%02X%02X%02X%02X%02X}",
                iid.Data1, iid.Data2, iid.Data3,
                iid.Data4[0], iid.Data4[1], iid.Data4[2], iid.Data4[3],
                iid.Data4[4], iid.Data4[5], iid.Data4[6], iid.Data4[7]);
            WriteDiagLine(msg);
            return E_NOINTERFACE;
        }
        reinterpret_cast<IUnknown*>(*ppv)->AddRef();
        return S_OK;
    }

    ULONG STDMETHODCALLTYPE NonDelegatingAddRef() override
    {
        return static_cast<ULONG>(InterlockedIncrement(&m_refCount));
    }

    ULONG STDMETHODCALLTYPE NonDelegatingRelease() override
    {
        LONG c = InterlockedDecrement(&m_refCount);
        if (c == 0)
        {
            delete this;
            return 0;
        }
        return static_cast<ULONG>(c);
    }

    // IAudioProcessorCore
    HRESULT STDMETHODCALLTYPE Reset() override
    {
        if (m_childCore) m_childCore->Reset();
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetLatency(LONGLONG* pTime) override
    {
        if (!pTime) return E_POINTER;
        *pTime = 0;
        if (m_childCore) m_childCore->GetLatency(pTime);
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetRegistrationProperties(ProcessorRegistrationProperties** ppRegProps) override
    {
        if (!ppRegProps) return E_POINTER;
        auto* props = static_cast<ProcessorRegistrationProperties*>(CoTaskMemAlloc(sizeof(ProcessorRegistrationProperties)));
        if (!props) return E_OUTOFMEMORY;
        ZeroMemory(props, sizeof(ProcessorRegistrationProperties));
        props->Clsid = CLSID_VoiceOnlyProcessor;
        props->Flags = 0x0D; // InPlace | FramesPerSecond | BitsPerSample (matches Registry)
        wcscpy_s(props->FriendlyName, L"VoiceOnlyAudioProcessor");
        wcscpy_s(props->CopyrightInfo, L"VoiceOnly");
        props->MajorVersion = 1;
        props->MinorVersion = 0;
        props->MinInputConnections = 1;
        props->MaxInputConnections = 1;
        props->MinOutputConnections = 1;
        props->MaxOutputConnections = 1;
        props->MaxInstances = 0xFFFFFFFF;
        props->NumInterfaces = 1;
        props->InterfaceList[0] = IID_AudioProcessor;
        *ppRegProps = props;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE Initialize(UINT32 cbDataSize, BYTE* pbyData) override
    {
        if ((pbyData == nullptr && cbDataSize != 0) || (pbyData != nullptr && cbDataSize == 0))
            return E_INVALIDARG;

        ResetChild();
        EnsureSharedBridge();

        char msg[160]{};
        snprintf(msg, sizeof(msg), "Initialize called; cbDataSize=%u; bridgeMapped=%d", cbDataSize, m_pBridge != nullptr ? 1 : 0);
        WriteDiagLine(msg);

        if (m_pBridge)
            InterlockedIncrement(&m_pBridge->HookInitCount);

        if (pbyData != nullptr && cbDataSize >= sizeof(SystemEffectsInitHeader))
        {
            auto* init = reinterpret_cast<SystemEffectsInitHeader*>(pbyData);
            if (init->EndpointProperties != nullptr)
            {
                PROPVARIANT pv;
                PropVariantInit(&pv);
                if (SUCCEEDED(init->EndpointProperties->GetValue(EndpointGuidPropertyKey, &pv)) && pv.vt == VT_LPWSTR && pv.pwszVal != nullptr)
                {
                    TryLoadChildProcessor(pv.pwszVal, cbDataSize, pbyData);
                }
                PropVariantClear(&pv);
            }
        }
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE IsInputFormatSupported(IAudioMediaTypeInfo* pOpposite, IAudioMediaTypeInfo* pRequested, IAudioMediaTypeInfo** ppSupported) override
    {
        if (!pRequested || !ppSupported) return E_POINTER;
        *ppSupported = nullptr;

        if (m_childCore)
        {
            HRESULT hr = m_childCore->IsInputFormatSupported(pOpposite, pRequested, ppSupported);
            if (SUCCEEDED(hr)) return hr;
            WriteDiagLine("Child IsInputFormatSupported failed; falling back to direct processor.");
            ResetChild();
        }
        return NegotiateFloatFormat(pOpposite, pRequested, ppSupported, true);
    }

    HRESULT STDMETHODCALLTYPE IsOutputFormatSupported(IAudioMediaTypeInfo* pOpposite, IAudioMediaTypeInfo* pRequested, IAudioMediaTypeInfo** ppSupported) override
    {
        if (!pRequested || !ppSupported) return E_POINTER;
        *ppSupported = nullptr;

        if (m_childCore)
        {
            HRESULT hr = m_childCore->IsOutputFormatSupported(pOpposite, pRequested, ppSupported);
            if (SUCCEEDED(hr)) return hr;
            WriteDiagLine("Child IsOutputFormatSupported failed; falling back to direct processor.");
            ResetChild();
        }
        return NegotiateFloatFormat(pOpposite, pRequested, ppSupported, false);
    }

    HRESULT STDMETHODCALLTYPE GetInputChannelCount(UINT32* pu32ChannelCount) override
    {
        if (!pu32ChannelCount) return E_POINTER;
        *pu32ChannelCount = m_inChannels;
        return S_OK;
    }

    // IAudioProcessorConfiguration
    HRESULT STDMETHODCALLTYPE LockForProcess(UINT32 numIn, AudioConnectionDescriptor** ppIn, UINT32 numOut, AudioConnectionDescriptor** ppOut) override
    {
        if (numIn == 0 || numOut == 0 || !ppIn || !ppOut || !ppIn[0] || !ppOut[0])
            return E_POINTER;

        UncompressedAudioFormat inFmt{};
        UncompressedAudioFormat outFmt{};
        HRESULT hr = ppIn[0]->Format->GetUncompressedAudioFormat(&inFmt);
        if (FAILED(hr)) return hr;
        hr = ppOut[0]->Format->GetUncompressedAudioFormat(&outFmt);
        if (FAILED(hr)) return hr;

        if (m_childCfg)
        {
            HRESULT childHr = m_childCfg->LockForProcess(numIn, ppIn, numOut, ppOut);
            if (FAILED(childHr))
            {
                WriteDiagLine("Child LockForProcess failed; detaching child.");
                ResetChild();
            }
        }

        m_inChannels  = inFmt.SamplesPerFrame > 0 ? inFmt.SamplesPerFrame : 2;
        m_outChannels = outFmt.SamplesPerFrame > 0 ? outFmt.SamplesPerFrame : 2;
        m_sampleRate  = outFmt.FramesPerSecond > 0 ? static_cast<UINT32>(outFmt.FramesPerSecond + 0.5f) : 48000;
        m_isLocked    = true;

        EnsureSharedBridge();
        if (m_pBridge)
        {
            InterlockedExchange(&m_pBridge->SampleRate, static_cast<LONG>(m_sampleRate));
            InterlockedExchange(&m_pBridge->Channels, static_cast<LONG>(m_outChannels));
            InterlockedIncrement(&m_pBridge->HookInitCount);
        }

        char msg[160]{};
        snprintf(msg, sizeof(msg), "LockForProcess OK; inCh=%u outCh=%u sr=%u child=%d bridge=%d",
            m_inChannels, m_outChannels, m_sampleRate, m_childRt != nullptr ? 1 : 0, m_pBridge != nullptr ? 1 : 0);
        WriteDiagLine(msg);
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE UnlockForProcess() override
    {
        if (m_childCfg) m_childCfg->UnlockForProcess();
        m_isLocked = false;
        return S_OK;
    }

    // IAudioProcessorRealTime
    UINT32 STDMETHODCALLTYPE CalcInputFrames(UINT32 outFrameCount) override { return outFrameCount; }
    UINT32 STDMETHODCALLTYPE CalcOutputFrames(UINT32 inFrameCount) override { return inFrameCount; }

    void STDMETHODCALLTYPE ProcessFrames(UINT32 numIn, AudioConnectionProperty** ppIn, UINT32 numOut, AudioConnectionProperty** ppOut) override
    {
        if (numIn == 0 || numOut == 0 || !ppIn || !ppOut || !ppIn[0] || !ppOut[0])
            return;

        AudioConnectionProperty* inConn  = ppIn[0];
        AudioConnectionProperty* outConn = ppOut[0];
        UINT32 frames = inConn->ValidFrameCount;
        UINT32 inCh   = m_inChannels > 0 ? m_inChannels : 2;
        UINT32 outCh  = m_outChannels > 0 ? m_outChannels : 2;
        float* inBuf  = reinterpret_cast<float*>(inConn->BufferPointer);
        float* outBuf = reinterpret_cast<float*>(outConn->BufferPointer);

        if (inConn->BufferFlags == BufferSilent)
            memset(inBuf, 0, static_cast<size_t>(frames) * inCh * sizeof(float));

        if (m_childRt)
        {
            m_childRt->ProcessFrames(numIn, ppIn, numOut, ppOut);
        }
        else if (outBuf != inBuf)
        {
            if (inCh == outCh)
            {
                memcpy(outBuf, inBuf, static_cast<size_t>(frames) * outCh * sizeof(float));
            }
            else
            {
                for (UINT32 f = 0; f < frames; f++)
                {
                    for (UINT32 c = 0; c < outCh; c++)
                        outBuf[f * outCh + c] = (c < inCh) ? inBuf[f * inCh + c] : 0.0f;
                }
            }
        }

        outConn->ValidFrameCount = frames;

        SharedAudioBridge* bridge = m_pBridge;
        if (!bridge)
        {
            outConn->BufferFlags = inConn->BufferFlags;
            return;
        }

        InterlockedIncrement(&bridge->HookCallbackCount);
        InterlockedExchange(&bridge->SampleRate, static_cast<LONG>(m_sampleRate));
        InterlockedExchange(&bridge->Channels, static_cast<LONG>(outCh));

        bool active = (bridge->IsFilterActive != 0);
        if (active)
        {
            LARGE_INTEGER now{};
            QueryPerformanceCounter(&now);
            LONGLONG hb = bridge->ClientHeartbeatQpc;
            LONGLONG maxAge = m_qpcFreq / 4; // 250 ms timeout guarantees instant recovery if client exits
            if (hb == 0 || (now.QuadPart - hb) > maxAge || (hb - now.QuadPart) > maxAge)
                active = false;
        }

        if (!active)
        {
            if (inConn->BufferFlags == BufferSilent && !m_childRt)
                outConn->BufferFlags = BufferSilent;
            else
                outConn->BufferFlags = (inConn->BufferFlags == BufferSilent) ? outConn->BufferFlags : BufferValid;
            return;
        }

        LONG targetSession = bridge->SessionId;
        if (bridge->HookAckSessionId != targetSession)
        {
            bridge->InWritePos  = 0;
            bridge->InReadPos   = 0;
            bridge->OutWritePos = 0;
            bridge->OutReadPos  = 0;
            bridge->Primed      = 0;
            InterlockedExchange(&bridge->HookAckSessionId, targetSession);
        }

        LONG inW = bridge->InWritePos;
        LONG inR = bridge->InReadPos;
        if ((inW - inR) + static_cast<LONG>(frames) <= static_cast<LONG>(RingCapacityFrames))
        {
            for (UINT32 f = 0; f < frames; f++)
            {
                UINT32 idx = (static_cast<UINT32>(inW) + f) & RingMask;
                float left  = outBuf[f * outCh];
                float right = (outCh >= 2) ? outBuf[f * outCh + 1] : left;
                bridge->InStereo[idx * 2]     = left;
                bridge->InStereo[idx * 2 + 1] = right;
            }
            MemoryBarrier();
            bridge->InWritePos = inW + static_cast<LONG>(frames);
        }

        LONG outW = bridge->OutWritePos;
        LONG outR = bridge->OutReadPos;
        LONG avail = outW - outR;

        LONG primeTarget = static_cast<LONG>(m_sampleRate / 50); // 20 ms
        if (bridge->Primed == 0 && avail >= primeTarget + static_cast<LONG>(frames))
            bridge->Primed = 1;

        LONG maxAllowed = static_cast<LONG>(m_sampleRate / 12); // ~83 ms cap
        if (avail > maxAllowed)
        {
            outR = outW - primeTarget - static_cast<LONG>(frames);
            bridge->OutReadPos = outR;
            avail = outW - outR;
        }

        if (bridge->Primed != 0 && avail >= static_cast<LONG>(frames))
        {
            bool allZero = true;
            for (UINT32 f = 0; f < frames; f++)
            {
                UINT32 idx = (static_cast<UINT32>(outR) + f) & RingMask;
                float l = bridge->OutStereo[idx * 2];
                float r = bridge->OutStereo[idx * 2 + 1];
                if (l > 1e-8f || l < -1e-8f || r > 1e-8f || r < -1e-8f)
                    allZero = false;
                outBuf[f * outCh] = l;
                if (outCh >= 2) outBuf[f * outCh + 1] = r;
                for (UINT32 c = 2; c < outCh; c++)
                    outBuf[f * outCh + c] = 0.0f;
            }
            MemoryBarrier();
            bridge->OutReadPos = outR + static_cast<LONG>(frames);
            outConn->BufferFlags = allZero ? BufferSilent : BufferValid;
        }
        else
        {
            memset(outBuf, 0, static_cast<size_t>(frames) * outCh * sizeof(float));
            outConn->BufferFlags = BufferSilent;
        }
    }

private:
    static HRESULT NegotiateFloatFormat(
        IAudioMediaTypeInfo* pOpposite,
        IAudioMediaTypeInfo* pRequested,
        IAudioMediaTypeInfo** ppSupported,
        bool isInput)
    {
        UncompressedAudioFormat req{};
        HRESULT hr = pRequested->GetUncompressedAudioFormat(&req);
        if (FAILED(hr)) return hr;

        bool modified = false;
        if (req.FormatType != SubtypeIeeeFloat || req.BytesPerSampleContainer != 4 || req.ValidBitsPerSample != 32)
        {
            req.FormatType = SubtypeIeeeFloat;
            req.BytesPerSampleContainer = 4;
            req.ValidBitsPerSample = 32;
            modified = true;
        }

        if (pOpposite != nullptr)
        {
            UncompressedAudioFormat opp{};
            if (SUCCEEDED(pOpposite->GetUncompressedAudioFormat(&opp)))
            {
                if (fabsf(req.FramesPerSecond - opp.FramesPerSecond) > 0.5f)
                {
                    req.FramesPerSecond = opp.FramesPerSecond;
                    modified = true;
                }
                if (isInput && req.SamplesPerFrame > 2 && req.SamplesPerFrame > opp.SamplesPerFrame)
                {
                    req.SamplesPerFrame = opp.SamplesPerFrame;
                    req.ChannelMask = opp.ChannelMask;
                    modified = true;
                }
            }
        }

        if (!modified)
        {
            // CRITICAL CONTRACT: On S_OK, *ppSupported MUST point to pRequested with incremented refcount!
            *ppSupported = pRequested;
            pRequested->AddRef();
            return S_OK;
        }

        hr = CreateAudioMediaTypeFromUncompressedAudioFormat(&req, ppSupported);
        return SUCCEEDED(hr) ? S_FALSE : hr;
    }

    void EnsureSharedBridge()
    {
        if (m_pBridge != nullptr)
            return;

        m_hBridgeFile = CreateFileW(
            SharedBridgeFilePath,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            nullptr);

        if (m_hBridgeFile == INVALID_HANDLE_VALUE)
        {
            char err[128]{};
            snprintf(err, sizeof(err), "CreateFileW(AudioBridge.bin) failed; err=%lu", GetLastError());
            WriteDiagLine(err);
            return;
        }

        m_hMapFile = CreateFileMappingW(
            m_hBridgeFile,
            nullptr,
            PAGE_READWRITE,
            0,
            sizeof(SharedAudioBridge),
            nullptr);

        if (!m_hMapFile)
        {
            char err[128]{};
            snprintf(err, sizeof(err), "CreateFileMappingW failed; err=%lu", GetLastError());
            WriteDiagLine(err);
            CloseHandle(m_hBridgeFile);
            m_hBridgeFile = INVALID_HANDLE_VALUE;
            return;
        }

        m_pBridge = static_cast<SharedAudioBridge*>(
            MapViewOfFile(m_hMapFile, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(SharedAudioBridge)));

        if (!m_pBridge)
        {
            char err[128]{};
            snprintf(err, sizeof(err), "MapViewOfFile failed; err=%lu", GetLastError());
            WriteDiagLine(err);
            CloseSharedBridge();
            return;
        }

        m_pBridge->ProtocolVersion = 2;
        m_pBridge->SampleRate = static_cast<LONG>(m_sampleRate);
        m_pBridge->Channels = static_cast<LONG>(m_outChannels);
        m_pBridge->QpcFrequency = m_qpcFreq;
        InterlockedExchange(&m_pBridge->Magic, 0x564F4E4C);
    }

    void CloseSharedBridge()
    {
        if (m_pBridge)
        {
            UnmapViewOfFile(m_pBridge);
            m_pBridge = nullptr;
        }
        if (m_hMapFile)
        {
            CloseHandle(m_hMapFile);
            m_hMapFile = nullptr;
        }
        if (m_hBridgeFile != INVALID_HANDLE_VALUE)
        {
            CloseHandle(m_hBridgeFile);
            m_hBridgeFile = INVALID_HANDLE_VALUE;
        }
    }

    void TryLoadChildProcessor(const wchar_t* endpointGuid, UINT32 cbDataSize, BYTE* pbyData)
    {
        wchar_t subKey[256]{};
        wcscpy_s(subKey, L"SOFTWARE\\VoiceOnly\\Endpoints\\");
        wcscat_s(subKey, endpointGuid);

        HKEY hKey = nullptr;
        if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, subKey, 0, KEY_QUERY_VALUE | KEY_WOW64_64KEY, &hKey) != ERROR_SUCCESS)
            return;

        wchar_t clsidStr[128]{};
        DWORD cb = sizeof(clsidStr);
        DWORD type = 0;
        LSTATUS st = RegQueryValueExW(hKey, L"OriginalEffectClsid", nullptr, &type, reinterpret_cast<LPBYTE>(clsidStr), &cb);
        RegCloseKey(hKey);

        if (st != ERROR_SUCCESS || type != REG_SZ || clsidStr[0] == L'\0')
            return;

        GUID childClsid{};
        if (FAILED(CLSIDFromString(clsidStr, &childClsid)) || childClsid == CLSID_VoiceOnlyProcessor)
            return;

        HRESULT hr = CoCreateInstance(childClsid, nullptr, CLSCTX_INPROC_SERVER, IID_AudioProcessor, reinterpret_cast<void**>(&m_childCore));
        if (FAILED(hr))
        {
            ResetChild();
            return;
        }

        if (FAILED(m_childCore->QueryInterface(IID_AudioProcessorRealTime, reinterpret_cast<void**>(&m_childRt))) ||
            FAILED(m_childCore->QueryInterface(IID_AudioProcessorConfig, reinterpret_cast<void**>(&m_childCfg))))
        {
            ResetChild();
            return;
        }

        // Pass child's own CLSID in SystemEffectsInitHeader so child's ValidateInitializeParameters succeeds
        BYTE initCopy[256]{};
        if (cbDataSize <= sizeof(initCopy))
        {
            memcpy(initCopy, pbyData, cbDataSize);
            reinterpret_cast<SystemEffectsInitHeader*>(initCopy)->ProcessorClsid = childClsid;
            hr = m_childCore->Initialize(cbDataSize, initCopy);
        }
        else
        {
            hr = m_childCore->Initialize(cbDataSize, pbyData);
        }

        if (FAILED(hr))
        {
            char err[128]{};
            snprintf(err, sizeof(err), "Child Initialize failed; hr=0x%08lX", static_cast<unsigned long>(hr));
            WriteDiagLine(err);
            ResetChild();
        }
        else
        {
            WriteDiagLine("Child processor initialized successfully.");
        }
    }

    void ResetChild()
    {
        if (m_childCfg)  { m_childCfg->Release();  m_childCfg = nullptr; }
        if (m_childRt)   { m_childRt->Release();   m_childRt = nullptr; }
        if (m_childCore) { m_childCore->Release(); m_childCore = nullptr; }
    }

    LONG                          m_refCount;
    IUnknown*                     m_pUnkOuter;
    bool                          m_isLocked;
    UINT32                        m_inChannels;
    UINT32                        m_outChannels;
    UINT32                        m_sampleRate;
    LONGLONG                      m_qpcFreq;
    HANDLE                        m_hBridgeFile;
    HANDLE                        m_hMapFile;
    SharedAudioBridge*            m_pBridge;
    IAudioProcessorCore*          m_childCore;
    IAudioProcessorRealTime*      m_childRt;
    IAudioProcessorConfiguration* m_childCfg;
};

class VoiceOnlyClassFactory final : public IClassFactory
{
public:
    VoiceOnlyClassFactory() : m_refCount(1) {}

    HRESULT STDMETHODCALLTYPE QueryInterface(const IID& iid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (iid == IID_IUnknown || iid == IID_IClassFactory)
        {
            *ppv = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(InterlockedIncrement(&m_refCount)); }

    ULONG STDMETHODCALLTYPE Release() override
    {
        LONG c = InterlockedDecrement(&m_refCount);
        if (c == 0) { delete this; return 0; }
        return static_cast<ULONG>(c);
    }

    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* pUnkOuter, const IID& iid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (pUnkOuter != nullptr && iid != IID_IUnknown)
            return CLASS_E_NOAGGREGATION;

        auto* obj = new (std::nothrow) VoiceOnlyAudioProcessor(pUnkOuter);
        if (!obj) return E_OUTOFMEMORY;

        HRESULT hr = obj->NonDelegatingQueryInterface(iid, ppv);
        obj->NonDelegatingRelease();
        return hr;
    }

    HRESULT STDMETHODCALLTYPE LockServer(BOOL fLock) override
    {
        if (fLock) InterlockedIncrement(&g_serverLocks);
        else InterlockedDecrement(&g_serverLocks);
        return S_OK;
    }

private:
    LONG m_refCount;
};

BOOL WINAPI DllMain(HINSTANCE hInstance, DWORD dwReason, LPVOID)
{
    if (dwReason == DLL_PROCESS_ATTACH)
        DisableThreadLibraryCalls(hInstance);
    return TRUE;
}

STDAPI DllCanUnloadNow()
{
    return (g_instanceCount == 0 && g_serverLocks == 0) ? S_OK : S_FALSE;
}

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, LPVOID* ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (rclsid != CLSID_VoiceOnlyProcessor)
        return CLASS_E_CLASSNOTAVAILABLE;

    WriteDiagLine("DllGetClassObject called for VoiceOnlyProcessor.");
    auto* factory = new (std::nothrow) VoiceOnlyClassFactory();
    if (!factory) return E_OUTOFMEMORY;

    HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}
