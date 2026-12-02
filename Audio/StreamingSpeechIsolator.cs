using System.Globalization;
using System.Reflection;
using Microsoft.ML.OnnxRuntime;

namespace VoiceOnly.Audio;

/// <summary>
/// Executes real-time 48 kHz streaming neural speech isolation with stereo Mid/Side music pre-suppression
/// and automatic NVIDIA DirectML to CPU fallback.
/// </summary>
internal sealed class StreamingSpeechIsolator : IDisposable
{
    const bool IsLogEnabled = true;

    InferenceSession? _session;
    RunOptions? _runOptions;
    OrtValue? _ortSpecIn;
    OrtValue? _ortStateIn;
    OrtValue? _ortSpecOut;
    OrtValue? _ortStateOut;
    string[] _inputNames = [];
    string[] _outputNames = [];

    int _modelSampleRate = 48000;
    int _nFft = 960;
    int _hopLength = 480;
    int _windowLength = 960;
    int _freqBins = 481;
    int _stateSize;
    int _erbNormSize;
    float[] _erbInit = [];
    float[] _specInit = [];

    float[] _window = [];
    float[] _analysisMid = [];
    float[] _analysisSide = [];
    float[] _olaBuffer = [];
    float[] _fftTimeMid = [];
    float[] _fftTimeSide = [];
    float[] _specMid = [];
    float[] _specSide = [];
    float[] _specEnhanced = [];
    float[] _stateIn = [];
    float[] _stateOut = [];
    float[] _ifftTimeOut = [];

    FastRealFft960? _fft960;
    bool _started;
    float _midEnergyEma;
    float _leftEnergyEma;

    // Streaming resampler state for non-48kHz endpoints
    double _inResamplePhase;
    float _prevInL;
    float _prevInR;
    double _outResamplePhase;
    float _prevOutSample;
    readonly List<float> _pendingModelMidL = new(2048);
    readonly List<float> _pendingModelMidR = new(2048);
    readonly List<float> _pendingModelOut = new(2048);

    /// <summary>Gets whether the active ONNX session runs on NVIDIA DirectML rather than CPU.</summary>
    public bool IsUsingGpu { get; private set; }

    /// <summary>Gets the active execution backend name for logs and telemetry.</summary>
    public string ActiveBackendName { get; private set; } = "CPU";

    /// <summary>
    /// Loads the embedded 48 kHz speech isolation ONNX model, preferring NVIDIA DirectML when available
    /// and automatically falling back to CPU on any provider error, then runs warmup frames.
    /// </summary>
    /// <param name="preferNvidiaGpu">Whether NVIDIA DirectML should be attempted first.</param>
    /// <param name="onGpuFallback">Optional callback invoked if DirectML fails and CPU fallback is chosen.</param>
    public void InitializeAndWarmup(bool preferNvidiaGpu, Action? onGpuFallback = null)
    {
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            byte[] modelBytes = LoadEmbeddedModelBytes();
            Log($"Embedded speech model read; sizeBytes={modelBytes.Length}", isRun: IsLogEnabled);

            bool loadedOnGpu = false;
            if (preferNvidiaGpu)
            {
                var (nvidiaIdx, nvidiaName) = HardwareMonitor.FindNvidiaAdapter();
                if (nvidiaIdx >= 0)
                {
                    try
                    {
                        InitializeSessionCore(modelBytes, useDirectMl: true, dmlDeviceId: nvidiaIdx, backendLabel: nvidiaName);
                        WarmupFrames(24);
                        loadedOnGpu = true;
                    }
                    catch (Exception gpuEx)
                    {
                        Log($"DirectML initialization/warmup failed on device={nvidiaIdx} ({nvidiaName}); falling back to CPU; error={gpuEx}", isRun: IsLogEnabled);
                        DisposeSessionOnly();
                        onGpuFallback?.Invoke();
                    }
                }
            }

            if (!loadedOnGpu)
            {
                InitializeSessionCore(modelBytes, useDirectMl: false, dmlDeviceId: 0, backendLabel: "CPU");
                WarmupFrames(16);
            }

            ResetStreamState();
        }
        finally
        {
            sw.Stop();
            Log($"StreamingSpeechIsolator ready; backend={ActiveBackendName}; gpu={IsUsingGpu}; elapsedMs={sw.Elapsed.TotalMilliseconds:F2}", isRun: IsLogEnabled);
        }
    }

    /// <summary>Resets all streaming STFT, resampler, and recurrent neural network state buffers for a new audio session.</summary>
    public void ResetStreamState()
    {
        Array.Clear(_analysisMid);
        Array.Clear(_analysisSide);
        Array.Clear(_olaBuffer);
        Array.Clear(_stateIn);
        if (_erbInit.Length > 0)
            Array.Copy(_erbInit, 0, _stateIn, 0, _erbInit.Length);
        if (_specInit.Length > 0)
            Array.Copy(_specInit, 0, _stateIn, _erbNormSize, _specInit.Length);

        _started = false;
        _midEnergyEma = 1e-4f;
        _leftEnergyEma = 1e-4f;
        _inResamplePhase = 0.0;
        _prevInL = 0f;
        _prevInR = 0f;
        _outResamplePhase = 0.0;
        _prevOutSample = 0f;
        _pendingModelMidL.Clear();
        _pendingModelMidR.Clear();
        _pendingModelOut.Clear();
    }

    /// <summary>
    /// Processes interleaved stereo input frames at the endpoint sample rate and appends isolated stereo voice frames to <paramref name="outputInterleavedStereo"/>.
    /// </summary>
    /// <param name="inputInterleavedStereo">Interleaved L/R input samples (<c>frameCount * 2</c> floats).</param>
    /// <param name="frameCount">Number of stereo frames in <paramref name="inputInterleavedStereo"/>.</param>
    /// <param name="endpointSampleRate">The Windows audio endpoint sample rate (typically 48000 Hz).</param>
    /// <param name="outputInterleavedStereo">Destination list receiving interleaved L/R isolated speech frames.</param>
    public void ProcessStereoChunk(ReadOnlySpan<float> inputInterleavedStereo, int frameCount, int endpointSampleRate, List<float> outputInterleavedStereo)
    {
        if (_session is null || _fft960 is null || frameCount <= 0)
            return;

        if (endpointSampleRate == _modelSampleRate)
        {
            for (int i = 0; i < frameCount; i++)
            {
                _pendingModelMidL.Add(inputInterleavedStereo[i * 2]);
                _pendingModelMidR.Add(inputInterleavedStereo[i * 2 + 1]);
            }
        }
        else
        {
            ResampleInputToModelRate(inputInterleavedStereo, frameCount, endpointSampleRate);
        }

        int available = _pendingModelMidL.Count;
        int consumed = 0;
        while (available - consumed >= _hopLength)
        {
            ProcessSingle48kHop(consumed);
            consumed += _hopLength;
        }

        if (consumed > 0)
        {
            _pendingModelMidL.RemoveRange(0, consumed);
            _pendingModelMidR.RemoveRange(0, consumed);
        }

        if (_pendingModelOut.Count == 0)
            return;

        if (endpointSampleRate == _modelSampleRate)
        {
            for (int i = 0; i < _pendingModelOut.Count; i++)
            {
                float voice = _pendingModelOut[i];
                outputInterleavedStereo.Add(voice);
                outputInterleavedStereo.Add(voice);
            }
            _pendingModelOut.Clear();
        }
        else
        {
            ResampleModelOutputToEndpointRate(endpointSampleRate, outputInterleavedStereo);
        }
    }

    void ProcessSingle48kHop(int offset)
    {
        int keep = _windowLength - _hopLength;
        Array.Copy(_analysisMid, _hopLength, _analysisMid, 0, keep);
        Array.Copy(_analysisSide, _hopLength, _analysisSide, 0, keep);

        float hopMidSq = 0f;
        float hopLeftSq = 0f;
        for (int i = 0; i < _hopLength; i++)
        {
            float l = _pendingModelMidL[offset + i];
            float r = _pendingModelMidR[offset + i];
            float mid = 0.5f * (l + r);
            float side = 0.5f * (l - r);
            hopMidSq += mid * mid;
            hopLeftSq += l * l;
            _analysisMid[keep + i] = mid;
            _analysisSide[keep + i] = side;
        }

        _midEnergyEma = 0.92f * _midEnergyEma + 0.08f * (hopMidSq / _hopLength);
        _leftEnergyEma = 0.92f * _leftEnergyEma + 0.08f * (hopLeftSq / _hopLength);

        // Guard against broken out-of-phase mono streams where L = -R
        bool phaseInvertedMono = _leftEnergyEma > 1e-5f && _midEnergyEma < _leftEnergyEma * 0.05f;
        if (phaseInvertedMono)
        {
            for (int i = 0; i < _hopLength; i++)
            {
                _analysisMid[keep + i] = _pendingModelMidL[offset + i];
                _analysisSide[keep + i] = 0f;
            }
        }

        for (int i = 0; i < _windowLength; i++)
        {
            float w = _window[i];
            _fftTimeMid[i] = _analysisMid[i] * w;
            _fftTimeSide[i] = _analysisSide[i] * w;
        }

        _fft960!.Forward(_fftTimeMid, _specMid);
        _fft960.Forward(_fftTimeSide, _specSide);

        // Soft stereo-width suppression: attenuate bins dominated by wide stereo music before neural speech isolation
        for (int k = 1; k < _freqBins; k++)
        {
            float mr = _specMid[2 * k];
            float mi = _specMid[2 * k + 1];
            float sr = _specSide[2 * k];
            float si = _specSide[2 * k + 1];

            float midPow = mr * mr + mi * mi;
            float sidePow = sr * sr + si * si;
            float excessSide = sidePow - 0.55f * midPow;
            if (excessSide > 0f)
            {
                float gain = Math.Max(0.22f, midPow / (midPow + 0.85f * excessSide + 1e-12f));
                _specMid[2 * k] = mr * gain;
                _specMid[2 * k + 1] = mi * gain;
            }
        }

        _session!.Run(_runOptions!, _inputNames, [_ortSpecIn!, _ortStateIn!], _outputNames, [_ortSpecOut!, _ortStateOut!]);
        Buffer.BlockCopy(_stateOut, 0, _stateIn, 0, _stateSize * sizeof(float));

        _fft960.Inverse(_specEnhanced, _ifftTimeOut);

        Array.Copy(_olaBuffer, _hopLength, _olaBuffer, 0, keep);
        Array.Clear(_olaBuffer, keep, _hopLength);
        for (int i = 0; i < _windowLength; i++)
            _olaBuffer[i] += _ifftTimeOut[i] * _window[i];

        if (!_started)
        {
            _started = true;
            return;
        }

        for (int i = 0; i < _hopLength; i++)
        {
            float sample = Math.Clamp(_olaBuffer[i], -0.995f, 0.995f);
            _pendingModelOut.Add(sample);
        }
    }

    void ResampleInputToModelRate(ReadOnlySpan<float> inputStereo, int frameCount, int inRate)
    {
        double step = (double)inRate / _modelSampleRate;
        while (_inResamplePhase < frameCount)
        {
            int idx = (int)_inResamplePhase;
            float frac = (float)(_inResamplePhase - idx);
            float l0 = idx == 0 ? _prevInL : inputStereo[(idx - 1) * 2];
            float r0 = idx == 0 ? _prevInR : inputStereo[(idx - 1) * 2 + 1];
            float l1 = inputStereo[idx * 2];
            float r1 = inputStereo[idx * 2 + 1];
            _pendingModelMidL.Add(l0 + (l1 - l0) * frac);
            _pendingModelMidR.Add(r0 + (r1 - r0) * frac);
            _inResamplePhase += step;
        }
        _inResamplePhase -= frameCount;
        _prevInL = inputStereo[(frameCount - 1) * 2];
        _prevInR = inputStereo[(frameCount - 1) * 2 + 1];
    }

    void ResampleModelOutputToEndpointRate(int outRate, List<float> outputStereo)
    {
        int count = _pendingModelOut.Count;
        double step = (double)_modelSampleRate / outRate;
        while (_outResamplePhase < count)
        {
            int idx = (int)_outResamplePhase;
            float frac = (float)(_outResamplePhase - idx);
            float s0 = idx == 0 ? _prevOutSample : _pendingModelOut[idx - 1];
            float s1 = _pendingModelOut[idx];
            float v = s0 + (s1 - s0) * frac;
            outputStereo.Add(v);
            outputStereo.Add(v);
            _outResamplePhase += step;
        }
        _outResamplePhase -= count;
        _prevOutSample = _pendingModelOut[count - 1];
        _pendingModelOut.Clear();
    }

    void InitializeSessionCore(byte[] modelBytes, bool useDirectMl, int dmlDeviceId, string backendLabel)
    {
        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
        };

        if (useDirectMl)
        {
            options.EnableMemoryPattern = false;
            options.AppendExecutionProvider_DML(dmlDeviceId);
        }
        else
        {
            options.IntraOpNumThreads = 2;
            options.InterOpNumThreads = 1;
        }

        _session = new InferenceSession(modelBytes, options);
        _runOptions = new RunOptions();
        _inputNames = [.. _session.InputNames];
        _outputNames = [.. _session.OutputNames];

        var meta = _session.ModelMetadata.CustomMetadataMap;
        _modelSampleRate = int.Parse(meta["sample_rate"], CultureInfo.InvariantCulture);
        _nFft = int.Parse(meta["n_fft"], CultureInfo.InvariantCulture);
        _hopLength = int.Parse(meta["hop_length"], CultureInfo.InvariantCulture);
        _windowLength = int.Parse(meta["window_length"], CultureInfo.InvariantCulture);
        _freqBins = int.Parse(meta["freq_bins"], CultureInfo.InvariantCulture);
        _stateSize = int.Parse(meta["state_size"], CultureInfo.InvariantCulture);
        _erbNormSize = int.Parse(meta["erb_norm_state_size"], CultureInfo.InvariantCulture);
        string winType = meta["window_type"];

        _erbInit = meta["erb_norm_init"].Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        _specInit = meta["spec_norm_init"].Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();

        _window = BuildWindow(winType, _windowLength);
        _analysisMid = new float[_windowLength];
        _analysisSide = new float[_windowLength];
        _olaBuffer = new float[_windowLength];
        _fftTimeMid = new float[_windowLength];
        _fftTimeSide = new float[_windowLength];
        _specMid = new float[_freqBins * 2];
        _specSide = new float[_freqBins * 2];
        _specEnhanced = new float[_freqBins * 2];
        _stateIn = new float[_stateSize];
        _stateOut = new float[_stateSize];
        _ifftTimeOut = new float[_windowLength];
        _fft960 = new FastRealFft960();

        _ortSpecIn = OrtValue.CreateTensorValueFromMemory(_specMid, [1, 1, _freqBins, 2]);
        _ortStateIn = OrtValue.CreateTensorValueFromMemory(_stateIn, [_stateSize]);
        _ortSpecOut = OrtValue.CreateTensorValueFromMemory(_specEnhanced, [1, 1, _freqBins, 2]);
        _ortStateOut = OrtValue.CreateTensorValueFromMemory(_stateOut, [_stateSize]);

        IsUsingGpu = useDirectMl;
        ActiveBackendName = backendLabel;
    }

    void WarmupFrames(int iterations)
    {
        ResetStreamState();
        for (int i = 0; i < iterations; i++)
        {
            _session!.Run(_runOptions!, _inputNames, [_ortSpecIn!, _ortStateIn!], _outputNames, [_ortSpecOut!, _ortStateOut!]);
            Buffer.BlockCopy(_stateOut, 0, _stateIn, 0, _stateSize * sizeof(float));
        }
    }

    static byte[] LoadEmbeddedModelBytes()
    {
        Assembly asm = typeof(StreamingSpeechIsolator).Assembly;
        using Stream stream = asm.GetManifestResourceStream(EmbeddedSpeechModelResource)
            ?? throw new FileNotFoundException($"Missing embedded speech model resource '{EmbeddedSpeechModelResource}'.");
        using var ms = new MemoryStream((int)stream.Length);
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    static float[] BuildWindow(string windowType, int length)
    {
        float[] window = new float[length];
        if (windowType == "vorbis")
        {
            double half = length / 2.0;
            for (int i = 0; i < length; i++)
            {
                double s = Math.Sin(0.5 * Math.PI * (i + 0.5) / half);
                window[i] = (float)Math.Sin(0.5 * Math.PI * s * s);
            }
        }
        else
        {
            for (int i = 0; i < length; i++)
                window[i] = (float)Math.Sqrt(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / length)));
        }
        return window;
    }

    void DisposeSessionOnly()
    {
        _ortSpecIn?.Dispose(); _ortSpecIn = null;
        _ortStateIn?.Dispose(); _ortStateIn = null;
        _ortSpecOut?.Dispose(); _ortSpecOut = null;
        _ortStateOut?.Dispose(); _ortStateOut = null;
        _runOptions?.Dispose(); _runOptions = null;
        _session?.Dispose(); _session = null;
    }

    /// <summary>Releases ONNX Runtime session and pinned tensor handles.</summary>
    public void Dispose() => DisposeSessionOnly();
}
