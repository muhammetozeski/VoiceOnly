using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.Audio;
using Windows.Win32.System.Com;
using Windows.Win32.System.Services;

namespace VoiceOnly.Audio;

/// <summary>Describes the active default Windows audio output endpoint.</summary>
internal sealed record AudioEndpointDescriptor(string FullDeviceId, string EndpointGuid, string FriendlyName);

/// <summary>
/// Manages registration, file-backed shared bridge provisioning, and verification of the user-mode
/// audio processor COM library on the active Windows audio output endpoint.
/// </summary>
internal static class EndpointSetupService
{
    const bool IsLogEnabled = true;

    const string AudioPolicyKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Audio";
    const string RenderEndpointsBaseKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render";
    const string VoiceOnlyRegistryBase = @"SOFTWARE\VoiceOnly\Endpoints";
    const string CombinedDeviceProperty = "{b3f8fa53-0004-438e-9003-51a46e139bfc},41";
    const string ModeEffectProperty = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},6";
    const string EndpointEffectProperty = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},7";
    const string ModeProcessingModesProperty = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},6";
    const string EndpointProcessingModesProperty = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},7";
    const string DisableEnhancementsProperty = "{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5";
    const string AudioServiceSidString = "S-1-5-80-2970612574-78537857-698502321-558674196-1451644582";

    /// <summary>Queries the current default Windows playback device identifier, endpoint GUID, and display name.</summary>
    /// <returns>The active default playback endpoint descriptor.</returns>
    public static unsafe AudioEndpointDescriptor GetDefaultRenderEndpoint()
    {
        HRESULT hr = PInvoke.CoCreateInstance(
            typeof(MMDeviceEnumerator).GUID,
            null,
            CLSCTX.CLSCTX_ALL,
            out IMMDeviceEnumerator? enumerator);
        if (hr.Failed || enumerator is null)
            throw Marshal.GetExceptionForHR(hr.Value) ?? new InvalidOperationException("Failed to create MMDeviceEnumerator.");

        IMMDevice? endpoint = null;
        try
        {
            enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out endpoint);
            if (endpoint is null)
                throw new InvalidOperationException("No active default audio playback endpoint found.");

            PWSTR rawId = default;
            endpoint.GetId(&rawId);
            string fullId;
            try
            {
                fullId = rawId.ToString();
            }
            finally
            {
                PInvoke.CoTaskMemFree(rawId.Value);
            }

            int dotIdx = fullId.LastIndexOf('.');
            string endpointGuid = dotIdx >= 0 ? fullId[(dotIdx + 1)..] : fullId;
            string friendlyName = ReadEndpointFriendlyNameFromRegistry(endpointGuid);
            if (string.IsNullOrWhiteSpace(friendlyName))
                friendlyName = endpointGuid;

            return new AudioEndpointDescriptor(fullId, endpointGuid, friendlyName);
        }
        finally
        {
            if (endpoint is not null)
                Marshal.FinalReleaseComObject(endpoint);
            Marshal.FinalReleaseComObject(enumerator);
        }
    }

    /// <summary>Checks whether the embedded audio processor library, shared bridge file, and endpoint effect registration are up to date.</summary>
    /// <param name="endpointGuid">The render endpoint GUID including braces.</param>
    /// <returns><c>true</c> if fully configured and current; otherwise <c>false</c>.</returns>
    public static bool IsEndpointConfigured(string endpointGuid)
    {
        try
        {
            if (!File.Exists(SystemHookDllPath) || !File.Exists(SystemBridgeFilePath))
                return false;

            var bridgeInfo = new FileInfo(SystemBridgeFilePath);
            if (bridgeInfo.Length != RealtimeAudioBridgeService.TotalBridgeBytes)
                return false;

            byte[] embeddedBytes = ReadEmbeddedHookBytes();
            byte[] installedHash = SHA256.HashData(File.ReadAllBytes(SystemHookDllPath));
            byte[] expectedHash = SHA256.HashData(embeddedBytes);
            if (!installedHash.AsSpan().SequenceEqual(expectedHash))
                return false;

            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var audioKey = hklm.OpenSubKey(AudioPolicyKeyPath, writable: false);
            if (audioKey?.GetValue("DisableProtectedAudioDG") is not int dgVal || dgVal != 1)
                return false;

            using var inprocKey = hklm.OpenSubKey($@"SOFTWARE\Classes\CLSID\{ProcessorClsidText}\InprocServer32", writable: false);
            string? registeredPath = inprocKey?.GetValue(null) as string;
            if (!string.Equals(registeredPath, SystemHookDllPath, StringComparison.OrdinalIgnoreCase))
                return false;

            string slotName = SelectEffectSlotProperty(hklm, endpointGuid, out _);
            using var fxKey = hklm.OpenSubKey($@"{RenderEndpointsBaseKeyPath}\{endpointGuid}\FxProperties", writable: false);
            string? activeClsid = fxKey?.GetValue(slotName) as string;
            return string.Equals(activeClsid, ProcessorClsidText, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log($"IsEndpointConfigured check failed for {endpointGuid}; error={ex.Message}", isRun: IsLogEnabled);
            return false;
        }
    }

    /// <summary>Launches the current executable elevated to perform one-time audio endpoint configuration.</summary>
    /// <param name="switchToModeSlot">When true, hooks the Mode Effect slot (,6) instead of Endpoint Effect (,7).</param>
    /// <returns><c>true</c> if the elevated setup completed with exit code 0.</returns>
    public static bool RunElevatedInstall(bool switchToModeSlot = false)
    {
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            string args = switchToModeSlot ? $"{InstallHookArg} --mode-slot" : InstallHookArg;
            var psi = new ProcessStartInfo
            {
                FileName = ThisExePath,
                Arguments = args,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = ThisExeFolder
            };

            Log($"Starting elevated endpoint configuration; exe={ThisExePath}; args={args}", isRun: IsLogEnabled);
            using Process? proc = Process.Start(psi);
            if (proc is null)
                return false;

            proc.WaitForExit();
            Log($"Elevated endpoint configuration finished; exitCode={proc.ExitCode}; elapsedMs={sw.Elapsed.TotalMilliseconds:F1}", isRun: IsLogEnabled);
            return proc.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Log($"Elevated endpoint configuration canceled or failed; error={ex.Message}", isRun: IsLogEnabled);
            return false;
        }
    }

    /// <summary>Executes inside the elevated helper process to deploy the hook, provision the shared bridge file, register COM, and restart Audio Service.</summary>
    /// <param name="forceModeSlot">When true, attaches to the Mode Effect slot (,6) for drivers that skip Endpoint Effect (,7).</param>
    /// <returns>Process exit code (0 on success).</returns>
    public static int ExecuteElevatedInstallCore(bool forceModeSlot = false)
    {
        var outcome = RunSafely(() =>
        {
            var endpoint = GetDefaultRenderEndpoint();
            Log($"Installing audio processor; endpoint={endpoint.FriendlyName} ({endpoint.EndpointGuid}); forceModeSlot={forceModeSlot}", isRun: IsLogEnabled);

            StopAudioServiceOnly();
            DeployHookAndBridgeFiles();
            RegisterComProcessor();
            ConfigureEndpointProperties(endpoint.EndpointGuid, forceModeSlot);
            StartAudioServiceOnly();
            WakeRenderEndpointOnce();
        });

        return outcome.Succeeded ? 0 : 1;
    }

    /// <summary>Executes inside an elevated process to restore original endpoint settings and unregister the audio processor.</summary>
    /// <returns>Process exit code (0 on success).</returns>
    public static int ExecuteElevatedUninstallCore()
    {
        var outcome = RunSafely(() =>
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using (var backupRoot = hklm.OpenSubKey(VoiceOnlyRegistryBase, writable: false))
            {
                if (backupRoot is not null)
                {
                    foreach (string endpointGuid in backupRoot.GetSubKeyNames())
                    {
                        using var epBackup = backupRoot.OpenSubKey(endpointGuid, writable: false);
                        RestoreSlotFromBackup(hklm, endpointGuid, epBackup, "SlotPropertyName", "OriginalEffectClsid");
                        RestoreSlotFromBackup(hklm, endpointGuid, epBackup, "SecondarySlotPropertyName", "SecondaryOriginalClsid");
                    }
                }
            }

            StopAudioServiceOnly();
            hklm.DeleteSubKeyTree(@"SOFTWARE\VoiceOnly", throwOnMissingSubKey: false);
            hklm.DeleteSubKeyTree($@"SOFTWARE\Classes\CLSID\{ProcessorClsidText}", throwOnMissingSubKey: false);
            hklm.DeleteSubKeyTree($@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{ProcessorClsidText}", throwOnMissingSubKey: false);
            StartAudioServiceOnly();
        });

        return outcome.Succeeded ? 0 : 1;
    }

    /// <summary>Submits a brief 60 ms silent buffer to the default render endpoint so the Windows audio graph locks and ticks immediately.</summary>
    public static unsafe void WakeRenderEndpointOnce()
    {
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
                Guid iidRenderClient = typeof(IAudioRenderClient).GUID;
                client.GetService(&iidRenderClient, out void* renderPtr);
                if (renderPtr != null)
                {
                    renderClient = (IAudioRenderClient)Marshal.GetObjectForIUnknown((IntPtr)renderPtr);
                    Marshal.Release((IntPtr)renderPtr);
                    uint writeFrames = Math.Min(bufferFrames, 2400u);
                    renderClient.GetBuffer(writeFrames, out _);
                    renderClient.ReleaseBuffer(writeFrames, (uint) _AUDCLNT_BUFFERFLAGS.AUDCLNT_BUFFERFLAGS_SILENT);
                }

                client.Start();
                Thread.Sleep(65);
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
            Log($"WakeRenderEndpointOnce notice: {ex.Message}", isRun: IsLogEnabled);
        }
    }

    static void RestoreSlotFromBackup(RegistryKey hklm, string endpointGuid, RegistryKey? epBackup, string slotKeyName, string origKeyName)
    {
        string? slot = epBackup?.GetValue(slotKeyName) as string;
        if (string.IsNullOrWhiteSpace(slot))
            return;

        string? original = epBackup?.GetValue(origKeyName) as string;
        using var fxKey = hklm.OpenSubKey(
            $@"{RenderEndpointsBaseKeyPath}\{endpointGuid}\FxProperties",
            RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.SetValue | RegistryRights.QueryValues);
        if (fxKey is null)
            return;

        if (string.IsNullOrEmpty(original))
            fxKey.DeleteValue(slot, throwOnMissingValue: false);
        else
            fxKey.SetValue(slot, original, RegistryValueKind.String);
    }

    static void DeployHookAndBridgeFiles()
    {
        Directory.CreateDirectory(SystemHookDirectory);

        var dirInfo = new DirectoryInfo(SystemHookDirectory);
        DirectorySecurity dirSecurity = dirInfo.GetAccessControl();
        var localServiceSid = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
        var everyoneSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var audioSrvSid = new SecurityIdentifier(AudioServiceSidString);

        foreach (SecurityIdentifier sid in new[] { localServiceSid, everyoneSid, audioSrvSid })
        {
            dirSecurity.AddAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }
        dirInfo.SetAccessControl(dirSecurity);

        // 1. Write signed VoiceOnlyHook.dll (ReadAndExecute for audio service & users, Write only for Admins/SYSTEM)
        byte[] hookBytes = ReadEmbeddedHookBytes();
        File.WriteAllBytes(SystemHookDllPath, hookBytes);
        GrantFileAccess(SystemHookDllPath, FileSystemRights.ReadAndExecute, localServiceSid, everyoneSid, audioSrvSid);

        // 2. Provision file-backed shared memory AudioBridge.bin (Read + Write for audio service & desktop user)
        byte[] initialBridge = new byte[RealtimeAudioBridgeService.TotalBridgeBytes];
        BinaryPrimitives.WriteInt32LittleEndian(initialBridge.AsSpan(0, 4), SharedBridgeMagic);
        BinaryPrimitives.WriteInt32LittleEndian(initialBridge.AsSpan(4, 4), SharedBridgeProtocolVersion);
        BinaryPrimitives.WriteInt32LittleEndian(initialBridge.AsSpan(8, 4), 48000);
        BinaryPrimitives.WriteInt32LittleEndian(initialBridge.AsSpan(12, 4), 2);
        PInvoke.QueryPerformanceFrequency(out long qpcFreq);
        BinaryPrimitives.WriteInt64LittleEndian(initialBridge.AsSpan(40, 8), qpcFreq);

        File.WriteAllBytes(SystemBridgeFilePath, initialBridge);
        GrantFileAccess(SystemBridgeFilePath, FileSystemRights.Modify, localServiceSid, everyoneSid, audioSrvSid);

        // 3. Provision diagnostic trace log file writable by audio service
        File.WriteAllText(SystemHookDiagPath, string.Empty, new UTF8Encoding(false));
        GrantFileAccess(SystemHookDiagPath, FileSystemRights.Modify, localServiceSid, everyoneSid, audioSrvSid);

        Log($"Provisioned hook binary ({hookBytes.Length}B) and shared bridge ({initialBridge.Length}B) under {SystemHookDirectory}", isRun: IsLogEnabled);
    }

    static void GrantFileAccess(string filePath, FileSystemRights rights, params SecurityIdentifier[] sids)
    {
        var fi = new FileInfo(filePath);
        FileSecurity fs = fi.GetAccessControl();
        foreach (SecurityIdentifier sid in sids)
        {
            fs.AddAccessRule(new FileSystemAccessRule(sid, rights, AccessControlType.Allow));
        }
        fi.SetAccessControl(fs);
    }

    static void RegisterComProcessor()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

        using (var audioKey = hklm.CreateSubKey(AudioPolicyKeyPath, writable: true))
        {
            audioKey.SetValue("DisableProtectedAudioDG", 1, RegistryValueKind.DWord);
        }

        using (var clsidKey = hklm.CreateSubKey($@"SOFTWARE\Classes\CLSID\{ProcessorClsidText}", writable: true))
        {
            clsidKey.SetValue(null, "VoiceOnly Audio Processor", RegistryValueKind.String);
            using var inproc = clsidKey.CreateSubKey("InprocServer32", writable: true);
            inproc.SetValue(null, SystemHookDllPath, RegistryValueKind.String);
            inproc.SetValue("ThreadingModel", "Both", RegistryValueKind.String);
        }

        using (var regKey = hklm.CreateSubKey($@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{ProcessorClsidText}", writable: true))
        {
            regKey.SetValue("FriendlyName", "VoiceOnlyAudioProcessor", RegistryValueKind.String);
            regKey.SetValue("Copyright", "VoiceOnly", RegistryValueKind.String);
            regKey.SetValue("MajorVersion", 1, RegistryValueKind.DWord);
            regKey.SetValue("MinorVersion", 0, RegistryValueKind.DWord);
            regKey.SetValue("Flags", 0x0D, RegistryValueKind.DWord);
            regKey.SetValue("MinInputConnections", 1, RegistryValueKind.DWord);
            regKey.SetValue("MaxInputConnections", 1, RegistryValueKind.DWord);
            regKey.SetValue("MinOutputConnections", 1, RegistryValueKind.DWord);
            regKey.SetValue("MaxOutputConnections", 1, RegistryValueKind.DWord);
            regKey.SetValue("MaxInstances", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
            regKey.SetValue("NumAPOInterfaces", 1, RegistryValueKind.DWord);
            regKey.SetValue("APOInterface0", ProcessorInterfaceText, RegistryValueKind.String);
        }
    }

    static void ConfigureEndpointProperties(string endpointGuid, bool forceModeSlot)
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        string slotProperty = forceModeSlot
            ? ModeEffectProperty
            : SelectEffectSlotProperty(hklm, endpointGuid, out _);
        string modesProperty = slotProperty == ModeEffectProperty
            ? ModeProcessingModesProperty
            : EndpointProcessingModesProperty;

        using var fxKey = hklm.OpenSubKey(
            $@"{RenderEndpointsBaseKeyPath}\{endpointGuid}\FxProperties",
            RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.SetValue | RegistryRights.QueryValues)
            ?? throw new InvalidOperationException($"Unable to open FxProperties for {endpointGuid}.");

        using var backupKey = hklm.CreateSubKey($@"{VoiceOnlyRegistryBase}\{endpointGuid}", writable: true);

        // If switching from Endpoint slot to Mode slot, restore the previous Endpoint slot first so only one post-mix hook runs
        if (forceModeSlot && backupKey.GetValue("SlotPropertyName") as string == EndpointEffectProperty)
        {
            string prevOrig = (backupKey.GetValue("OriginalEffectClsid") as string) ?? string.Empty;
            if (string.IsNullOrEmpty(prevOrig))
                fxKey.DeleteValue(EndpointEffectProperty, throwOnMissingValue: false);
            else
                fxKey.SetValue(EndpointEffectProperty, prevOrig, RegistryValueKind.String);
        }

        string existingClsid = (fxKey.GetValue(slotProperty) as string) ?? string.Empty;
        if (!string.Equals(existingClsid, ProcessorClsidText, StringComparison.OrdinalIgnoreCase))
        {
            backupKey.SetValue("OriginalEffectClsid", existingClsid, RegistryValueKind.String);
            backupKey.SetValue("SlotPropertyName", slotProperty, RegistryValueKind.String);

            Directory.CreateDirectory(AppPaths.UserData);
            string backupFile = Path.Combine(AppPaths.UserData, $"EndpointBackup_{endpointGuid.Trim('{', '}')}.txt");
            File.WriteAllText(backupFile, $"{slotProperty}={existingClsid}{Environment.NewLine}", new UTF8Encoding(false));
        }

        fxKey.SetValue(slotProperty, ProcessorClsidText, RegistryValueKind.String);
        if (fxKey.GetValue(modesProperty) is null)
            fxKey.SetValue(modesProperty, new[] { DefaultSignalModeText }, RegistryValueKind.MultiString);

        if (fxKey.GetValue(DisableEnhancementsProperty) is int disabled && disabled != 0)
            fxKey.SetValue(DisableEnhancementsProperty, 0, RegistryValueKind.DWord);
    }

    static string SelectEffectSlotProperty(RegistryKey hklm, string endpointGuid, out string modesProperty)
    {
        using var backupKey = hklm.OpenSubKey($@"{VoiceOnlyRegistryBase}\{endpointGuid}", writable: false);
        if (backupKey?.GetValue("SlotPropertyName") is string savedSlot && !string.IsNullOrWhiteSpace(savedSlot))
        {
            modesProperty = savedSlot == ModeEffectProperty ? ModeProcessingModesProperty : EndpointProcessingModesProperty;
            return savedSlot;
        }

        using var propKey = hklm.OpenSubKey($@"{RenderEndpointsBaseKeyPath}\{endpointGuid}\Properties", writable: false);
        bool isCombinedBluetooth = propKey?.GetValue(CombinedDeviceProperty) is not null;
        if (isCombinedBluetooth)
        {
            modesProperty = ModeProcessingModesProperty;
            return ModeEffectProperty;
        }

        modesProperty = EndpointProcessingModesProperty;
        return EndpointEffectProperty;
    }

    static string ReadEndpointFriendlyNameFromRegistry(string endpointGuid)
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var propKey = hklm.OpenSubKey($@"{RenderEndpointsBaseKeyPath}\{endpointGuid}\Properties", writable: false);
            string? conn = propKey?.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2") as string;
            string? dev = propKey?.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6") as string;
            if (!string.IsNullOrWhiteSpace(conn) && !string.IsNullOrWhiteSpace(dev))
                return $"{conn} ({dev})";
            return conn ?? dev ?? endpointGuid;
        }
        catch
        {
            return endpointGuid;
        }
    }

    static byte[] ReadEmbeddedHookBytes()
    {
        Assembly asm = typeof(EndpointSetupService).Assembly;
        using Stream s = asm.GetManifestResourceStream(EmbeddedHookBinaryResource)
            ?? throw new FileNotFoundException($"Missing embedded hook resource '{EmbeddedHookBinaryResource}'.");
        using var ms = new MemoryStream((int)s.Length);
        s.CopyTo(ms);
        return ms.ToArray();
    }

    static void StopAudioServiceOnly()
    {
        using var scm = PInvoke.OpenSCManager((string?)null, null, PInvoke.SC_MANAGER_ALL_ACCESS);
        if (scm.IsInvalid)
            throw new InvalidOperationException($"OpenSCManager failed with Win32 error {Marshal.GetLastWin32Error()}.");

        using var svc = PInvoke.OpenService(scm, "Audiosrv", PInvoke.SERVICE_STOP | PInvoke.SERVICE_QUERY_STATUS);
        if (svc.IsInvalid)
            throw new InvalidOperationException($"OpenService(Audiosrv) failed with Win32 error {Marshal.GetLastWin32Error()}.");

        PInvoke.ControlService(svc, PInvoke.SERVICE_CONTROL_STOP, out _);
        WaitForServiceState(svc, SERVICE_STATUS_CURRENT_STATE.SERVICE_STOPPED, TimeSpan.FromSeconds(15));
    }

    static void StartAudioServiceOnly()
    {
        using var scm = PInvoke.OpenSCManager((string?)null, null, PInvoke.SC_MANAGER_ALL_ACCESS);
        if (scm.IsInvalid)
            throw new InvalidOperationException($"OpenSCManager failed with Win32 error {Marshal.GetLastWin32Error()}.");

        using var svc = PInvoke.OpenService(scm, "Audiosrv", PInvoke.SERVICE_START | PInvoke.SERVICE_QUERY_STATUS);
        if (svc.IsInvalid)
            throw new InvalidOperationException($"OpenService(Audiosrv) failed with Win32 error {Marshal.GetLastWin32Error()}.");

        if (!PInvoke.StartService(svc, ReadOnlySpan<string>.Empty))
        {
            int err = Marshal.GetLastWin32Error();
            if (err != 1056) // ERROR_SERVICE_ALREADY_RUNNING
                throw new InvalidOperationException($"StartService(Audiosrv) failed with Win32 error {err}.");
        }

        WaitForServiceState(svc, SERVICE_STATUS_CURRENT_STATE.SERVICE_RUNNING, TimeSpan.FromSeconds(15));
        Log("Windows Audio Service (Audiosrv) started and running.", isRun: IsLogEnabled);
    }

    static unsafe void WaitForServiceState(SafeHandle svc, SERVICE_STATUS_CURRENT_STATE desired, TimeSpan timeout)
    {
        Stopwatch sw = Stopwatch.StartNew();
        Span<byte> buf = stackalloc byte[sizeof(SERVICE_STATUS_PROCESS)];
        while (sw.Elapsed < timeout)
        {
            if (PInvoke.QueryServiceStatusEx(svc, SC_STATUS_TYPE.SC_STATUS_PROCESS_INFO, buf, out _))
            {
                ref readonly SERVICE_STATUS_PROCESS ssp = ref MemoryMarshal.AsRef<SERVICE_STATUS_PROCESS>(buf);
                if (ssp.dwCurrentState == desired)
                    return;
            }
            Thread.Sleep(80);
        }
    }
}
