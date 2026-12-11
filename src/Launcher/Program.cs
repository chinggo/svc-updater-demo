using System.IO.Pipes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ServiceUpdateDemo.Launcher;

// 單實例護欄：控制管道已被佔用 → 代表已有一個 Launcher 在跑（避免雙重生）
using (var probe = new NamedPipeClientStream(".", UpdaterCommandPipe.PipeName, PipeDirection.Out))
{
    try
    {
        probe.Connect(500);
        Console.Error.WriteLine("已有 Launcher 在運行，本實例結束");
        return 1;
    }
    catch (TimeoutException) { /* 沒有人接聽 = 我們是第一個，正常 */ }
    catch (Exception) { /* 其他 pipe 錯誤（不存在等），正常繼續 */ }
}

var builder = Host.CreateApplicationBuilder(args);

// 註冊為 Windows 服務（SCM 註冊的是這個 Launcher.exe，之後換版永遠不用動 SCM）
builder.Services.AddWindowsService(o => o.ServiceName = "DemoSvc");

// 停服務時留給子程序充足的優雅退出時間（搭配 install-service.ps1 的 sc timeout 60s）
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(50));

builder.Services.AddSingleton<VersionStore>();
builder.Services.AddSingleton(sp =>
    new ChildControlPipe(sp.GetRequiredService<ILoggerFactory>().CreateLogger("ChildPipe")));
builder.Services.AddSingleton(sp =>
    new UpdaterCommandPipe(sp.GetRequiredService<ILoggerFactory>().CreateLogger("CtlPipe")));
builder.Services.AddHostedService<ProcessRelauncher>();

await builder.Build().RunAsync();
return 0;
