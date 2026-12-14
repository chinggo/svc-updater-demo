using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace ServiceUpdateDemo.Launcher;

/// <summary>
/// Launcher 設定（對應 Launcher 旁 appsettings.json 的 "Launcher" 區段）。
/// 含名稱合法性檢查、資料夾自動推導預設名、以及依安裝路徑雜湊隔離父子管道與單實例鎖。
/// </summary>
public sealed partial class LauncherOptions
{
    public const string DefaultServiceName = "DemoSvc";
    public const string DefaultEntryExe = "MyService.exe";

    public string ServiceName { get; set; } = "";
    public string EntryExe { get; set; } = "";
    /// <summary>
    /// true（預設）：透過 FileSystemWatcher 即時監看 current.json 變更與預約生效時間並熱切換；
    /// false：運行期間不主動換版，僅在服務重啟（例如 Windows 重啟排程）時套用新版本或到期排程。
    /// </summary>
    public bool AutoReload { get; set; } = true;

    public string RootDir { get; private set; } = "";
    public string PathHash { get; private set; } = "";
    public bool ServiceNameAutoDerived { get; private set; }
    public bool EntryExeAutoAppended { get; private set; }

    /// <summary>父子控制管道：帶安裝路徑雜湊，避免同機誤用同 ServiceName 時互相誤發 STOP。</summary>
    public string ChildPipeName => $"{ServiceName}.{PathHash}.child";

    /// <summary>外部控制管道（RESTART 指令）。</summary>
    public string ControlPipeName => $"{ServiceName}.ctl";

    /// <summary>單實例鎖名稱：依安裝路徑雜湊，精準區分「同目錄重複開」與「跨目錄撞名」。</summary>
    public string InstanceMutexName => $"SvcUpdaterDemo.Launcher.{PathHash}";

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,80}$")]
    private static partial Regex ValidServiceNameRegex();

    [GeneratedRegex(@"[^A-Za-z0-9._-]+")]
    private static partial Regex InvalidServiceNameCharsRegex();

    /// <summary>
    /// 從設定檔載入並驗證 LauncherOptions；不合法時回傳錯誤訊息（由呼叫端明確提示並結束）。
    /// </summary>
    public static (LauncherOptions? Options, string? Error) LoadAndValidate(IConfiguration config, string rootDir)
    {
        var fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(fullRoot.ToUpperInvariant()));
        var pathHash = Convert.ToHexString(hashBytes)[..8].ToLowerInvariant();

        var opts = new LauncherOptions
        {
            RootDir = fullRoot,
            PathHash = pathHash,
        };
        config.GetSection("Launcher").Bind(opts);

        // 1) ServiceName：未填時依最後一層資料夾名稱自動推導；有填時嚴格驗證字元
        var rawService = opts.ServiceName?.Trim() ?? "";
        if (string.IsNullOrEmpty(rawService))
        {
            var folderName = Path.GetFileName(fullRoot);
            var sanitized = InvalidServiceNameCharsRegex().Replace(folderName, "");
            if (sanitized.Length > 80) sanitized = sanitized[..80];
            opts.ServiceName = string.IsNullOrEmpty(sanitized) ? DefaultServiceName : sanitized;
            opts.ServiceNameAutoDerived = true;
        }
        else
        {
            if (!ValidServiceNameRegex().IsMatch(rawService))
            {
                return (null,
                    $"appsettings.json 的 Launcher:ServiceName 值「{rawService}」不合法。" +
                    "僅允許 1~80 字元的英數字、點(.)、底線(_)、連字號(-)，不可含空白或斜線。");
            }
            opts.ServiceName = rawService;
        }

        // 2) EntryExe：只允許純檔名（防路徑穿越），漏寫 .exe 時自動補上
        var rawEntry = opts.EntryExe?.Trim() ?? "";
        if (string.IsNullOrEmpty(rawEntry))
        {
            opts.EntryExe = DefaultEntryExe;
        }
        else
        {
            if (rawEntry.Contains("..")
                || rawEntry.IndexOfAny(['\\', '/', ':']) >= 0
                || rawEntry.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return (null,
                    $"appsettings.json 的 Launcher:EntryExe 值「{rawEntry}」不合法。" +
                    "只允許純執行檔名（例如 MyService.exe），不可包含資料夾路徑或非法字元。");
            }

            if (!rawEntry.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                opts.EntryExe = rawEntry + ".exe";
                opts.EntryExeAutoAppended = true;
            }
            else
            {
                opts.EntryExe = rawEntry;
            }
        }

        return (opts, null);
    }

    /// <summary>
    /// 致命啟動錯誤提示：同時輸出到 Console、本機 logs\launcher-error.log 與 Windows 事件檢視器，
    /// 避免以 Windows 服務模式啟動失敗時默默結束而找不到原因。
    /// </summary>
    public static void ReportFatal(string message, string rootDir, string? serviceName = null)
    {
        var stamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz");
        var fullMsg = $"[{stamp}] [Launcher 啟動失敗] {message}";

        // 1. Console（本機終端機模式立即可見）
        Console.Error.WriteLine(fullMsg);

        // 2. 檔案日誌（Windows 服務無主控台時一定看得到）
        try
        {
            var logsDir = Path.Combine(rootDir, "logs");
            Directory.CreateDirectory(logsDir);
            File.AppendAllText(Path.Combine(logsDir, "launcher-error.log"), fullMsg + Environment.NewLine);
        }
        catch { /* 磁碟權限不足時忽略，仍繼續嘗試 EventLog */ }

        // 3. Windows 事件檢視器（services.msc 啟動失敗時可直接在事件檢視器看到）
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var source = string.IsNullOrWhiteSpace(serviceName) ? DefaultServiceName : serviceName;
                if (!EventLog.SourceExists(source)) source = "Application";
                EventLog.WriteEntry(source, fullMsg, EventLogEntryType.Error);
            }
            catch { /* 非管理員權限或 EventLog 不可用時忽略 */ }
        }
    }
}
