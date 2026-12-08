using System.Diagnostics;
using Sparxie.Contracts.Errors;
using Sparxie.Contracts.Models;
using Sparxie.Contracts.Rpc;
using Sparxie.SessionHost.Hosting;
using Sparxie.SessionHost.Sessions;

namespace SessionHost.Tests;

/// <summary>
/// 会话进程处置边界：仅清理本次由 SessionHost 创建且尚未进入 Running 的进程，
/// 绝不误杀外部无关进程或已存在的同名游戏进程。
/// </summary>
[Collection("GameSessionProcess")]
public sealed class GameSessionEdgeCaseTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sparxie-session-edge-" + Guid.NewGuid().ToString("N"));

    public GameSessionEdgeCaseTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string CopyFakeZzzExe()
    {
        var exe = Path.Combine(_dir, "ZenlessZoneZero.exe");
        if (!File.Exists(exe))
        {
            File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), exe);
        }

        return exe;
    }

    private static Process StartBystanderProcess(string? exePath = null) =>
        Process.Start(new ProcessStartInfo
        {
            FileName = exePath ?? Path.Combine(Environment.SystemDirectory, "ping.exe"),
            Arguments = "-n 30 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

    private static HostOptions CreateZzzOptions(string exePath, string extraArgs = "-n 30 127.0.0.1") => new(
        SessionId: "edge-" + Guid.NewGuid().ToString("N"),
        HostPipeName: "unused-pipe",
        Profile: new ProfileSnapshot
        {
            ProfileId = "zzz-edge",
            DisplayName = "绝区零边界",
            Game = GameIds.ZenlessZoneZero,
            ExecutablePath = exePath,
            Launch = new Sparxie.Contracts.Rpc.LaunchSettings { ExtraArguments = extraArgs },
        });

    [Fact]
    public async Task Running前Install失败时终止本次启动进程_无关进程保持存活()
    {
        var fakeExe = CopyFakeZzzExe();
        using var bystander = StartBystanderProcess();
        var events = new List<HostEvent>();
        int? launchedPid = null;

        try
        {
            using var controller = new StubController(
                onInstall: (proc, jobHandle) =>
                {
                    Assert.NotNull(proc);
                    Assert.NotEqual(IntPtr.Zero, jobHandle);
                    launchedPid = proc!.Id;
                    throw new InvalidOperationException("模拟注入失败");
                });

            await using var session = new GameSession(CreateZzzOptions(fakeExe), controller, ev =>
            {
                events.Add(ev);
                return Task.CompletedTask;
            });

            await session.RunAsync(CancellationToken.None);

            Assert.NotNull(launchedPid);
            Assert.True(HasProcessExited(launchedPid!.Value), "Running 前失败必须终止本次会话创建的游戏进程");
            Assert.False(bystander.HasExited, "无关进程不得被 SessionHost 处置");
            Assert.Contains(events, e => e.State == SessionStates.Starting);
            Assert.Contains(events, e => e.State == SessionStates.Failed);
            Assert.DoesNotContain(events, e => e.State == SessionStates.Running);
            Assert.True(controller.Aborted);
        }
        finally
        {
            if (!bystander.HasExited) { bystander.Kill(); }
        }
    }

    [Fact]
    public async Task Running前PostInstall失败时终止本次启动进程且拒绝进入Running()
    {
        var fakeExe = CopyFakeZzzExe();
        using var bystander = StartBystanderProcess();
        var events = new List<HostEvent>();
        int? launchedPid = null;

        try
        {
            using var controller = new StubController(
                onInstall: (proc, _) => launchedPid = proc?.Id,
                onPostInstall: () => throw new InvalidOperationException("模拟收尾转换失败"));

            await using var session = new GameSession(CreateZzzOptions(fakeExe), controller, ev =>
            {
                events.Add(ev);
                return Task.CompletedTask;
            });

            await session.RunAsync(CancellationToken.None);

            Assert.NotNull(launchedPid);
            Assert.True(HasProcessExited(launchedPid!.Value), "PostInstall 失败时仍处于 Running 前，必须终止本次进程");
            Assert.False(bystander.HasExited);
            Assert.Contains(events, e => e.State == SessionStates.Failed);
            Assert.DoesNotContain(events, e => e.State == SessionStates.Running);
        }
        finally
        {
            if (!bystander.HasExited) { bystander.Kill(); }
        }
    }

    [Fact]
    public async Task 同名游戏进程已存在时拒绝接管且绝不终止已有进程()
    {
        var fakeExe = CopyFakeZzzExe();
        using var preExisting = StartBystanderProcess(fakeExe);
        var events = new List<HostEvent>();

        try
        {
            using var controller = new StubController();
            await using var session = new GameSession(CreateZzzOptions(fakeExe), controller, ev =>
            {
                events.Add(ev);
                return Task.CompletedTask;
            });

            await session.RunAsync(CancellationToken.None);

            var failed = Assert.Single(events, e => e.State == SessionStates.Failed);
            Assert.Equal((int)StageCode.Mutex, failed.Stage);
            Assert.Equal((int)ErrorCode.GameAlreadyRunning, failed.ErrorCode);
            Assert.False(controller.InstallCalled);
            Assert.False(preExisting.HasExited, "非本次会话创建的已有游戏进程必须保持运行");
        }
        finally
        {
            if (!preExisting.HasExited) { preExisting.Kill(); }
        }
    }

    private static bool HasProcessExited(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.WaitForExit(3000);
        }
        catch (ArgumentException)
        {
            return true; // 进程已退出且 PID 不再存在
        }
    }

    private sealed class StubController(
        Action<Process?, IntPtr>? onInstall = null,
        Action? onPostInstall = null) : IGameController
    {
        public bool CreatesProcess => false;
        public bool InstallCalled { get; private set; }
        public bool Aborted { get; private set; }

        public Task PrepareLaunchAsync(ProfileSnapshot profile, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task InstallAsync(Process? gameProcess, IntPtr preRunningJobHandle, HoyoProfileSettings? hoyoSettings, CancellationToken cancellationToken)
        {
            InstallCalled = true;
            onInstall?.Invoke(gameProcess, preRunningJobHandle);
            return Task.CompletedTask;
        }

        public Task PostInstallAsync(CancellationToken cancellationToken)
        {
            onPostInstall?.Invoke();
            return Task.CompletedTask;
        }

        public Task SetParamAsync(string name, long value, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task WaitExitAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task AbortAsync(CancellationToken cancellationToken)
        {
            Aborted = true;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}
