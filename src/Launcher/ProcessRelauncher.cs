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
    private readonly ChildControlPipe _childPipe;
    private readonly UpdaterCommandPipe _ctlPipe;
    private readonly ILogger<ProcessRelauncher> _log;

    private readonly ConcurrentDictionary<string, int> _rapidCrashes = new();
    private readonly TaskCompletionSource _stopSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _stopping;
    private volatile string? _restartTarget;

    public ProcessRelauncher(VersionStore store, ChildControlPipe childPipe,
        UpdaterCommandPipe ctlPipe, ILogger<ProcessRelauncher> log)
    {
        _store = store;
        _childPipe = childPipe;
        _ctlPipe = ctlPipe;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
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

        while (!ct.IsCancellationRequested)
        {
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
                _log.LogError("版本 {V} 找不到 {Exe}，10 秒後重試", version, exe);
                if (!await DelayOrNull(TimeSpan.FromSeconds(10), ct)) break;
                continue;
            }

            var startedAt = DateTimeOffset.UtcNow;
            var exitCode = await RunChildAsync(exe, version);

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

    private async Task<int> RunChildAsync(string exe, string version)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
        };
        psi.Environment["DEMOSVC_PIPE"] = ChildControlPipe.PipeName;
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
