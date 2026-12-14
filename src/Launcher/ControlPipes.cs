using System.IO;
using System.IO.Pipes;
using Microsoft.Extensions.Logging;

namespace ServiceUpdateDemo.Launcher;

/// <summary>
/// Launcher → 子程序 的控制管道：只有單一指令 STOP（請子程序優雅退出）。
/// 管道採「斷線自動重建」：Send 失敗即標記損壞，迴圈重新開一個 server 等新子程序連進來。
/// </summary>
public sealed class ChildControlPipe
{
    public string PipeName { get; }

    private readonly ILogger _log;
    private StreamWriter? _writer;
    private TaskCompletionSource? _broken;

    public ChildControlPipe(string pipeName, ILogger log)
    {
        PipeName = pipeName;
        _log = log;
    }

    public void StartLoop(CancellationToken ct) => _ = Task.Run(() => LoopAsync(ct));

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.Out, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var broken = new TaskCompletionSource();
            _broken = broken;
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                _writer = new StreamWriter(pipe) { AutoFlush = true };
                _log.LogInformation("控制管道：子程序已連線");
                await broken.Task.WaitAsync(ct); // 等 Send 失敗或服務停止
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _log.LogWarning(ex, "控制管道異常"); }
            finally { _writer = null; }

            try { await Task.Delay(300).WaitAsync(ct); } // 讓舊 pipe 徹底關閉後再重開
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>對子程序發一行指令（未連線時安靜忽略，子程序端有重試/逾時兜底）。</summary>
    public void Send(string command)
    {
        var w = _writer;
        if (w is null) return;
        try
        {
            w.WriteLine(command);
        }
        catch (IOException) { MarkBroken(); }
        catch (ObjectDisposedException) { MarkBroken(); }
    }

    private void MarkBroken()
    {
        _writer = null;
        try { _broken?.TrySetResult(); } catch { /* ignore */ }
    }
}

/// <summary>
/// Updater → Launcher 的指令管道：行協定「RESTART &lt;version&gt;」（换版）或「RESTART &lt;空&gt;」。
/// </summary>
public sealed class UpdaterCommandPipe
{
    public string PipeName { get; }

    private readonly ILogger _log;
    public event Action<string>? LineReceived;

    public UpdaterCommandPipe(string pipeName, ILogger log)
    {
        PipeName = pipeName;
        _log = log;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(pipe);
                while (await reader.ReadLineAsync(ct) is { } line)
                {
                    _log.LogInformation("收到 Updater 指令：{Line}", line);
                    LineReceived?.Invoke(line);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (IOException) { /* Updater 提前斷線，等下一組連線 */ }
        }
    }
}
