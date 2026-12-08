using System.Diagnostics;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sparxie.Broker.Hosting;
using Sparxie.Broker.Services;
using Sparxie.Broker.Sessions;
using Sparxie.Contracts.Errors;
using Sparxie.Contracts.Models;
using Sparxie.Contracts.Rpc;
using Sparxie.Infrastructure.Rpc;

namespace Broker.Tests;

/// <summary>
/// Broker 对 SessionHost 在 Running 前/后崩溃或提前退出的收尾边界：
/// 必须发布 HostCrashed* 事件、释放 SessionRegistry 中的游戏互斥槽位，不得无限等待或卡死后续启动。
/// </summary>
[Collection("SessionHostProcess")]
public sealed class HostCrashEdgeCaseTests : IAsyncLifetime
{
    private WebApplication? _brokerApp;
    private SessionRegistry _registry = null!;
    private readonly string _brokerPipe = $"sparxie-crash-broker-{Guid.NewGuid():N}";
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "sparxie-host-crash-" + Guid.NewGuid().ToString("N"));
    private string? _originalHostExe;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _originalHostExe = Environment.GetEnvironmentVariable(SessionLauncher.SessionHostExeEnv);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options =>
            options.ListenNamedPipe(_brokerPipe, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton<SessionRegistry>();
        builder.Services.AddSingleton(new BrokerLifecycleOptions { Enabled = false });
        builder.Logging.ClearProviders();

        _brokerApp = builder.Build();
        _registry = _brokerApp.Services.GetRequiredService<SessionRegistry>();
        _brokerApp.MapGrpcService<BrokerService>();
        await _brokerApp.StartAsync();
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable(SessionLauncher.SessionHostExeEnv, _originalHostExe);
        if (_brokerApp is not null)
        {
            await _brokerApp.StopAsync();
            await _brokerApp.DisposeAsync();
        }

        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private SparxieBroker.SparxieBrokerClient CreateBrokerClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = (_, ct) => new NamedPipesConnectionFactory(_brokerPipe).ConnectAsync(ct),
        };
        var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler });
        return new SparxieBroker.SparxieBrokerClient(channel);
    }

    private static ProfileSnapshot StarRailProfile() => new()
    {
        ProfileId = "p-crash",
        DisplayName = "星铁崩溃边界",
        Game = GameIds.StarRail,
        ExecutablePath = @"D:\Games\StarRail.exe",
        Hoyo = new HoyoSettings
        {
            TargetFps = 120,
            BackgroundFps = 10,
            ProcessPriority = "normal",
            GenshinPreset30Fps = 60,
            GenshinPreset60Fps = 1000,
            GenshinTouchUiScalePercent = 400,
        },
    };

    [Fact]
    public async Task SessionHost建连前即退出时立刻发布HostCrashedBeforeRunning并释放游戏互斥槽位()
    {
        // where.exe 无参数运行会立即以非零退出码退出，模拟 SessionHost 建连前崩溃
        var fakeHost = Path.Combine(_tempDir, "CrashHost.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), fakeHost);
        Environment.SetEnvironmentVariable(SessionLauncher.SessionHostExeEnv, fakeHost);

        var client = CreateBrokerClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var stream = client.StreamEvents(new StreamEventsRequest
        {
            ProtocolVersion = RpcContract.ProtocolVersion,
            RequestId = Guid.NewGuid().ToString("N"),
        }, cancellationToken: cts.Token);
        await stream.ResponseHeadersAsync.WaitAsync(TimeSpan.FromSeconds(5));

        var crashes = System.Threading.Channels.Channel.CreateUnbounded<SessionEvent>();
        var readTask = Task.Run(async () =>
        {
            await foreach (var ev in stream.ResponseStream.ReadAllAsync(cts.Token))
            {
                if (ev.State == "HostCrashedBeforeRunning")
                {
                    crashes.Writer.TryWrite(ev);
                }
            }
        });

        var sw = Stopwatch.StartNew();
        var first = await client.StartSessionAsync(new StartSessionRequest
        {
            ProtocolVersion = RpcContract.ProtocolVersion,
            RequestId = Guid.NewGuid().ToString("N"),
            Profile = StarRailProfile(),
        });
        Assert.True(first.Accepted, first.Message);

        var evCrash = await crashes.Reader.ReadAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        sw.Stop();

        Assert.Equal(first.SessionId, evCrash.SessionId);
        Assert.Equal((int)StageCode.HostFault, evCrash.Stage);
        Assert.Equal((int)ErrorCode.HostCrashedBeforeRunning, evCrash.ErrorCode);
        Assert.False(_registry.HasActiveSessions);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Host 提前退出后应立即感知，实际耗时 {sw.Elapsed}");

        // 槽位已清理：同款游戏再次启动不会被永久 MutexConflict 锁死
        var second = await client.StartSessionAsync(new StartSessionRequest
        {
            ProtocolVersion = RpcContract.ProtocolVersion,
            RequestId = Guid.NewGuid().ToString("N"),
            Profile = StarRailProfile(),
        });
        Assert.True(second.Accepted, $"旧会话收尾后应允许重启，实际拒绝: {second.Message}");

        var secondCrash = await crashes.Reader.ReadAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(second.SessionId, secondCrash.SessionId);
        Assert.False(_registry.HasActiveSessions);

        cts.Cancel();
        try { await readTask; } catch (Exception ex) when (ex is OperationCanceledException or RpcException) { }
    }

    [Theory]
    [InlineData("Starting", true, "HostCrashedBeforeRunning", ErrorCode.HostCrashedBeforeRunning)]
    [InlineData("Starting", false, "HostCrashedBeforeRunning", ErrorCode.HostCrashedBeforeRunning)]
    [InlineData("Running", true, "HostCrashedAfterRunning", ErrorCode.HostCrashedAfterRunning)]
    [InlineData("Running", false, "HostCrashedAfterRunning", ErrorCode.HostCrashedAfterRunning)]
    public async Task Host流未达终态即中断或关闭时按最后状态发布HostCrashed(
        string lastEmittedState, bool throwFault, string expectedCrashState, ErrorCode expectedError)
    {
        var hostPipe = $"sparxie-crash-host-{Guid.NewGuid():N}";
        await using var hostApp = await StartFakeHostAsync(hostPipe, new FakeHostBehavior(lastEmittedState, throwFault));

        var received = new List<HostEvent>();
        var crashEvent = new TaskCompletionSource<HostEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new HostSession("s-edge", hostPipe, GameIds.StarRail, ev =>
        {
            lock (received) { received.Add(ev); }
            if (ev.State == expectedCrashState)
            {
                crashEvent.TrySetResult(ev);
            }
        });

        await session.ConnectAsync(CancellationToken.None);
        var crash = await crashEvent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal((int)StageCode.HostFault, crash.Stage);
        Assert.Equal((int)expectedError, crash.ErrorCode);
        await hostApp.StopAsync();
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Exited")]
    public async Task Host正常发送终态事件后关闭流_不误报HostCrashed(string terminalState)
    {
        var hostPipe = $"sparxie-term-host-{Guid.NewGuid():N}";
        await using var hostApp = await StartFakeHostAsync(hostPipe, new FakeHostBehavior(terminalState, ThrowFault: false));

        var received = new List<HostEvent>();
        var done = new TaskCompletionSource<HostEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new HostSession("s-term", hostPipe, GameIds.StarRail, ev =>
        {
            lock (received) { received.Add(ev); }
            if (ev.State == terminalState)
            {
                done.TrySetResult(ev);
            }
        });

        await session.ConnectAsync(CancellationToken.None);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await hostApp.StopAsync();

        // 停服并释放后确认不会误发 HostCrashed*
        await session.DisposeAsync();
        lock (received)
        {
            Assert.DoesNotContain(received, ev => ev.State.StartsWith("HostCrashed", StringComparison.Ordinal));
        }
    }

    private static async Task<WebApplication> StartFakeHostAsync(string pipeName, FakeHostBehavior behavior)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options =>
            options.ListenNamedPipe(pipeName, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(behavior);
        builder.Logging.ClearProviders();

        var app = builder.Build();
        app.MapGrpcService<ScriptedHostService>();
        await app.StartAsync();
        return app;
    }

    private sealed record FakeHostBehavior(string EmitState, bool ThrowFault);

    private sealed class ScriptedHostService(FakeHostBehavior behavior) : SparxieHost.SparxieHostBase
    {
        public override async Task Connect(
            IAsyncStreamReader<HostCommand> requestStream,
            IServerStreamWriter<HostEvent> responseStream,
            ServerCallContext context)
        {
            await responseStream.WriteAsync(new HostEvent
            {
                SessionId = "s-edge",
                State = behavior.EmitState,
                Stage = (int)StageCode.CreateProcess,
                ErrorCode = (int)ErrorCode.None,
            });

            if (behavior.ThrowFault)
            {
                throw new RpcException(new Status(StatusCode.Internal, "simulated host crash"));
            }
        }
    }
}
