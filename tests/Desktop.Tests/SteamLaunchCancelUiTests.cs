using Sparxie.Contracts.Errors;
using Sparxie.Contracts.Rpc;
using Sparxie.Desktop.ViewModels;

namespace Desktop.Tests;

/// <summary>Steam 启动等待阶段的界面判断：只有 Host 明确说在等 Steam 时才允许“取消启动”。</summary>
public sealed class SteamLaunchCancelUiTests
{
    [Fact]
    public void 只有WaitSteam阶段的Starting事件才算在等Steam()
    {
        Assert.True(HomeViewModel.IsSteamWaitEvent(new SessionEvent { State = "Starting", Stage = (int)StageCode.WaitSteam }));
        Assert.False(HomeViewModel.IsSteamWaitEvent(new SessionEvent { State = "Starting", Stage = (int)StageCode.Validation }));
        Assert.False(HomeViewModel.IsSteamWaitEvent(new SessionEvent { State = "Running", Stage = (int)StageCode.WaitSteam }));
        Assert.False(HomeViewModel.IsSteamWaitEvent(new SessionEvent { State = "Failed", Stage = (int)StageCode.WaitSteam }));
    }
}
