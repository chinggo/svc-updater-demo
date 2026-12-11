using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace ServiceUpdateDemo.Launcher;

/// <summary>current.json 的內容。PreviousVersion 供自動回滾。</summary>
public sealed record VersionState(string Version, string? PreviousVersion, DateTimeOffset UpdatedAt);

/// <summary>
/// 版本指標 current.json 的讀取與「原子翻轉」。
/// 根目錄 = Launcher 安裝目錄，結構：
///   &lt;root&gt;\current.json
///   &lt;root&gt;\versions\&lt;版本&gt;\MyService.exe
/// </summary>
public sealed class VersionStore
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ILogger<VersionStore> _log;

    public VersionStore(ILogger<VersionStore> log) => _log = log;

    public string Root { get; } = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    public string VersionsDir => Path.Combine(Root, "versions");
    public string CurrentFile => Path.Combine(Root, "current.json");
    public string VersionDir(string version) => Path.Combine(VersionsDir, version);
    public string ExePathIn(string version) => Path.Combine(VersionDir(version), "MyService.exe");

    public VersionState? Read()
    {
        try
        {
            return JsonSerializer.Deserialize<VersionState>(File.ReadAllText(CurrentFile), JsonOpts);
        }
        catch (Exception)
        {
            return null; // 檔不存在/損毀 → 呼叫端自行重試
        }
    }

    /// <summary>
    /// 原子翻轉指標：先寫 tmp，再用 File.Replace（同磁碟、kernel 層換檔）。
    /// 任何瞬間讀 current.json 的程式讀到的都是「完整舊版」或「完整新版」，不會讀到半截。
    /// </summary>
    public void SwitchTo(string newVersion)
    {
        var current = Read();
        var state = new VersionState(newVersion, current?.Version, DateTimeOffset.Now);
        var tmp = CurrentFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOpts));
        if (File.Exists(CurrentFile))
            File.Replace(tmp, CurrentFile, null);
        else
            File.Move(tmp, CurrentFile);
        _log.LogInformation("版本指標 → v{V}（previous v{P}）", newVersion, current?.Version ?? "-");
    }
}
