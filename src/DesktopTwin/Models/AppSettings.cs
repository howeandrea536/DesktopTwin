using System;
using System.Collections.Generic;

namespace DesktopTwin.Models;

/// <summary>
/// 应用全部可持久化设置。整体写入 <c>%AppData%\DesktopTwin\settings.json</c>。
/// </summary>
public sealed class AppSettings
{
    /// <summary>
    /// 当前设置文件的结构版本。新增需要迁移的默认值变更时递增。
    /// </summary>
    public const int CurrentVersion = 3;

    /// <summary>
    /// 设置文件写入时的结构版本。旧文件里没有这一项，反序列化后为 0。
    /// </summary>
    public int SettingsVersion { get; set; }

    /// <summary>
    /// 桌面分身会话相关设置。
    /// </summary>
    public SessionSettings Session { get; set; } = new();

    /// <summary>
    /// 在分身中启动程序相关设置。
    /// </summary>
    public LaunchSettings Launch { get; set; } = new();

    /// <summary>
    /// 窗口外观相关设置。
    /// </summary>
    public WindowSettings Window { get; set; } = new();

    /// <summary>
    /// 与外部工具联动、以及自动登录相关的可选设置。
    /// </summary>
    public AutomationSettings Automation { get; set; } = new();

    /// <summary>
    /// 供外部 AI 客户端使用的本机 MCP 控制服务。默认关闭。
    /// </summary>
    public McpSettings Mcp { get; set; } = new();

    /// <summary>
    /// 用户是否已确认过「本程序会修改系统级 Child Sessions 开关」的首次运行提示。
    /// 未确认前不会真正启动分身，避免用户在不了解后果的情况下改动系统设置。
    /// </summary>
    public bool ChildSessionNoticeAccepted { get; set; }

    /// <summary>
    /// 还有一次「深扫」义务没完成。
    ///
    /// 语义：termsrv.dll 曾被判定篡改（或干脆不存在），文件后来已还原，
    /// 但还没跑过一次干净的完整深扫。存在设置里是为了跨重启保持——
    /// 否则程序恰好在深扫前退出，下次启动就退回浅扫，系统子树里的残留任务
    /// 从此再也看不见。
    /// </summary>
    public bool PersistenceDeepScanPending { get; set; }
}

/// <summary>
/// 自动分辨率跟随的目标。
/// </summary>
public enum AutomaticDesktopSizeTarget
{
    /// <summary>跟随窗口视口。</summary>
    Window = 0,

    /// <summary>跟随主桌面/当前显示器分辨率。</summary>
    MainDesktop = 1
}

/// <summary>
/// 桌面分身会话设置。
/// </summary>
public sealed class SessionSettings
{
    /// <summary>
    /// 分身桌面宽度的下限。再小的话 Windows 桌面和登录界面会显示不全。
    /// </summary>
    public const int MinDesktopWidth = 640;

    /// <summary>
    /// 分身桌面宽度的上限。8K 已经远超 RDP 的实用范围，再大只会拖慢编码。
    /// </summary>
    public const int MaxDesktopWidth = 7680;

    /// <summary>
    /// 分身桌面高度的下限。
    /// </summary>
    public const int MinDesktopHeight = 480;

    /// <summary>
    /// 分身桌面高度的上限。
    /// </summary>
    public const int MaxDesktopHeight = 4320;

    /// <summary>
    /// 判断一组尺寸是否在允许范围内。
    /// </summary>
    public static bool IsValidDesktopSize(int width, int height) =>
        width >= MinDesktopWidth && width <= MaxDesktopWidth
        && height >= MinDesktopHeight && height <= MaxDesktopHeight;

    /// <summary>
    /// 分身桌面的逻辑分辨率宽度，默认 1920。
    /// </summary>
    public int DesktopWidth { get; set; } = 1920;

    /// <summary>
    /// 分身桌面的逻辑分辨率高度，默认 1080。
    /// </summary>
    public int DesktopHeight { get; set; } = 1080;

    /// <summary>
    /// RDP 画面是否自适应窗口。关闭时按 1:1 像素显示。
    ///
    /// 默认关闭（1:1）：分身桌面通常是 1920×1080，而窗口大小取决于屏幕与用户拖动，
    /// 自适应缩放会把画面重采样，文字发虚。1:1 是清晰的那一档，需要铺满时再手动切。
    /// </summary>
    public bool SmartSizing { get; set; }

    /// <summary>
    /// 自动分辨率：远程桌面跟随窗口视口或主桌面大小变化。
    /// 默认关闭，保持用户显式选择的固定分辨率。
    /// </summary>
    public bool AutomaticDesktopSize { get; set; }

    /// <summary>
    /// 自动分辨率跟随的目标。旧设置没有该字段时按「跟随窗口」处理。
    /// </summary>
    public AutomaticDesktopSizeTarget AutomaticDesktopTarget { get; set; }

    /// <summary>当前自动分辨率是否跟随主桌面/当前显示器。</summary>
    public bool UsesMainDesktopAutomaticSize =>
        AutomaticDesktopSize && AutomaticDesktopTarget == AutomaticDesktopSizeTarget.MainDesktop;

    /// <summary>
    /// Alt+Tab、Windows 键等系统组合键是否发送到分身。切换需重连 RDP。
    /// </summary>
    public bool SendSystemShortcutsToRemote { get; set; } = true;

    /// <summary>
    /// 是否关闭分身声音。已连接且音频重定向开启时优先用本机音频会话
    /// 立即静音/恢复；静音模式建立的连接恢复声音需要重连 RDP。
    /// </summary>
    public bool AudioMuted { get; set; }

    /// <summary>
    /// 观看模式：仅显示画面，本机键鼠不会进入分身。
    /// </summary>
    public bool WatchMode { get; set; }

    /// <summary>
    /// 游戏鼠标/相对输入：捕获原始鼠标位移并注入子会话。
    /// 默认关闭；开关即时生效，不需要重连。
    /// </summary>
    public bool RelativeMouseMode { get; set; }

    /// <summary>
    /// 硬件加速：连接时请求 RDP 共享帧缓冲与硬件解码。
    /// 默认关闭；切换需要重连。属性不被服务端接受时会自动回退。
    /// </summary>
    public bool LocalGraphicsAcceleration { get; set; }

    /// <summary>
    /// 窗口是否置顶。
    /// </summary>
    public bool Topmost { get; set; }

    /// <summary>
    /// 是否允许开机自启动项在分身会话里运行。
    ///
    /// 默认开启：分身在同一个账户下登录，Windows 会把用户和公共启动项在子会话里再跑一遍；
    /// 单实例程序还会通过协议 / IPC 把窗口拉回主桌面，用户看到的就是「主桌面又冒出来一堆」。
    /// 需要隔离时把这一项关掉：连接前临时禁用、断开时按原样恢复（见 <c>StartupSnoozeService</c>）。
    /// 启动项隔离默认关闭（即本项保持 true），避免升级后行为悄然变化。
    /// </summary>
    public bool StartupAppsEnabled { get; set; } = true;
}

/// <summary>
/// 在分身会话中启动目标程序的设置。
/// </summary>
/// <summary>
/// 「在分身内启动」的一条目标程序。
/// </summary>
public sealed class LaunchTarget
{
    /// <summary>可执行文件完整路径。</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>命令行参数。</summary>
    public string Arguments { get; set; } = string.Empty;

    /// <summary>启动时使用的工作目录；为空时使用程序所在目录。</summary>
    public string WorkingDirectory { get; set; } = string.Empty;

    /// <summary>是否以管理员权限启动。</summary>
    public bool RunAsAdministrator { get; set; }

    /// <summary>连接成功后是否自动启动。</summary>
    public bool LaunchOnConnect { get; set; } = true;

    /// <summary>
    /// 「管理员 + 自动启动」的一次性授权凭据（DPAPI 加密的 Base64）。
    /// 与路径、参数绑定；修改目标后自动失效。
    /// </summary>
    public string? ElevatedLaunchConsent { get; set; }
}

/// <summary>
/// 分身内启动设置。
/// </summary>
public sealed class LaunchSettings
{
    /// <summary>要在分身内启动的目标程序。</summary>
    public List<LaunchTarget> Targets { get; set; } = [];

    // 以下字段属于旧版单目标设置，仅用于 v3 迁移，迁移后清空。
    public string? TargetPath { get; set; }
    public string TargetArguments { get; set; } = string.Empty;
    /// <summary>
    /// 旧版单目标设置里的「连接后自动启动」。可空是为了区分旧文件里
    /// 缺省（旧版默认 true）和显式 false。
    /// </summary>
    public bool? AutoLaunchOnConnect { get; set; }
    public bool RunAsAdministrator { get; set; }
    public string? ElevatedAutoLaunchConsent { get; set; }
    public List<string> RecentTargets { get; set; } = [];
}

/// <summary>
/// 窗口外观设置。
/// </summary>
public sealed class WindowSettings
{
    /// <summary>
    /// 普通窗口模式下的窗口位置（物理像素）。
    /// </summary>
    public WindowPosition? NormalPosition { get; set; }

    /// <summary>
    /// 小窗模式下的窗口位置（物理像素）。
    /// </summary>
    public WindowPosition? SmallPosition { get; set; }

    /// <summary>
    /// 上次退出时是否处于小窗模式。
    /// </summary>
    public bool SmallWindowMode { get; set; }

    /// <summary>
    /// 全屏模式下顶部的悬浮按钮栏是否固定显示。
    ///
    /// 默认 false：只在鼠标移到屏幕顶端、以及刚进入全屏时显示 10 秒。
    /// 用户点过图钉后记下来，之后每次进全屏都保持固定。
    /// </summary>
    public bool FullscreenBarPinned { get; set; }
}

/// <summary>
/// 与外部工具联动、以及自动登录相关的可选设置。
///
/// 除「自动登录」外，这里的每一项都默认关闭：它们要么会结束本机别的进程（UU 视角切换），
/// 要么会保存登录凭据（自动登录），必须由用户主动打开。
/// 自动登录默认开启：它只是「尽量自动填」，没存密码时退回 RDP 的缓存凭据/手动输入，
/// 本身不保存任何密码，不需要用户先做一次选择。
/// </summary>
public sealed class AutomationSettings
{
    /// <summary>
    /// 是否启用 UU 视角切换热键。
    /// </summary>
    public bool UuViewSwitchEnabled { get; set; }

    /// <summary>
    /// UU 视角切换的全局热键，形如 <c>Ctrl+Alt+U</c>。
    /// </summary>
    public string UuViewSwitchHotkey { get; set; } = "Ctrl+Alt+U";

    /// <summary>
    /// 是否启用 UU 视角锁定：定时检查串流端是否还在记录的会话里，跑掉了就自动切回。
    ///
    /// 与「UU 视角切换」相互独立。只开锁定时不注册热键、不安装分身内代理，
    /// 记录值固定为电脑主机。
    /// </summary>
    public bool UuViewLockEnabled { get; set; }

    /// <summary>
    /// 是否启用分身自动登录。默认开启：没存密码时只尝试 RDP 记住的上一次凭据，
    /// 失败或没有就退回手动输入，不会静默改变任何东西。
    /// </summary>
    public bool AutoLoginEnabled { get; set; } = true;

    /// <summary>
    /// 是否在连接/重连时用 UI Automation 自动填写 Windows 凭据框。
    /// 默认关闭：只有用户明确需要兜底时才打开；主路径仍由 RDP 直接提交凭据。
    /// </summary>
    public bool AutoFillCredentialDialogEnabled { get; set; }

    /// <summary>
    /// 自动登录使用的用户名。留空表示使用当前 Windows 账户。
    /// </summary>
    public string? AutoLoginUserName { get; set; }

}

/// <summary>
/// MCP 控制服务设置。
///
/// 服务只绑定 IPv4 回环地址，且要求请求路径携带随机令牌。端口和令牌会持久化，
/// 这样 MCP 客户端配置不必每次启动都改。令牌不是账户凭据，但能发起键鼠操作，
/// 因此不要粘贴到不可信的日志或公开配置里。
/// </summary>
public sealed class McpSettings
{
    /// <summary>
    /// 默认监听端口。端口被占用时会自动改用系统分配的端口并写回这里。
    /// </summary>
    public const int DefaultPort = 39721;

    /// <summary>
    /// 是否启用 MCP 控制服务。
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// 监听端口。0 表示由系统分配。
    /// </summary>
    public int Port { get; set; } = DefaultPort;

    /// <summary>
    /// 访问令牌。运行时从管理员 ACL 保护的独立文件加载，不写入 settings.json。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string AccessToken { get; set; } = string.Empty;

    /// <summary>
    /// 主进程与分身代理之间的命名管道名。为空时生成随机值。
    /// </summary>
    public string PipeName { get; set; } = string.Empty;

    /// <summary>
    /// 是否允许 MCP 使用宿主侧 RDP 控件窗口截图（transport=rdp 及 auto 的 RDP 回退）。
    /// 该路径通过 Windows.Graphics.Capture 捕获，可能绕过子会话内的截图阻止；默认允许。
    /// </summary>
    public bool AllowRdpScreenshot { get; set; } = true;

    /// <summary>
    /// 纯文本模式：不返回截图图像，observe/act 不附带截图。
    /// </summary>
    public bool TextOnly { get; set; }
}

/// <summary>
/// 窗口左上角坐标。
/// </summary>
public sealed class WindowPosition
{
    /// <summary>
    /// 创建空位置。
    /// </summary>
    public WindowPosition()
    {
    }

    /// <summary>
    /// 创建指定坐标的位置。
    /// </summary>
    public WindowPosition(int left, int top)
    {
        Left = left;
        Top = top;
    }

    /// <summary>
    /// 水平坐标。
    /// </summary>
    public int Left { get; set; }

    /// <summary>
    /// 垂直坐标。
    /// </summary>
    public int Top { get; set; }

    /// <summary>
    /// 窗口宽度（设备无关像素）。旧设置没有这一项时为 null。
    /// </summary>
    public double? Width { get; set; }

    /// <summary>
    /// 窗口高度（设备无关像素）。旧设置没有这一项时为 null。
    /// </summary>
    public double? Height { get; set; }

    /// <summary>
    /// 所在显示器设备名（如 <c>\\.\DISPLAY1</c>）。显示器布局变化后用于回退。
    /// </summary>
    public string? Monitor { get; set; }

    /// <summary>
    /// 判断两个位置是否相同。
    /// </summary>
    public bool Matches(WindowPosition? other)
    {
        return other is not null && other.Left == Left && other.Top == Top;
    }
}
