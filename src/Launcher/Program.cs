using System.IO.Pipes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ServiceUpdateDemo.Launcher;

var rootDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

// 一律以 Launcher.exe 所在目錄為 ContentRoot，確保從任何工作目錄啟動或跑 Windows 服務都能讀到旁邊的 appsettings.json
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

// 1) 讀取並驗證 Launcher 設定（名稱非法時明確提示並結束，絕不靜默失敗）
var (launcherOpts, configError) = LauncherOptions.LoadAndValidate(builder.Configuration, rootDir);
if (configError is not null || launcherOpts is null)
{
    LauncherOptions.ReportFatal(configError ?? "Launcher 設定載入失敗", rootDir);
    return 1;
}

// 2) 同安裝目錄單實例鎖（精準攔截同一個目錄被重複啟動）
Mutex? instanceMutex = null;
try
{
    instanceMutex = TryAcquireInstanceMutex(launcherOpts.InstanceMutexName);
}
catch (Exception ex)
{
    LauncherOptions.ReportFatal($"無法建立單實例鎖：{ex.Message}", rootDir, launcherOpts.ServiceName);
    return 1;
}

if (instanceMutex is null)
{
    LauncherOptions.ReportFatal(
        $"本安裝目錄（{launcherOpts.RootDir}）已有 Launcher 在運行，禁止重複啟動。",
        rootDir, launcherOpts.ServiceName);
    return 1;
}

using (instanceMutex)
{
    // 3) 跨目錄 ServiceName 撞名檢查：控制管道已被佔用 → 代表另一個安裝目錄用了同一個 ServiceName
    using (var probe = new NamedPipeClientStream(".", launcherOpts.ControlPipeName, PipeDirection.Out))
    {
        try
        {
            probe.Connect(500);
            LauncherOptions.ReportFatal(
                $"控制管道 '{launcherOpts.ControlPipeName}' 已被另一個執行中的服務佔用。" +
                $"請檢查 {launcherOpts.RootDir}\\appsettings.json 的 Launcher:ServiceName，為這組服務設定不重複的名稱。",
                rootDir, launcherOpts.ServiceName);
            return 1;
        }
        catch (TimeoutException) { /* 沒有人接聽 = 無撞名，正常繼續 */ }
        catch (Exception) { /* 管道不存在等，正常繼續 */ }
    }

    // 註冊為 Windows 服務（SCM 註冊的是這個 Launcher.exe，之後換版永遠不用動 SCM）
    builder.Services.AddWindowsService(o => o.ServiceName = launcherOpts.ServiceName);

    // 停服務時留給子程序充足的優雅退出時間（搭配 install 的 sc timeout 60s）
    builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(50));

    builder.Services.AddSingleton(launcherOpts);
    builder.Services.AddSingleton<VersionStore>();
    builder.Services.AddSingleton(sp =>
        new ChildControlPipe(launcherOpts.ChildPipeName, sp.GetRequiredService<ILoggerFactory>().CreateLogger("ChildPipe")));
    builder.Services.AddSingleton(sp =>
        new UpdaterCommandPipe(launcherOpts.ControlPipeName, sp.GetRequiredService<ILoggerFactory>().CreateLogger("CtlPipe")));
    builder.Services.AddHostedService<ProcessRelauncher>();

    await builder.Build().RunAsync();
    return 0;
}

static Mutex? TryAcquireInstanceMutex(string baseName)
{
    // 優先使用 Global\（跨 Session 0 服務與桌面工作階段都有效）；受權限限制時退回 Local\
    try
    {
        var m = new Mutex(initiallyOwned: true, $@"Global\{baseName}", out bool createdNew);
        if (createdNew) return m;
        m.Dispose();
        return null;
    }
    catch (UnauthorizedAccessException)
    {
        var m = new Mutex(initiallyOwned: true, $@"Local\{baseName}", out bool createdNew);
        if (createdNew) return m;
        m.Dispose();
        return null;
    }
}
