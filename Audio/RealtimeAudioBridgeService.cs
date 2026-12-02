using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VoiceOnly.Localization;
using Windows.Win32;

namespace VoiceOnly.Audio;

/// <summary>
/// Coordinates endpoint verification, ONNX speech isolator warmup, shared-memory IPC with the Windows audio service,
/// and the real-time audio filtering worker thread.
/// </summary>
internal sealed class RealtimeAudioBridgeService : IDisposable
{
    const bool IsLogEnabled = true;
    const int RingCapacityFrames = 16384;
    const int RingMask = RingCapacityFrames - 1;
    const int HeaderSizeBytes = 72;
    const int TotalBridgeBytes = HeaderSizeBytes + (RingCapacityFrames * 2 * sizeof(float) * 2);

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
        public int Reserved;
    }

    readonly object _lifecycleLock = new();
    StreamingSpeechIsolator? _isolator;
    MemoryMappedFile? _mmf;
    MemoryMappedViewAccessor? _accessor;
    nint _basePtr;
    EventWaitHandle? _inputEvent;
    CancellationTokenSource? _workerCts;
    Thread? _workerThread;
    string _activeEndpointGuid = string.Empty;

    /// <summary>Gets whether real-time speech filtering is currently running.</summary>
    public bool IsRunning { get; private set; }

    /// <summary>Gets whether the ONNX speech isolator is currently executing on an NVIDIA GPU.</summary>
    public bool IsUsingGpu => _isolator?.IsUsingGpu ?? false;

    /// <summary>
    /// Ensures the audio output hook is configured, warms up the speech model, opens the shared-memory bridge,
    /// and starts real-time background music suppression.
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
                bool installed = await Task.Run(EndpointSetupService.RunElevatedInstall, cancellationToken).ConfigureAwait(false);
                if (!installed || !EndpointSetupService.IsEndpointConfigured(endpoint.EndpointGuid))
                    throw new InvalidOperationException(Strings.LogErrorAudioSetupCanceled);
            }

            _activeEndpointGuid = endpoint.EndpointGuid;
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

            await ConnectSharedBridgeWithRetryAsync(cancellationToken).ConfigureAwait(false);
            StartWorkerThread();
            reportUserLog(Strings.LogRunningActive);
        }
        finally
        {
            sw.Stop();
            Log($"StartFilteringAsync finished; running={IsRunning}; elapsedMs={sw.Elapsed.TotalMilliseconds:F2}", isRun: IsLogEnabled);
        }
    }

    /// <summary>Immediately switches the shared bridge back to zero-latency pass-through and stops the worker thread.</summary>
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
            _inputEvent?.Set();
            if (worker is not null && worker.IsAlive)
                worker.Join(TimeSpan.FromMilliseconds(500));
            cts.Dispose();
        }

        CloseSharedBridgeHandles();
        Log("Real-time filtering stopped; audio pass-through restored.", isRun: IsLogEnabled);
    }

    async Task ConnectSharedBridgeWithRetryAsync(CancellationToken cancellationToken)
    {
        await Resilience.ExecuteResilientlyAsync(
            async token =>
            {
                EndpointSetupService.WakeRenderEndpoint();
                await Task.Delay(40, token).ConfigureAwait(false);
                OpenSharedBridgeHandles();
            },
            shouldRetry: ex => ex is FileNotFoundException or WaitHandleCannotBeOpenedException or IOException or UnauthorizedAccessException,
            cancellationToken: cancellationToken,
            retryCount: 6,
            attemptTimeout: TimeSpan.FromSeconds(4),
            totalTimeout: TimeSpan.FromSeconds(20),
            retryDelay: TimeSpan.FromMilliseconds(150)).ConfigureAwait(false);
    }

    unsafe void OpenSharedBridgeHandles()
    {
        CloseSharedBridgeHandles();

        _mmf = MemoryMappedFile.OpenExisting(SharedBridgeMapName, MemoryMappedFileRights.ReadWrite);
        _accessor = _mmf.CreateViewAccessor(0, TotalBridgeBytes, MemoryMappedFileAccess.ReadWrite);
        byte* ptr = null;
        _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        _basePtr = (nint)ptr;

        BridgeHeader* header = (BridgeHeader*)ptr;
        if (Volatile.Read(ref header->Magic) != SharedBridgeMagic)
            throw new IOException("Shared audio bridge header is not initialized yet.");

        try
        {
            _inputEvent = EventWaitHandle.OpenExisting(SharedBridgeEventName);
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            _inputEvent = null;
        }

        Log($"Connected to shared audio bridge; sampleRate={header->SampleRate}; channels={header->Channels}; callbacks={header->HookCallbackCount}", isRun: IsLogEnabled);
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
                    if (_inputEvent is not null)
                        _inputEvent.WaitOne(12);
                    else
                        Thread.Sleep(4);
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
        _inputEvent?.Dispose(); _inputEvent = null;
    }

    /// <summary>Stops filtering, restores immediate audio pass-through, and releases ONNX and IPC handles.</summary>
    public void Dispose()
    {
        StopFiltering();
        _isolator?.Dispose();
        _isolator = null;
    }
}
