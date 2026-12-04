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

/// <summary>Broker CancelSession 校验与转发到 SessionHost 的集成测试（用于放弃一直等不到结果的 Steam 启动）。</summary>
public sealed class CancelSessionBrokerTests : IAsyncLifetime
{
    private WebApplication? _brokerApp;
    private SessionRegistry _registry = null!;
    private readonly string _brokerPipe = $"sparxie-cancel-broker-{Guid.NewGuid():N}";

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
    public async Task 空RequestId和不存在会话均被拒绝()
    {
        var client = CreateBrokerClient();

        var emptyReq = await client.CancelSessionAsync(new CancelSessionRequest { RequestId = "", SessionId = "s1" });
        Assert.False(emptyReq.Applied);
        Assert.Equal((int)ErrorCode.InvalidArgument, emptyReq.ErrorCode);

        var missing = await client.CancelSessionAsync(new CancelSessionRequest { RequestId = "r1", SessionId = "missing-session" });
        Assert.False(missing.Applied);
        Assert.Equal((int)ErrorCode.SessionNotFound, missing.ErrorCode);
    }

    [Fact]
    public async Task 活动会话收到cancel_launch命令()
    {
        var hostPipe = $"sparxie-cancel-host-{Guid.NewGuid():N}";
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

        var session = new HostSession("s-zzz-steam", hostPipe, GameIds.ZenlessZoneZero, _ => { });
        _registry.TryAdd(session);
        try
        {
            await session.ConnectAsync(CancellationToken.None);

            var response = await CreateBrokerClient().CancelSessionAsync(new CancelSessionRequest
            {
                RequestId = Guid.NewGuid().ToString("N"),
                SessionId = session.SessionId,
            });

            Assert.True(response.Applied, response.Message);
            var command = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("cancel_launch", command.Command);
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
