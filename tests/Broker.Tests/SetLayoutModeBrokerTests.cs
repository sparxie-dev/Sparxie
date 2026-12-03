using System.Threading.Channels;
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

/// <summary>Broker SetLayoutMode 校验与转发到 SessionHost 命令流的集成测试。</summary>
public sealed class SetLayoutModeBrokerTests : IAsyncLifetime
{
    private WebApplication? _brokerApp;
    private SessionRegistry _registry = null!;
    private readonly string _brokerPipe = $"sparxie-layout-broker-{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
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
        if (_brokerApp is not null)
        {
            await _brokerApp.StopAsync();
            await _brokerApp.DisposeAsync();
        }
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

    [Fact]
    public async Task 空RequestId和非法Mode和不存在会话均被拒绝()
    {
        var client = CreateBrokerClient();

        var emptyReq = await client.SetLayoutModeAsync(new SetLayoutModeRequest
        {
            RequestId = "",
            SessionId = "s1",
            Mode = (int)LayoutMode.Pc,
        });
        Assert.False(emptyReq.Applied);
        Assert.Equal((int)ErrorCode.InvalidArgument, emptyReq.ErrorCode);

        var badMode = await client.SetLayoutModeAsync(new SetLayoutModeRequest
        {
            RequestId = "r1",
            SessionId = "s1",
            Mode = 9,
        });
        Assert.False(badMode.Applied);
        Assert.Equal((int)ErrorCode.InvalidArgument, badMode.ErrorCode);

        var missing = await client.SetLayoutModeAsync(new SetLayoutModeRequest
        {
            RequestId = "r2",
            SessionId = "missing-session",
            Mode = (int)LayoutMode.Pc,
        });
        Assert.False(missing.Applied);
        Assert.Equal((int)ErrorCode.SessionNotFound, missing.ErrorCode);
    }

    [Fact]
    public async Task 非绝区零会话拒绝热切换布局模式()
    {
        var session = new HostSession("s-genshin", "unused-pipe", GameIds.Genshin, _ => { });
        _registry.TryAdd(session);
        try
        {
            var client = CreateBrokerClient();
            var response = await client.SetLayoutModeAsync(new SetLayoutModeRequest
            {
                RequestId = "r-genshin",
                SessionId = session.SessionId,
                Mode = (int)LayoutMode.Pc,
            });

            Assert.False(response.Applied);
            Assert.Equal((int)ErrorCode.InvalidArgument, response.ErrorCode);
        }
        finally
        {
            _registry.Remove(session.SessionId);
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task 绝区零活动会话收到set_layout_mode命令()
    {
        var hostPipe = $"sparxie-layout-host-{Guid.NewGuid():N}";
        var received = Channel.CreateUnbounded<HostCommand>();

        var hostBuilder = WebApplication.CreateBuilder();
        hostBuilder.WebHost.ConfigureKestrel(options =>
            options.ListenNamedPipe(hostPipe, listen => listen.Protocols = HttpProtocols.Http2));
        hostBuilder.Services.AddGrpc();
        hostBuilder.Services.AddSingleton(received);
        hostBuilder.Logging.ClearProviders();

        await using var hostApp = hostBuilder.Build();
        hostApp.MapGrpcService<RecordingHostService>();
        await hostApp.StartAsync();

        var session = new HostSession("s-zzz", hostPipe, GameIds.ZenlessZoneZero, _ => { });
        _registry.TryAdd(session);
        try
        {
            await session.ConnectAsync(CancellationToken.None);

            var client = CreateBrokerClient();
            foreach (var mode in new[] { LayoutMode.Pc, LayoutMode.Touch, LayoutMode.Toggle })
            {
                var response = await client.SetLayoutModeAsync(new SetLayoutModeRequest
                {
                    RequestId = Guid.NewGuid().ToString("N"),
                    SessionId = session.SessionId,
                    Mode = (int)mode,
                });

                Assert.True(response.Applied, response.Message);
                var cmd = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("set_layout_mode", cmd.Command);
                Assert.Equal((int)mode, cmd.LayoutMode);
            }
        }
        finally
        {
            _registry.Remove(session.SessionId);
            await session.DisposeAsync();
            await hostApp.StopAsync();
        }
    }

    private sealed class RecordingHostService(Channel<HostCommand> received) : SparxieHost.SparxieHostBase
    {
        public override async Task Connect(
            IAsyncStreamReader<HostCommand> requestStream,
            IServerStreamWriter<HostEvent> responseStream,
            ServerCallContext context)
        {
            await foreach (var command in requestStream.ReadAllAsync(context.CancellationToken))
            {
                await received.Writer.WriteAsync(command, context.CancellationToken);
            }
        }
    }
}
