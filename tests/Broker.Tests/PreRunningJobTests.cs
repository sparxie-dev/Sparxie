using System.Diagnostics;
using System.Runtime.InteropServices;
using Sparxie.Infrastructure.Jobs;

namespace Broker.Tests;

/// <summary>Running 前失效保护 Job 的生命周期验证。</summary>
public class PreRunningJobTests
{
    private static Process StartSleepingProcess()
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ping.exe",
            Arguments = "-n 30 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        return Process.Start(psi)!;
    }

    [Fact]
    public void 关闭句柄时killOnClose终止进程()
    {
        using var game = StartSleepingProcess();
        try
        {
            using (var job = PreRunningJob.Create())
            {
                job.Assign(game.SafeHandle);
            } // 句柄关闭 → 进程被终止

            game.WaitForExit(5000);
            Assert.True(game.HasExited, "KILL_ON_JOB_CLOSE 应终止 Job 内进程");
        }
        finally
        {
            if (!game.HasExited)
            {
                game.Kill();
            }

            game.Dispose();
        }
    }

    [Fact]
    public void 撤销killOnClose后关闭句柄进程存活()
    {
        using var game = StartSleepingProcess();
        try
        {
            using (var job = PreRunningJob.Create())
            {
                job.Assign(game.SafeHandle);
                job.ReleaseKillOnClose(); // 进入 Running：撤销杀进程语义
            } // 句柄关闭 → 进程应存活

            Thread.Sleep(500);
            Assert.False(game.HasExited, "撤销后关闭句柄不应终止进程");
        }
        finally
        {
            if (!game.HasExited)
            {
                game.Kill();
            }

            game.Dispose();
        }
    }

    [Fact]
    public void 撤销操作可读回验证()
    {
        using var game = StartSleepingProcess();
        try
        {
            using var job = PreRunningJob.Create();
            job.Assign(game.SafeHandle);
            job.ReleaseKillOnClose(); // 内部读回验证标志已清除，失败会抛异常

            // 连续两次撤销应幂等
            job.ReleaseKillOnClose();
        }
        finally
        {
            if (!game.HasExited)
            {
                game.Kill();
            }

            game.Dispose();
        }
    }

    [Fact]
    public void Job句柄不可继承_防止子进程持有句柄导致关闭不生效()
    {
        using var job = PreRunningJob.Create();

        Assert.True(GetHandleInformation(job.JobHandle, out var flags));
        Assert.Equal(0u, flags & HandleFlagInherit);
    }

    [Fact]
    public void 嵌套Job内关闭PreRunningJob只终止本次会话进程_不影响外层Job的无关进程()
    {
        var outerJob = CreateJobObjectW(IntPtr.Zero, null);
        Assert.NotEqual(IntPtr.Zero, outerJob);

        using var target = StartSleepingProcess();
        using var bystander = StartSleepingProcess();
        try
        {
            Assert.True(AssignProcessToJobObject(outerJob, target.SafeHandle));
            Assert.True(AssignProcessToJobObject(outerJob, bystander.SafeHandle));

            using (var inner = PreRunningJob.Create())
            {
                inner.Assign(target.SafeHandle);
            }

            Assert.True(target.WaitForExit(5000), "内层 PreRunningJob 关闭后目标进程应被终止");
            Assert.False(bystander.WaitForExit(300), "外层 Job 中的无关进程不应受内层 PreRunningJob 影响");
            Assert.False(bystander.HasExited);
        }
        finally
        {
            if (!target.HasExited) { target.Kill(); }
            if (!bystander.HasExited) { bystander.Kill(); }
            CloseHandle(outerJob);
        }
    }

    [Fact]
    public void 嵌套Job内撤销killOnClose后关闭PreRunningJob_进程仍存活()
    {
        var outerJob = CreateJobObjectW(IntPtr.Zero, null);
        Assert.NotEqual(IntPtr.Zero, outerJob);

        using var target = StartSleepingProcess();
        try
        {
            Assert.True(AssignProcessToJobObject(outerJob, target.SafeHandle));

            using (var inner = PreRunningJob.Create())
            {
                inner.Assign(target.SafeHandle);
                inner.ReleaseKillOnClose();
            }

            Assert.False(target.WaitForExit(300), "嵌套 Job 内撤销 KILL_ON_JOB_CLOSE 后关闭内层句柄不应终止进程");
            Assert.False(target.HasExited);
        }
        finally
        {
            if (!target.HasExited) { target.Kill(); }
            CloseHandle(outerJob);
        }
    }

    [Fact]
    public void Dispose幂等且释放后句柄归零_再次操作抛ObjectDisposedException()
    {
        var job = PreRunningJob.Create();
        Assert.NotEqual(IntPtr.Zero, job.JobHandle);

        job.Dispose();
        job.Dispose();

        Assert.Equal(IntPtr.Zero, job.JobHandle);
        Assert.Throws<ObjectDisposedException>(() => job.ReleaseKillOnClose());
        Assert.Throws<ObjectDisposedException>(() => job.Assign(Process.GetCurrentProcess().SafeHandle));
    }

    private const uint HandleFlagInherit = 0x00000001;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetHandleInformation(IntPtr hObject, out uint lpdwFlags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, SafeHandle hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
