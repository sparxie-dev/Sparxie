# Sparxie 测试覆盖缺口清单

依据启动器核心提取计划与桌面端演进逐项审计。
当前离线测试基线：892 通过 / 0 失败（Config 417 / Desktop 274 / Broker 94 / LauncherCore 44 / SessionHost 22 / HoyoAbi 22 / Zzz 19）。

## 已由离线测试覆盖

### LauncherCore 与控制台宿主

- Profile ID、显示名、默认选中、回退首项、重名歧义、空配置和不存在项；
- Profile 快照全字段与游戏/优先级枚举映射；
- Broker 受控 `--pipe-name` 参数生成、严格解析和拒绝未知参数；
- `runas` 启动参数构造、连接超时与不通过环境变量传递管道名；
- 会话事件按 SessionId 路由、终态关闭会话流、目标 FPS 范围和交互命令解析；
- 真实 Broker/SessionHost 进程链路中的 Ping、控制流握手、会话启动与确定性失败终态（含 `Hoyo不存在游戏失败路径` 确定性加固）。

### Broker、SessionHost、配置与 Runtime

- Broker 单控制流、控制端断连、空闲退出、活动 Host 收尾与 `SessionHost` 建连前退出/Running 前后流中断时的 `HostCrashed*` 上报及互斥槽位释放；
- `SessionHost` 只处置本次会话创建的进程、Running 前 `Install`/`PostInstall` 失败清理，以及绝不终止外部无关进程或已存在的同名游戏进程；
- `PreRunningJob` 句柄不可继承、嵌套 Job 边界、`ReleaseKillOnClose` 撤销与 `Dispose` 幂等清理；
- 便携自包含目录与壳启动器 `app-<版本>` 目录配置解析（读写邻近 `config.json`，不依赖当前工作目录，不落 `AppData`）；
- 配置损坏备份恢复、原子保存、目录错误、路径往返、注册表三方还原与发布凭据审计；
- 完整脱敏诊断包敏感项审计（排除 `config.json`、`config.invalid-*`、`config.repaired-*`、`plugin-trust.json`、`recovery/`、`plugin-data/`、`diagnostics/` 与非 `.log` 文件，脱敏用户路径、盘符完整路径与 Bearer/键值对凭据）；
- 固定 ZZZ Runtime 清单的版本、资产名、SHA-256、DLL 清单与 ZIP 发布审计；
- ZZZ 恢复记录、配置读写、移动端布局跨 UID 导出/合并覆盖、跨配置按分辨率/比例自动切换与退出 diff 捕获布局库（`ZzzMobileLayoutLibrary`）与 Runtime 清单；
- 多源自动更新、镜像故障转移、SHA-256 校验、社区插件市场索引拉取与多源校验下载、插件导入/信任/远程 URL 策略；
- 自有 60 秒心跳游戏时长落盘（`PlaytimeStore`）、可选 Starward 协议（`starward://playtime`）联动与降级；
- HoyoTouchCore C ABI 导出与 .NET P/Invoke 冒烟。

### WinUI 3 桌面端无头 ViewModel 与服务

- `HomeViewModel`：游戏/配置偏好持久化与旧版键迁移、EXE 路径缺失/非法本地化文案、会话运行中/Steam 等待取消/外部运行进程检测与退出恢复、绝区零运行中热切换布局状态与按分辨率自动预写/退出同步、自有游戏时长心跳统计与 `sparxie://` 外部协议唤起/确认启动；
- `SettingsViewModel`：关闭行为/启动后行为/主题/调试模式/更新偏好/`sparxie://` 协议开关/自定义背景/Starward 联动/绝区零自动布局同步开关的自动保存与双向联动、越界序号忽略与手动检查更新状态；
- `SettingsPanelState` 与 `UrlProtocol`：窄窗设置抽屉宽度自适应计算、`sparxie://` URI 解析校验与 `HKCU` 注册表命令同步；
- `AccentColorExtractor`：纯色主色提取与饱和度/明度规整、暗图/亮图可读性约束、高亮度背景判定、无彩色与损坏/缺失文件回退、`WithSv` 全色相派生；
- `GameBackgroundService`：官方背景与图标本地缓存命中/过滤、自定义单背景（图片/视频）优先级与清除回退、动态背景视频原子落盘、离线回退旧缓存、插件远端下载大小上限（含 `Content-Length`/流式超限与 `MaxApiBytes`）/非图片/内网跳转拦截，以及主页构造期同步加载缓存背景回归；
- `ProfileManagerViewModel`、`PluginsViewModel`、`PluginMarketViewModel`（搜索筛选、离线缓存回退、下载状态保留、运行中游戏二次校验与确认启用流）、非规范宿主机 `%TEMP%` ACL 下的目录可写探测与插件权限拒绝。

## 离线缺口

无（原离线可补项均已覆盖；桌面端实际渲染布局、真实 DPI 与触屏交互归入下方实机验证清单）。

## 只能由真实 Runtime 或实机证明

- Hoyo 真实特征扫描、目标唯一性、页属性与原始字节校验；
- Hoyo FPS Patch/触屏载荷/FpsValue 读取与游戏内实际效果；
- 原神档位、后台 FPS、虚拟 DPI 实际效果；
- Running 后 Host 消失：游戏保留、最后 FPS 保留、热调停止；
- ZZZ 真实 DLL ABI、注入、Hook、触点状态、ZZZTouchRelease；
- ZZZ 各配置切换阶段恢复回滚；
- 三款游戏 Running 前/后 Host 强杀语义；
- 临时 Job 对真实游戏启动链与反作弊的影响；
- 桌面端实机触屏操作、高 DPI 缩放、窄窗与真机视觉布局验收；
- 六个首版发布阻塞安装（原神/星铁/ZZZ × 国服/国际服正式服）；
- 国服/国际服组合并行验收。

## 已由架构保证（无需单测）

- Profile 快照不可变：快照经 JSON 序列化传给独立 Host 进程（天然副本）；
- Desktop 与私有 Broker 不跨进程重连或接管旧会话；
- 控制端退出不主动结束已进入 Running 的游戏。

## 跟踪方式

- 离线测试：随每次构建运行全量 `dotnet test Sparxie.slnx`，要求 100% 通过；
- 实机项：阻塞首版发布，需真实游戏与触屏设备环境逐项验收。
