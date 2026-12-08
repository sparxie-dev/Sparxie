using System.Diagnostics;
using Grpc.Core;
using Grpc.Net.Client;
using Sparxie.Contracts.Errors;
using Sparxie.Contracts.Rpc;
using Sparxie.Infrastructure.Rpc;

namespace Broker.Tests;

/// <summary>
/// 全链路集成：真实 Broker + 真实 SessionHost + 缺失的白名单游戏路径，
/// 验证 StartSession → Host 私有管道 → SessionHost Validation Failed → Broker 事件转发。
/// Hoyo native launch 失败路径由 HoyoAbi.Tests 单独覆盖，避免把上游扫描耗时耦合进管道测试。
/// </summary>
[Collection("SessionHostProcess")]
public sealed class HostPipelineIntegrationTests : IAsyncLifetime
{
    private Process? _brokerProcess;
    private readonly System.Text.StringBuilder _brokerOutput = new();
    private readonly object _outputLock = new();
    private readonly string _brokerPipe = $"sparxie-pipe-{Guid.NewGuid():N}";
    private readonly string _missingGamePath = Path.Combine(
        Path.GetTempPath(), "sparxie-missinggame", Guid.NewGuid().ToString("N"), "StarRail.exe");

    public Task InitializeAsync()
    {
        // SessionHost.exe 不在测试输出目录：显式指向其构建输出。
        Environment.SetEnvironmentVariable(
            Sparxie.Broker.Hosting.SessionLauncher.SessionHostExeEnv,
            LocateSessionHostExe());

        var brokerExe = LocateBrokerExe();
        var psi = new ProcessStartInfo
        {
            FileName = brokerExe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(brokerExe)!,
        };
        psi.Environment["SPARXIE_PIPE_NAME"] = _brokerPipe;
        _brokerProcess = Process.Start(psi);
        Assert.NotNull(_brokerProcess);
        // 异步排空标准输出/错误，避免管道缓冲区写满死锁，同时保留失败诊断上下文。
        _brokerProcess.OutputDataReceived += (_, e) => AppendBrokerOutput("OUT", e.Data);
        _brokerProcess.ErrorDataReceived += (_, e) => AppendBrokerOutput("ERR", e.Data);
        _brokerProcess.BeginOutputReadLine();
        _brokerProcess.BeginErrorReadLine();

        return Task.CompletedTask;
    }

    private void AppendBrokerOutput(string kind, string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (_outputLock)
        {
            _brokerOutput.Append('[').Append(kind).Append("] ").AppendLine(line);
        }
    }

    private string ReadBrokerOutput()
    {
        lock (_outputLock)
        {
            return _brokerOutput.ToString();
        }
    }

    public async Task DisposeAsync()
    {
        // 只清理由本测试直接启动的 Broker 进程树。不要按进程名全局查找 SessionHost，
        // 否则并行运行的其他测试程序集也可能有同名 Host，被误杀后形成跨测试竞态。
        if (_brokerProcess is { HasExited: false })
        {
            _brokerProcess.Kill(entireProcessTree: true);
            await _brokerProcess.WaitForExitAsync();
        }

        _brokerProcess?.Dispose();
    }

    [Fact]
    public async Task Hoyo不存在游戏失败路径事件流到达Failed()
    {
        var client = CreateBrokerClient();

        // 1) 先用 Ping 等 Broker 管道完全就绪，避免 StreamEvents 在冷启动期间连不上或与 StartSession 竞态。
        await WaitForBrokerReadyAsync(client, TimeSpan.FromSeconds(30));

        var events = new List<SessionEvent>();
        var failedEvent = new TaskCompletionSource<SessionEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        // 2) 同步发起 StreamEvents 并等待响应头，确保 Broker 已登记控制流后再发 StartSession，
        //    彻底消除“Host 快速失败时控制流尚未就绪导致 Broker 空闲退出”的竞态。
        using var eventCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var stream = client.StreamEvents(new StreamEventsRequest
        {
            ProtocolVersion = RpcContract.ProtocolVersion,
            RequestId = Guid.NewGuid().ToString("N"),
        }, cancellationToken: eventCts.Token);
        await stream.ResponseHeadersAsync.WaitAsync(TimeSpan.FromSeconds(10));

        var eventTask = Task.Run(async () =>
        {
            await foreach (var ev in stream.ResponseStream.ReadAllAsync(eventCts.Token))
            {
                lock (events)
                {
                    events.Add(ev);
                }

                if (ev.State == "Failed")
                {
                    failedEvent.TrySetResult(ev);
                }
            }
        });

        // 3) Broker 已就绪且控制流已建立，直接发 StartSession。
        var startResponse = await client.StartSessionAsync(new StartSessionRequest
        {
            ProtocolVersion = RpcContract.ProtocolVersion,
            RequestId = Guid.NewGuid().ToString("N"),
            Profile = new ProfileSnapshot
            {
                ProfileId = "p1",
                DisplayName = "不存在的星铁",
                Game = "starRail",
                // Broker 只校验白名单文件名；文件存在性由真实 SessionHost 校验，
                // 因此这里可以稳定覆盖 Broker → Host → Failed 的完整转发链路，
                // 而不进入耗时不确定的 native bootstrap 扫描。
                ExecutablePath = _missingGamePath,
                Hoyo = new HoyoSettings
                {
                    FpsUnlockEnabled = true,
                    TargetFps = 120,
                    BackgroundFps = 10,
                    ProcessPriority = "normal",
                    GenshinPreset30Fps = 60,
                    GenshinPreset60Fps = 1000,
                    GenshinTouchUiScalePercent = 400,
                },
            },
        }, cancellationToken: eventCts.Token);

        Assert.True(startResponse.Accepted, startResponse.Message);

        // 缺失 EXE 应在 SessionHost Validation 阶段确定性地产生 Failed；若事件流意外提前结束则立即感知而非空等 30 秒。
        var winner = await Task.WhenAny(failedEvent.Task, eventTask, Task.Delay(TimeSpan.FromSeconds(30)));

        List<SessionEvent> snapshot;
        lock (events)
        {
            snapshot = [.. events];
        }

        eventCts.Cancel();
        Exception? streamError = null;
        try
        {
            await eventTask;
        }
        catch (OperationCanceledException)
        {
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled)
        {
        }
        catch (Exception ex)
        {
            streamError = ex;
        }

        var states = string.Join(" → ", snapshot.Select(e => e.State));
        Assert.True(
            winner == failedEvent.Task,
            $"未收到 Failed（实际事件: {states}，streamError: {streamError?.Message}，brokerExited: {_brokerProcess?.HasExited}，brokerOutput: {ReadBrokerOutput()}）");

        var failed = await failedEvent.Task;
        Assert.Equal((int)StageCode.Validation, failed.Stage);
        Assert.Equal((int)ErrorCode.ExecutableNotFound, failed.ErrorCode);
        Assert.Contains(snapshot, e => e.State == "Failed");
        Assert.DoesNotContain(snapshot, e => e.State is "Starting" or "Running" or "Exited");
    }

    private async Task WaitForBrokerReadyAsync(SparxieBroker.SparxieBrokerClient client, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        Exception? lastError = null;
        while (!cts.IsCancellationRequested)
        {
            if (_brokerProcess!.HasExited)
            {
                Assert.Fail($"Broker 在就绪前已退出 (exitCode={_brokerProcess.ExitCode})：{ReadBrokerOutput()}");
            }
            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                attemptCts.CancelAfter(TimeSpan.FromSeconds(2));
                await client.PingAsync(new PingRequest
                {
                    ProtocolVersion = RpcContract.ProtocolVersion,
                    RequestId = Guid.NewGuid().ToString("N"),
                }, cancellationToken: attemptCts.Token);
                return;
            }
            catch (Exception ex) when (!cts.IsCancellationRequested)
            {
                lastError = ex;
                await Task.Delay(100, cts.Token);
            }
        }

        throw new TimeoutException($"Broker 在 {timeout} 内未就绪: {lastError?.Message}\n{ReadBrokerOutput()}");
    }

    private SparxieBroker.SparxieBrokerClient CreateBrokerClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = (_, ct) => new NamedPipesConnectionFactory(_brokerPipe).ConnectAsync(ct),
        };
        var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = handler,
        });
        return new SparxieBroker.SparxieBrokerClient(channel);
    }

    private static string TestConfiguration =>
        Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.Name
        ?? throw new InvalidOperationException("Test output does not have a configuration directory.");

    private static string LocateBrokerExe()
    {
        var root = LocateRepoRoot();
        var candidate = Path.Combine(root.FullName,
            "src", "Sparxie.Broker", "bin", TestConfiguration, "net10.0-windows", "Sparxie.Broker.exe");
        Assert.True(File.Exists(candidate), $"未找到 {candidate}");
        return candidate;
    }

    private static string LocateSessionHostExe()
    {
        var root = LocateRepoRoot();
        var candidate = Path.Combine(root.FullName,
            "src", "Sparxie.SessionHost", "bin", TestConfiguration, "net10.0-windows", "Sparxie.SessionHost.exe");
        Assert.True(File.Exists(candidate), $"未找到 {candidate}");
        return candidate;
    }

    private static DirectoryInfo LocateRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        var root = new DirectoryInfo(dir);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Sparxie.slnx")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        return root;
    }
}
