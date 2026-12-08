using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace Sparxie.Desktop.Services;

/// <summary>
/// 桌面端单实例：重复启动时通知已有实例显示并激活窗口（必要时转发 sparxie:// 链接），自己随即退出。
/// 互斥体名固定、不含路径和版本（与 Starward 一致）：同一用户会话里只允许一个实例；
/// 管道限定 CurrentUserOnly + SessionId，防止跨用户向运行中实例注入激活消息。
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const int MaxPayloadBytes = 4096;
    private const int ConnectTimeoutMs = 2000;

    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly Action<string?> _onActivate;
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    private SingleInstance(Mutex mutex, string pipeName, NamedPipeServerStream initialServer, Action<string?> onActivate)
    {
        _mutex = mutex;
        _pipeName = pipeName;
        _onActivate = onActivate;
        var token = _cts.Token;
        _ = Task.Run(() => ListenLoopAsync(initialServer, token));
    }

    /// <summary>
    /// 尝试成为主实例。成功返回对象；已有实例时唤醒它（并转发可选的协议 URI）后返回 null。
    /// <paramref name="onActivate"/> 在线程池线程上回调，需自行切回 UI 线程。
    /// </summary>
    public static SingleInstance? TryAcquire(
        Action<string?> onActivate,
        string? activationUri = null,
        string instanceName = "Sparxie")
    {
        var mutex = new Mutex(true, $@"Local\{instanceName}.Instance", out var created);
        var pipeName = $"{instanceName}.Activate.{Process.GetCurrentProcess().SessionId}";
        if (!created)
        {
            try
            {
                AllowSetForegroundWindow(-1); // ASFW_ANY：让已有实例有权把窗口提到前台
                SendActivation(pipeName, activationUri);
            }
            catch (Exception ex)
            {
                DesktopLog.Write("通知已有实例激活失败", ex);
            }
            finally
            {
                mutex.Dispose();
            }

            return null;
        }

        // 返回前同步建好首个服务端管道，消除第二个实例紧随其后连接时的空窗期。
        NamedPipeServerStream initialServer;
        try
        {
            initialServer = CreatePipeServer(pipeName);
        }
        catch
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
            throw;
        }

        return new SingleInstance(mutex, pipeName, initialServer, onActivate);
    }

    /// <summary>退出开始时就释放，避免收尾较慢期间新启动被误判为重复实例。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 非获取线程释放时直接关闭句柄，仍能释放内核互斥体。
        }

        _mutex.Dispose();
    }

    private static NamedPipeServerStream CreatePipeServer(string pipeName) => new(
        pipeName,
        PipeDirection.In,
        NamedPipeServerStream.MaxAllowedServerInstances,
        PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static void SendActivation(string pipeName, string? activationUri)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
        client.Connect(ConnectTimeoutMs);
        if (!string.IsNullOrEmpty(activationUri))
        {
            var bytes = Encoding.UTF8.GetBytes(activationUri);
            if (bytes.Length <= MaxPayloadBytes)
            {
                client.Write(bytes);
            }
        }

        client.Flush();
    }

    private async Task ListenLoopAsync(NamedPipeServerStream? pendingServer, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await using var server = pendingServer ?? CreatePipeServer(_pipeName);
                    pendingServer = null;

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    var payload = await ReadPayloadAsync(server, ct).ConfigureAwait(false);
                    try
                    {
                        _onActivate(payload);
                    }
                    catch (Exception ex)
                    {
                        DesktopLog.Write("处理单实例激活回调失败", ex);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    DesktopLog.Write("单实例管道监听异常", ex);
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (pendingServer is not null)
            {
                await pendingServer.DisposeAsync().ConfigureAwait(false);
            }

            _cts.Dispose();
        }
    }

    private static async Task<string?> ReadPayloadAsync(Stream stream, CancellationToken ct)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(ConnectTimeoutMs);
        var readToken = readCts.Token;

        var buffer = new byte[MaxPayloadBytes];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), readToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        if (total == 0)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(buffer, 0, total);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
