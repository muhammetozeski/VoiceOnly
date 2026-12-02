using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dxgi;

namespace VoiceOnly.Audio;

/// <summary>
/// Discovers DirectX graphics adapters and samples process CPU and NVIDIA GPU utilization in real time.
/// </summary>
internal sealed class HardwareMonitor
{
    const bool IsLogEnabled = true;

    readonly Process _currentProcess = Process.GetCurrentProcess();
    readonly Stopwatch _cpuWallClock = Stopwatch.StartNew();
    TimeSpan _lastProcessorTime;
    double _lastCpuPercent;
    IntPtr _nvmlDevice;
    bool _nvmlReady;

    /// <summary>Initializes process CPU tracking and probes NVML for NVIDIA GPU telemetry.</summary>
    public HardwareMonitor()
    {
        _lastProcessorTime = _currentProcess.TotalProcessorTime;
        TryInitializeNvml();
    }

    /// <summary>Finds the first discrete NVIDIA DXGI adapter index and friendly name, or -1 if unavailable.</summary>
    /// <returns>The zero-based DXGI adapter index and adapter description.</returns>
    public static unsafe (int AdapterIndex, string AdapterName) FindNvidiaAdapter()
    {
        try
        {
            Guid iid = typeof(IDXGIFactory1).GUID;
            HRESULT hr = PInvoke.CreateDXGIFactory1(&iid, out object? factoryObj);
            if (hr.Failed || factoryObj is not IDXGIFactory1 factory)
                return (-1, string.Empty);

            try
            {
                for (uint index = 0; ; index++)
                {
                    HRESULT enumHr = factory.EnumAdapters1(index, out IDXGIAdapter1? adapter);
                    if (enumHr.Failed || adapter is null)
                        break;

                    try
                    {
                        DXGI_ADAPTER_DESC1 desc = adapter.GetDesc1();
                        string name = desc.Description.ToString();
                        Log($"DXGI adapter[{index}]={name}; vramMb={desc.DedicatedVideoMemory / (1024 * 1024)}", isRun: IsLogEnabled);
                        if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                            return ((int)index, name);
                    }
                    finally
                    {
                        Marshal.FinalReleaseComObject(adapter);
                    }
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(factory);
            }
        }
        catch (Exception ex)
        {
            Log($"DXGI adapter discovery failed; error={ex}", isRun: IsLogEnabled);
        }

        return (-1, string.Empty);
    }

    /// <summary>Samples the current process CPU percentage and GPU utilization percentage since the previous call.</summary>
    /// <param name="includeGpu">Whether GPU utilization should be reported when inference runs on NVIDIA DirectML.</param>
    /// <returns>Clamped CPU percentage and GPU percentage.</returns>
    public (double CpuPercent, int GpuPercent) SampleUsage(bool includeGpu)
    {
        double elapsedSeconds = _cpuWallClock.Elapsed.TotalSeconds;
        if (elapsedSeconds >= 0.25)
        {
            _currentProcess.Refresh();
            TimeSpan nowCpu = _currentProcess.TotalProcessorTime;
            double cpuDeltaSeconds = (nowCpu - _lastProcessorTime).TotalSeconds;
            _lastProcessorTime = nowCpu;
            _cpuWallClock.Restart();

            double raw = (cpuDeltaSeconds / elapsedSeconds) / Math.Max(1, Environment.ProcessorCount) * 100.0;
            _lastCpuPercent = Math.Clamp(raw, 0.0, 100.0);
        }

        int gpuPercent = 0;
        if (includeGpu && _nvmlReady && NvmlNative.nvmlDeviceGetUtilizationRates(_nvmlDevice, out var rates) == 0)
            gpuPercent = (int)Math.Clamp(rates.Gpu, 0u, 100u);

        return (_lastCpuPercent, gpuPercent);
    }

    void TryInitializeNvml()
    {
        try
        {
            if (NvmlNative.nvmlInit_v2() == 0 && NvmlNative.nvmlDeviceGetHandleByIndex_v2(0, out _nvmlDevice) == 0)
            {
                _nvmlReady = true;
                Log("NVML initialized successfully for GPU telemetry.", isRun: IsLogEnabled);
            }
        }
        catch (Exception ex)
        {
            _nvmlReady = false;
            Log($"NVML unavailable; falling back to zero GPU metric; detail={ex.Message}", isRun: IsLogEnabled);
        }
    }

    static class NvmlNative
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct UtilizationRates
        {
            public uint Gpu;
            public uint Memory;
        }

        [DllImport("nvml.dll", ExactSpelling = true)]
        public static extern int nvmlInit_v2();

        [DllImport("nvml.dll", ExactSpelling = true)]
        public static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

        [DllImport("nvml.dll", ExactSpelling = true)]
        public static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out UtilizationRates utilization);
    }
}
