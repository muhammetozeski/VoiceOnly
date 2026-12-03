using VoiceOnly.Audio;
using VoiceOnly.Localization;
using VoiceOnly.UI;

namespace VoiceOnly;

/// <summary>Application entry point supporting elevated hook maintenance, self-verification, live verification, and the single-instance WinForms UI.</summary>
internal static class Program
{
    const bool IsLogEnabled = true;

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0)
        {
            if (string.Equals(args[0], InstallHookArg, StringComparison.OrdinalIgnoreCase))
            {
                bool forceModeSlot = args.Length > 1 && string.Equals(args[1], "--mode-slot", StringComparison.OrdinalIgnoreCase);
                return EndpointSetupService.ExecuteElevatedInstallCore(forceModeSlot);
            }

            if (string.Equals(args[0], UninstallHookArg, StringComparison.OrdinalIgnoreCase))
                return EndpointSetupService.ExecuteElevatedUninstallCore();

            if (string.Equals(args[0], SelfTestArg, StringComparison.OrdinalIgnoreCase))
                return RunSelfVerification();

            if (string.Equals(args[0], LiveTestArg, StringComparison.OrdinalIgnoreCase))
                return RunLiveBridgeVerification();
        }

        var initialization = ApplicationServices.Initialize();
        if (!initialization.Succeeded)
            return 1;

        using var singleInstanceMutex = new Mutex(initiallyOwned: true, "VoiceOnly-SingleInstance-Mutex", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(Strings.AlreadyRunning, Strings.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        ApplicationConfiguration.Initialize();

        var runResult = RunSafely(() =>
        {
            using var mainForm = new MainForm();
            Application.Run(mainForm);
        }, operationName: "RunGuiApplication");

        return runResult.Succeeded ? 0 : 1;
    }

    static int RunLiveBridgeVerification()
    {
        var init = ApplicationServices.Initialize();
        if (!init.Succeeded)
            return 2;

        var outcome = RunSafelyAsync(async token =>
        {
            using var bridge = new RealtimeAudioBridgeService();
            await bridge.StartFilteringAsync(msg => Log($"LiveTest UI: {msg}", isRun: IsLogEnabled), token).ConfigureAwait(false);
            int startCount = bridge.CurrentHookCallbackCount;
            await Task.Delay(500, token).ConfigureAwait(false);
            int endCount = bridge.CurrentHookCallbackCount;
            Log($"LiveTest active stream verified; callbacksStart={startCount}; callbacksEnd={endCount}; delta={endCount - startCount}", isRun: IsLogEnabled);
            if (endCount <= startCount)
                throw new InvalidOperationException("Hook callbacks did not advance during live stream test.");
            bridge.StopFiltering();
        }, operationName: "RunLiveBridgeVerification").GetAwaiter().GetResult();

        return outcome.Succeeded ? 0 : 4;
    }

    static int RunSelfVerification()
    {
        var init = ApplicationServices.Initialize();
        if (!init.Succeeded)
            return 2;

        var testOutcome = RunSafely(() =>
        {
            var en = ApplicationServices.ChangeLanguage("en", persist: false);
            if (!en.Succeeded || Strings.ButtonStop != "Stop")
                throw new InvalidOperationException("English localization verification failed.");

            var tr = ApplicationServices.ChangeLanguage("tr", persist: false);
            if (!tr.Succeeded || Strings.ButtonStop != "Durdur")
                throw new InvalidOperationException("Turkish localization verification failed.");

            ApplicationServices.ChangeLanguage(Settings.Language.Value, persist: false);

            using var isolator = new StreamingSpeechIsolator();
            isolator.InitializeAndWarmup(preferNvidiaGpu: Settings.PreferNvidiaGpu.Value);

            const int sr = 48000;
            const int frames = sr * 2;
            float[] stereoMusic = new float[frames * 2];
            for (int i = 0; i < frames; i++)
            {
                double t = (double)i / sr;
                float l = (float)(0.20 * Math.Sin(2 * Math.PI * 220 * t) + 0.15 * Math.Sin(2 * Math.PI * 440 * t));
                float r = (float)(0.20 * Math.Sin(2 * Math.PI * 330 * t) + 0.15 * Math.Sin(2 * Math.PI * 554.37 * t));
                stereoMusic[i * 2] = l;
                stereoMusic[i * 2 + 1] = r;
            }

            var output = new List<float>(frames * 2);
            isolator.ProcessStereoChunk(stereoMusic, frames, sr, output);

            double inEnergy = 0, outEnergy = 0;
            int measureStart = sr / 2;
            int outFrames = output.Count / 2;
            for (int i = measureStart; i < outFrames; i++)
            {
                inEnergy += stereoMusic[i * 2] * stereoMusic[i * 2];
                outEnergy += output[i * 2] * output[i * 2];
            }

            double suppressionDb = 10.0 * Math.Log10((outEnergy + 1e-12) / (inEnergy + 1e-12));
            Log($"SelfTest passed; backend={isolator.ActiveBackendName}; gpu={isolator.IsUsingGpu}; musicSuppressionDb={suppressionDb:F2}", isRun: IsLogEnabled);
            if (suppressionDb > -15.0)
                throw new InvalidOperationException($"Insufficient music suppression in self-test: {suppressionDb:F2} dB");
        });

        return testOutcome.Succeeded ? 0 : 3;
    }
}
