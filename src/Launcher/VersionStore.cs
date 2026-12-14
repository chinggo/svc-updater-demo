using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace ServiceUpdateDemo.Launcher;

/// <summary>
/// current.json 的內容。
/// PreviousVersion 供自動回滾；NextVersion + EffectiveAt 供「提早放版、指定日期/時間自動生效」。
/// </summary>
public sealed record VersionState(
    string Version,
    string? PreviousVersion,
    DateTimeOffset UpdatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EffectiveAt = null);

/// <summary>
/// 版本指標 current.json 的讀取、排程升級與「原子翻轉」。
/// 根目錄 = Launcher 安裝目錄，結構：
///   &lt;root&gt;\current.json
///   &lt;root&gt;\versions\&lt;版本&gt;\&lt;EntryExe&gt;
/// </summary>
public sealed class VersionStore
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ILogger<VersionStore> _log;
    private readonly string _entryExe;
    private readonly object _writeLock = new();

    public VersionStore(LauncherOptions options, ILogger<VersionStore> log)
    {
        _entryExe = options.EntryExe;
        _log = log;
    }

    public string Root { get; } = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    public string VersionsDir => Path.Combine(Root, "versions");
    public string CurrentFile => Path.Combine(Root, "current.json");
    public string VersionDir(string version) => Path.Combine(VersionsDir, version);
    public string ExePathIn(string version) => Path.Combine(VersionDir(version), _entryExe);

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
    /// 解析生效時間字串，支援 "2026-12-20"、"2026-12-20 03:00" 或完整 ISO-8601（無時區時視為本機時間）。
    /// </summary>
    public static bool TryParseEffectiveAt(string? raw, out DateTimeOffset result)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            result = default;
            return false;
        }
        return DateTimeOffset.TryParse(
            raw.Trim(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal | DateTimeStyles.AllowWhiteSpaces,
            out result);
    }

    /// <summary>
    /// 檢查 current.json 是否有排程版本已達生效時間；到期且目標 exe 存在時，原子翻轉 current.json 並回傳 true。
    /// 若日期格式錯誤或目標檔案缺失，不翻指標、維持原版運行，並透過 error 回傳明確提示。
    /// </summary>
    public bool TryPromoteScheduled(out string? promotedVersion, out string? error)
    {
        promotedVersion = null;
        error = null;

        var state = Read();
        if (state is null || string.IsNullOrWhiteSpace(state.NextVersion))
            return false;

        var next = state.NextVersion.Trim();

        if (!string.IsNullOrWhiteSpace(state.EffectiveAt))
        {
            if (!TryParseEffectiveAt(state.EffectiveAt, out var effectiveAt))
            {
                error = $"current.json 的 effectiveAt「{state.EffectiveAt}」格式無法解析（建議如 \"2026-12-20\" 或 \"2026-12-20 03:00\"），暫不切換，維持 v{state.Version} 運行。";
                return false;
            }

            if (DateTimeOffset.Now < effectiveAt)
                return false; // 還沒到生效時間
        }

        // 已到期：若目標就是現行版本，清掉排程欄位即可
        if (string.Equals(next, state.Version, StringComparison.OrdinalIgnoreCase))
        {
            WriteAtomic(state with { NextVersion = null, EffectiveAt = null, UpdatedAt = DateTimeOffset.Now });
            return false;
        }

        // 防呆：確認新版主程式真的在磁碟上才翻指標，避免切到不存在的版本導致服務中斷
        var nextExe = ExePathIn(next);
        if (!File.Exists(nextExe))
        {
            error = $"排程版本 v{next} 已達生效時間，但找不到 {nextExe}，暫不切換，維持現行 v{state.Version} 繼續運行。";
            return false;
        }

        var promoted = new VersionState(next, state.Version, DateTimeOffset.Now, NextVersion: null, EffectiveAt: null);
        WriteAtomic(promoted);
        _log.LogInformation("排程版本到期：版本指標 v{Old} → v{New}", state.Version, next);
        promotedVersion = next;
        return true;
    }

    /// <summary>
    /// 原子翻轉指標：先寫 tmp，再用 File.Replace（同磁碟、kernel 層換檔）。
    /// 任何瞬間讀 current.json 的程式讀到的都是「完整舊版」或「完整新版」，不會讀到半截。
    /// </summary>
    public void SwitchTo(string newVersion)
    {
        var current = Read();
        var state = new VersionState(newVersion, current?.Version, DateTimeOffset.Now, NextVersion: null, EffectiveAt: null);
        WriteAtomic(state);
        _log.LogInformation("版本指標 → v{V}（previous v{P}）", newVersion, current?.Version ?? "-");
    }

    private void WriteAtomic(VersionState state)
    {
        lock (_writeLock)
        {
            var tmp = CurrentFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOpts));
            if (File.Exists(CurrentFile))
                File.Replace(tmp, CurrentFile, null);
            else
                File.Move(tmp, CurrentFile);
        }
    }
}
