// DevCli — Chrome 式自更新服務的開發/發布/維運工具（純 .NET，無任何外來腳本依賴）
// 用法：
//   DevCli init     --dir C:\MySvc --version 1.0.0
//   DevCli pack     --version 1.0.3 [--out out]
//   DevCli publish  --version 1.0.3 [--share \\nas\update]
//   DevCli install  [--dir C:\MySvc] [--service DemoSvc] [--zip \\fileserver\update\MyService-latest.zip] [--sha256 <hex>] [--interval 15]
//   DevCli schedule [--dir C:\MySvc] --version 1.0.2 --at "2026-12-20 00:00"  (或 --cancel 取消預約)
//   DevCli rollback [--dir C:\MySvc] [--service DemoSvc] [--target 1.0.2]
//   DevCli uninstall [--service DemoSvc]
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "";
var opt = ParseFlags(args.Skip(1).ToArray());

try
{
    return cmd switch
    {
        "init" => Init(opt),
        "pack" => Pack(opt),
        "publish" => Publish(opt),
        "install" => Install(opt),
        "schedule" => Schedule(opt),
        "rollback" => Rollback(opt),
        "uninstall" => Uninstall(opt),
        _ => Usage(),
    };
}
catch (Exception ex)
{
    Console.Error.WriteLine($"DevCli 失敗：{ex.Message}");
    return 1;
}

// ───────── 指令 ─────────

/// <summary>打包：publish MyService → 加 package.json → zip → 列 SHA256。</summary>
static int Pack(Dictionary<string, string> o)
{
    var version = Opt(o, "version");
    if (string.IsNullOrWhiteSpace(version))
    {
        Console.Error.WriteLine("pack 需要 --version");
        return 2;
    }

    string repo = FindRepoRoot();
    string proj = Path.Combine(repo, "src", "MyService", "MyService.csproj");
    string outDir = Path.Combine(repo, Opt(o, "out") ?? "out");
    string stage = Path.Combine(Path.GetTempPath(), $"svc-pack-{version}-{Guid.NewGuid():N}");
    Directory.CreateDirectory(stage);
    try
    {
        int rc = Run("dotnet", $"publish \"{proj}\" -c Release -o \"{stage}\" --nologo -v q");
        if (rc != 0)
        {
            Console.Error.WriteLine("dotnet publish 失敗");
            return rc;
        }

        // 套件清單：Updater 靠它決定目錄名與主程式
        File.WriteAllText(Path.Combine(stage, "package.json"),
            JsonSerializer.Serialize(new PackageManifest(version, "MyService.exe"), Json.Web));

        Directory.CreateDirectory(outDir);
        string zip = Path.Combine(outDir, $"MyService-{version}.zip");
        if (File.Exists(zip)) File.Delete(zip);
        ZipFile.CreateFromDirectory(stage, zip);

        string sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zip)));
        Console.WriteLine($"套件：{zip}");
        Console.WriteLine($"SHA256：{sha}");
        return 0;
    }
    finally
    {
        try { Directory.Delete(stage, true); } catch { /* ignore */ }
    }
}

/// <summary>發版：pack 後推送更新來源（固定檔名 latest.zip 給排程用）。</summary>
static int Publish(Dictionary<string, string> o)
{
    int rc = Pack(o);
    if (rc != 0) return rc;
    string version = o["version"];
    string zip = Path.Combine(FindRepoRoot(), "out", $"MyService-{version}.zip");

    var share = Opt(o, "share");
    if (!string.IsNullOrEmpty(share))
    {
        Directory.CreateDirectory(share);
        File.Copy(zip, Path.Combine(share, $"MyService-{version}.zip"), overwrite: true);
        // 排程任務用固定檔名指向最新版：內容換掉、內部版號換掉，指標自然會動
        File.Copy(zip, Path.Combine(share, "MyService-latest.zip"), overwrite: true);
        Console.WriteLine($"已推送更新來源：{Path.Combine(share, "MyService-latest.zip")}");
    }
    Console.WriteLine("建議流程：先 staging 先導一台（--sha256 釘雜湊）→ 驗證後再推正式（README §10.1/§10.4）");
    return 0;
}

/// <summary>一次性安裝：建目錄、註冊服務、ACL、更新器排程、啟動。</summary>
static int Install(Dictionary<string, string> o)
{
    string dir = Opt(o, "dir") ?? @"C:\MySvc";
    string svc = Opt(o, "service") ?? "DemoSvc";
    var zip = Opt(o, "zip");
    var sha = Opt(o, "sha256");
    int interval = int.TryParse(Opt(o, "interval"), out var n) && n > 0 ? n : 15;

    if (!File.Exists(Path.Combine(dir, "current.json")))
    {
        Console.Error.WriteLine($"缺少 {dir}\\current.json，請先執行 DevCli init（見 README §10）");
        return 1;
    }

    // 防呆：核對 appsettings.json 裡的 Launcher:ServiceName 與 --service 是否一致，避免註冊後名稱對不上或撞管道
    var appSettingsPath = Path.Combine(dir, "appsettings.json");
    if (File.Exists(appSettingsPath))
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(appSettingsPath));
            if (doc.RootElement.TryGetProperty("Launcher", out var launcherSec)
                && launcherSec.TryGetProperty("ServiceName", out var svcProp)
                && svcProp.ValueKind == JsonValueKind.String)
            {
                var configuredSvc = svcProp.GetString()?.Trim();
                if (!string.IsNullOrEmpty(configuredSvc)
                    && !string.Equals(configuredSvc, svc, StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine(
                        $"服務名稱不一致：{appSettingsPath} 的 Launcher:ServiceName 為「{configuredSvc}」，" +
                        $"但 install 的 --service 為「{svc}」。請統一兩邊名稱後再執行 install。");
                    return 1;
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"讀取 {appSettingsPath} 失敗（JSON 格式可能有誤）：{ex.Message}");
            return 1;
        }
    }

    if (!string.IsNullOrEmpty(zip) && !File.Exists(zip))
    {
        Console.Error.WriteLine($"--zip 更新來源檔案不存在（UNC 路徑請確認分享可讀）：{zip}");
        return 1;
    }

    // 機器狀態目錄（日誌/資料絕不能放進版本目錄——舊版會被 Prune 掃除）
    foreach (var d in new[] { "versions", "logs", "data" })
        Directory.CreateDirectory(Path.Combine(dir, d));

    string launcher = Path.Combine(dir, "Launcher.exe");
    Check(Run("sc.exe", $"create {svc} binPath= \"{launcher}\" start= auto"));
    Check(Run("sc.exe", $"description {svc} \"Chrome 式自更新服務（並存版本目錄＋常駐 Launcher）\""));
    Check(Run("sc.exe", $"failure {svc} reset= 86400 actions= restart/5000/restart/10000/restart/30000"));
    Check(Run("sc.exe", $"timeout {svc} servicespipe= 60000"));
    Check(Run("icacls", $"\"{dir}\" /grant \"NT SERVICE\\{svc}\":(OI)(CI)M /T"));

    if (!string.IsNullOrEmpty(zip))
    {
        string updater = Path.Combine(dir, "Updater", "Updater.exe");
        string taskCmd = $"\"{updater}\" \"{zip}\" --root \"{dir}\""
            + (sha is null ? "" : $" --sha256 {sha}");
        Check(Run("schtasks",
            $"/create /f /tn {svc}.Updater /tr \"{taskCmd.Replace("\"", "\\\"")}\" /sc minute /mo {interval} /ru SYSTEM"));
    }

    Check(Run("sc.exe", $"start {svc}"));
    Console.WriteLine($"已安裝並啟動 {svc}；更新器排程{(zip is null ? "未建立（未提供 --zip）" : "已建立")}");
    return 0;
}

/// <summary>預約版本生效時間：寫入 current.json 的 nextVersion 與 effectiveAt（或 --cancel 取消）。</summary>
static int Schedule(Dictionary<string, string> o)
{
    string dir = Opt(o, "dir") ?? @"C:\MySvc";
    string currentFile = Path.Combine(dir, "current.json");
    if (!File.Exists(currentFile))
    {
        Console.Error.WriteLine($"找不到 {currentFile}，請確認 --dir 是否正確或先執行 DevCli init");
        return 1;
    }

    var cur = JsonSerializer.Deserialize<VersionState>(File.ReadAllText(currentFile), Json.Web);
    if (cur is null || string.IsNullOrWhiteSpace(cur.Version))
    {
        Console.Error.WriteLine($"無法解析 {currentFile}");
        return 1;
    }

    if (o.ContainsKey("cancel"))
    {
        var cleared = cur with { NextVersion = null, EffectiveAt = null, UpdatedAt = DateTimeOffset.Now };
        WriteCurrentAtomic(currentFile, cleared);
        Console.WriteLine($"已取消排程（現行維持 v{cur.Version}）");
        return 0;
    }

    var version = Opt(o, "version");
    var atRaw = Opt(o, "at");
    if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(atRaw))
    {
        Console.Error.WriteLine("schedule 需要 --version 與 --at（或使用 --cancel 取消排程）");
        Console.Error.WriteLine("範例：DevCli schedule --dir C:\\MySvc --version 1.0.2 --at \"2026-12-20 00:00\"");
        return 2;
    }

    if (!DateTimeOffset.TryParse(atRaw.Trim(), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal | DateTimeStyles.AllowWhiteSpaces, out var effectiveAt))
    {
        Console.Error.WriteLine($"--at 日期時間格式無效：「{atRaw}」（範例：\"2026-12-20\" 或 \"2026-12-20 03:00\"）");
        return 2;
    }

    if (string.Equals(version, cur.Version, StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine($"目標 v{version} 已是目前現行版本，無需排程");
        return 1;
    }

    // 防呆：確認目標版本與主程式已就位於 versions\<version>\
    string entryExe = ReadConfiguredEntryExe(dir);
    string targetDir = Path.Combine(dir, "versions", version);
    string targetExe = Path.Combine(targetDir, entryExe);
    if (!Directory.Exists(targetDir))
    {
        Console.Error.WriteLine($"找不到版本目錄：{targetDir}（請先把新版檔案放進 versions\\{version}\\ 再預約）");
        return 1;
    }
    if (!File.Exists(targetExe))
    {
        Console.Error.WriteLine($"找不到主程式：{targetExe}（請確認新版檔案完整或檢查 appsettings.json 的 Launcher:EntryExe）");
        return 1;
    }

    var scheduled = cur with
    {
        NextVersion = version,
        EffectiveAt = effectiveAt.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
        UpdatedAt = DateTimeOffset.Now,
    };
    WriteCurrentAtomic(currentFile, scheduled);

    Console.WriteLine($"已預約熱切換：現行 v{cur.Version} → 將於 {effectiveAt:yyyy-MM-dd HH:mm:ss zzz} 自動切換為 v{version}");
    if (effectiveAt <= DateTimeOffset.Now)
        Console.WriteLine("提示：指定時間已到期，運行中的 Launcher 將於數秒內自動偵測並切換");
    return 0;
}

static void WriteCurrentAtomic(string currentFile, VersionState state)
{
    var tmp = currentFile + ".tmp";
    File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json.Indented));
    if (File.Exists(currentFile)) File.Replace(tmp, currentFile, null);
    else File.Move(tmp, currentFile);
}

static string ReadConfiguredEntryExe(string dir)
{
    var appSettingsPath = Path.Combine(dir, "appsettings.json");
    if (File.Exists(appSettingsPath))
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(appSettingsPath));
            if (doc.RootElement.TryGetProperty("Launcher", out var launcherSec)
                && launcherSec.TryGetProperty("EntryExe", out var exeProp)
                && exeProp.ValueKind == JsonValueKind.String)
            {
                var raw = exeProp.GetString()?.Trim();
                if (!string.IsNullOrEmpty(raw))
                    return raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? raw : raw + ".exe";
            }
        }
        catch { /* 交由預設值處理 */ }
    }
    return "MyService.exe";
}

/// <summary>手動回滾：指標切回舊版＋重啟服務（自動回滾是 Launcher 的連錯策略，README §6）。</summary>
static int Rollback(Dictionary<string, string> o)
{
    string dir = Opt(o, "dir") ?? @"C:\MySvc";
    string svc = Opt(o, "service") ?? "DemoSvc";
    string currentFile = Path.Combine(dir, "current.json");
    if (!File.Exists(currentFile))
    {
        Console.Error.WriteLine($"找不到 {currentFile}");
        return 1;
    }

    var cur = JsonSerializer.Deserialize<VersionState>(File.ReadAllText(currentFile), Json.Web);
    var target = Opt(o, "target") ?? cur?.PreviousVersion;
    if (string.IsNullOrEmpty(target))
        throw new InvalidOperationException("current.json 無 previousVersion，請用 --target 指定");
    if (!Directory.Exists(Path.Combine(dir, "versions", target)))
    {
        Console.Error.WriteLine($"versions\\{target} 不存在（可能被 PruneOldVersions 掃除，只保留最近 3 套）");
        return 1;
    }

    Console.WriteLine($"指標 {cur?.Version} → {target}，重啟服務生效");
    Run("sc.exe", $"stop {svc}");

    // 原子翻指標（與 Updater 同邏輯：tmp + File.Replace）
    var state = new VersionState(target, cur?.Version, DateTimeOffset.Now);
    var tmp = currentFile + ".tmp";
    File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json.Indented));
    if (File.Exists(currentFile)) File.Replace(tmp, currentFile, null);
    else File.Move(tmp, currentFile);

    Check(Run("sc.exe", $"start {svc}"));
    Console.WriteLine($"回滾完成：服務將以 v{target} 運行");
    return 0;
}

static int Uninstall(Dictionary<string, string> o)
{
    string svc = Opt(o, "service") ?? "DemoSvc";
    Run("schtasks", $"/delete /tn {svc}.Updater /f"); // 任務可能不存在，忽略結果
    Check(Run("sc.exe", $"stop {svc}"));
    Check(Run("sc.exe", $"delete {svc}"));
    Console.WriteLine($"{svc} 已卸載（檔案目錄請自行刪除）");
    return 0;
}

static int Usage()
{
    Console.WriteLine(
        "DevCli — Chrome 式自更新服務的工具（純 .NET）\n" +
        "  DevCli init     --dir C:\\MySvc --version 1.0.0\n" +
        "  DevCli pack     --version 1.0.3 [--out out]\n" +
        "  DevCli publish  --version 1.0.3 [--share \\\\nas\\update]\n" +
        "  DevCli install  [--dir C:\\MySvc] [--service DemoSvc] [--zip \\\\fileserver\\update\\MyService-latest.zip] [--sha256 <hex>] [--interval 15]\n" +
        "  DevCli schedule [--dir C:\\MySvc] --version 1.0.2 --at \"2026-12-20 00:00\"  (或 --cancel)\n" +
        "  DevCli rollback [--dir C:\\MySvc] [--service DemoSvc] [--target 1.0.2]\n" +
        "  DevCli uninstall [--service DemoSvc]");
    return 2;
}

/// <summary>初次部署前置：預建安裝佈局（目錄＋current.json＋初版 package.json），
/// 之後用 VS 發布（或 dotnet publish）放入各元件，再 DevCli install 註冊。</summary>
static int Init(Dictionary<string, string> o)
{
    string dir = Opt(o, "dir") ?? @"C:\MySvc";
    string version = Opt(o, "version") ?? "1.0.0";

    if (File.Exists(Path.Combine(dir, "current.json")))
    {
        Console.Error.WriteLine($"{dir}\\current.json 已存在——這目錄已初始化；要重來請先手動清空");
        return 1;
    }

    Directory.CreateDirectory(dir);
    // 機器狀態目錄（日誌/資料絕不能放進版本目錄——舊版會被 Prune 掃除）
    foreach (var d in new[] { "versions", "logs", "data" })
        Directory.CreateDirectory(Path.Combine(dir, d));

    // 初版目錄：MyService.exe 之後由 VS/dotnet publish 放進來（package.json 不會被刪）
    var verDir = Path.Combine(dir, "versions", version);
    Directory.CreateDirectory(verDir);
    File.WriteAllText(Path.Combine(verDir, "package.json"),
        JsonSerializer.Serialize(new PackageManifest(version, "MyService.exe"), Json.Web));

    // 指標：Launcher 靠它決定要拉起哪個版本（Updater/rollback 之後會原子翻轉它）
    var state = new VersionState(version, null, DateTimeOffset.Now);
    File.WriteAllText(Path.Combine(dir, "current.json"),
        JsonSerializer.Serialize(state, Json.Indented));

    Console.WriteLine($"已建立安裝佈局：{dir}（初版 v{version}）");
    Console.WriteLine("下一步：");
    Console.WriteLine("  1. VS 對 Launcher/Updater/MyService 按右鍵→發布（資料夾），或 dotnet publish（README §10.5）");
    Console.WriteLine($"  2. DevCli install --dir {dir} --service <服務名> [--zip <更新來源檔路徑>]");
    return 0;
}

// ───────── 小工具 ─────────

/// <summary>--key value 或 --flag 旗標；空字串視為未提供。</summary>
static Dictionary<string, string> ParseFlags(string[] a)
{
    var o = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (int i = 0; i < a.Length; i++)
    {
        if (!a[i].StartsWith("--")) continue;
        var key = a[i][2..];
        o[key] = (i + 1 < a.Length && !a[i + 1].StartsWith("--")) ? a[++i] : "";
    }
    return o;
}

static string? Opt(Dictionary<string, string> o, string key) =>
    o.TryGetValue(key, out var v) && v.Length > 0 ? v : null;

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "svc-updater-demo.slnx")))
        dir = dir.Parent;
    return dir?.FullName ?? throw new InvalidOperationException("找不到 repo 根目錄（svc-updater-demo.slnx）");
}

/// <summary>執行外部指令（sc/schtasks/icacls/dotnet），收乾輸出後回傳 exit code。</summary>
static int Run(string exe, string arguments)
{
    var psi = new ProcessStartInfo(exe, arguments)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    using var p = Process.Start(psi)!;
    var stdout = p.StandardOutput.ReadToEndAsync();
    var stderr = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    if (!string.IsNullOrWhiteSpace(stdout.Result)) Console.WriteLine(stdout.Result.Trim());
    if (!string.IsNullOrWhiteSpace(stderr.Result)) Console.Error.WriteLine(stderr.Result.Trim());
    return p.ExitCode;
}

static void Check(int rc)
{
    if (rc != 0) throw new InvalidOperationException($"外部指令回傳 {rc}");
}

file static class Json
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    public static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };
}

internal sealed record PackageManifest(string Version, string Entry);
internal sealed record VersionState(
    string Version,
    string? PreviousVersion,
    DateTimeOffset UpdatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EffectiveAt = null);
