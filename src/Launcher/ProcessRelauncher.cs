using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ServiceUpdateDemo.Launcher;

/// <summary>
/// Launcher 核心：讀 current.json → 拉起對應版本的子程序 →
///   · 子程序非零退出 → 指數退避重試；同版本 60 秒內連錯 3 次 → 自動回滾 PreviousVersion
///   · 收到 Updater 的 RESTART → 請子程序優雅退出，再以新版本重生
///   · 收到 SCM Stop → 轉發 STOP 給子程序，等它 drain 完才結束
/// </summary>
public sealed class ProcessRelauncher : BackgroundService
{
    /// <summary>保留退出碼：子程序要求自我重啟（不算崩潰，直接依 current.json 重生）。</summary>
    public const int ExitSelfRestart = 42;

    private readonly VersionStore _store;
    private readonly LauncherOptions _options;
    private readonly ChildControlPipe _childPipe;
    private readonly UpdaterCommandPipe _ctlPipe;
    private readonly ILogger<ProcessRelauncher> _log;

    private readonly ConcurrentDictionary<string, int> _rapidCrashes = new();
    private readonly TaskCompletionSource _stopSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _stopping;
    private volatile string? _restartTarget;
    private volatile string? _runningVersion;
    private string? _lastWatchError;
    private string? _lastLoggedSchedule;

    public ProcessRelauncher(VersionStore store, LauncherOptions options, ChildControlPipe childPipe,
        UpdaterCommandPipe ctlPipe, ILogger<ProcessRelauncher> log)
    {
        _store = store;
        _options = options;
        _childPipe = childPipe;
        _ctlPipe = ctlPipe;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _log.LogInformation(
            "Launcher 啟動：ServiceName={ServiceName}{Derived}，EntryExe={EntryExe}，AutoReload={AutoReload}，CtlPipe={CtlPipe}，ChildPipe={ChildPipe}",
            _options.ServiceName,
            _options.ServiceNameAutoDerived ? "（由資料夾自動推導）" : "",
            _options.EntryExe,
            _options.AutoReload,
            _options.ControlPipeName,
            _options.ChildPipeName);
        if (_options.EntryExeAutoAppended)
            _log.LogWarning("appsettings.json 的 Launcher:EntryExe 未含 .exe 副檔名，已自動補全為 {EntryExe}", _options.EntryExe);
        // SCM Stop → 先讓子程序優雅退出，本服務才結束
        ct.Register(() =>
        {
            _stopping = true;
            _stopSignal.TrySetResult();
            _childPipe.Send("STOP");
        });

        _ctlPipe.LineReceived += OnCtlLine;
        _childPipe.StartLoop(ct);
        _ = Task.Run(() => _ctlPipe.RunAsync(ct));
        if (_options.AutoReload)
            _ = Task.Run(() => WatchCurrentFileAsync(ct));
        else
            _log.LogInformation("AutoReload=false：運行期間不主動監看 current.json，僅於服務重啟或收到 RESTART 時套用新版本");

        while (!ct.IsCancellationRequested)
        {
            // 若啟動或重生當下已有排程版本到期，直接先翻指標再拉起新版
            if (_store.TryPromoteScheduled(out var dueVersion, out var dueError))
            {
                _lastWatchError = null;
                _restartTarget ??= dueVersion;
            }
            else if (dueError is not null && dueError != _lastWatchError)
            {
                _lastWatchError = dueError;
                _log.LogError("{Error}", dueError);
            }

            var version = _restartTarget ?? _store.Read()?.Version;
            _restartTarget = null;
            if (version is null)
            {
                _log.LogError("current.json 不存在或讀取失敗，10 秒後重試");
                await Task.Delay(10_000);
                continue;
            }

            var exe = _store.ExePathIn(version);
            if (!File.Exists(exe))
            {
                var verDir = _store.VersionDir(version);
                if (Directory.Exists(verDir))
                {
                    var foundExes = Directory.GetFiles(verDir, "*.exe").Select(Path.GetFileName).ToArray();
                    var hint = foundExes.Length > 0
                        ? $"該目錄內找到的 exe：{string.Join(", ", foundExes)}（請檢查 appsettings.json 的 Launcher:EntryExe 是否正確）"
                        : "該目錄內沒有任何 .exe 檔";
                    _log.LogError("版本 {V} 找不到 {Exe}；{Hint}，10 秒後重試", version, exe, hint);
                }
                else
                {
                    _log.LogError("版本目錄不存在：{VerDir}（請確認 current.json 的 version 或將該版本放進 versions\\），10 秒後重試", verDir);
                }
                if (!await DelayOrNull(TimeSpan.FromSeconds(10), ct)) break;
                continue;
            }

            var startedAt = DateTimeOffset.UtcNow;
            _runningVersion = version;
            int exitCode;
            try
            {
                exitCode = await RunChildAsync(exe, version);
            }
            finally
            {
                _runningVersion = null;
            }

            if (_stopping || ct.IsCancellationRequested) break;

            if (exitCode == ExitSelfRestart)
            {
                _log.LogInformation("子程序要求自我重啟(42)：依 current.json 重生");
                continue;
            }

            var ranSeconds = (DateTimeOffset.UtcNow - startedAt).TotalSeconds;
            if (exitCode != 0 && ranSeconds < 60)
            {
                var count = _rapidCrashes.AddOrUpdate(version, 1, (_, c) => c + 1);
                _log.LogWarning("版本 {V} 異常退出 code={Code}（同版本連錯第 {N} 次）", version, exitCode, count);

                var prev = _store.Read()?.PreviousVersion;
                if (count >= 3 && prev is not null && prev != version
                    && Directory.Exists(_store.VersionDir(prev)))
                {
                    _log.LogWarning("連續 3 次失敗 → 自動回滾到 v{P}", prev);
                    _store.SwitchTo(prev);
                    _rapidCrashes.TryRemove(version, out _);
                }

                if (!await DelayOrNull(TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, count))), ct)) break;
            }
            else
            {
                _rapidCrashes.TryRemove(version, out _);
                if (!await DelayOrNull(TimeSpan.FromSeconds(1), ct)) break; // 最小重生間隔，防快速跳動
            }
        }

        _ctlPipe.LineReceived -= OnCtlLine;
    }

    private void OnCtlLine(string line)
    {
        var parts = line.Split(' ', 2, StringSplitOptions.TrimEntries);
        if (parts is ["RESTART", var v] && !string.IsNullOrWhiteSpace(v))
        {
            _restartTarget = v;
            _childPipe.Send("STOP"); // 讓子程序優雅退出(code 0)，主迴圈再以新版本重生
        }
        else
        {
            _log.LogWarning("不認識的控制指令：{Line}", line);
        }
    }

    /// <summary>
    /// 透過 FileSystemWatcher 事件驅動監看 current.json（平常 0 輪詢、0 I/O）：
    ///   1) current.json 發生異動 → 300ms 防抖後檢查版本變更或新預約排程
    ///   2) 有未來預約 effectiveAt → 精準休眠至生效時間（每分鐘最多對一次系統時間防休眠/NTP 漂移，期間不讀檔）
    /// </summary>
    private async Task WatchCurrentFileAsync(CancellationToken ct)
    {
        using var signal = new SemaphoreSlim(0, 1);
        void Notify()
        {
            if (signal.CurrentCount == 0)
            {
                try { signal.Release(); }
                catch (SemaphoreFullException) { /* 已有待處理訊號 */ }
                catch (ObjectDisposedException) { /* 服務停止中 */ }
            }
        }

        void OnFsEvent(object _, FileSystemEventArgs e)
        {
            if (string.Equals(e.Name, "current.json", StringComparison.OrdinalIgnoreCase))
                Notify();
        }

        void OnRenamed(object _, RenamedEventArgs e)
        {
            if (string.Equals(e.Name, "current.json", StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.OldName, "current.json", StringComparison.OrdinalIgnoreCase))
                Notify();
        }

        using var fsw = new FileSystemWatcher(_store.Root)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
        };
        fsw.Changed += OnFsEvent;
        fsw.Created += OnFsEvent;
        fsw.Renamed += OnRenamed;
        fsw.Error += (_, _) => Notify();
        fsw.EnableRaisingEvents = true;

        DateTimeOffset? scheduledWakeAt = null;
        bool needRead = true; // 啟動時讀一次，偵測是否已有既有排程

        try
        {
            while (!ct.IsCancellationRequested && !_stopping)
            {
                if (needRead)
                {
                    // 等主迴圈拉起子程序（剛啟動時可能還沒設 _runningVersion）
                    if (_runningVersion is null)
                    {
                        await Task.Delay(300, ct);
                        continue;
                    }

                    needRead = false;
                    scheduledWakeAt = EvaluateCurrentFile();
                }

                // 計算下一次喚醒時間：沒排程就無限等待（0 輪詢）；有排程則最多每 1 分鐘對一次系統時間
                TimeSpan waitTimeout;
                if (scheduledWakeAt is { } wakeAt)
                {
                    var remaining = wakeAt - DateTimeOffset.Now;
                    if (remaining <= TimeSpan.Zero)
                    {
                        needRead = true;
                        continue;
                    }
                    waitTimeout = remaining > TimeSpan.FromMinutes(1)
                        ? TimeSpan.FromMinutes(1)
                        : remaining + TimeSpan.FromMilliseconds(150);
                }
                else
                {
                    waitTimeout = Timeout.InfiniteTimeSpan;
                }

                bool triggeredByFs = await signal.WaitAsync(waitTimeout, ct);
                if (triggeredByFs)
                {
                    // 防抖 300ms：合併記事本存檔或 File.Replace 的連續事件，並避開短暫寫入鎖檔
                    await Task.Delay(300, ct);
                    while (signal.CurrentCount > 0) signal.Wait(0);
                    needRead = true;
                }
                else if (scheduledWakeAt is { } target && DateTimeOffset.Now >= target)
                {
                    // 到達預約時間 → 真正讀檔並執行升級
                    needRead = true;
                }
                // 否則只是 1 分鐘對時檢查且尚未到期 → 不讀檔、繼續睡
            }
        }
        catch (OperationCanceledException) { /* 服務停止，正常結束監看 */ }
    }

    /// <summary>
    /// 評估 current.json：到期升級、手動改版熱切換、或回傳下一次預約生效時間。
    /// </summary>
    private DateTimeOffset? EvaluateCurrentFile()
    {
        var running = _runningVersion;
        if (running is null || _restartTarget is not null) return null;

        if (_store.TryPromoteScheduled(out var promoted, out var scheduleErr))
        {
            _lastWatchError = null;
            _lastLoggedSchedule = null;
            if (promoted is not null && !string.Equals(promoted, running, StringComparison.OrdinalIgnoreCase))
            {
                _log.LogInformation("排程版本 v{New} 已達生效時間，通知現行 v{Cur} 優雅退出並熱切換", promoted, running);
                _restartTarget = promoted;
                _childPipe.Send("STOP");
            }
            return null;
        }

        if (scheduleErr is not null)
        {
            if (scheduleErr != _lastWatchError)
            {
                _lastWatchError = scheduleErr;
                _log.LogError("{Error}", scheduleErr);
            }
            return null;
        }

        var state = _store.Read();
        if (state is null || string.IsNullOrWhiteSpace(state.Version)) return null;

        var desired = state.Version.Trim();
        if (!string.Equals(desired, running, StringComparison.OrdinalIgnoreCase))
        {
            var desiredExe = _store.ExePathIn(desired);
            if (!File.Exists(desiredExe))
            {
                var err = $"偵測到 current.json 改為 v{desired}，但找不到 {desiredExe}，暫不切換，維持現行 v{running} 繼續運行。";
                if (err != _lastWatchError)
                {
                    _lastWatchError = err;
                    _log.LogError("{Error}", err);
                }
                return null;
            }

            _lastWatchError = null;
            _log.LogInformation("偵測到 current.json 變更：v{Cur} → v{New}，觸發熱切換", running, desired);
            _restartTarget = desired;
            _childPipe.Send("STOP");
            return null;
        }

        _lastWatchError = null;

        // 若有未來預約排程，記錄一次日誌並回傳精準喚醒時間
        if (!string.IsNullOrWhiteSpace(state.NextVersion)
            && VersionStore.TryParseEffectiveAt(state.EffectiveAt, out var effectiveAt)
            && effectiveAt > DateTimeOffset.Now)
        {
            var key = $"{state.NextVersion.Trim()}@{effectiveAt:O}";
            if (key != _lastLoggedSchedule)
            {
                _lastLoggedSchedule = key;
                _log.LogInformation("已偵測到預約排程：v{Next} 將於 {At:yyyy-MM-dd HH:mm:ss zzz} 自動生效", state.NextVersion.Trim(), effectiveAt);
            }
            return effectiveAt;
        }

        _lastLoggedSchedule = null;
        return null;
    }

    private async Task<int> RunChildAsync(string exe, string version)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
        };
        psi.Environment["DEMOSVC_PIPE"] = _childPipe.PipeName;
        psi.Environment["DEMOSVC_VERSION"] = version;
        psi.Environment["DEMOSVC_ROOT"] = _store.Root; // 安裝根目錄：配置/日誌/資料都該錨定這裡

        using var p = Process.Start(psi)!;
        _log.LogInformation("子程序啟動：v{V} pid={Pid}", version, p.Id);

        // 正常情況無限等待（長駐服務可能跑幾個月才停）；
        // 只有收到「服務停止」請求後，才開始算 45 秒 drain 期限，逾時硬殺兜底。
        var exited = p.WaitForExitAsync();
        if (await Task.WhenAny(exited, _stopSignal.Task) == _stopSignal.Task)
        {
            var drain = Task.Delay(TimeSpan.FromSeconds(45));
            if (await Task.WhenAny(exited, drain) == drain)
            {
                _log.LogWarning("子程序 45 秒未退出，強制終止");
                try { p.Kill(entireProcessTree: true); await p.WaitForExitAsync(); } catch { /* ignore */ }
            }
        }

        var code = 0;
        try { code = p.ExitCode; } catch { /* ignore */ }
        _log.LogInformation("子程序結束：v{V} code={Code}", version, code);
        return code;
    }

    /// <summary>可中斷的 Delay；ct 取消時回傳 false（呼叫端據此跳出主迴圈）。</summary>
    private static async Task<bool> DelayOrNull(TimeSpan d, CancellationToken ct)
    {
        try { await Task.Delay(d).WaitAsync(ct); return true; }
        catch (OperationCanceledException) { return false; }
    }
}
