namespace VoiceOnly.Localization;

/// <summary>
/// User-facing UI strings, Turkish by default. <see cref="LocManager"/> reflection-writes these
/// fields to <c>lang.tr.xml</c> when it is missing, and loads matching XML entries when a language
/// is selected.
/// </summary>
internal static class Strings
{
    private const bool IsLogEnabled = true;

    // Application
    public static string AppTitle = "VoiceOnly";
    public static string AlreadyRunning = "VoiceOnly zaten çalışıyor.";

    // Main controls
    public static string ButtonStarting = "Başlıyor...";
    public static string ButtonStart = "Başlat";
    public static string ButtonStop = "Durdur";
    public static string ToggleAutoStart = "Otomatik Aç";

    // Telemetry and state
    public static string CpuFormat = "CPU: %{0:0.0}";
    public static string GpuFormat = "GPU: %{0:0}";
    public static string StatusPrefix = "Durum: {0}";
    public static string StatePreparing = "Hazırlanıyor";
    public static string StateRunning = "Çalışıyor";
    public static string StateError = "Hata";
    public static string StateReady = "Hazır";

    // Concise user status log lines
    public static string LogCheckingAudioConnection = "Ses çıkışı bağlantısı kontrol ediliyor...";
    public static string LogInstallingAudioHook = "Ses çıkışı bağlantısı ilk kez kuruluyor (yönetici onayı bekleniyor)...";
    public static string LogAudioHookReady = "Ses çıkışı bağlantısı hazır ({0}).";
    public static string LogWarmingUpGpu = "Konuşma ayrıştırma modeli hazırlanıyor ({0})...";
    public static string LogWarmingUpCpu = "Konuşma ayrıştırma modeli hazırlanıyor (CPU)...";
    public static string LogGpuFallbackToCpu = "GPU başlatılamadı, CPU moduna geçildi.";
    public static string LogRunningActive = "Aktif — arka plan müziği engelleniyor, konuşma sesi aktarılıyor.";
    public static string LogStoppedReady = "Durduruldu — ses doğrudan aktarılıyor.";
    public static string LogDeviceSwitched = "Varsayılan ses çıkışı değişti ({0}), bağlantı güncellendi.";
    public static string LogErrorAudioSetupCanceled = "Ses çıkışı kurulumu iptal edildi veya tamamlanamadı.";
    public static string LogErrorStartupFailed = "Başlatma tamamlanamadı. Ayrıntılar günlük dosyasına kaydedildi.";
}
