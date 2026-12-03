using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VoiceOnly.Localization;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.Audio;
using Windows.Win32.System.Com;

namespace VoiceOnly.Audio;

/// <summary>
/// Coordinates endpoint verification, ONNX speech isolator warmup, file-backed shared-memory IPC
/// with the Windows audio service, silent standby-prevention stream, and the real-time audio worker thread.
/// </summary>
internal sealed class RealtimeAudioBridgeService : IDisposable
{
    const bool IsLogEnabled = true;
    const int RingCapacityFrames = 16384;
    const int RingMask = RingCapacityFrames - 1;
    const int HeaderSizeBytes = 72;

    /// <summary>Exact byte length of the file-backed shared audio bridge.</summary>
    public const int TotalBridgeBytes = HeaderSizeBytes + (RingCapacityFrames * 2 * sizeof(float) * 2);

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    struct BridgeHeader
    {
        public int Magic;
        public int ProtocolVersion;
        public int SampleRate;
        public int Channels;
        public int IsFilterActive;
        public int SessionId;
        public int HookAckSessionId;
        public int HookCallbackCount;
        public long ClientHeartbeatQpc;
        public long QpcFrequency;
        public int InWritePos;
        public int InReadPos;
        public int OutWritePos;
        public int OutReadPos;
        public int Primed;
        public int HookInitCount;
    }

    readonly object _lifecycleLock = new();
    StreamingSpeechIsolator? _isolator;
    MemoryMappedFile? _mmf;
    MemoryMappedViewAccessor? _accessor;
    nint _basePtr;
    CancellationTokenSource? _workerCts;
    Thread? _workerThread;
    CancellationTokenSource? _keepAliveCts;
    Thread? _keepAliveThread;

    /// <summary>Gets whether real-time speech filtering is currently running.</summary>
    public bool IsRunning { get; private set; }

    /// <summary>Gets whether the ONNX speech isolator is currently executing on an NVIDIA GPU.</summary>
    public bool IsUsingGpu => _isolator?.IsUsingGpu ?? false;

    /// <summary>Gets the current hook callback count observed from the Windows audio graph.</summary>
    public unsafe int CurrentHookCallbackCount => _basePtr != 0
        ? Volatile.Read(ref ((BridgeHeader*)_basePtr)->HookCallbackCount)
        : 0;

    /// <summary>
    /// Ensures the audio output hook is configured, warms up the speech model, opens the shared-memory bridge,
    /// verifies live audio graph callbacks, and starts real-time background music suppression.
    /// </summary>
    /// <param name="reportUserLog">Callback for concise user-visible status messages.</param>
    /// <param name="cancellationToken">Cancellation token for aborting startup.</param>
    public async Task StartFilteringAsync(Action<string> reportUserLog, CancellationToken cancellationToken = default)
    {
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            StopFiltering();

            reportUserLog(Strings.LogCheckingAudioConnection);
            AudioEndpointDescriptor endpoint = await Task.Run(EndpointSetupService.GetDefaultRenderEndpoint, cancellationToken).ConfigureAwait(false);
            Log($"Default render endpoint resolved; name={endpoint.FriendlyName}; guid={endpoint.EndpointGuid}", isRun: IsLogEnabled);

            bool configured = await Task.Run(() => EndpointSetupService.IsEndpointConfigured(endpoint.EndpointGuid), cancellationToken).ConfigureAwait(false);
            if (!configured)
            {
                reportUserLog(Strings.LogInstallingAudioHook);
                bool installed = await Task.Run(() => EndpointSetupService.RunElevatedInstall(switchToModeSlot: false), cancellationToken).ConfigureAwait(false);
                if (!installed || !EndpointSetupService.IsEndpointConfigured(endpoint.EndpointGuid))
                    throw new InvalidOperationException(Strings.LogErrorAudioSetupCanceled);
            }

            reportUserLog(string.Format(Strings.LogAudioHookReady, endpoint.FriendlyName));

            if (_isolator is null)
            {
                var (nvidiaIndex, nvidiaName) = HardwareMonitor.FindNvidiaAdapter();
                if (Settings.PreferNvidiaGpu.Value && nvidiaIndex >= 0)
                    reportUserLog(string.Format(Strings.LogWarmingUpGpu, nvidiaName));
                else
                    reportUserLog(Strings.LogWarmingUpCpu);

                var isolator = new StreamingSpeechIsolator();
                await Task.Run(() =>
                {
                    isolator.InitializeAndWarmup(
                        Settings.PreferNvidiaGpu.Value,
                        onGpuFallback: () => reportUserLog(Strings.LogGpuFallbackToCpu));
                }, cancellationToken).ConfigureAwait(false);
                _isolator = isolator;
            }
            else
            {
                _isolator.ResetStreamState();
            }

            StartSilentKeepAliveStream();
            await ConnectAndVerifyLiveBridgeAsync(cancellationToken).ConfigureAwait(false);
            StartWorkerThread();
            reportUserLog(Strings.LogRunningActive);
        }
        catch
        {
            StopSilentKeepAliveStream();
            CloseSharedBridgeHandles();
            throw;
        }
        finally
        {
            sw.Stop();
            Log($"StartFilteringAsync finished; running={IsRunning}; elapsedMs={sw.Elapsed.TotalMilliseconds:F2}", isRun: IsLogEnabled);
        }
    }

    /// <summary>Immediately switches the shared bridge back to zero-latency pass-through and stops worker threads.</summary>
    public void StopFiltering()
    {
        CancellationTokenSource? cts;
        Thread? worker;
        lock (_lifecycleLock)
        {
            DeactivateBridgeHeaderImmediate();
            IsRunning = false;
            cts = _workerCts;
            _workerCts = null;
            worker = _workerThread;
            _workerThread = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            if (worker is not null && worker.IsAlive)
                worker.Join(TimeSpan.FromMilliseconds(500));
            cts.Dispose();
        }

        StopSilentKeepAliveStream();
        CloseSharedBridgeHandles();
        Log("Real-time filtering stopped; audio pass-through restored.", isRun: IsLogEnabled);
    }

    async Task ConnectAndVerifyLiveBridgeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await VerifyBridgeCallbacksWithRetryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException firstEx)
        {
            // Recovery path: if the driver skips Endpoint Effect (,7), automatically switch to Mode Effect (,6)
            string diagText = ReadHookDiagnosticTail();
            Log($"Endpoint slot did not tick ({firstEx.Message}); diag={diagText}; attempting Mode Effect slot recovery.", isRun: IsLogEnabled);

            StopSilentKeepAliveStream();
            CloseSharedBridgeHandles();

            bool switched = await Task.Run(() => EndpointSetupService.RunElevatedInstall(switchToModeSlot: true), cancellationToken).ConfigureAwait(false);
            if (!switched)
                throw;

            StartSilentKeepAliveStream();
            await VerifyBridgeCallbacksWithRetryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    async Task VerifyBridgeCallbacksWithRetryAsync(CancellationToken cancellationToken)
    {
        await Resilience.ExecuteResilientlyAsync(
            async token =>
            {
                OpenSharedBridgeHandles();
                int before = CurrentHookCallbackCount;
                EndpointSetupService.WakeRenderEndpointOnce();
                await Task.Delay(90, token).ConfigureAwait(false);
                int after = CurrentHookCallbackCount;
                Log($"Bridge callback probe; before={before}; after={after}", isRun: IsLogEnabled);
                if (after == before)
                    throw new TimeoutException($"Audio graph processor callbacks did not advance (count={after}).");
            },
            shouldRetry: ex => ex is IOException or TimeoutException or UnauthorizedAccessException,
            cancellationToken: cancellationToken,
            retryCount: 4,
            attemptTimeout: TimeSpan.FromSeconds(4),
            totalTimeout: TimeSpan.FromSeconds(16),
            retryDelay: TimeSpan.FromMilliseconds(180)).ConfigureAwait(false);
    }

    unsafe void OpenSharedBridgeHandles()
    {
        if (_basePtr != 0)
            return;

        var stream = new FileStream(
            SystemBridgeFilePath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);

        _mmf = MemoryMappedFile.CreateFromFile(
            stream,
            mapName: null,
            capacity: TotalBridgeBytes,
            MemoryMappedFileAccess.ReadWrite,
            HandleInheritability.None,
            leaveOpen: false);

        _accessor = _mmf.CreateViewAccessor(0, TotalBridgeBytes, MemoryMappedFileAccess.ReadWrite);
        byte* ptr = null;
        _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        _basePtr = (nint)ptr;

        BridgeHeader* header = (BridgeHeader*)ptr;
        if (Volatile.Read(ref header->Magic) != SharedBridgeMagic)
            throw new IOException("Shared audio bridge header signature mismatch.");

        Log($"Opened file-backed shared bridge; sr={header->SampleRate}; ch={header->Channels}; initCount={header->HookInitCount}; callbacks={header->HookCallbackCount}", isRun: IsLogEnabled);
    }

    void StartSilentKeepAliveStream()
    {
        StopSilentKeepAliveStream();
        var cts = new CancellationTokenSource();
        _keepAliveCts = cts;
        _keepAliveThread = new Thread(() => SilentKeepAliveLoop(cts.Token))
        {
            Name = "VoiceOnlyStandbyGuard",
            IsBackground = true
        };
        _keepAliveThread.Start();
    }

    void StopSilentKeepAliveStream()
    {
        var cts = _keepAliveCts;
        var thread = _keepAliveThread;
        _keepAliveCts = null;
        _keepAliveThread = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            if (thread is not null && thread.IsAlive)
                thread.Join(TimeSpan.FromMilliseconds(400));
            cts.Dispose();
        }
    }

    static unsafe void SilentKeepAliveLoop(CancellationToken token)
    {
        PInvoke.CoInitializeEx(null, COINIT.COINIT_MULTITHREADED);
        try
        {
            HRESULT hr = PInvoke.CoCreateInstance(
                typeof(MMDeviceEnumerator).GUID,
                null,
                CLSCTX.CLSCTX_ALL,
                out IMMDeviceEnumerator? enumerator);
            if (hr.Failed || enumerator is null)
                return;

            IMMDevice? endpoint = null;
            IAudioClient? client = null;
            IAudioRenderClient? renderClient = null;
            WAVEFORMATEX* mixFormat = null;
            try
            {
                enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out endpoint);
                Guid iidAudioClient = typeof(IAudioClient).GUID;
                endpoint.Activate(&iidAudioClient, CLSCTX.CLSCTX_ALL, null, out object clientObj);
                client = (IAudioClient)clientObj;
                client.GetMixFormat(&mixFormat);
                client.Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, 0, 1_000_000, 0, mixFormat, null);
                client.GetBufferSize(out uint bufferFrames);

                Guid iidRender = typeof(IAudioRenderClient).GUID;
                client.GetService(&iidRender, out void* renderPtr);
                if (renderPtr == null)
                    return;

                renderClient = (IAudioRenderClient)Marshal.GetObjectForIUnknown((IntPtr)renderPtr);
                Marshal.Release((IntPtr)renderPtr);

                renderClient.GetBuffer(bufferFrames, out _);
                renderClient.ReleaseBuffer(bufferFrames, (uint)_AUDCLNT_BUFFERFLAGS.AUDCLNT_BUFFERFLAGS_SILENT);
                client.Start();

                while (!token.IsCancellationRequested)
                {
                    Thread.Sleep(35);
                    client.GetCurrentPadding(out uint padding);
                    uint avail = bufferFrames > padding ? bufferFrames - padding : 0u;
                    if (avail > 0)
                    {
                        renderClient.GetBuffer(avail, out _);
                        renderClient.ReleaseBuffer(avail, (uint)_AUDCLNT_BUFFERFLAGS.AUDCLNT_BUFFERFLAGS_SILENT);
                    }
                }

                client.Stop();
            }
            finally
            {
                if (mixFormat != null) PInvoke.CoTaskMemFree(mixFormat);
                if (renderClient is not null) Marshal.FinalReleaseComObject(renderClient);
                if (client is not null) Marshal.FinalReleaseComObject(client);
                if (endpoint is not null) Marshal.FinalReleaseComObject(endpoint);
                Marshal.FinalReleaseComObject(enumerator);
            }
        }
        catch (Exception ex)
        {
            Log($"SilentKeepAliveLoop ended: {ex.Message}", isRun: IsLogEnabled);
        }
        finally
        {
            PInvoke.CoUninitialize();
        }
    }

    void StartWorkerThread()
    {
        lock (_lifecycleLock)
        {
            var cts = new CancellationTokenSource();
            _workerCts = cts;
            _workerThread = new Thread(() => WorkerLoop(cts.Token))
            {
                Name = "VoiceOnlyAudioRealtimeWorker",
                IsBackground = true,
                Priority = ThreadPriority.Highest
            };
            IsRunning = true;
            _workerThread.Start();
        }
    }

    unsafe void WorkerLoop(CancellationToken token)
    {
        _ = WinMmTimer.timeBeginPeriod(1);
        try
        {
            if (_basePtr == 0 || _isolator is null)
                return;

            byte* rawPtr = (byte*)_basePtr;
            BridgeHeader* header = (BridgeHeader*)rawPtr;
            float* inStereoPtr = (float*)(rawPtr + HeaderSizeBytes);
            float* outStereoPtr = inStereoPtr + (RingCapacityFrames * 2);

            _isolator.ResetStreamState();

            int nextSession = Interlocked.Increment(ref header->SessionId);
            WriteHeartbeat(header);
            Volatile.Write(ref header->IsFilterActive, 1);

            float[] inputScratch = new float[4096 * 2];
            var outputScratch = new List<float>(4096 * 2);
            int lastAckSession = nextSession;

            Log($"WorkerLoop active; sessionId={nextSession}", isRun: IsLogEnabled);

            while (!token.IsCancellationRequested)
            {
                WriteHeartbeat(header);

                int ack = Volatile.Read(ref header->HookAckSessionId);
                if (ack != lastAckSession)
                {
                    _isolator.ResetStreamState();
                    lastAckSession = ack;
                }

                int inW = Volatile.Read(ref header->InWritePos);
                int inR = Volatile.Read(ref header->InReadPos);
                int availableFrames = inW - inR;

                if (availableFrames <= 0)
                {
                    Thread.Sleep(2);
                    continue;
                }

                if (availableFrames > RingCapacityFrames)
                {
                    inR = inW - 960;
                    Volatile.Write(ref header->InReadPos, inR);
                    availableFrames = 960;
                }

                int batchFrames = Math.Min(availableFrames, 2048);
                for (int f = 0; f < batchFrames; f++)
                {
                    int idx = (inR + f) & RingMask;
                    inputScratch[f * 2] = inStereoPtr[idx * 2];
                    inputScratch[f * 2 + 1] = inStereoPtr[idx * 2 + 1];
                }
                Volatile.Write(ref header->InReadPos, inR + batchFrames);

                int endpointRate = Volatile.Read(ref header->SampleRate);
                if (endpointRate <= 0)
                    endpointRate = 48000;

                outputScratch.Clear();
                _isolator.ProcessStereoChunk(inputScratch.AsSpan(0, batchFrames * 2), batchFrames, endpointRate, outputScratch);

                int producedFrames = outputScratch.Count / 2;
                if (producedFrames > 0)
                {
                    int outW = Volatile.Read(ref header->OutWritePos);
                    int outR = Volatile.Read(ref header->OutReadPos);
                    if ((outW - outR) + producedFrames <= RingCapacityFrames)
                    {
                        for (int f = 0; f < producedFrames; f++)
                        {
                            int idx = (outW + f) & RingMask;
                            outStereoPtr[idx * 2] = outputScratch[f * 2];
                            outStereoPtr[idx * 2 + 1] = outputScratch[f * 2 + 1];
                        }
                        Volatile.Write(ref header->OutWritePos, outW + producedFrames);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log($"WorkerLoop terminated with error; error={ex}", isRun: IsLogEnabled);
        }
        finally
        {
            DeactivateBridgeHeaderImmediate();
            _ = WinMmTimer.timeEndPeriod(1);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe void WriteHeartbeat(BridgeHeader* header)
    {
        PInvoke.QueryPerformanceCounter(out long qpc);
        Volatile.Write(ref header->ClientHeartbeatQpc, qpc);
    }

    unsafe void DeactivateBridgeHeaderImmediate()
    {
        if (_basePtr != 0)
        {
            BridgeHeader* header = (BridgeHeader*)_basePtr;
            Volatile.Write(ref header->IsFilterActive, 0);
            Volatile.Write(ref header->ClientHeartbeatQpc, 0);
        }
    }

    void CloseSharedBridgeHandles()
    {
        if (_accessor is not null && _basePtr != 0)
        {
            try { _accessor.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
            _basePtr = 0;
        }
        _accessor?.Dispose(); _accessor = null;
        _mmf?.Dispose(); _mmf = null;
    }

    static string ReadHookDiagnosticTail()
    {
        try
        {
            if (!File.Exists(SystemHookDiagPath))
                return "no-diag-file";
            string text = File.ReadAllText(SystemHookDiagPath);
            return text.Length > 400 ? text[^400..] : text;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Stops filtering, restores immediate audio pass-through, and releases ONNX and IPC handles.</summary>
    public void Dispose()
    {
        StopFiltering();
        _isolator?.Dispose();
        _isolator = null;
    }

    static class WinMmTimer
    {
        [DllImport("winmm.dll", ExactSpelling = true)]
        public static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll", ExactSpelling = true)]
        public static extern uint timeEndPeriod(uint uPeriod);
    }
}
