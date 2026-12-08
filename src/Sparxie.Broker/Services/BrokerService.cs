using System.Reflection;
using Grpc.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sparxie.Broker.Hosting;
using Sparxie.Broker.Sessions;
using Sparxie.Broker.Validation;
using Sparxie.Contracts.Errors;
using Sparxie.Contracts.Models;
using Sparxie.Contracts.Rpc;
using Sparxie.Infrastructure.Plugins;

namespace Sparxie.Broker.Services;

/// <summary>
/// UI/Launcher 只连接 Broker。本服务负责协议/请求校验、会话注册，
/// 为每个 SessionHost 建立私有管道并转发状态、错误与热调请求。
/// </summary>
public sealed class BrokerService : SparxieBroker.SparxieBrokerBase
{
    public static readonly string BrokerVersion =
        typeof(BrokerService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";

    private readonly ILogger<BrokerService> _logger;
    private readonly SessionRegistry _registry;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly BrokerLifecycleOptions _lifecycle;

    public BrokerService(
        ILogger<BrokerService> logger,
        SessionRegistry registry,
        IHostApplicationLifetime lifetime,
        BrokerLifecycleOptions lifecycle)
    {
        _logger = logger;
        _registry = registry;
        _lifetime = lifetime;
        _lifecycle = lifecycle;
    }

    public override Task<PingResponse> Ping(PingRequest request, ServerCallContext context)
    {
        var error = ValidateRequest(request.ProtocolVersion, request.RequestId);
        if (error is not null)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, error.Value.Message));
        }

        return Task.FromResult(new PingResponse
        {
            ProtocolVersion = RpcContract.ProtocolVersion,
            BrokerVersion = BrokerVersion,
        });
    }

    public override Task<StartSessionResponse> StartSession(StartSessionRequest request, ServerCallContext context)
    {
        var error = ValidateRequest(request.ProtocolVersion, request.RequestId);
        if (error is not null)
        {
            return Task.FromResult(Reject(StageCode.Validation, error.Value));
        }

        var profileError = ProfileSnapshotValidator.Validate(request.Profile, CombinedGameCatalog.CreateDefault());
        if (profileError is not null)
        {
            _logger.LogWarning("StartSession 校验拒绝: {Message}", profileError.Value.Message);
            return Task.FromResult(Reject(StageCode.Validation, profileError.Value));
        }

        if (_registry.HasActiveSessionForGame(request.Profile.Game))
        {
            return Task.FromResult(Reject(StageCode.Mutex, (ErrorCode.MutexConflict, "同款游戏已有活动会话")));
        }

        var sessionId = Guid.NewGuid().ToString("N");
        var pipeName = HostEnvironment.PipeNameFor(sessionId);

        System.Diagnostics.Process hostProcess;
        try
        {
            hostProcess = SessionLauncher.Launch(sessionId, request.Profile);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "启动 SessionHost 失败");
            return Task.FromResult(Reject(StageCode.CreateProcess, (ErrorCode.ProcessCreateFailed, $"启动 SessionHost 失败: {ex.Message}")));
        }

        var hostSession = new HostSession(sessionId, pipeName, request.Profile.Game, HandleHostEvent);
        _registry.TryAdd(hostSession);

        _logger.LogInformation("StartSession 已接受: profile={ProfileId} session={SessionId}",
            request.Profile.ProfileId, sessionId);

        // 后台连接 Host 私有管道；若 Host 在建连前退出/崩溃，立即发布 HostCrashedBeforeRunning 并释放互斥槽位。
        _ = Task.Run(async () =>
        {
            using (hostProcess)
            {
                try
                {
                    await hostSession.ConnectAsync(CancellationToken.None, hostProcess).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "连接 SessionHost 失败: session={SessionId}", sessionId);
                    HandleHostEvent(new HostEvent
                    {
                        SessionId = sessionId,
                        State = "HostCrashedBeforeRunning",
                        Stage = (int)StageCode.HostFault,
                        ErrorCode = (int)ErrorCode.HostCrashedBeforeRunning,
                        Message = $"SessionHost 启动后未能建立连接: {ex.Message}",
                    });
                }
            }
        });

        return Task.FromResult(new StartSessionResponse
        {
            Accepted = true,
            SessionId = sessionId,
            Stage = (int)StageCode.CreateProcess,
            ErrorCode = (int)ErrorCode.None,
            Message = "已接受，正在启动会话",
        });
    }

    public override async Task<SetTargetFpsResponse> SetTargetFps(SetTargetFpsRequest request, ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(request.RequestId))
        {
            return new SetTargetFpsResponse
            {
                Applied = false,
                Stage = (int)StageCode.Validation,
                ErrorCode = (int)ErrorCode.InvalidArgument,
                Message = "requestId 不能为空",
            };
        }

        if (request.TargetFps is < ProfileSnapshotValidator.MinFps or > ProfileSnapshotValidator.MaxFps)
        {
            return new SetTargetFpsResponse
            {
                Applied = false,
                Stage = (int)StageCode.Validation,
                ErrorCode = (int)ErrorCode.InvalidArgument,
                Message = $"targetFps 超出 {ProfileSnapshotValidator.MinFps}–{ProfileSnapshotValidator.MaxFps}",
            };
        }

        if (!_registry.TryGet(request.SessionId, out var session))
        {
            return new SetTargetFpsResponse
            {
                Applied = false,
                Stage = (int)StageCode.HostFault,
                ErrorCode = (int)ErrorCode.SessionNotFound,
                Message = "会话不存在",
            };
        }

        try
        {
            await session.SendCommandAsync(new HostCommand
            {
                Command = "set_target_fps",
                TargetFps = request.TargetFps,
            }, context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "转发热调失败: session={SessionId}", request.SessionId);
            return new SetTargetFpsResponse
            {
                Applied = false,
                Stage = (int)StageCode.HostFault,
                ErrorCode = (int)ErrorCode.HostCrashedAfterRunning,
                Message = "Host 不可达，热调失败",
            };
        }

        return new SetTargetFpsResponse
        {
            Applied = true,
            Stage = (int)StageCode.Running,
            ErrorCode = (int)ErrorCode.None,
            Message = "热调已下发",
        };
    }

    public override async Task<SetLayoutModeResponse> SetLayoutMode(SetLayoutModeRequest request, ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(request.RequestId))
        {
            return new SetLayoutModeResponse
            {
                Applied = false,
                Stage = (int)StageCode.Validation,
                ErrorCode = (int)ErrorCode.InvalidArgument,
                Message = "requestId 不能为空",
            };
        }

        if (request.Mode is < (int)LayoutMode.Pc or > (int)LayoutMode.Toggle)
        {
            return new SetLayoutModeResponse
            {
                Applied = false,
                Stage = (int)StageCode.Validation,
                ErrorCode = (int)ErrorCode.InvalidArgument,
                Message = "mode 必须为 0（PC）、1（触屏）或 2（切换）",
            };
        }

        if (!_registry.TryGet(request.SessionId, out var session))
        {
            return new SetLayoutModeResponse
            {
                Applied = false,
                Stage = (int)StageCode.HostFault,
                ErrorCode = (int)ErrorCode.SessionNotFound,
                Message = "会话不存在",
            };
        }

        if (!string.Equals(session.Game, GameIds.ZenlessZoneZero, StringComparison.Ordinal))
        {
            return new SetLayoutModeResponse
            {
                Applied = false,
                Stage = (int)StageCode.Validation,
                ErrorCode = (int)ErrorCode.InvalidArgument,
                Message = "仅绝区零支持运行中热切换触屏/PC 模式",
            };
        }

        try
        {
            await session.SendCommandAsync(new HostCommand
            {
                Command = "set_layout_mode",
                LayoutMode = request.Mode,
            }, context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "转发布局热切换失败: session={SessionId}", request.SessionId);
            return new SetLayoutModeResponse
            {
                Applied = false,
                Stage = (int)StageCode.HostFault,
                ErrorCode = (int)ErrorCode.HostCrashedAfterRunning,
                Message = "Host 不可达，布局热切换失败",
            };
        }

        return new SetLayoutModeResponse
        {
            Applied = true,
            Stage = (int)StageCode.Running,
            ErrorCode = (int)ErrorCode.None,
            Message = "布局切换已下发",
        };
    }

    /// <summary>取消还没进入 Running 的会话：只转发给 Host，由 Host 判断是否仍在启动阶段（已 Running 的会话不受影响）。</summary>
    public override async Task<CancelSessionResponse> CancelSession(CancelSessionRequest request, ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(request.RequestId))
        {
            return new CancelSessionResponse
            {
                Applied = false,
                Stage = (int)StageCode.Validation,
                ErrorCode = (int)ErrorCode.InvalidArgument,
                Message = "requestId 不能为空",
            };
        }

        if (!_registry.TryGet(request.SessionId, out var session))
        {
            return new CancelSessionResponse
            {
                Applied = false,
                Stage = (int)StageCode.HostFault,
                ErrorCode = (int)ErrorCode.SessionNotFound,
                Message = "会话不存在",
            };
        }

        try
        {
            await session.SendCommandAsync(new HostCommand { Command = "cancel_launch" }, context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "转发取消启动失败: session={SessionId}", request.SessionId);
            return new CancelSessionResponse
            {
                Applied = false,
                Stage = (int)StageCode.HostFault,
                ErrorCode = (int)ErrorCode.HostCrashedBeforeRunning,
                Message = "Host 不可达，取消启动失败",
            };
        }

        return new CancelSessionResponse
        {
            Applied = true,
            Stage = (int)StageCode.Cleanup,
            ErrorCode = (int)ErrorCode.None,
            Message = "取消请求已下发",
        };
    }

    public override async Task StreamEvents(
        StreamEventsRequest request,
        IServerStreamWriter<SessionEvent> responseStream,
        ServerCallContext context)
    {
        var error = ValidateRequest(request.ProtocolVersion, request.RequestId);
        if (error is not null)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, error.Value.Message));
        }

        var acquired = !_lifecycle.Enabled || _registry.TryAcquireControlStream();
        if (!acquired)
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists, "控制事件流已存在"));
        }

        try
        {
            // 立即下发响应头，让调用端可确定性确认控制流已就绪再发 StartSession，避免竞态触发空闲退出。
            await context.WriteResponseHeadersAsync(Metadata.Empty).ConfigureAwait(false);
            await foreach (var ev in _registry.Events.ReadAllAsync(context.CancellationToken).ConfigureAwait(false))
            {
                await responseStream.WriteAsync(ev).ConfigureAwait(false);
            }
        }
        finally
        {
            if (_lifecycle.Enabled)
            {
                _registry.ReleaseControlStream();
                RequestStopIfIdle();
            }
        }
    }

    /// <summary>Host 事件处理：写入控制端事件总线；会话结束或 Host 崩溃后移除会话。</summary>
    private async void HandleHostEvent(HostEvent ev)
    {
        _registry.Publish(new SessionEvent
        {
            SessionId = ev.SessionId,
            State = ev.State,
            Stage = ev.Stage,
            ErrorCode = ev.ErrorCode,
            Message = ev.Message,
            GamePid = ev.GamePid,
        });

        HostSession? removedSession = null;
        if (ev.State is "Exited" or "Failed" or "HostCrashedBeforeRunning" or "HostCrashedAfterRunning")
        {
            removedSession = _registry.Remove(ev.SessionId);
            if (removedSession is not null)
            {
                await removedSession.DisposeAsync().ConfigureAwait(false);
            }
        }

        RequestStopIfIdle();
    }

    private void RequestStopIfIdle()
    {
        if (_lifecycle.Enabled && !_registry.HasControlStream && !_registry.HasActiveSessions)
        {
            _lifetime.StopApplication();
        }
    }

    private static (ErrorCode Code, string Message)? ValidateRequest(int protocolVersion, string requestId)
    {
        if (protocolVersion != RpcContract.ProtocolVersion)
        {
            return (ErrorCode.ProtocolVersionMismatch, $"协议版本不匹配: {protocolVersion} != {RpcContract.ProtocolVersion}");
        }

        if (string.IsNullOrWhiteSpace(requestId))
        {
            return (ErrorCode.InvalidArgument, "requestId 不能为空");
        }

        return null;
    }

    private static StartSessionResponse Reject(StageCode stage, (ErrorCode Code, string Message) error) => new()
    {
        Accepted = false,
        Stage = (int)stage,
        ErrorCode = (int)error.Code,
        Message = error.Message,
    };
}
