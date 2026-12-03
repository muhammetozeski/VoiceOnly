namespace VoiceOnly;

/// <summary>Contains application identity, resource names, and shared system identifiers.</summary>
internal static class AppConstants
{
    internal const bool IsLogEnabled = true;

    public const bool PublishMode = true;
    public const string AppTitle = "VoiceOnly";
    public const string CommentPrefix = "#";
    public const string KeyValueSeparator = "=";

    public const string EmbeddedSpeechModelResource = "VoiceOnly.Assets.SpeechModel48k.onnx";
    public const string EmbeddedHookBinaryResource = "VoiceOnly.Assets.VoiceOnlyHook.dll";

    public const int SharedBridgeMagic = 0x564F4E4C;
    public const int SharedBridgeProtocolVersion = 2;

    public const string ProcessorClsidText = "{D4A8E671-92F3-4C5B-B81E-67C32984A501}";
    public const string ProcessorInterfaceText = "{FD7F2B29-24D0-4B5C-B177-592C39F9CA10}";
    public const string DefaultSignalModeText = "{C18E2F7E-933D-4965-B7D1-1EEF228D2AF3}";

    public const string InstallHookArg = "--install-hook";
    public const string UninstallHookArg = "--uninstall-hook";
    public const string SelfTestArg = "--self-test";
    public const string LiveTestArg = "--live-test";

    public static readonly string ThisExePath = Environment.ProcessPath!;
    public static readonly string ThisExeFolder = Path.GetDirectoryName(ThisExePath)!;
    public static readonly string ConfigFileName = Path.Combine(AppPaths.UserData, "settings.txt");
    public static readonly string SystemHookDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "VoiceOnly");
    public static readonly string SystemHookDllPath = Path.Combine(SystemHookDirectory, "VoiceOnlyHook.dll");
    public static readonly string SystemBridgeFilePath = Path.Combine(SystemHookDirectory, "AudioBridge.bin");
    public static readonly string SystemHookDiagPath = Path.Combine(SystemHookDirectory, "HookDiag.log");
}
