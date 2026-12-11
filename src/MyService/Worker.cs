using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ServiceUpdateDemo.MyService;

/// <summary>業務 worker 佔位：換成你們真正的業務（監聽/輪詢/消費佇列）。</summary>
public sealed class Worker(ILogger<Worker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var version = Environment.GetEnvironmentVariable("DEMOSVC_VERSION") ?? "?";
        log.LogInformation("業務服務啟動 v{Version} pid={Pid}", version, Environment.ProcessId);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                // 這裡放真正的業務；有 in-flight 工作時，取消只是「停止接新工作」的信號，
                // 手上有未完成的請求/訊息要在此完成或用 CancellationTokenSource 設定 grace 期限。
                log.LogDebug("v{Version} tick", version);
            }
        }
        catch (OperationCanceledException)
        {
            log.LogInformation("v{Version} 優雅 drain 完成，退出", version);
        }
    }
}
