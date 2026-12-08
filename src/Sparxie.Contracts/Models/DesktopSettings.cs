namespace Sparxie.Contracts.Models;

/// <summary>桌面端界面偏好，作为 config.json 的可选 desktop 段保存，不影响启动领域数据。</summary>
public sealed class DesktopSettings
{
    public string Theme { get; set; } = "System";

    /// <summary>点击窗口关闭按钮时：Ask 退出前确认 / Tray 最小化到系统托盘 / Exit 直接退出；缺省按 Ask。</summary>
    public string? CloseAction { get; set; }

    /// <summary>调试模式：主页显示启动/注入状态条等诊断信息。默认关闭；环境变量 SPARXIE_DEBUG=1 可强制开启。</summary>
    public bool DebugMode { get; set; }

    /// <summary>游戏进入运行后主窗口的行为：Keep 保持不变（缺省）/ Minimize 最小化。</summary>
    public string? AfterLaunch { get; set; }

    /// <summary>主页最后选中的游戏标签，跨启动持久化。</summary>
    public string? SelectedGame { get; set; }

    /// <summary>每个游戏上次使用的配置 ID（键为 GameType 名）。点游戏标题时据此恢复，保证结果可预期。</summary>
    public Dictionary<string, string> LastProfileByGame { get; set; } = new();

    /// <summary>已经提示过“首次启动会注入游戏”的插件（键为 id:module.dll 哈希）；插件文件变化后会再提示一次。</summary>
    public List<string> AcknowledgedPluginLaunches { get; set; } = new();

    /// <summary>启动时后台静默检查更新；默认开启。</summary>
    public bool AutoCheckUpdate { get; set; } = true;

    /// <summary>更新渠道：Stable 稳定版（缺省）/ Preview 预览版。</summary>
    public string? UpdateChannel { get; set; }

    /// <summary>更新源偏好：Auto 自动（缺省）/ Website 官网 / JsDelivr / GitHub。</summary>
    public string? UpdateSource { get; set; }

    /// <summary>用户选择忽略的版本号，自动检查时跳过（手动检查仍会提示）。</summary>
    public string? IgnoredUpdateVersion { get; set; }

    /// <summary>更新完成后自动重启；默认关闭。</summary>
    public bool AutoRestartAfterUpdate { get; set; }

    /// <summary>注册自定义 URL 协议 sparxie://（HKCU，无需管理员权限），允许外部链接唤起或启动指定配置；默认关闭。</summary>
    public bool EnableUrlProtocol { get; set; }

    /// <summary>用户自定义的本地背景文件路径（图片或视频）；为空时使用各游戏默认背景。</summary>
    public string? CustomBackgroundPath { get; set; }

    /// <summary>所有游戏共用同一张背景；开启后切换游戏不再更换背景。</summary>
    public bool UseSingleBackground { get; set; }

    /// <summary>游戏进入运行后通过 starward://playtime 协议联动 Starward 计时；默认关闭。</summary>
    public bool EnableStarwardPlaytime { get; set; }

    /// <summary>绝区零启动前按目标分辨率/比例自动应用移动端触屏布局，退出后自动保存改动（跨配置共享）；默认关闭。</summary>
    public bool AutoSyncZzzMobileLayout { get; set; }
}
