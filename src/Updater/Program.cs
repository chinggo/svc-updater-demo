// Chrome 式更新器（執行檔放在 versions\ 外面，本身不隨版更新）
// 流程：取得套件 → 解壓 staging → 驗證 → 更名就位 → selfcheck → 原子翻指標 → 通知 Launcher 重生
// 用法：Updater.exe <package.zip> | --url <zipUrl> [--root C:\MySvc] [--sha256 <hex>] [--no-restart]
using System.IO.Compression;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;

var opt = ParseArgs(args);
var root = Path.GetFullPath(opt.Root);
var versionsDir = Path.Combine(root, "versions");
Directory.CreateDirectory(versionsDir);
var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };

// 1) 取得套件（本機路徑或下載；ParseArgs 以空字串表「未提供」）
var zip = string.IsNullOrEmpty(opt.Url) ? opt.Zip : await DownloadAsync(opt.Url);
Console.WriteLine($"套件：{zip}");

// 2) 驗證來源雜湊（若有提供）—— 解壓前做，避免處理髒檔
if (opt.Sha256 is not null)
{
    using var fs = File.OpenRead(zip);
    var hex = Convert.ToHexString(SHA256.HashData(fs));
    if (!hex.Equals(opt.Sha256.Replace("-", ""), StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine($"SHA256 不符：預期 {opt.Sha256}，實際 {hex}");
        return 1;
    }
    Console.WriteLine("SHA256 驗證通過");
}

// 3) 解壓進 staging（絕不直接動正式目錄）
var staging = Path.Combine(versionsDir, "staging");
if (Directory.Exists(staging)) Directory.Delete(staging, true);
using (var archive = ZipFile.OpenRead(zip))
{
    foreach (var entry in archive.Entries)
    {
        if (string.IsNullOrEmpty(entry.Name)) continue; // 目錄項目
        var dest = Path.GetFullPath(Path.Combine(staging, entry.FullName));
        if (!dest.StartsWith(Path.GetFullPath(staging) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"套件內含非法路徑（zip-slip）：{entry.FullName}");
            return 1;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        entry.ExtractToFile(dest, overwrite: true);
    }
}

// 4) 讀套件清單
var currentFile = Path.Combine(root, "current.json");
var manifestPath = Path.Combine(staging, "package.json");
if (!File.Exists(manifestPath))
{
    Console.Error.WriteLine("套件內缺少 package.json（{\"version\":\"x.y.z\",\"entry\":\"MyService.exe\"}）");
    return 1;
}
var manifest = JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(manifestPath), jsonOpts);
if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version)
    || string.IsNullOrWhiteSpace(manifest.Entry))
{
    Console.Error.WriteLine("package.json 解析失敗");
    return 1;
}
var version = manifest.Version;
var entryExe = manifest.Entry;
if (!File.Exists(Path.Combine(staging, entryExe)))
{
    Console.Error.WriteLine($"套件內找不到主程式 {entryExe}");
    return 1;
}

// 4.5) 冪等護欄：目標＝正運行的版本 → 直接略過（避免刪除在跑的版本目錄、避免無謂重生）
var running = ReadState(currentFile)?.Version;
if (string.Equals(running, version, StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine($"目標 v{version} 即目前運行版本 → 略過更新（冪等重跑安全）");
    return 0;
}

// 5) 更名就位：同磁碟 Directory.Move 就是原子 rename
var target = Path.Combine(versionsDir, version);
if (Directory.Exists(target)) Directory.Delete(target, true); // 重複推同一版時覆蓋（此時必非運行版，步驟 4.5 已擋）
Directory.Move(staging, target);
Console.WriteLine($"已就定位：versions\\{version}");

// 6) 自我檢查：新版能起來才算數（此刻指標還未動，失敗不影響正式版）
if (!await SelfCheckAsync(target, entryExe, version))
{
    Console.Error.WriteLine("新版本自我檢查失敗 → 放棄更新（正式版仍指向舊版）");
    return 1;
}
Console.WriteLine("新版本自我檢查通過");

// 7) 原子翻轉 current.json（記錄 previousVersion 供回滾）
var state = ReadState(currentFile);
var newState = new VersionState(version, state?.Version, DateTimeOffset.Now);
var tmp = currentFile + ".tmp";
File.WriteAllText(tmp, JsonSerializer.Serialize(newState, jsonOpts));
if (File.Exists(currentFile)) File.Replace(tmp, currentFile, null);
else File.Move(tmp, currentFile);
Console.WriteLine($"指標翻轉 → v{version}（previous v{state?.Version ?? "-"}）");

// 8) 通知 Launcher：立即以新版本重生子程序
if (!opt.NoRestart)
{
    using var ctl = new NamedPipeClientStream(".", "DemoSvc.ctl", PipeDirection.Out);
    try
    {
        ctl.Connect(3000);
        using var w = new StreamWriter(ctl) { AutoFlush = true };
        w.WriteLine($"RESTART {version}");
        Console.WriteLine($"已通知 Launcher 切換到 v{version}（服務不間斷，僅子程序重生的毫秒級空檔）");
    }
    catch (Exception)
    {
        Console.WriteLine("未連線到 Launcher 控制管道：指標已更新，下次服務啟動時生效");
    }
}

// 9) 掃除舊版本：保留最近 3 套（含正跑與回滾版）
PruneOldVersions(versionsDir, keep: 3);
Console.WriteLine("更新流程完成");
return 0;

// ───────── 小工具 ─────────

static async Task<string> DownloadAsync(string url)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"svc-update-{Guid.NewGuid():N}.zip");
    using var http = new HttpClient();
    using var fs = File.Create(tmp);
    await (await http.GetStreamAsync(url)).CopyToAsync(fs);
    return tmp;
}

static async Task<bool> SelfCheckAsync(string targetDir, string entryExe, string version)
{
    var psi = new System.Diagnostics.ProcessStartInfo(
        Path.Combine(targetDir, entryExe), "--selfcheck")
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    psi.Environment["DEMOSVC_VERSION"] = version;
    using var p = System.Diagnostics.Process.Start(psi);
    if (p is null) return false;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try
    {
        await p.WaitForExitAsync(timeout.Token);
    }
    catch (OperationCanceledException)
    {
        try { p.Kill(entireProcessTree: true); await p.WaitForExitAsync(); } catch { /* ignore */ }
        return false;
    }
    if (p.ExitCode != 0)
        Console.Error.WriteLine($"selfcheck 輸出：{await p.StandardOutput.ReadToEndAsync()}{await p.StandardError.ReadToEndAsync()}");
    return p.ExitCode == 0;
}

static VersionState? ReadState(string currentFile)
{
    try
    {
        return JsonSerializer.Deserialize<VersionState>(File.ReadAllText(currentFile),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }
    catch { return null; }
}

static void PruneOldVersions(string versionsDir, int keep)
{
    var stale = Directory.GetDirectories(versionsDir)
        .Where(d => !Path.GetFileName(d).Equals("staging", StringComparison.OrdinalIgnoreCase))
        .OrderByDescending(d => Directory.GetLastWriteTimeUtc(d))
        .Skip(keep);
    foreach (var d in stale)
    {
        try { Directory.Delete(d, true); Console.WriteLine($"已掃除舊版：{Path.GetFileName(d)}"); }
        catch { /* 正被佔用（極少見，該版正在跑）→ 跳過 */ }
    }
}

static Options ParseArgs(string[] a)
{
    string root = AppContext.BaseDirectory, zip = "", url = "", sha = "";
    bool noRestart = false;
    for (int i = 0; i < a.Length; i++)
    {
        switch (a[i])
        {
            case "--root": root = a[++i]; break;
            case "--zip": zip = a[++i]; break;
            case "--url": url = a[++i]; break;
            case "--sha256": sha = a[++i]; break;
            case "--no-restart": noRestart = true; break;
            default:
                if (string.IsNullOrEmpty(zip)) zip = a[i];
                break;
        }
    }
    if (string.IsNullOrEmpty(zip) && string.IsNullOrEmpty(url))
    {
        Console.Error.WriteLine(
            @"用法：Updater.exe <package.zip> | --url <zipUrl> [--root C:\MySvc] [--sha256 <hex>] [--no-restart]");
        Environment.Exit(2);
    }
    return new Options(root, zip, url, sha, noRestart);
}

internal sealed record Options(string Root, string Zip, string Url, string Sha256, bool NoRestart);
internal sealed record PackageManifest(string Version, string Entry);
internal sealed record VersionState(string Version, string? PreviousVersion, DateTimeOffset UpdatedAt);
