using System.IO;
using System.IO.Pipes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ServiceUpdateDemo.MyService;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHostedService<Worker>();
using var host = builder.Build();
var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();

// Updater 翻指標前的自我檢查：只驗證起得來，不碰正式端口/資源
if (args.Contains("--selfcheck"))
{
    Console.WriteLine($"selfcheck ok v={Environment.GetEnvironmentVariable("DEMOSVC_VERSION")}");
    return 0;
}

// ★ 既有服務要接進來的「全部」就是這段：收 STOP 管道 + 優雅退出
_ = Task.Run(() => ListenStopPipeAsync(lifetime));

host.Run();
return 0;

static async Task ListenStopPipeAsync(IHostApplicationLifetime lifetime)
{
    var pipeName = Environment.GetEnvironmentVariable("DEMOSVC_PIPE") ?? "DemoSvc.child";
    while (!lifetime.ApplicationStopping.IsCancellationRequested)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In);
            await pipe.ConnectAsync(lifetime.ApplicationStopping);
            using var reader = new StreamReader(pipe);
            while (await reader.ReadLineAsync(lifetime.ApplicationStopping) is { } line)
            {
                if (line.Trim().Equals("STOP", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("收到 STOP，開始優雅退出");
                    lifetime.StopApplication(); // → 觸發 Worker.ExecuteAsync 的取消 → drain → 退出 code 0
                    return;
                }
            }
        }
        catch (OperationCanceledException) { break; }
        catch (Exception)
        {
            // Launcher 還沒起來或管道短暫損壞：重試
            await Task.Delay(500);
        }
    }
}
