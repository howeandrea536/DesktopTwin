using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DesktopTwin.Localization;
using DesktopTwin.Models;
using DesktopTwin.Services;
using DesktopTwin.View;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace DesktopTwin.ViewModel;

/// <summary>
/// 主窗口 ViewModel：把 <see cref="ChildSessionService"/> 的状态映射为界面可绑定的属性与命令。
/// </summary>
public partial class MainWindowViewModel : ObservableObject
{
    private const double DefaultWindowWidth = 1280d;
    private const double SmallWindowWidth = 500d;
    private const long SessionAgentStartupReconcileIntervalMs = 10_000;
    private static readonly TimeSpan McpElevationConsentTimeout = TimeSpan.FromSeconds(60);

    private readonly ChildSessionService _childSessionService;
    private readonly SettingsService _settings;
    private readonly DispatcherTimer _notificationTimer;
    private readonly UuViewSwitchService _uuViewSwitchService;
    private readonly UuViewLockService _uuViewLockService;
    private LaunchManagerWindow? _launchManagerWindow;
    private readonly SessionAgentService _sessionAgent;
    private readonly McpEnablementCoordinator _mcpEnablementCoordinator;
    private readonly object _sessionAgentSyncGate = new();
    private long _lastAgentStartTicks;
    private long _lastSessionAgentStartupReconcileTicks;
    private volatile bool _sessionAgentStartupNeedsReconcile;
    private int _sessionAgentHealthProbeInProgress;
    private int _sessionAgentStartupReconcileInProgress;
    private int _sessionAgentOnlineSnapshot;
    private int _sessionAgentOnlineSessionId = -1;
    private GlobalHotkeyService? _globalHotkey;
    private McpLoopbackServer? _mcpServer;
    private string _mcpAccessToken = string.Empty;
    private readonly SemaphoreSlim _mcpElevationConsentGate = new(1, 1);
    private bool _mcpTokenRotationNoticeShown;
    private Window? _hotkeyWindow;
    private DiagnosticsWindow? _diagnosticsWindow;
    private bool _startRequested;
    private bool _resetInProgress;
    private bool _mcpStoppedForReset;
    private bool _mcpWasListeningBeforeReset;
    private bool _uuSwitchInProgress;

    [ObservableProperty]
    private Brush _connectionStatusBrush = Brushes.Red;

    [ObservableProperty]
    private string _connectionStatusToolTip = Locale.Get("Main.Status.ToolTip");

    [ObservableProperty]
    private string _connectionStatusTitle = Locale.Get("Main.Status.NotStarted");

    [ObservableProperty]
    private string _connectionStatusDescription =
        Locale.Get("Main.Status.Description");

    [ObservableProperty]
    private string _rdpStatusText = Locale.Get("Main.Rdp.NotConnected");

    [ObservableProperty]
    private string _childSessionStatusText = Locale.Get("Main.Session.None");

    [ObservableProperty]
    private bool _isRdpConnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartOrHideCommand))]
    [NotifyPropertyChangedFor(nameof(StartOrHideButtonText))]
    [NotifyPropertyChangedFor(nameof(StartOrHideButtonToolTip))]
    private bool _isLoginComplete;

    [ObservableProperty]
    private bool _isConnectionPromptVisible = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSessionInteractionEnabled))]
    private bool _isSessionClosing;

    [ObservableProperty]
    private bool _isTopmost;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartupAppsMenuText))]
    [NotifyPropertyChangedFor(nameof(StartupAppsMenuToolTip))]
    private bool _startupAppsEnabled;

    [ObservableProperty]
    private bool _isAdaptive = true;

    [ObservableProperty]
    private bool _isLocalGraphicsAccelerationEnabled;

    [ObservableProperty]
    private WindowPosition? _normalWindowPosition;

    [ObservableProperty]
    private WindowPosition? _smallWindowPosition;

    [ObservableProperty]
    private int _smallWindowResizeRequest;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowSizeModeMenuHeader))]
    [NotifyPropertyChangedFor(nameof(WindowSizeModeMenuToolTip))]
    [NotifyPropertyChangedFor(nameof(WindowResizeTargetWidth))]
    private bool _isSmallWindowMode;

    [ObservableProperty]
    private bool _sendSystemShortcutsToRemote = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WatchModeButtonText))]
    [NotifyPropertyChangedFor(nameof(WatchModeButtonShortText))]
    [NotifyPropertyChangedFor(nameof(WatchModeButtonToolTip))]
    [NotifyCanExecuteChangedFor(nameof(SwitchWindowCommand))]
    [NotifyCanExecuteChangedFor(nameof(ShowDesktopCommand))]
    [NotifyCanExecuteChangedFor(nameof(ShowTaskViewCommand))]
    private bool _isWatchModeEnabled;

    [ObservableProperty]
    private bool _isRelativeMouseModeEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AudioButtonToolTip))]
    private bool _isAudioMuted;

    [ObservableProperty]
    private bool _isNotificationOpen;

    [ObservableProperty]
    private string _notificationTitle = string.Empty;

    [ObservableProperty]
    private string _notificationMessage = string.Empty;

    [ObservableProperty]
    private InfoBarSeverity _notificationSeverity = InfoBarSeverity.Informational;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleSendSystemShortcutsToRemoteCommand))]
    private bool _isSystemShortcutsReconnectPending;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleAudioMutedCommand))]
    private bool _isAudioReconnectPending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UuViewSwitchMenuHeader))]
    private bool _uuViewSwitchEnabled;

    [ObservableProperty]
    private bool _uuViewLockEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoLoginMenuHeader))]
    [NotifyPropertyChangedFor(nameof(CanShowAutoFillCredentialDialog))]
    private bool _autoLoginEnabled;

    [ObservableProperty]
    private bool _autoFillCredentialDialogEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanShowAutoFillCredentialDialog))]
    private bool _hasAutoLoginPassword;

    /// <summary>
    /// 自动填凭证框只在自动登录真正可用（已启用且已保存密码）时显示，
    /// 避免默认状态下菜单里多出一个无效开关。
    /// </summary>
    public bool CanShowAutoFillCredentialDialog =>
        AutoLoginEnabled && HasAutoLoginPassword;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(McpMenuHeader))]
    [NotifyPropertyChangedFor(nameof(WatchModeButtonToolTip))]
    private bool _mcpEnabled;

    [ObservableProperty]
    private bool _allowMcpElevated;

    [ObservableProperty]
    private bool _allowRdpScreenshot;

    [ObservableProperty]
    private bool _mcpTextOnly;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyMcpClientConfigCommand))]
    private bool _isMcpListening;

    [ObservableProperty]
    private string _mcpStatusText = Locale.Get("Mcp.Status.Disabled");

    /// <summary>
    /// 创建 ViewModel 并订阅服务事件。
    /// </summary>
    public MainWindowViewModel(ChildSessionService childSessionService, SettingsService settings)
    {
        _childSessionService = childSessionService;
        _settings = settings;

        _isTopmost = childSessionService.TopmostEnabled;
        _startupAppsEnabled = settings.Current.Session.StartupAppsEnabled;
        _isAdaptive = childSessionService.SmartSizingEnabled;
        _isLocalGraphicsAccelerationEnabled = childSessionService.LocalGraphicsAccelerationEnabled;
        _normalWindowPosition = childSessionService.NormalWindowPosition;
        _smallWindowPosition = childSessionService.SmallWindowPosition;
        _sendSystemShortcutsToRemote = childSessionService.SendSystemShortcutsToRemote;
        _isAudioMuted = childSessionService.AudioMuted;
        _isWatchModeEnabled = childSessionService.WatchModeEnabled;
        _isRelativeMouseModeEnabled = childSessionService.RelativeMouseModeEnabled;
        _isSmallWindowMode = settings.Current.Window.SmallWindowMode;

        foreach (var target in settings.Current.Launch.Targets)
        {
            LaunchTargets.Add(new LaunchTargetItem(target, OnLaunchTargetsChanged));
        }

        _uuViewSwitchService = new UuViewSwitchService(childSessionService);
        _uuViewLockService = new UuViewLockService(_uuViewSwitchService, Dispatcher.CurrentDispatcher);
        _uuViewLockService.MonitoringFailed += OnUuViewLockMonitoringFailed;
        _uuViewSwitchEnabled = settings.Current.Automation.UuViewSwitchEnabled;
        _uuViewLockEnabled = settings.Current.Automation.UuViewLockEnabled;
        _autoLoginEnabled = settings.Current.Automation.AutoLoginEnabled;
        _autoFillCredentialDialogEnabled =
            settings.Current.Automation.AutoFillCredentialDialogEnabled;
        _hasAutoLoginPassword = childSessionService.AutoLogin?.HasStoredPassword == true;
        _mcpEnabled = settings.Current.Mcp.Enabled;
        _allowRdpScreenshot = settings.Current.Mcp.AllowRdpScreenshot;
        _mcpTextOnly = settings.Current.Mcp.TextOnly;
        AllowMcpElevated = McpTokenStore.TryReadState().AllowElevated;

        // 管道名/端口仍保存在设置里；访问令牌改放管理员 ACL 保护的独立文件。
        if (McpSecretStore.Ensure(settings.Current.Mcp))
        {
            settings.SaveSoon();
        }

        if (_mcpEnabled)
        {
            try
            {
                var state = McpTokenStore.Ensure(
                    settings.SettingsPath,
                    createIfMissing: true);
                _mcpAccessToken = state.Token;
                AllowMcpElevated = state.AllowElevated;
            }
            catch (Exception exception)
            {
                AppLog.Warn("加载 MCP 令牌失败，MCP 将无法启动。", exception);
            }
        }

        if (!string.IsNullOrEmpty(_mcpAccessToken))
        {
            settings.Current.Mcp.AccessToken = _mcpAccessToken;
        }

        // 分身内的热键代理：Console 侧的热键在焦点进分身画面后会失效，
        // 必须由分身会话里的这个代理接住，再回头通知主端执行切换。
        _sessionAgent = new SessionAgentService(
            Dispatcher.CurrentDispatcher,
            controlPipeProvider: () => _settings.Current.Mcp.Enabled
                ? _settings.Current.Mcp.PipeName
                : null);
        _sessionAgent.SwitchRequested += OnSessionAgentSwitchRequested;
        _sessionAgent.ElevationFallback += OnSessionAgentElevationFallback;

        // 切换后串流端被自动恢复成功时告诉用户一声，免得用户以为得手动重连。
        _uuViewSwitchService.StreamerRecovered += OnStreamerRecovered;

        _mcpEnablementCoordinator = new McpEnablementCoordinator(
            new McpEnablementCoordinator.Operations(
                persistEnabled: value =>
                {
                    _settings.Current.Mcp.Enabled = value;
                    _settings.SaveSoon();
                },
                startMcp: () => ApplyMcpService(
                    notifyUser: false,
                    notifySuccess: false,
                    rollbackOnFailure: false),
                syncSessionAgent: () => SyncSessionAgent(),
                stopMcp: StopMcpService,
                setUiEnabled: value =>
                {
                    McpEnabled = value;
                    // 回滚到原本的 false 时属性值没有变化，不会自动通知；
                    // 显式通知让单向绑定的菜单项取消勾选。
                    OnPropertyChanged(nameof(McpEnabled));
                },
                updateStatus: UpdateMcpStatus,
                notifyError: (title, message, exception) =>
                {
                    if (exception is not null)
                    {
                        AppLog.Error("MCP 启用失败，已回滚。", exception);
                    }

                    ShowNotification(
                        title,
                        message,
                        InfoBarSeverity.Error,
                        TimeSpan.FromSeconds(10));
                },
                reportRollbackSyncWarning: (message, exception) =>
                {
                    if (exception is null)
                    {
                        AppLog.Warn(message);
                    }
                    else
                    {
                        AppLog.Warn(message, exception);
                    }
                }));

        _notificationTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _notificationTimer.Tick += OnNotificationTimerTick;
        _ = NotifyIfMcpTokenRotated();

        _childSessionService.StateChanged += OnChildSessionStateChanged;
        _childSessionService.ConnectionFailed += OnChildSessionConnectionFailed;
        _childSessionService.IsolationFailed += OnChildSessionIsolationFailed;
        _childSessionService.SystemShortcutsReconnectCompleted += OnSystemShortcutsReconnectCompleted;
        _childSessionService.AudioReconnectCompleted += OnAudioReconnectCompleted;
        _childSessionService.AutoLaunchSkipped += OnAutoLaunchSkipped;
        _childSessionService.DesktopSizeChanged += OnDesktopSizeChanged;
        UpdateConnectionStatus();
    }

    /// <summary>
    /// 置顶按钮提示文本。
    /// </summary>
    public string TopmostButtonToolTip => IsTopmost ? Locale.Get("Main.Topmost.Off") : Locale.Get("Main.Topmost.On");

    /// <summary>
    /// 菜单里「开机自启动项」那一项的当前状态。
    /// </summary>
    public string StartupAppsMenuText => StartupAppsEnabled
        ? Locale.Get("Main.StartupApps.Allowed")
        : Locale.Get("Main.StartupApps.Suppressed");

    /// <summary>
    /// 「开机自启动项」菜单项的按下后行为。
    /// </summary>
    public string StartupAppsMenuToolTip => StartupAppsEnabled
        ? Locale.Get("Main.StartupApps.Off")
        : Locale.Get("Main.StartupApps.On");

    /// <summary>
    /// 音频按钮提示文本。
    /// </summary>
    public string AudioButtonToolTip => IsAudioMuted
        ? Locale.Get("Main.Audio.Unmute")
        : Locale.Get("Main.Audio.Mute");

    /// <summary>
    /// 小窗模式菜单文本。
    /// </summary>
    public string WindowSizeModeMenuHeader => IsSmallWindowMode ? Locale.Get("Main.SmallWindow.Restore") : Locale.Get("Main.SmallWindow.Enable");

    /// <summary>
    /// 小窗模式菜单提示。
    /// </summary>
    public string WindowSizeModeMenuToolTip => IsSmallWindowMode
        ? Locale.Get("Main.SmallWindow.Restore.ToolTip")
        : Locale.Get("Main.SmallWindow.Enable.ToolTip");

    /// <summary>
    /// 标题栏上观看/控制切换按钮显示的文字：显示**当前**所处的模式。
    /// </summary>
    /// <summary>
    /// 标题栏主按钮：登录完成后显示“隐藏”，否则显示“启动”。
    /// </summary>
    public ICommand StartOrHideCommand => IsLoginComplete ? HideCommand : StartCommand;

    public string StartOrHideButtonText => IsLoginComplete
        ? Locale.Get("Main.Hide")
        : Locale.Get("Main.Start");

    public string StartOrHideButtonToolTip => IsLoginComplete
        ? Locale.Get("Main.Hide.ToolTip")
        : Locale.Get("Main.Start.ToolTip");

    public string WatchModeButtonText => IsWatchModeEnabled
        ? Locale.Get("Main.WatchMode.Watch")
        : Locale.Get("Main.WatchMode.Control");

    /// <summary>标题栏使用短文案，避免压缩其它按钮；全屏工具条仍使用完整文案。</summary>
    public string WatchModeButtonShortText => IsWatchModeEnabled
        ? Locale.Get("Main.WatchMode.WatchShort")
        : Locale.Get("Main.WatchMode.ControlShort");

    /// <summary>
    /// 观看/控制切换按钮的提示：说明当前模式，并告知点击后的去向。
    /// </summary>
    public string WatchModeButtonToolTip => McpEnabled
        ? IsWatchModeEnabled
            ? Locale.Get("Main.WatchMode.Button.Watch.McpEnabled.ToolTip")
            : Locale.Get("Main.WatchMode.Button.Control.McpEnabled.ToolTip")
        : IsWatchModeEnabled
            ? Locale.Get("Main.WatchMode.Button.Watch.ToolTip")
            : Locale.Get("Main.WatchMode.Button.Control.ToolTip");

    /// <summary>
    /// 尺寸切换目标宽度。
    /// </summary>
    public double WindowResizeTargetWidth => IsSmallWindowMode ? SmallWindowWidth : DefaultWindowWidth;

    /// <summary>
    /// 当前是否已连接。
    /// </summary>
    public bool IsSessionInteractionEnabled => !IsSessionClosing;

    /// <summary>
    /// 当前分辨率是否为 1920 × 1080。
    /// </summary>
    public bool IsAutomaticResolution => _settings.Current.Session.AutomaticDesktopSize;

    public bool IsAutomaticFullscreenResolution =>
        _settings.Current.Session.UsesMainDesktopAutomaticSize;

    public bool IsAutomaticWindowResolution =>
        IsAutomaticResolution && !IsAutomaticFullscreenResolution;

    public bool IsFixedResolution => !IsAutomaticResolution;

    public bool IsDefaultResolutionSelected =>
        IsFixedResolution
        && _settings.Current.Session.DesktopWidth == 1920
        && _settings.Current.Session.DesktopHeight == 1080;

    /// <summary>
    /// 当前分辨率是否为 2560 × 1440。
    /// </summary>
    public bool IsQuadHdResolutionSelected =>
        IsFixedResolution
        && _settings.Current.Session.DesktopWidth == 2560
        && _settings.Current.Session.DesktopHeight == 1440;

    /// <summary>
    /// 当前分辨率是否为 1600 × 900。
    /// </summary>
    public bool IsHdPlusResolutionSelected =>
        IsFixedResolution
        && _settings.Current.Session.DesktopWidth == 1600
        && _settings.Current.Session.DesktopHeight == 900;

    /// <summary>
    /// 当前分辨率是否为 1280 × 720。
    /// </summary>
    public bool IsHdResolutionSelected =>
        IsFixedResolution
        && _settings.Current.Session.DesktopWidth == 1280
        && _settings.Current.Session.DesktopHeight == 720;

    /// <summary>
    /// 当前分辨率不在预设列表里，也就是用户自定义的尺寸。
    /// </summary>
    public bool IsCustomResolutionSelected =>
        IsFixedResolution
        && !IsDefaultResolutionSelected
        && !IsQuadHdResolutionSelected
        && !IsHdPlusResolutionSelected
        && !IsHdResolutionSelected;

    /// <summary>
    /// 当前分辨率的显示文本，形如 <c>1920 × 1080</c>。
    /// </summary>
    public string CurrentResolutionText => IsAutomaticFullscreenResolution
        ? Locale.Get("Menu.Resolution.AutomaticFullscreen")
        : IsAutomaticResolution
            ? Locale.Get("Menu.Resolution.Automatic")
            : $"{_settings.Current.Session.DesktopWidth} × {_settings.Current.Session.DesktopHeight}";

    /// <summary>
    /// 分身桌面的宽高比。窗口锁定与全屏黑边都按它算——DesktopTwin 的分辨率可配，
    /// 用户设成 1920×1200 时窗口就该锁 16:10，不能沿用固定的 16:9。
    /// </summary>
    public double DesktopAspectRatio
    {
        get
        {
            var session = _settings.Current.Session;
            var size = session.AutomaticDesktopSize
                ? _childSessionService.RenderedDesktopSize
                : new System.Drawing.Size(session.DesktopWidth, session.DesktopHeight);
            return size.Height > 0
                ? (double)size.Width / size.Height
                : 16d / 9d;
        }
    }

    /// <summary>
    /// 断开 RDP 并注销分身会话，用于关闭窗口前的确认流程。
    /// </summary>
    public Task LogoffAndHideAsync() =>
        LogoffAndHideCoreAsync(showErrors: true, CancellationToken.None);

    /// <summary>
    /// MCP 调用入口：注销流程与界面按钮一致，但失败只写日志，不弹提示。
    /// </summary>
    internal Task LogoffFromMcpAsync(CancellationToken cancellationToken) =>
        InvokeOnUiAsync(
            async () =>
            {
                await LogoffAndHideCoreAsync(showErrors: false, cancellationToken);
                return true;
            },
            cancellationToken);

    private async Task LogoffAndHideCoreAsync(bool showErrors, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsSessionClosing)
        {
            return;
        }

        IsSessionClosing = true;
        UpdateConnectionStatus();

        try
        {
            // 先让「正在关闭」状态完成渲染，再执行可能耗时的注销操作。
            await Dispatcher.Yield(DispatcherPriority.Render);
            cancellationToken.ThrowIfCancellationRequested();
            await _childSessionService.LogoffAndHideAsync();

            // 注销分身会触发 UU 服务重启串流端：视角在主机时这次重启会进入僵尸态
            // （进程在但不再注册云端，手机显示已离线），从外部检测不到，只能重启
            // 服务清掉。UU 功能都没开时不做（服务多半没装，白卡几秒）。
            // 失败只记日志，不阻塞退出。
            if (UuViewSwitchEnabled || UuViewLockEnabled)
            {
                try
                {
                    await _uuViewSwitchService.RestartStreamerServiceAsync(
                        CancellationToken.None).ConfigureAwait(true);
                }
                catch (Exception uuException)
                {
                    AppLog.Warn("退出时重启 UU 串流服务失败。", uuException);
                }
            }
        }
        catch (OperationCanceledException)
        {
            AppLog.Info("注销分身已取消。");
            if (!showErrors)
            {
                // MCP 调用方必须知道注销未完成，不能返回成功。
                throw;
            }
        }
        catch (Exception exception)
        {
            if (showErrors)
            {
                ShowError(exception);
            }
            else
            {
                AppLog.Warn("MCP 注销分身失败。", exception);
                // 让 McpHostController 得到真实失败，而不是把仍在运行的会话
                // 报告为注销成功。界面路径仍只显示错误，不向外抛。
                throw;
            }
        }
        finally
        {
            IsSessionClosing = false;
            UpdateConnectionStatus();
        }
    }

    partial void OnNormalWindowPositionChanged(WindowPosition? value)
    {
        _childSessionService.NormalWindowPosition = value;
    }

    partial void OnSmallWindowPositionChanged(WindowPosition? value)
    {
        _childSessionService.SmallWindowPosition = value;
    }

    partial void OnIsTopmostChanged(bool value)
    {
        OnPropertyChanged(nameof(TopmostButtonToolTip));
    }

    partial void OnStartupAppsEnabledChanged(bool value)
    {
        _settings.Current.Session.StartupAppsEnabled = value;
        _settings.SaveSoon();
    }

    partial void OnIsSmallWindowModeChanged(bool value)
    {
        _settings.Current.Window.SmallWindowMode = value;
        _settings.SaveSoon();
    }

    /// <summary>分身内启动目标列表（菜单与启动管理共用）。</summary>
    public ObservableCollection<LaunchTargetItem> LaunchTargets { get; } = [];

    /// <summary>是否已配置任何目标程序。</summary>
    public bool HasLaunchTargets => LaunchTargets.Count > 0;

    private void OnLaunchTargetsChanged()
    {
        _settings.SaveSoon();
        OnPropertyChanged(nameof(HasLaunchTargets));
    }

    /// <summary>
    /// 为「自动启动 + 管理员权限」取得一次性授权。
    ///
    /// 授权与目标程序的路径、参数绑定：之后改了目标就要重新确认。
    /// </summary>
    /// <returns>已授权（或不需要授权）时返回 true；用户拒绝返回 false。</returns>
    private async Task<bool> EnsureElevatedLaunchConsentAsync(LaunchTargetItem item)
    {
        if (!item.RunAsAdministrator || !item.LaunchOnConnect)
        {
            return true;
        }

        if (ElevatedLaunchConsent.IsValid(
                item.Model.ElevatedLaunchConsent,
                item.Path,
                item.Arguments,
                item.WorkingDirectory))
        {
            return true;
        }

        var confirmedPath = item.Path;
        var confirmedArguments = item.Arguments;
        var confirmedDirectory = item.WorkingDirectory;
        var details = string.Empty;
        if (!string.IsNullOrWhiteSpace(confirmedArguments))
        {
            details += Locale.Format("Startup.ElevatedConfirm.Arguments", confirmedArguments);
        }
        if (!string.IsNullOrWhiteSpace(confirmedDirectory))
        {
            details += Locale.Format(
                "Startup.ElevatedConfirm.WorkingDirectory",
                confirmedDirectory);
        }
        var confirmed = await Dialogs.ConfirmAsync(
            Locale.Format(
                "Startup.ElevatedConfirm.Message",
                confirmedPath,
                details),
            Locale.Get("Startup.ElevatedConfirm.Title"));

        if (!confirmed)
        {
            return false;
        }

        // 确认框是非模态的：确认期间条目可能被修改。授权必须绑定用户
        // 实际确认的那份路径/参数/工作目录，变化后要求重新确认。
        if (!string.Equals(item.Path, confirmedPath, StringComparison.Ordinal)
            || !string.Equals(item.Arguments, confirmedArguments, StringComparison.Ordinal)
            || !string.Equals(item.WorkingDirectory, confirmedDirectory, StringComparison.Ordinal))
        {
            return false;
        }

        item.Model.ElevatedLaunchConsent = ElevatedLaunchConsent.Issue(
            confirmedPath,
            confirmedArguments,
            confirmedDirectory);
        OnLaunchTargetsChanged();
        AppLog.Info($"已授权「自动以管理员权限启动」：{confirmedPath}");
        return true;
    }

    /// <summary>启动管理窗口：确认「管理员 + 自动启动」授权。</summary>
    internal Task<bool> ConfirmTargetLaunchOptionsAsync(LaunchTargetItem item) =>
        EnsureElevatedLaunchConsentAsync(item);

    /// <summary>启动管理窗口：只读预览将禁用的启动项。</summary>
    internal Task<StartupIsolationPreview> LoadStartupIsolationPreviewAsync(
        CancellationToken cancellationToken = default) =>
        _childSessionService.PreviewStartupIsolationAsync(cancellationToken);

    /// <summary>启动管理窗口：删除一条目标程序。</summary>
    internal void RemoveLaunchTarget(LaunchTargetItem item)
    {
        if (LaunchTargets.Remove(item))
        {
            _settings.UpdateLaunchTargets(targets => targets.Remove(item.Model));
            OnLaunchTargetsChanged();
        }
    }

    /// <summary>
    /// 提交启动目标的原位编辑：先按启动器规则校验路径，再拒绝与另一条
    /// 目标重复的路径，最后才修改模型。
    /// </summary>
    internal bool TryCommitLaunchTargetEdit(LaunchTargetItem item, out string error)
    {
        if (!item.TryValidateEdit(out var fullPath, out error))
        {
            return false;
        }

        if (LaunchTargets.Any(other =>
                !ReferenceEquals(other, item)
                && string.Equals(
                    NormalizeLaunchPath(other.Path),
                    fullPath,
                    StringComparison.OrdinalIgnoreCase)))
        {
            error = Locale.Get("LaunchManager.Duplicate.Message");
            return false;
        }

        return item.TryCommitEdit(fullPath, out error);
    }

    private static string NormalizeLaunchPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException
                                              or NotSupportedException
                                              or PathTooLongException)
        {
            return path;
        }
    }

    /// <summary>
    /// 添加一条要在此分身内启动的程序。重复路径会被拒绝。
    /// </summary>
    internal async Task<bool> AddLaunchTargetAsync(string path, bool runAsAdministrator)
    {
        if (LaunchTargets.Any(item =>
                string.Equals(
                    NormalizeLaunchPath(item.Path),
                    NormalizeLaunchPath(path),
                    StringComparison.OrdinalIgnoreCase)))
        {
            ShowNotification(
                Locale.Get("LaunchManager.Duplicate.Title"),
                Locale.Get("LaunchManager.Duplicate.Message"),
                InfoBarSeverity.Informational);
            return false;
        }

        var target = new LaunchTarget
        {
            Path = path,
            RunAsAdministrator = runAsAdministrator,
            LaunchOnConnect = true
        };
        var item = new LaunchTargetItem(target, OnLaunchTargetsChanged);
        LaunchTargets.Add(item);
        _settings.UpdateLaunchTargets(targets => targets.Add(target));
        OnLaunchTargetsChanged();

        if (target.RunAsAdministrator && !await EnsureElevatedLaunchConsentAsync(item))
        {
            item.RunAsAdministrator = false;
        }

        return true;
    }

    /// <summary>
    /// 启动桌面分身。
    ///
    /// 环境预检只用于诊断展示，不参与启动决策：无论预检结论如何，用户点启动都会
    /// 真正发起连接。诊断与修复面板只在连接失败后由
    /// <see cref="OnChildSessionConnectionFailed"/> 自动弹出。
    /// </summary>
    [RelayCommand]
    private Task StartAsync() =>
        StartSessionCoreAsync(CancellationToken.None, showErrors: true, disclose: true);

    /// <summary>
    /// MCP 调用入口：走与「启动并连接」完全相同的流程，但错误只写日志。
    /// 调用方可能在 HTTP 线程上，这里先切回 UI 线程再执行。
    /// </summary>
    internal Task<bool> StartFromMcpAsync(CancellationToken cancellationToken) =>
        InvokeOnUiAsync(
            () => StartSessionCoreAsync(cancellationToken, showErrors: false, disclose: false),
            cancellationToken);

    private async Task<bool> StartSessionCoreAsync(
        CancellationToken cancellationToken,
        bool showErrors,
        bool disclose)
    {
        // 清空数据流程已经注销分身、即将删除配置；等待启动项恢复期间
        // MCP 或界面命令都不能再开一个新会话。
        if (_resetInProgress)
        {
            AppLog.Info("正在清空数据，忽略新的启动请求。");
            return false;
        }

        using var operation = _childSessionService.BeginSessionOperation(cancellationToken);

        // 上次异常退出可能留下尚未恢复的启动项。恢复失败只记录日志，
        // 不阻止用户启动；恢复流程会在后续连接/退出时继续尝试。
        try
        {
            var recovery = await Task.Run(_childSessionService.RecoverStartupIsolationBeforeConnect);
            if (recovery is { Success: false })
            {
                AppLog.Warn("连接前恢复开机启动项失败，继续启动：" + recovery.Message);
            }
        }
        catch (Exception exception)
        {
            AppLog.Warn("连接前恢复开机启动项异常，继续启动。", exception);
        }

        // 代理同步失败同样不阻塞连接；代理未就绪只影响 MCP/热键，
        // 分身本身仍可以正常建立。
        try
        {
            operation.Token.ThrowIfCancellationRequested();
            var synced = await Task.Run(() => SyncSessionAgent(startInChildSession: false), operation.Token);
            // 令牌不能中断已开始的同步；它返回 false 时先看用户是否已注销。
            operation.Token.ThrowIfCancellationRequested();
            if (!synced)
            {
                AppLog.Warn("连接前同步分身代理失败，继续启动；分身端功能可能暂不可用。");
            }
        }
        catch (OperationCanceledException)
        {
            // 注销/取消不是错误：安静结束本次启动，不再弹失败提示。
            AppLog.Info("连接前准备已取消，跳过本次启动。");
            return false;
        }

        _startRequested = true;
        IsConnectionPromptVisible = false;
        try
        {
            if (disclose)
            {
                DiscloseSystemChangeOnce();
            }
            else
            {
                AcceptSystemChangeNoticeSilently();
            }

            operation.Token.ThrowIfCancellationRequested();
            return await _childSessionService.StartAsync(operation.Token, background: false);
        }
        catch (OperationCanceledException)
        {
            // 注销或退出取消整次启动，不再显示成连接故障。
            return false;
        }
        catch (Exception exception)
        {
            if (showErrors)
            {
                ShowError(exception);
            }
            else
            {
                AppLog.Warn("MCP 启动分身失败。", exception);
            }

            return false;
        }
        finally
        {
            _startRequested = false;
            UpdateConnectionStatus();
        }
    }

    /// <summary>
    /// MCP 无人值守启动时不能弹首启提示，也不能替用户确认已经看到提示；
    /// 保留未告知状态，让后续从界面启动时仍会显示系统级改动说明。
    /// </summary>
    private void AcceptSystemChangeNoticeSilently()
    {
        if (!_settings.Current.ChildSessionNoticeAccepted)
        {
            AppLog.Info("MCP 首次启动：保留系统级设置告知，等待用户从界面启动时显示。");
        }
    }

    /// <summary>
    /// 把异步操作切到 UI 线程执行；已经在 UI 线程时直接运行。
    /// </summary>
    private static Task<T> InvokeOnUiAsync<T>(
        Func<Task<T>> action,
        CancellationToken cancellationToken)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            return action();
        }

        return dispatcher
            .InvokeAsync(action, DispatcherPriority.Normal, cancellationToken)
            .Task
            .Unwrap();
    }

    /// <summary>
    /// 首次启动时，把「会修改系统级设置」这件事明确告诉用户。
    ///
    /// 这一步不能省：`WTSEnableChildSessions(true)` 是持久设置，重启后依然生效，
    /// 用户有权在第一次动手之前就知道，而不是事后从 README 里读到。
    ///
    /// 但它只是告知，不是启动条件：弹窗不等待、也没有「取消」，不会以任何理由
    /// 拦住用户点下的启动。
    /// </summary>
    private void DiscloseSystemChangeOnce()
    {
        if (_settings.Current.ChildSessionNoticeAccepted)
        {
            return;
        }

        _settings.Current.ChildSessionNoticeAccepted = true;
        _settings.SaveSoon();
        Dialogs.ShowError(
            Locale.Get("Startup.FirstRun.Message"),
            Locale.Get("Startup.FirstRun.Title"));
    }

    [RelayCommand]
    private void Hide()
    {
        Execute(_childSessionService.HideWindow);
    }

    [RelayCommand(CanExecute = nameof(CanUseSessionNavigation))]
    private void SwitchWindow()
    {
        if (!RejectSessionNavigationWhileWatchMode())
        {
            return;
        }

        Execute(_childSessionService.ShowChildSessionTaskView);
    }

    private bool CanUseSessionNavigation() => !IsWatchModeEnabled;

    /// <summary>
    /// 观看模式锁住 RDP 输入窗口时，切换窗口/桌面视图都要发送系统组合键。
    /// XAML 的 CanExecute 只是按钮提示，代码后置仍可直接 Execute，所以这里再守一道。
    /// </summary>
    private bool RejectSessionNavigationWhileWatchMode()
    {
        if (!IsWatchModeEnabled)
        {
            return true;
        }

        ShowNotification(
            Locale.Get("Notify.WatchMode.NavigationBlocked.Title"),
            Locale.Get("Notify.WatchMode.NavigationBlocked.Message"),
            InfoBarSeverity.Informational);
        return false;
    }

    /// <summary>
    /// 选择要在分身中运行的程序；对话框左下角可选择是否以管理员权限启动。
    /// </summary>
    [RelayCommand]
    private async Task SelectTargetProgramAsync()
    {
        var selection = await SelectProgramDialog.ShowAsync(
            Application.Current?.MainWindow,
            initialPath: null,
            initialRunAsAdministrator: false);
        if (selection is not { } picked)
        {
            return;
        }

        if (!await AddLaunchTargetAsync(picked.Path, picked.RunAsAdministrator))
        {
            return;
        }

        ShowNotification(
            Locale.Get("Notify.TargetSelected.Title"),
            Locale.Format("Notify.TargetSelected.Message", Path.GetFileName(picked.Path)),
            InfoBarSeverity.Success);
    }

    /// <summary>
    /// 打开「启动管理」。
    /// </summary>
    [RelayCommand]
    private void OpenLaunchManager()
    {
        if (_launchManagerWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        _launchManagerWindow = LaunchManagerWindow.Create(this);
        _launchManagerWindow.Closed += (_, _) => _launchManagerWindow = null;
        Dialogs.Show(_launchManagerWindow);
    }

    /// <summary>
    /// 串流端被后台恢复循环成功拉起。
    /// </summary>
    private void OnStreamerRecovered(object? sender, EventArgs e)
    {
        void Notify()
        {
            _uuViewLockService.RequestCheck();
            ShowNotification(
                Locale.Get("Uu.Recovered.Title"),
                Locale.Get("Uu.Recovered.Message"),
                InfoBarSeverity.Success,
                TimeSpan.FromSeconds(8));
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        if (!dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(new Action(Notify));
            return;
        }

        Notify();
    }

    /// <summary>
    /// 在分身中立即启动一条已配置的目标程序。
    /// </summary>
    [RelayCommand]
    private async Task LaunchConfiguredTargetAsync(LaunchTargetItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Path))
        {
            return;
        }

        if (item.RunAsAdministrator)
        {
            // 确认框是非模态的，确认期间启动管理仍可修改同一条目。先把用户
            // 实际看到的路径/参数快照下来，确认后只启动这份快照。
            var confirmedTarget = new LaunchTarget
            {
                Path = item.Path,
                Arguments = item.Arguments,
                WorkingDirectory = item.WorkingDirectory,
                RunAsAdministrator = true,
                LaunchOnConnect = item.LaunchOnConnect,
                ElevatedLaunchConsent = item.Model.ElevatedLaunchConsent
            };

            var details = string.Empty;
            if (!string.IsNullOrWhiteSpace(confirmedTarget.Arguments))
            {
                details += Locale.Format(
                    "Startup.ElevatedConfirm.Arguments",
                    confirmedTarget.Arguments);
            }
            if (!string.IsNullOrWhiteSpace(confirmedTarget.WorkingDirectory))
            {
                details += Locale.Format(
                    "Startup.ElevatedConfirm.WorkingDirectory",
                    confirmedTarget.WorkingDirectory);
            }
            var confirmed = await Dialogs.ConfirmAsync(
                Locale.Format(
                    "Startup.ElevatedLaunch.Message",
                    confirmedTarget.Path,
                    details),
                Locale.Get("Startup.ElevatedLaunch.Title"));
            if (!confirmed)
            {
                return;
            }

            await ExecuteAsync(() => _childSessionService.LaunchTargetAsync(confirmedTarget));
            return;
        }

        await ExecuteAsync(() => _childSessionService.LaunchTargetAsync(item.Model));
    }

    /// <summary>
    /// 开关 MCP 桌面控制。默认关闭，开启后只监听 IPv4 环回地址。
    /// </summary>
    [RelayCommand]
    private void ToggleMcpControl()
    {
        var enabling = !McpEnabled;

        if (!enabling)
        {
            // 关闭同样必须走统一安全路径：stop 抛错时仍要落盘 false、刷新 UI，
            // 并重新同步分身代理，不能因为一次 Dispose 异常跳过后续清理。
            if (_mcpEnablementCoordinator.Disable(
                    Locale.Get("Notify.McpDisableFailed.Title"),
                    Locale.Get("Notify.McpDisableFailed.Message"),
                    notifyUser: true))
            {
                ShowNotification(
                    Locale.Get("Notify.McpDisabled.Title"),
                    Locale.Get("Notify.McpDisabled.Message"),
                    InfoBarSeverity.Informational);
            }

            return;
        }

        _mcpTokenRotationNoticeShown = false;
        if (!_mcpEnablementCoordinator.Enable(
                Locale.Get("Notify.McpFailed.Title"),
                "MCP 已启动，但分身控制通道安装失败。"))
        {
            return;
        }

        // 令牌轮换警告优先展示；否则紧随其后的成功通知会把它覆盖。
        if (!_mcpTokenRotationNoticeShown)
        {
            ShowNotification(
                Locale.Get("Notify.McpEnabled.Title"),
                Locale.Format(
                    "Notify.McpEnabled.Message",
                    _mcpServer?.Port ?? _settings.Current.Mcp.Port),
                InfoBarSeverity.Success,
                TimeSpan.FromSeconds(7));
        }
    }

    /// <summary>
    /// 切换是否允许 MCP 使用宿主侧 RDP 截图（含 auto 模式的 RDP 回退）。
    /// </summary>
    [RelayCommand]
    private void ToggleMcpAllowRdpScreenshot()
    {
        AllowRdpScreenshot = !AllowRdpScreenshot;
        _settings.Current.Mcp.AllowRdpScreenshot = AllowRdpScreenshot;
        _settings.SaveSoon();
    }

    /// <summary>
    /// 切换纯文本模式：MCP 不再返回截图图像，但保留 UIA、窗口和动作结果。
    /// </summary>
    [RelayCommand]
    private void ToggleMcpTextOnly()
    {
        McpTextOnly = !McpTextOnly;
        _settings.Current.Mcp.TextOnly = McpTextOnly;
        _settings.SaveSoon();
    }

    /// <summary>
    /// 切换是否自动允许 MCP 提权操作；值保存在受保护的令牌文件中。
    /// </summary>
    [RelayCommand]
    private void ToggleMcpElevated()
    {
        var target = !AllowMcpElevated;
        try
        {
            var state = McpTokenStore.SetAllowElevated(_settings.SettingsPath, target);
            AdoptMcpTokenState(state);
        }
        catch (Exception exception)
        {
            AppLog.Warn("保存 MCP 提权开关失败。", exception);
            // 菜单已经先切换了勾选状态；持久化失败时通知绑定回到真实值。
            OnPropertyChanged(nameof(AllowMcpElevated));
            ShowError(exception);
        }
    }

    /// <summary>
    /// 复制可直接粘贴到 MCP 客户端配置里的 JSON。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCopyMcpClientConfig))]
    private void CopyMcpClientConfig()
    {
        if (_mcpServer is null || !_mcpServer.IsListening)
        {
            return;
        }

        try
        {
            var config = new Dictionary<string, object>
            {
                ["mcpServers"] = new Dictionary<string, object>
                {
                    ["desktop-twin"] = new Dictionary<string, object>
                    {
                        ["type"] = "http",
                        ["url"] = _mcpServer.Endpoint,
                        ["headers"] = new Dictionary<string, string>
                        {
                            ["Authorization"] = "Bearer " + _mcpAccessToken
                        }
                    }
                }
            };

            var json = JsonSerializer.Serialize(
                config,
                new JsonSerializerOptions { WriteIndented = true });
            Clipboard.SetText(json);
            ShowNotification(
                Locale.Get("Notify.McpConfigCopied.Title"),
                Locale.Get("Notify.McpConfigCopied.Message"),
                InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
    }

    private void AdoptMcpTokenState(McpTokenStore.McpTokenState state)
    {
        AllowMcpElevated = state.AllowElevated;
        if (string.Equals(state.Token, _mcpAccessToken, StringComparison.Ordinal))
        {
            return;
        }

        if (_mcpServer is not null)
        {
            try
            {
                _mcpServer.Dispose();
            }
            catch (Exception exception)
            {
                // 停止未确认成功时保留引用，后续 Stop/重试仍能访问它；
                // 不要在这个状态下启动第二个监听器。
                AppLog.Warn("令牌轮换后停止旧 MCP 监听器失败，保留旧实例。", exception);
                _mcpEnablementCoordinator.RollbackAfterFailure(
                    Locale.Get("Notify.McpFailed.Title"),
                    exception.GetBaseException().Message,
                    notifyUser: false,
                    failureException: exception);
                return;
            }

            _mcpServer = null;
            IsMcpListening = false;
        }

        _mcpAccessToken = state.Token;
        _settings.Current.Mcp.AccessToken = state.Token;

        if (McpEnabled)
        {
            try
            {
                ApplyMcpService(
                    notifyUser: false,
                    notifySuccess: false,
                    rollbackOnFailure: false);
            }
            catch (Exception exception)
            {
                // 旧监听器已经停止，替换启动失败时必须走统一回滚，
                // 不能把 MCP 留在“已启用但没有监听器”的状态。
                AppLog.Error("令牌轮换后重启 MCP 失败，将回滚。", exception);
                _mcpEnablementCoordinator.RollbackAfterFailure(
                    Locale.Get("Notify.McpFailed.Title"),
                    exception.GetBaseException().Message,
                    notifyUser: false,
                    failureException: exception);
            }
        }
        else
        {
            UpdateMcpStatus();
            if (!_mcpTokenRotationNoticeShown)
            {
                _mcpTokenRotationNoticeShown = NotifyIfMcpTokenRotated();
            }
        }
    }

    /// <summary>
    /// MCP 提权请求的显式授权入口。同一时间只显示一个授权窗口。
    /// </summary>
    private async Task<bool> RequestMcpElevationAsync(
        McpElevationRequest request,
        CancellationToken cancellationToken)
    {
        await _mcpElevationConsentGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (AllowMcpElevated)
            {
                return true;
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return false;
            }

            if (dispatcher.CheckAccess())
            {
                return await ShowMcpElevationDialogAsync(request, cancellationToken).ConfigureAwait(false);
            }

            var operation = dispatcher.InvokeAsync(
                () => ShowMcpElevationDialogAsync(request, cancellationToken),
                DispatcherPriority.Normal,
                cancellationToken);
            return await (await operation.Task.ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            _mcpElevationConsentGate.Release();
        }
    }

    private async Task<bool> ShowMcpElevationDialogAsync(
        McpElevationRequest request,
        CancellationToken cancellationToken)
    {
        using var consentTimeout =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        consentTimeout.CancelAfter(McpElevationConsentTimeout);

        var result = await Dialogs.ConfirmWithCheckboxAsync(
            Locale.Get("Mcp.Elevation.Message"),
            request.Details,
            Locale.Get("Mcp.Elevation.Title"),
            Locale.Get("Mcp.Elevation.Allow"),
            Locale.Get("Mcp.Elevation.DontAsk"),
            Locale.Get("Common.Cancel"),
            consentTimeout.Token).ConfigureAwait(true);

        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (consentTimeout.IsCancellationRequested)
        {
            AppLog.Info("MCP 提权授权等待超过 60 秒，已按拒绝处理。");
            return false;
        }

        if (result.Confirmed && result.Checked)
        {
            try
            {
                var state = McpTokenStore.SetAllowElevated(_settings.SettingsPath, true);
                AdoptMcpTokenState(state);
            }
            catch (Exception exception)
            {
                // 允许本次操作，但自动允许写入失败；下次仍会询问。
                AppLog.Warn("保存 MCP 提权开关失败，本次授权仍然有效。", exception);
                ShowNotification(
                    Locale.Get("Notify.McpElevationSaveFailed.Title"),
                    Locale.Get("Notify.McpElevationSaveFailed.Message"),
                    InfoBarSeverity.Warning,
                    TimeSpan.FromSeconds(8));
            }
        }

        return result.Confirmed;
    }

    /// <summary>
    /// UU 视角切换菜单文本。
    /// </summary>
    public string UuViewSwitchMenuHeader => UuViewSwitchEnabled
        ? Locale.Format("Menu.UuSwitch.Enabled", UuHotkeyText)
        : Locale.Get("Menu.UuSwitch.Disabled");

    /// <summary>
    /// 自动登录菜单文本。
    /// </summary>
    public string AutoLoginMenuHeader => AutoLoginEnabled
        ? Locale.Get("Menu.AutoLogin.Enabled")
        : Locale.Get("Menu.AutoLogin.Disabled");

    /// <summary>
    /// MCP 菜单文本。
    /// </summary>
    public string McpMenuHeader => McpEnabled
        ? Locale.Get("Menu.Mcp.Enabled")
        : Locale.Get("Menu.Mcp.Disabled");

    /// <summary>
    /// 是否已有可复制的 MCP 端点。
    /// </summary>
    public bool CanCopyMcpClientConfig => IsMcpListening && _mcpServer is not null;

    /// <summary>
    /// 当前 UU 切换热键的可读文本。
    /// </summary>
    public string UuHotkeyText =>
        GlobalHotkeyService.Format(_settings.Current.Automation.UuViewSwitchHotkey);

    /// <summary>
    /// 把窗口交给 ViewModel，用于注册全局热键。窗口创建后调用一次。
    /// </summary>
    /// <param name="window">主窗口。</param>
    internal void AttachWindow(Window window)
    {
        _hotkeyWindow = window;
        var mcpApplied = ApplyMcpService(notifyUser: false, notifySuccess: false);
        // 注册热键必须留在 UI 线程；分身端安装会替换文件、写 ACL 和计划任务，
        // 统一延后到用户点击启动后的后台连接准备阶段。
        var agentReady = ApplyUuHotkey(notifySuccess: false, syncSessionAgent: false);
        if (mcpApplied && McpEnabled && !agentReady)
        {
            RollbackMcpEnablement(
                Locale.Get("Notify.McpFailed.Title"),
                "MCP 已启动，但分身控制通道安装失败。",
                notifyUser: true);
        }

        // 应用启动时如果分身会话已经存在，启动预检不会再次执行；此时必须补一次
        // 代理参数同步，否则看门狗重启代理时可能拿不到 MCP 控制管道。
        if (mcpApplied && McpEnabled && _childSessionService.HasActiveChildSession())
        {
            _ = Task.Run(() =>
            {
                try
                {
                    if (!SyncSessionAgent(startInChildSession: true))
                    {
                        AppLog.Warn("启动时补做分身端参数同步未完成。");
                    }
                }
                catch (Exception exception)
                {
                    AppLog.Warn("启动时补做分身端参数同步失败。", exception);
                }
            });
        }
    }

    /// <summary>
    /// 窗口关闭时释放热键与后台服务。
    /// </summary>
    internal void Detach()
    {
        _childSessionService.DesktopSizeChanged -= OnDesktopSizeChanged;
        try
        {
            StopMcpService();
        }
        catch (Exception exception)
        {
            // 关闭流程已无法再向 UI 回滚；记录后继续释放代理和热键，
            // 不能因一个 listener 的 Dispose 异常漏掉其余进程内资源。
            AppLog.Error("关闭窗口时停止 MCP 监听器失败。", exception);
        }

        _globalHotkey?.Dispose();
        _globalHotkey = null;
        _sessionAgent.SwitchRequested -= OnSessionAgentSwitchRequested;
        _sessionAgent.ElevationFallback -= OnSessionAgentElevationFallback;
        _sessionAgent.Dispose();
        _uuViewSwitchService.StreamerRecovered -= OnStreamerRecovered;
        _uuViewLockService.MonitoringFailed -= OnUuViewLockMonitoringFailed;
        _uuViewLockService.Dispose();
        _uuViewSwitchService.Dispose();
    }

    /// <summary>
    /// 重启 UU 的串流服务。
    ///
    /// 用于「快速连续切换之后，手机上的 UU 显示设备离线」的情况：
    /// 切换要靠结束串流端来实现，短时间内连续结束会被 UU 服务当成连续崩溃而进入
    /// 重启退避，之后它不再拉起串流端。重启服务可以清掉这个状态。
    /// </summary>
    [RelayCommand]
    private async Task RepairUuStreamingAsync()
    {
        if (_uuSwitchInProgress)
        {
            return;
        }

        _uuSwitchInProgress = true;
        try
        {
            ShowNotification(
                Locale.Get("Uu.Repair.Title"),
                Locale.Get("Uu.Repair.Message"),
                InfoBarSeverity.Informational,
                TimeSpan.FromSeconds(30));

            var result = await _uuViewSwitchService.RestartStreamerServiceAsync(CancellationToken.None);
            AppLog.Info($"UU 串流修复：{(result.Success ? "成功" : "失败")} —— {result.Message}");
            ShowNotification(
                result.Success
                    ? Locale.Get("Uu.Repair.Done")
                    : Locale.Get("Uu.Repair.Failed"),
                result.Message,
                result.Success ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                TimeSpan.FromSeconds(10));
        }
        finally
        {
            _uuSwitchInProgress = false;
            _uuViewLockService.RequestCheck();
        }
    }

    /// <summary>
    /// 立即执行一次视角切换。菜单项和热键走同一条路径。
    /// </summary>
    [RelayCommand]
    private async Task TriggerUuViewSwitchAsync()
    {
        if (!UuViewSwitchEnabled || _uuSwitchInProgress)
        {
            return;
        }

        _uuSwitchInProgress = true;
        try
        {
            // 「正在切换」要贯穿整个切换过程（断开、杀串流端、等 UU 重新挑会话，
            // 可能长达 30 秒）。之前只显示 3 秒，窗口还原进全屏时提示早就没了，
            // 用户看到的是「无任何提示直接进全屏」。
            ShowNotification(
                Locale.Get("Uu.Switching.Title"),
                Locale.Get("Uu.Switching.Message"),
                InfoBarSeverity.Informational,
                TimeSpan.FromSeconds(35));

            var result = await _uuViewSwitchService.ToggleAsync(CancellationToken.None);

            // 结果必须落日志：这次实测里切换的成败只出现在界面上，
            // 排障时只能从「有没有杀串流端」间接猜，代价太高。
            AppLog.Info(
                $"视角切换结束：{(result.Success ? "成功" : "失败")} —— {result.Message}");

            if (result.Success)
            {
                // 用户主动切换：新的落点就是「正确位置」，不更新的话下一轮锁定会把它纠正回去。
                _uuViewLockService.RebaseTo(result.Target);
            }

            ShowNotification(
                result.Success
                    ? Locale.Get("Uu.Done.Title")
                    : Locale.Get("Uu.Failed.Title"),
                result.Message,
                result.Success ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                TimeSpan.FromSeconds(8));

            // 切到「整台电脑」的收尾会把窗口最小化（分身挂后台），
            // InfoBar 在最小化的窗口里根本看不见——托盘气泡是唯一的可见通道。
            // 切回分身时窗口会还原，InfoBar 可见，气泡只是顺手多一层保险。
            if (!_childSessionService.IsDesktopVisible)
            {
                App.ShowTrayBalloon(
                    result.Success
                        ? Locale.Get("Uu.Done.Title")
                        : Locale.Get("Uu.Failed.Title"),
                    result.Message);
            }
        }
        finally
        {
            _uuSwitchInProgress = false;
            _uuViewLockService.RequestCheck();
        }
    }

    /// <summary>
    /// 启用 / 关闭 UU 视角锁定。
    ///
    /// 只开锁定时不注册热键、不安装分身内代理——那种用法只在主机上操作，
    /// 记录值固定为电脑主机。
    /// </summary>
    [RelayCommand]
    private void ToggleUuViewLock()
    {
        UuViewLockEnabled = !UuViewLockEnabled;
        _settings.Current.Automation.UuViewLockEnabled = UuViewLockEnabled;
        _settings.SaveSoon();
        ApplyUuViewLock();
    }

    private void ApplyUuViewLock()
    {
        try
        {
            _uuViewLockService.SetEnabled(UuViewLockEnabled, UuViewSwitchEnabled);
        }
        catch (Exception exception)
        {
            OnUuViewLockMonitoringFailed(this, exception);
        }
    }

    private void OnUuViewLockMonitoringFailed(object? sender, Exception exception)
    {
        AppLog.Warn("UU 视角锁定事件监听失败。", exception);
        UuViewLockEnabled = false;
        _settings.Current.Automation.UuViewLockEnabled = false;
        _settings.SaveSoon();
        ShowNotification(Locale.Get("Notify.UuLockFailed.Title"),
            Locale.Get("Notify.UuLockFailed.Message"), InfoBarSeverity.Warning);
    }

    /// <summary>
    /// 启用 / 关闭 UU 视角切换热键。
    /// </summary>
    [RelayCommand]
    private void ToggleUuViewSwitch()
    {
        UuViewSwitchEnabled = !UuViewSwitchEnabled;
        _settings.Current.Automation.UuViewSwitchEnabled = UuViewSwitchEnabled;
        _settings.SaveSoon();

        // 锁定基线依赖「视角切换」是否开启：两个都开时记录当前会话，只开锁定时固定主机。
        ApplyUuViewLock();

        if (UuViewSwitchEnabled)
        {
            ApplyUuHotkey(notifySuccess: true);
            return;
        }

        // 关闭热键不只是注销主窗口的 RegisterHotKey，还必须把禁用状态同步到
        // 分身端代理。否则已经运行在子会话里的代理仍会接住 UU 热键并请求切换，
        // 表现为“菜单明明显示已关闭，热键却还能用”。
        if (!ApplyUuHotkey(notifySuccess: false))
        {
            AppLog.Warn("UU 视角切换已关闭，但分身端热键代理未能同步禁用；将忽略迟到的代理切换请求。");
        }
        ShowNotification(
                Locale.Get("Notify.UuDisabled.Title"),
                Locale.Get("Notify.UuDisabled.Message"),
            InfoBarSeverity.Informational);
    }

    /// <summary>
    /// 录制新的切换热键。
    /// </summary>
    [RelayCommand]
    private async Task ConfigureUuHotkeyAsync()
    {
        var current = _settings.Current.Automation.UuViewSwitchHotkey;
        if (await HotkeyDialog.ShowAsync(current) is not { } combination)
        {
            return;
        }

        _settings.Current.Automation.UuViewSwitchHotkey = combination;
        _settings.SaveSoon();
        OnPropertyChanged(nameof(UuHotkeyText));
        OnPropertyChanged(nameof(UuViewSwitchMenuHeader));

        // 录了热键就是要用它：顺手把开关打开，省得用户再找一次菜单。
        UuViewSwitchEnabled = true;
        _settings.Current.Automation.UuViewSwitchEnabled = true;
        _settings.SaveSoon();
        ApplyUuHotkey(notifySuccess: true);
    }

    /// <summary>
    /// 全屏时提示「分身分辨率与屏幕分辨率不一致」。
    /// </summary>
    /// <param name="screenWidth">屏幕物理宽度。</param>
    /// <param name="screenHeight">屏幕物理高度。</param>
    internal void NotifyFullscreenResolution(int screenWidth, int screenHeight)
    {
        var session = _settings.Current.Session;
        if (session.DesktopWidth == screenWidth && session.DesktopHeight == screenHeight)
        {
            return;
        }

        ShowNotification(
                Locale.Get("Notify.ResolutionMismatch.Title"),
                Locale.Format(
                    "Notify.ResolutionMismatch.Message",
                    session.DesktopWidth,
                    session.DesktopHeight,
                    screenWidth,
                    screenHeight),
            InfoBarSeverity.Warning,
            TimeSpan.FromSeconds(12));
    }

    /// <summary>
    /// 分身分辨率被改动（菜单里改的，或检测到分身内部自己改的）。
    /// 刷新分辨率菜单的勾选状态与状态栏文本。
    /// </summary>
    private void OnDesktopSizeChanged(object? sender, EventArgs e)
    {
        NotifyResolutionChanged();
    }

    /// <summary>
    /// 打开诊断与修复面板。已经打开时把它叫到前面并刷新一次。
    /// </summary>
    [RelayCommand]
    private void OpenDiagnostics() => ShowDiagnostics(showAll: false);

    /// <summary>
    /// 打开「全部检查项」视图：把当前没有触发的检查也列出来。
    ///
    /// 入口是「按住 Shift 点诊断与修复」。正常视图只列当前存在的问题，
    /// 想核对某条文案（尤其是改翻译）时根本看不到它——这个视图补上这一块。
    /// 不带 [RelayCommand]：它需要参数，由菜单项的 Click 事件直接调用。
    /// </summary>
    /// <param name="showAll">是否列出未触发的检查项。</param>
    /// <param name="startupFailure">
    /// true 表示这次是被「启动失败」带进来的：面板顶部会显示「启动失败」与下一步引导。
    /// </param>
    /// <param name="credentialHint">
    /// true 表示补一条「密码可能不正确」的运行时结论。只有连接失败后的现场才传 true。
    /// </param>
    internal void ShowDiagnostics(
        bool showAll,
        bool startupFailure = false,
        bool credentialHint = false)
    {
        if (_diagnosticsWindow is { IsLoaded: true } existing)
        {
            if (startupFailure)
            {
                existing.MarkStartupFailure();
            }

            existing.SetCredentialHint(credentialHint);
            existing.RefreshNow();
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        var window = new DiagnosticsWindow(showAll, startupFailure, credentialHint);
        window.PasswordSetupRequested += OnPasswordSetupRequested;
        window.Closed += (_, _) => _diagnosticsWindow = null;
        _diagnosticsWindow = window;
        Dialogs.Show(window);
    }

    /// <summary>
    /// 打开「自动登录方式」对话框：让用户在本程序自动登录与 Windows 系统自动登录之间自己选。
    ///
    /// 已经启用本程序的自动登录时不再弹这个对话框：里面那个「启用自动登录」按钮
    /// 对着已经启用的用户是废话，用户点进来通常就是想换密码——直接复用
    /// 「设置登录密码」的弹窗。（系统自动登录有单独的菜单项，不受影响。）
    /// </summary>
    [RelayCommand]
    private async Task ShowAutoLoginOptionsAsync()
    {
        var autoLogin = _childSessionService.AutoLogin;
        if (autoLogin is null)
        {
            ShowNotification(Locale.Get("AutoLogin.Unavailable.Title"), Locale.Get("AutoLogin.Unavailable.Message"), InfoBarSeverity.Warning);
            return;
        }

        if (AutoLoginEnabled)
        {
            await TrySaveAndVerifyPasswordAsync();
            return;
        }

        var systemEnabled = autoLogin.IsSystemAutoLoginEnabled(out var systemUser);
        var choice = await AutoLoginDialog.ShowAsync(
            AutoLoginEnabled,
            HasAutoLoginPassword,
            autoLogin.UserName,
            systemEnabled,
            systemUser);

        switch (choice)
        {
            case AutoLoginDialog.Choice.EnableAppAutoLogin:
                if (!HasAutoLoginPassword && !await TrySaveAndVerifyPasswordAsync())
                {
                    return;
                }

                EnableAppAutoLogin();
                break;

            case AutoLoginDialog.Choice.OpenSystemAutoLogin:
                OpenSystemAutoLoginSettings();
                break;
        }
    }

    /// <summary>
    /// 直接打开 Windows 的 netplwiz，配置系统级自动登录。
    /// </summary>
    [RelayCommand]
    private void OpenSystemAutoLoginSettings()
    {
        var autoLogin = _childSessionService.AutoLogin;
        if (autoLogin is null)
        {
            return;
        }

        if (!autoLogin.TryOpenSystemAutoLoginSettings(out var error))
        {
            ShowNotification(Locale.Get("AutoLogin.OpenFailed.Title"), error, InfoBarSeverity.Warning, TimeSpan.FromSeconds(7));
            return;
        }

        ShowNotification(
                Locale.Get("AutoLogin.SystemOpened.Title"),
                Locale.Get("AutoLogin.SystemOpened.Message"),
            InfoBarSeverity.Informational,
            TimeSpan.FromSeconds(12));
    }

    /// <summary>
    /// 启用本程序自带的自动登录（调用方负责先确保密码已保存）。
    /// </summary>
    private void EnableAppAutoLogin()
    {
        var autoLogin = _childSessionService.AutoLogin;
        AutoLoginEnabled = true;
        _settings.Current.Automation.AutoLoginEnabled = true;
        _settings.SaveSoon();
        ShowNotification(
                Locale.Get("AutoLogin.Enabled.Title"),
                Locale.Format("AutoLogin.Enabled.Message", autoLogin?.UserName),
            InfoBarSeverity.Success,
            TimeSpan.FromSeconds(7));
    }

    /// <summary>
    /// 启用 / 关闭分身自动登录。
    /// </summary>
    [RelayCommand]
    private async Task ToggleAutoLoginAsync()
    {
        var autoLogin = _childSessionService.AutoLogin;
        if (autoLogin is null)
        {
            ShowNotification(Locale.Get("AutoLogin.Unavailable.Title"), Locale.Get("AutoLogin.Unavailable.Message"), InfoBarSeverity.Warning);
            return;
        }

        if (AutoLoginEnabled)
        {
            AutoLoginEnabled = false;
            _settings.Current.Automation.AutoLoginEnabled = false;
            _settings.SaveSoon();
            ShowNotification(
                Locale.Get("AutoLogin.Disabled.Title"),
                Locale.Get("AutoLogin.Disabled.Message"),
                InfoBarSeverity.Informational);
            return;
        }

        // 没有密码就先要一个：只开开关不存密码，等于开了个没用的开关。
        if (!autoLogin.HasStoredPassword && !await TrySaveAndVerifyPasswordAsync())
        {
            return;
        }

        EnableAppAutoLogin();
    }

    /// <summary>
    /// 启用/关闭“自动填充凭证框”。默认关闭；关闭时仍保留自动登录的
    /// 主路径（RDP 直接提交凭据），只是不再用 UI Automation 填系统弹窗。
    /// </summary>
    [RelayCommand]
    private void ToggleAutoFillCredentialDialog()
    {
        AutoFillCredentialDialogEnabled = !AutoFillCredentialDialogEnabled;
        _settings.Current.Automation.AutoFillCredentialDialogEnabled =
            AutoFillCredentialDialogEnabled;
        _settings.SaveSoon();
    }

    /// <summary>
    /// 设置（或更新）自动登录密码，并立即校验一次。
    /// </summary>
    [RelayCommand]
    private async Task SetAutoLoginPasswordAsync()
    {
        _ = await TrySaveAndVerifyPasswordAsync();
    }

    /// <summary>
    /// 清除已保存的自动登录密码，并关闭自动登录。
    /// </summary>
    [RelayCommand]
    private void ClearAutoLoginPassword()
    {
        var autoLogin = _childSessionService.AutoLogin;
        var cleared = autoLogin?.ClearPassword() ?? true;

        // 关闭自动登录和删除凭据是两件事：删除失败也要关掉开关，
        // 但不能对用户谎报「已清除」，否则下次启用时旧密码又会被静默使用。
        HasAutoLoginPassword = autoLogin?.HasStoredPassword == true;
        AutoLoginEnabled = false;
        _settings.Current.Automation.AutoLoginEnabled = false;
        _settings.SaveSoon();

        ShowNotification(
            Locale.Get(cleared ? "AutoLogin.Cleared.Title" : "AutoLogin.ClearFailed.Title"),
            Locale.Get(cleared ? "AutoLogin.Cleared.Message" : "AutoLogin.ClearFailed.Message"),
            cleared ? InfoBarSeverity.Informational : InfoBarSeverity.Warning);
    }

    /// <summary>
    /// 弹出密码框，在**弹窗内**完成校验，验证通过才保存。
    ///
    /// 校验用 <c>LogonUser</c> 的交互式登录（LOGON32_LOGON_INTERACTIVE）：不弹系统框、
    /// 不创建进程；对微软账户会先比对本机缓存，不匹配时联网校验并回写缓存，
    /// 因此云端改密后也能直接得到真实结论，顺带把缓存修好。
    ///
    /// 失败时窗口保持打开、显示原因，密码不落盘——避免把错密码存进去覆盖原来的正确密码。
    /// </summary>
    /// <returns>验证通过并保存成功返回 true。</returns>
    private async Task<bool> TrySaveAndVerifyPasswordAsync()
    {
        var autoLogin = _childSessionService.AutoLogin;
        if (autoLogin is null)
        {
            return false;
        }

        var result = await PasswordDialog.ShowAsync(
            autoLogin.UserName,
            confirmText: null,
            autoLogin.StoredAccountNames,
            async password =>
            {
                var (check, errorCode) = await Task.Run(() =>
                {
                    var outcome = autoLogin.VerifyPassword(password, out var code);
                    return (outcome, code);
                });

                if (check != AutoLoginService.PasswordCheckResult.Valid)
                {
                    return PasswordValidationResult.Fail(BuildVerifyFailureMessage(check, errorCode));
                }

                // 只有验证通过才落盘；失败时原有密码保持不变。
                return autoLogin.SavePassword(password)
                    ? PasswordValidationResult.Ok()
                    : PasswordValidationResult.Fail(Locale.Get("AutoLogin.SaveFailed.Message"));
            });

        if (result is null)
        {
            return false;
        }

        HasAutoLoginPassword = true;

        ShowNotification(
            Locale.Get("AutoLogin.VerifyOk.Title"),
            Locale.Get("AutoLogin.VerifyOk.Message"),
            InfoBarSeverity.Success,
            TimeSpan.FromSeconds(7));
        return true;
    }

    /// <summary>
    /// 把校验失败翻译成一句可执行的话，显示在密码框下面。
    ///
    /// 1326 已用交互式登录校验过（会对微软账户联网验证），所以「密码错」与「网络不通」
    /// 会得到同一个错误码，文案把这两种可能一起说清楚，而不是断言密码错了。
    /// </summary>
    private static string BuildVerifyFailureMessage(
        AutoLoginService.PasswordCheckResult result,
        int errorCode)
    {
        return result switch
        {
            AutoLoginService.PasswordCheckResult.AccountDisabled =>
                        Locale.Get("AutoLogin.Verify.AccountDisabled"),
            AutoLoginService.PasswordCheckResult.AccountLocked =>
                        Locale.Get("AutoLogin.Verify.AccountLocked"),
            AutoLoginService.PasswordCheckResult.PasswordMustChange =>
                        Locale.Get("AutoLogin.Verify.MustChangePassword"),
            AutoLoginService.PasswordCheckResult.PasswordExpired =>
                        Locale.Get("AutoLogin.Verify.PasswordExpired"),
            AutoLoginService.PasswordCheckResult.AccountRestricted =>
                        Locale.Get("AutoLogin.Verify.AccountRestricted"),
            AutoLoginService.PasswordCheckResult.InvalidPassword =>
                        Locale.Get("AutoLogin.Verify.BadPassword"),
            _ =>
                        Locale.Format("AutoLogin.Verify.Unknown", errorCode)
        };
    }

    /// <summary>
    /// 注册或注销 UU 切换热键。
    /// </summary>
    /// <param name="notifySuccess">注册成功时是否提示用户。</param>
    /// <param name="syncSessionAgent">
    /// 是否立即安装并同步分身端。窗口初始化只注册主窗口热键，重安装延后到后台启动准备阶段。
    /// </param>
    private bool ApplyUuHotkey(bool notifySuccess, bool syncSessionAgent = true)
    {
        if (_hotkeyWindow is null)
        {
            return false;
        }

        // 打开软件、切换开关都会走到这里，正好是刷新锁定基线（记录串流端位置）的时机。
        ApplyUuViewLock();

        _globalHotkey ??= new GlobalHotkeyService();
        _globalHotkey.Pressed -= OnUuHotkeyPressed;
        _globalHotkey.Pressed += OnUuHotkeyPressed;
        _globalHotkey.Unregister();

        if (!UuViewSwitchEnabled)
        {
            return !syncSessionAgent || SyncSessionAgent();
        }

        if (_hotkeyWindow is null)
        {
            return false;
        }

        var combination = _settings.Current.Automation.UuViewSwitchHotkey;
        if (_globalHotkey.TryRegister(_hotkeyWindow, combination, out var error))
        {
            // 分身端：Console 侧热键在焦点进分身画面后会失效，必须由分身会话里的代理接住。
            var agentReady = !syncSessionAgent || SyncSessionAgent();
            if (notifySuccess)
            {
                ShowNotification(
                    Locale.Get("Notify.UuEnabled.Title"),
                    Locale.Format(
                        agentReady ? "Notify.UuEnabled.Message.Agent" : "Notify.UuEnabled.Message",
                        GlobalHotkeyService.Format(combination)),
                    InfoBarSeverity.Success,
                    TimeSpan.FromSeconds(7));
            }

            return agentReady;
        }

        // 注册失败不退开关：退掉之后「快捷键设置」会跟着从菜单里消失（它只在
        // 视角切换开启时显示），用户连改键的入口都没有了。保持开关、只提示按键没生效。
        AppLog.Warn($"UU 视角切换热键注册失败：{error}");
        ShowNotification(
            Locale.Get("Hotkey.Registered.Failed.Title"),
            Locale.Format("Notify.Hotkey.Failed.Message", error),
            InfoBarSeverity.Warning,
            TimeSpan.FromSeconds(10));
        // 热键没注册成功不等于分身端安装失败：MCP 仍可能依赖同一个代理，
        // 继续按当前开关同步，返回值只反映分身端是否可用。
        return !syncSessionAgent || SyncSessionAgent();
    }

    /// <summary>
    /// 按当前功能开关同步分身端参数：UU 热键与 MCP 控制管道可以独立启用。
    /// </summary>
    /// <returns>分身端是否已按所需设置安装并可用。</returns>
    private bool SyncSessionAgent(bool startInChildSession = true)
    {
        // UI 命令、后台启动预检和延迟补同步都可能同时进入这里。必须在读配置之前
        // 串行化整段安装，否则较旧的一次调用可能在较新调用之后才完成文件替换。
        lock (_sessionAgentSyncGate)
        {
            return SyncSessionAgentCore(startInChildSession);
        }
    }

    private bool SyncSessionAgentCore(bool startInChildSession)
    {
        if (_hotkeyWindow is null)
        {
            return false;
        }

        try
        {
            // 后台调用不读取 ObservableProperty 的 UI 字段，而是在安装锁内读取
            // 设置对象的当前开关；同一把锁保证较旧调用不会覆盖较新的安装结果。
            var hotkey = _settings.Current.Automation.UuViewSwitchEnabled
                ? _settings.Current.Automation.UuViewSwitchHotkey
                : null;
            var controlPipe = _settings.Current.Mcp.Enabled
                ? _settings.Current.Mcp.PipeName
                : null;

            // 子会话开着或关停日志尚未恢复时，HKCU Run 可能正被隔离。
            // 这时只更新内存参数；若 Run 仍精确指向旧版 AppData 代理，可安全
            // 原地改成新路径，但绝不新建 Run 值或重新启用被隔离的启动项。
            var deferStartupMutation = _childSessionService.ShouldDeferSessionAgentStartupMutation();
            if (deferStartupMutation)
            {
                // 子会话结束或隔离日志恢复后必须再同步一次。Uninstall(false)
                // 会刻意保留登录任务和代理文件，否则隔离恢复会失去原启动项。
                _sessionAgentStartupNeedsReconcile = true;
            }

            if (string.IsNullOrWhiteSpace(hotkey) && string.IsNullOrWhiteSpace(controlPipe))
            {
                if (!_sessionAgent.Uninstall(removeStartupEntry: !deferStartupMutation))
                {
                    AppLog.Warn("分身端卸载未完成，登录任务或旧版自启项仍然存在。");
                    return false;
                }

                if (!deferStartupMutation)
                {
                    _sessionAgentStartupNeedsReconcile = false;
                }

                return true;
            }

            if (!_sessionAgent.EnsureInstalled(
                    hotkey,
                    controlPipe,
                    out var error,
                    updateStartupEntry: !deferStartupMutation))
            {
                AppLog.Warn($"分身端安装失败：{error}");
                return false;
            }

            if (!deferStartupMutation)
            {
                _sessionAgentStartupNeedsReconcile = false;
            }

            // 自启项只在下次登录时生效；当前分身已经在运行时立刻补拉一份。
            if (startInChildSession)
            {
                QueueSessionAgentStart();
            }

            return true;
        }
        catch (Exception exception)
        {
            AppLog.Warn("同步分身端参数失败。", exception);
            return false;
        }
    }

    /// <summary>
    /// 启动或停止 MCP 环回监听。
    /// </summary>
    /// <param name="rollbackOnFailure">
    /// 为 false 时失败只记录并返回 false，停止、回滚和通知全部由
    /// <see cref="McpEnablementCoordinator"/> 统一执行，避免递归和重复提示。
    /// 默认保留内部回滚语义。
    /// </param>
    private bool ApplyMcpService(bool notifyUser, bool notifySuccess = true, bool rollbackOnFailure = true)
    {
        if (!McpEnabled)
        {
            StopMcpService();
            UpdateMcpStatus();

            if (notifyUser)
            {
                ShowNotification(
                    Locale.Get("Notify.McpDisabled.Title"),
                    Locale.Get("Notify.McpDisabled.Message"),
                    InfoBarSeverity.Informational);
            }

            return true;
        }

        try
        {
            EnsureMcpWatchMode();

            var settings = _settings.Current.Mcp;
            if (McpSecretStore.Ensure(settings))
            {
                _settings.SaveSoon();
            }

            var previousAccessToken = _mcpAccessToken;
            var tokenState = McpTokenStore.Ensure(
                _settings.SettingsPath,
                createIfMissing: true);
            _mcpAccessToken = tokenState.Token;
            AllowMcpElevated = tokenState.AllowElevated;
            settings.AccessToken = _mcpAccessToken;
            _mcpTokenRotationNoticeShown = NotifyIfMcpTokenRotated();

            // 令牌因安全修复轮换时，已运行的监听器仍持有旧令牌；
            // 必须重建监听器，否则新配置和实际服务不一致。
            if (!string.IsNullOrEmpty(previousAccessToken)
                && !string.Equals(
                    previousAccessToken,
                    _mcpAccessToken,
                    StringComparison.Ordinal)
                && _mcpServer is not null)
            {
                _mcpServer.Dispose();
                _mcpServer = null;
            }

            // 上次停止失败会留下一个已经取消接收循环的实例：复用它只会让界面
            // 显示已启用，但实际没有新的监听。先彻底停掉旧实例，再重新创建。
            if (_mcpServer is { IsListening: false } stale)
            {
                stale.Dispose();
                if (ReferenceEquals(_mcpServer, stale))
                {
                    _mcpServer = null;
                }
            }

            if (_mcpServer is null)
            {
                // 会话管理工具在主进程执行；启动/注销复用本 ViewModel 的完整流程，
                // 与界面按钮保持一致。
                var hostController = new McpHostController(
                    _childSessionService,
                    StartFromMcpAsync,
                    LogoffFromMcpAsync,
                    Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher,
                    () => AllowMcpElevated,
                    RequestMcpElevationAsync);
                _mcpServer = new McpLoopbackServer(
                    _mcpAccessToken,
                    settings.Port,
                    () => _settings.Current.Mcp.PipeName,
                    hostController: hostController,
                    textOnly: settings.TextOnly,
                    textOnlyProvider: () => _settings.Current.Mcp.TextOnly,
                    allowRdpScreenshotProvider: () => _settings.Current.Mcp.AllowRdpScreenshot);
                _mcpServer.Start();
            }

            // 首选端口被占用时服务会退回系统端口；必须记住实际值，
            // 否则用户复制出去的端点在下次启动时会失效。
            if (settings.Port != _mcpServer.Port)
            {
                settings.Port = _mcpServer.Port;
                _settings.SaveSoon();
            }

            UpdateMcpStatus();
            if (notifyUser && notifySuccess)
            {
                ShowNotification(
                    Locale.Get("Notify.McpEnabled.Title"),
                    Locale.Format("Notify.McpEnabled.Message", _mcpServer.Port),
                    InfoBarSeverity.Success,
                    TimeSpan.FromSeconds(7));
            }

            return true;
        }
        catch (Exception exception)
        {
            if (rollbackOnFailure)
            {
                RollbackMcpEnablement(
                    Locale.Get("Notify.McpFailed.Title"),
                    exception.GetBaseException().Message,
                    notifyUser: true,
                    failureException: exception);
                return false;
            }

            // 协调器路径：停止、状态回滚、同步和唯一通知全部由协调器统一执行。
            // 这里不得再次回滚或通知，否则会递归并产生双通知。
            // 把具体异常抛给协调器，让它把真实失败原因写进唯一通知。
            AppLog.Error("MCP 控制服务启动失败，将由协调器回滚。", exception);
            throw;
        }
    }

    private void RollbackMcpEnablement(
        string title,
        string message,
        bool notifyUser,
        Exception? failureException = null)
    {
        _mcpEnablementCoordinator.RollbackAfterFailure(
            title,
            message,
            notifyUser,
            failureException);
    }

    /// <summary>
    /// MCP 启动时先切到观看模式，避免启动瞬间本机键鼠与 MCP 抢输入；
    /// 启动完成后允许在观看/控制模式之间运行时切换，MCP 服务不重启。
    /// 观看模式无法确认时只记录日志，不阻止 MCP 启动。
    /// </summary>
    private void EnsureMcpWatchMode()
    {
        // MCP 承诺剪贴板只留在分身内。已连接的会话如果建立时没有关闭
        // RDP 剪贴板重定向，直接结束会话内的 rdpclip 即可生效，不需要重连。
        if (_childSessionService.ConnectedState == 1
            && !_childSessionService.IsClipboardIsolationActive)
        {
            if (!_childSessionService.TryStopRdpClipForClipboardIsolation(out var clipboardError))
            {
                // 优先保证 MCP 可用：隔离失败只记录，用户仍可选择关闭 MCP 恢复剪贴板。
                AppLog.Warn("MCP 剪贴板隔离未完成，继续启用：" + clipboardError);
            }
        }

        if (!_childSessionService.WatchModeEnabled)
        {
            try
            {
                _childSessionService.SetWatchModeEnabled(true);
            }
            catch (Exception exception)
            {
                // 观看模式是隔离增强，不是 MCP 的硬前置条件；失败只记录。
                AppLog.Warn("MCP 无法启用观看模式，继续启动：" + exception.Message, exception);
            }
        }

        IsWatchModeEnabled = _childSessionService.WatchModeEnabled;
        if (!IsWatchModeEnabled)
        {
            AppLog.Warn("MCP 将在控制模式下启动：观看模式未能确认。");
            return;
        }

        // 设置里的布尔值可能是上次留下的，必须对当前 RDP 输入窗口重新读回；
        // 读回失败也只记录，不关闭 MCP。
        try
        {
            _childSessionService.VerifyWatchModeIsolation();
            if (_childSessionService.WatchModeVerified)
            {
                AppLog.Info("MCP 已开启，观看模式已自动启用并验证主桌面输入隔离。");
            }
            else
            {
                // 尚未连接时只记录了期望状态，不能宣称已经验证。
                AppLog.Info("MCP 已开启，观看模式已记录；当前尚未连接，登录后再验证输入隔离。");
            }
        }
        catch (Exception exception)
        {
            AppLog.Warn("MCP 观看模式隔离未能确认，继续启动：" + exception.Message, exception);
        }
    }

    private void StopMcpService()
    {
        var server = _mcpServer;
        if (server is null)
        {
            IsMcpListening = false;
            _childSessionService.ResetWgcCapture();
            return;
        }

        try
        {
            server.Dispose();

            // 只有底层停止成功后才摘掉引用；第一次 Dispose 失败时保留同一个服务，
            // 协调器的第二次 stop 才能继续尝试停止同一个 TcpListener。
            if (ReferenceEquals(_mcpServer, server))
            {
                _mcpServer = null;
            }

            IsMcpListening = false;
        }
        catch
        {
            IsMcpListening = server.IsListening;
            throw;
        }
        finally
        {
            // 先停监听器再清理 WGC；若在停止过程中有截图恢复执行，
            // 这里仍能把新登记的捕获会话释放掉。
            _childSessionService.ResetWgcCapture();
        }
    }

    /// <summary>
    /// 更新 MCP 状态文字。只显示端口，不在界面常驻展示访问令牌。
    /// </summary>
    private void UpdateMcpStatus()
    {
        IsMcpListening = _mcpServer?.IsListening == true;

        if (!McpEnabled)
        {
            McpStatusText = Locale.Get("Mcp.Status.Disabled");
            return;
        }

        if (!IsMcpListening || _mcpServer is null)
        {
            McpStatusText = Locale.Get("Mcp.Status.Failed");
            return;
        }

        if (_childSessionService.ConnectedState != 1)
        {
            Volatile.Write(ref _sessionAgentOnlineSnapshot, 0);
            Volatile.Write(ref _sessionAgentOnlineSessionId, -1);
            McpStatusText = Locale.Format("Mcp.Status.WaitingForSession", _mcpServer.Port);
            return;
        }

        // 只读后台健康探针发布的快照；状态文本每 500ms 刷新一次，
        // 不能在 UI 线程同步做 WTS 查询、进程枚举和心跳读取。
        var currentSessionId = _childSessionService.ChildSessionId;
        var agentOnline = Volatile.Read(ref _sessionAgentOnlineSnapshot) != 0
                          && currentSessionId is { } sessionId
                          && Volatile.Read(ref _sessionAgentOnlineSessionId) == (int)sessionId;
        McpStatusText = agentOnline
            ? Locale.Format("Mcp.Status.Ready", _mcpServer.Port)
            : Locale.Format("Mcp.Status.WaitingForAgent", _mcpServer.Port);
    }

    /// <summary>
    /// 分身端命中热键。和主窗口内的热键走同一条切换路径。
    /// </summary>
    private void OnSessionAgentSwitchRequested(object? sender, EventArgs e)
    {
        if (!ShouldAcceptUuSwitchInput(UuViewSwitchEnabled))
        {
            return;
        }

        _ = TriggerUuViewSwitchAsync();
    }

    private void OnSessionAgentElevationFallback(object? sender, string reason)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(
                DispatcherPriority.Normal,
                new Action(() => OnSessionAgentElevationFallback(sender, reason)));
            return;
        }

        ShowNotification(
            Locale.Get("Notify.AgentLimited.Title"),
            Locale.Format("Notify.AgentLimited.Message", reason),
            InfoBarSeverity.Warning,
            TimeSpan.FromSeconds(10));
    }

    private void OnUuHotkeyPressed(object? sender, EventArgs e)
    {
        if (!ShouldAcceptUuSwitchInput(UuViewSwitchEnabled))
        {
            return;
        }

        _ = TriggerUuViewSwitchAsync();
    }


    /// <summary>
    /// 切换为自动分辨率：远端桌面跟随窗口视口大小。
    /// </summary>
    [RelayCommand]
    private void UseAutomaticResolution()
    {
        if (Execute(_childSessionService.UseAutomaticDesktopSize))
        {
            NotifyResolutionChanged();
        }
    }

    /// <summary>
    /// 切换为自动（全屏）：跟随当前显示器/主桌面分辨率。
    /// </summary>
    [RelayCommand]
    private void UseAutomaticFullscreenResolution()
    {
        if (Execute(_childSessionService.UseAutomaticFullscreenDesktopSize))
        {
            NotifyResolutionChanged();
        }
    }

    /// <summary>
    /// 切换分辨率。参数形如 <c>1920x1080</c>。
    /// </summary>
    [RelayCommand]
    private void SelectResolution(string? resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution))
        {
            return;
        }

        var parts = resolution.Split('x', 'X');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var height))
        {
            return;
        }

        if (!Execute(() => _childSessionService.SetDesktopSize(width, height)))
        {
            return;
        }

        NotifyResolutionChanged();
    }

    /// <summary>
    /// 打开对话框输入自定义分辨率。
    /// </summary>
    [RelayCommand]
    private async Task CustomResolutionAsync()
    {
        var session = _settings.Current.Session;
        if (await ResolutionDialog.ShowAsync(session.DesktopWidth, session.DesktopHeight) is not { } size)
        {
            return;
        }

        if (!Execute(() => _childSessionService.SetDesktopSize(size.Width, size.Height)))
        {
            return;
        }

        NotifyResolutionChanged();
    }

    private void NotifyResolutionChanged()
    {
        OnPropertyChanged(nameof(IsAutomaticResolution));
        OnPropertyChanged(nameof(IsAutomaticFullscreenResolution));
        OnPropertyChanged(nameof(IsAutomaticWindowResolution));
        OnPropertyChanged(nameof(IsFixedResolution));
        OnPropertyChanged(nameof(IsDefaultResolutionSelected));
        OnPropertyChanged(nameof(IsQuadHdResolutionSelected));
        OnPropertyChanged(nameof(IsHdPlusResolutionSelected));
        OnPropertyChanged(nameof(IsHdResolutionSelected));
        OnPropertyChanged(nameof(IsCustomResolutionSelected));
        OnPropertyChanged(nameof(CurrentResolutionText));
        OnPropertyChanged(nameof(DesktopAspectRatio));
    }

    [RelayCommand]
    private void UseAdaptive()
    {
        // 菜单项是勾选框：勾上 = 自适应缩放，取消勾选 = 1:1 原始像素。
        var useAdaptive = !IsAdaptive;
        if (!Execute(() => _childSessionService.SetSmartSizing(useAdaptive)))
        {
            // WPF 已在命令执行前把勾选拨过去了，切换失败要把勾选状态拉回真实值。
            OnPropertyChanged(nameof(IsAdaptive));
            return;
        }

        IsAdaptive = useAdaptive;
    }

    [RelayCommand]
    private void ToggleSmallWindowMode()
    {
        IsSmallWindowMode = !IsSmallWindowMode;
        SmallWindowResizeRequest++;
    }

    [RelayCommand]
    private void ToggleLocalGraphicsAcceleration()
    {
        if (!Execute(() => _childSessionService.SetLocalGraphicsAcceleration(
                !IsLocalGraphicsAccelerationEnabled)))
        {
            return;
        }

        IsLocalGraphicsAccelerationEnabled = _childSessionService.LocalGraphicsAccelerationEnabled;
    }

    [RelayCommand(CanExecute = nameof(CanToggleSendSystemShortcutsToRemote))]
    private void ToggleSendSystemShortcutsToRemote()
    {
        try
        {
            var reconnectStarted = _childSessionService.SetSendSystemShortcutsToRemote(
                !SendSystemShortcutsToRemote);
            SendSystemShortcutsToRemote = _childSessionService.SendSystemShortcutsToRemote;
            IsSystemShortcutsReconnectPending = reconnectStarted;
            UpdateConnectionStatus();

            ShowNotification(
            reconnectStarted ? Locale.Get("Notify.SettingsApplying") : Locale.Get("Notify.SettingsSaved"),
                reconnectStarted
                ? Locale.Get("Notify.SystemShortcuts.Applying")
                : Locale.Get("Notify.SystemShortcuts.NextConnect"),
                InfoBarSeverity.Informational);
        }
        catch (Exception exception)
        {
            IsSystemShortcutsReconnectPending = false;
            SendSystemShortcutsToRemote = _childSessionService.SendSystemShortcutsToRemote;
            ShowNotification(
                Locale.Get("Notify.SettingsSwitchFailed.Title"),
                exception.GetBaseException().Message,
                InfoBarSeverity.Error,
                TimeSpan.FromSeconds(8));
            UpdateConnectionStatus();
        }
    }

    private bool CanToggleSendSystemShortcutsToRemote()
    {
        return !IsSystemShortcutsReconnectPending;
    }

    [RelayCommand]
    private void ToggleWatchMode()
    {
        var enabled = !IsWatchModeEnabled;
        if (!Execute(() => _childSessionService.SetWatchModeEnabled(enabled)))
        {
            IsWatchModeEnabled = _childSessionService.WatchModeEnabled;
            return;
        }

        IsWatchModeEnabled = _childSessionService.WatchModeEnabled;
        ShowNotification(
            enabled
                ? Locale.Get("Notify.WatchMode.On")
                : McpEnabled
                    ? Locale.Get("Notify.WatchMode.Off.WithMcp.Title")
                    : Locale.Get("Notify.WatchMode.Off"),
            enabled
                ? Locale.Get("Notify.WatchMode.On.Message")
                : McpEnabled
                    ? Locale.Get("Notify.WatchMode.Off.WithMcp.Message")
                    : Locale.Get("Notify.WatchMode.Off.Message"),
            enabled ? InfoBarSeverity.Informational : InfoBarSeverity.Success);
    }

    [RelayCommand]
    private void ToggleRelativeMouseMode()
    {
        var enabled = !IsRelativeMouseModeEnabled;
        if (!Execute(() => _childSessionService.SetRelativeMouseMode(enabled)))
        {
            IsRelativeMouseModeEnabled = _childSessionService.RelativeMouseModeEnabled;
            return;
        }

        IsRelativeMouseModeEnabled = _childSessionService.RelativeMouseModeEnabled;
        ShowNotification(
            Locale.Get("Menu.RelativeMouseMode"),
            Locale.Get(IsRelativeMouseModeEnabled
                ? "Notify.RelativeMouse.Requested"
                : "Notify.RelativeMouse.Disabled"),
            IsRelativeMouseModeEnabled ? InfoBarSeverity.Informational : InfoBarSeverity.Success);
    }

    private bool _audioMuteInProgress;

    [RelayCommand(CanExecute = nameof(CanToggleAudioMuted))]
    private async Task ToggleAudioMutedAsync()
    {
        if (_audioMuteInProgress)
        {
            return;
        }

        _audioMuteInProgress = true;
        try
        {
            var audioResult = await _childSessionService.SetAudioMutedAsync(!IsAudioMuted);
            IsAudioMuted = _childSessionService.AudioMuted;
            IsAudioReconnectPending = audioResult.ReconnectStarted;
            UpdateConnectionStatus();

            ShowNotification(
                audioResult.ReconnectStarted
                    ? Locale.Get("Notify.AudioApplying")
                    : audioResult.AppliedImmediately
                        ? Locale.Get("Notify.AudioApplied")
                        : Locale.Get("Notify.AudioSaved"),
                audioResult.ReconnectStarted
                    ? Locale.Get("Notify.Audio.Applying")
                    : audioResult.AppliedImmediately
                        ? IsAudioMuted
                            ? Locale.Get("Notify.AudioApplied.Muted")
                            : Locale.Get("Notify.AudioApplied.On")
                        : IsAudioMuted
                            ? Locale.Get("Notify.Audio.NextConnect.Muted")
                            : Locale.Get("Notify.Audio.NextConnect.On"),
                InfoBarSeverity.Informational);
        }
        catch (Exception exception)
        {
            IsAudioReconnectPending = false;
            IsAudioMuted = _childSessionService.AudioMuted;
            ShowNotification(
                Locale.Get("Notify.AudioSwitchFailed.Title"),
                exception.GetBaseException().Message,
                InfoBarSeverity.Error,
                TimeSpan.FromSeconds(8));
            UpdateConnectionStatus();
        }
        finally
        {
            _audioMuteInProgress = false;
        }
    }

    private bool CanToggleAudioMuted()
    {
        return !IsAudioReconnectPending && !_audioMuteInProgress;
    }

    [RelayCommand(CanExecute = nameof(CanUseSessionNavigation))]
    private void ShowDesktop()
    {
        if (!RejectSessionNavigationWhileWatchMode())
        {
            return;
        }

        Execute(_childSessionService.ShowChildSessionDesktop);
    }

    [RelayCommand(CanExecute = nameof(CanUseSessionNavigation))]
    private void ShowTaskView()
    {
        if (!RejectSessionNavigationWhileWatchMode())
        {
            return;
        }

        Execute(_childSessionService.ShowChildSessionTaskView);
    }

    [RelayCommand]
    private void ToggleStartupApps()
    {
        // 只改设置，真正的关停/恢复发生在下一次连接和断开时：
        // 会话正开着的时候改这个开关，不能悄悄把用户已经在用的启动项砍掉。
        StartupAppsEnabled = !StartupAppsEnabled;
    }

    [RelayCommand]
    private void ToggleTopmost()
    {
        if (!Execute(() => _childSessionService.SetTopmost(!IsTopmost)))
        {
            return;
        }

        IsTopmost = _childSessionService.TopmostEnabled;
    }

    /// <summary>
    /// 把环境快照复制到剪贴板，方便用户在反馈问题时直接粘贴。
    /// </summary>
    [RelayCommand]
    private void CopyDiagnostics()
    {
        try
        {
            var snapshot = ChildSessionEnvironmentCheck.BuildDiagnosticSnapshot();
            Clipboard.SetText(snapshot);
            ShowNotification(
                Locale.Get("Notify.EnvCopied.Title"),
                Locale.Get("Notify.EnvCopied.Message"),
                InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
    }

    /// <summary>
    /// 打开日志目录。
    /// </summary>
    [RelayCommand]
    private void OpenLogFolder()
    {
        Execute(() => OpenDirectory(AppLog.LogDirectory));
    }

    /// <summary>
    /// 打开设置文件所在目录。
    /// </summary>
    [RelayCommand]
    private void OpenSettingsFolder()
    {
        Execute(() => OpenDirectory(_settings.SettingsDirectory));
    }

    /// <summary>
    /// 用资源管理器打开目录。
    ///
    /// 这里刻意不直接 ShellExecute 目录路径：本程序以管理员权限运行，
    /// 对用户可写目录做 ShellExecute 会执行该目录下的 autorun 类处理程序。
    /// </summary>
    private static void OpenDirectory(string directory)
    {
        Directory.CreateDirectory(directory);

        // 必须给出 explorer.exe 的完整路径：UseShellExecute=false 走 CreateProcess 的搜索顺序，
        // 第一站是「本程序所在目录」。本程序以管理员权限运行，如果被解压到 Downloads 这类
        // 用户可写目录，同目录放一个 explorer.exe 就能在管理员上下文里执行。
        var explorerPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "explorer.exe");
        var startInfo = new ProcessStartInfo(explorerPath)
        {
            UseShellExecute = false
        };

        // 用 ArgumentList 而不是手工拼引号，避免目录名含引号时参数被截断。
        startInfo.ArgumentList.Add(directory);
        _ = Process.Start(startInfo);
    }

    /// <summary>
    /// 关闭 Windows 的 Child Sessions 功能，恢复系统原状。
    /// </summary>
    [RelayCommand]
    private async Task DisableChildSessionsAsync()
    {
        var confirmed = await Dialogs.ConfirmAsync(
                Locale.Get("Diag.DisableChildSessions.Message"),
                Locale.Get("Menu.Diagnostics.DisableChildSessions"));
        if (!confirmed)
        {
            return;
        }

        try
        {
            await _childSessionService.LogoffAndHideAsync();
            _childSessionService.DisableChildSessionsFeature();
            ShowNotification(
                Locale.Get("Notify.ChildSessionsOff.Title"),
                Locale.Get("Notify.ChildSessionsOff.Message"),
                InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
    }

    [RelayCommand]
    private async Task ExitPreserveSessionAsync()
    {
        var confirmed = await Dialogs.ConfirmAsync(
            Locale.Get("Diag.ExitPreserveSession.Message"),
            Locale.Get("Menu.Diagnostics.ExitPreserveSession"));
        if (!confirmed)
        {
            return;
        }

        try
        {
            var restore = await _childSessionService
                .RestoreStartupIsolationForPreservedExitAsync();
            if (!restore.Success)
            {
                // 单项失败不阻止退出；恢复核心已经继续处理后续项。
                AppLog.Warn("保留分身退出前启动项恢复不完整，仍继续退出："
                            + restore.Message
                            + " | "
                            + string.Join(" | ", restore.Warnings));
            }
        }
        catch (Exception exception)
        {
            // 恢复流程异常也不能阻止“保留分身退出”。
            AppLog.Warn("保留分身退出前恢复启动项发生异常，仍继续退出。", exception);
        }

        _childSessionService.PreserveSessionOnExit();
        ShutdownApplication();
    }

    [RelayCommand]
    private async Task ExitAndResetDataAsync()
    {
        var confirmed = await Dialogs.ConfirmAsync(
            Locale.Get("Diag.ExitAndResetData.Message"),
            Locale.Get("Menu.Diagnostics.ExitAndResetData"));
        if (!confirmed)
        {
            return;
        }

        // 从确认开始直到进程退出，都不允许再启动或恢复会话：等待启动项恢复
        // 的对话框可能停留很久，期间 MCP 仍可能尝试连接。先暂停服务层入口，
        // 再关闭 MCP 监听，最后才注销分身。
        _resetInProgress = true;
        _childSessionService.SuspendSessionStarts();
        _mcpWasListeningBeforeReset = _mcpServer?.IsListening == true;
        _mcpStoppedForReset = _mcpServer is not null;
        var shutdownStarted = false;
        try
        {
            // 放在 try 内：停止 MCP 失败时也要走 finally 恢复启动能力，
            // 不能把程序留在“服务已暂停、MCP 已关，但进程还在”的状态。
            StopMcpService();

            // 先正常注销并恢复启动项，避免删除仍在使用的 Agent/日志。
            await _childSessionService.LogoffAndHideAsync();
            var restore = await _childSessionService
                .RestoreStartupIsolationForResetAsync();

            while (!restore.Success)
            {
                var choice = await Dialogs.ChooseAsync(
                    Locale.Format(
                        "Diag.RestoreIncomplete.Message",
                        FormatStartupRestoreFailures(restore)),
                    Locale.Get("Diag.RestoreIncomplete.Title"),
                    Locale.Get("Common.Retry"),
                    Locale.Get("Common.Ignore"));

                if (choice == DialogChoice.Primary)
                {
                    restore = await _childSessionService
                        .RestoreStartupIsolationForResetAsync();
                    continue;
                }

                if (choice == DialogChoice.Secondary)
                {
                    AppLog.Warn("用户选择忽略启动项恢复不完整，继续清空数据："
                                + restore.Message
                                + " | "
                                + string.Join(" | ", restore.Warnings));
                    break;
                }

                // 取消：放弃整个清空流程。
                return;
            }

            // “清空配置和数据”同时尝试把系统 Child Sessions 开关恢复为禁用。
            // 这是尽力而为：该接口在某些系统上可能持续失败，不能因此让用户
            // 永远无法完成清空；失败只记日志，继续删除用户数据。
            try
            {
                _childSessionService.DisableChildSessionsFeature();
            }
            catch (Exception exception)
            {
                AppLog.Warn("清空数据时禁用子会话失败，继续清理。", exception);
            }

            if (!DataResetCommand.TryLaunch(Environment.ProcessId))
            {
                // 主窗口已在注销流程里隐藏，InfoBar 通知用户看不到。
                await Dialogs.ErrorAsync(
                    Locale.Get("Notify.ResetDataFailed.Message"),
                    Locale.Get("Notify.ResetDataFailed.Title"));
                return;
            }

            // Shutdown 正常返回（或进程直接退出）后才保留禁止启动的标记；
            // 若启动关闭时抛异常，finally 会恢复启动能力，避免永久卡死。
            ShutdownApplication();
            shutdownStarted = true;
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
        finally
        {
            // 成功路径会把标记保留到进程退出；取消或失败则恢复启动能力，
            // 并重新打开为清空数据而停止的 MCP 监听。
            if (!shutdownStarted)
            {
                _resetInProgress = false;
                _childSessionService.ResumeSessionStarts();
                RestoreMcpAfterAbortedReset();
            }
        }
    }

    /// <summary>
    /// 清空数据在注销前被取消或失败时，恢复原先正在监听的 MCP 服务；
    /// 用户本来就没开 MCP，或者已经关掉开关时只刷新状态。
    /// </summary>
    private void RestoreMcpAfterAbortedReset()
    {
        if (!_mcpStoppedForReset)
        {
            return;
        }

        _mcpStoppedForReset = false;
        var shouldRestart = _mcpWasListeningBeforeReset && McpEnabled;
        _mcpWasListeningBeforeReset = false;
        if (!shouldRestart)
        {
            UpdateMcpStatus();
            return;
        }

        try
        {
            ApplyMcpService(
                notifyUser: false,
                notifySuccess: false,
                rollbackOnFailure: false);
        }
        catch (Exception exception)
        {
            AppLog.Warn("取消清空数据后恢复 MCP 监听失败。", exception);
            UpdateMcpStatus();
        }
    }

    private static string FormatStartupRestoreFailures(StartupSnoozeResult result)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(result.Message))
        {
            lines.Add(result.Message);
        }

        lines.AddRange(result.Warnings);
        return string.Join("\n", lines.Distinct(StringComparer.Ordinal));
    }

    private void ShutdownApplication()
    {
        if (_hotkeyWindow is MainWindow mainWindow)
        {
            mainWindow.AllowClose = true;
        }

        Application.Current?.Shutdown();
    }

    private async Task ExecuteAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
        finally
        {
            UpdateConnectionStatus();
        }
    }

    private bool Execute(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception exception)
        {
            ShowError(exception);
            return false;
        }
        finally
        {
            UpdateConnectionStatus();
        }
    }

    private void OnChildSessionStateChanged(object? sender, EventArgs e)
    {
        if (Application.Current.Dispatcher.CheckAccess())
        {
            UpdateConnectionStatus();
            ReconcileDeferredSessionAgentStartup();
            EnsureSessionAgentRunning();
            return;
        }

        _ = Application.Current.Dispatcher.BeginInvoke(() =>
        {
            UpdateConnectionStatus();
            ReconcileDeferredSessionAgentStartup();
            EnsureSessionAgentRunning();
        });
    }

    /// <summary>
    /// 子会话结束后补做隔离期间推迟的登录任务或 Run 自启项同步。
    ///
    /// 子会话存在或启动项隔离日志尚未恢复时，<see cref="SyncSessionAgent"/> 只更新
    /// 当前代理，不会新建、改写或删除登录任务和 Run 值。状态轮询会持续触发本方法，
    /// 但只有 WTS 明确确认没有子会话且日志已清空后才重试，并限制失败重试频率。
    /// </summary>
    private void ReconcileDeferredSessionAgentStartup()
    {
        if (_hotkeyWindow is null
            || Interlocked.CompareExchange(
                ref _sessionAgentStartupReconcileInProgress,
                1,
                0) != 0)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (!ShouldAttemptDeferredSessionAgentStartupReconcile(
                _sessionAgentStartupNeedsReconcile,
                deferStartupMutation: false,
                now,
                Interlocked.Read(ref _lastSessionAgentStartupReconcileTicks),
                SessionAgentStartupReconcileIntervalMs))
        {
            Volatile.Write(ref _sessionAgentStartupReconcileInProgress, 0);
            return;
        }

        Interlocked.Exchange(ref _lastSessionAgentStartupReconcileTicks, now);
        _ = Task.Run(() =>
        {
            try
            {
                // WTS 查询、文件替换、ACL 和登录任务注册都可能被安全软件扫描数秒。
                // 状态轮询只负责排队；这些工作不能占着 UI 线程。
                var deferStartupMutation =
                    _childSessionService.ShouldDeferSessionAgentStartupMutation();
                if (deferStartupMutation || !_sessionAgentStartupNeedsReconcile)
                {
                    return;
                }

                if (SyncSessionAgent(startInChildSession: false))
                {
                    AppLog.Info("分身会话已结束，已补做登录自启项同步。");
                }
                else
                {
                    AppLog.Warn("分身会话已结束，但补做登录自启项同步失败；稍后重试。");
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException
                                                  and not StackOverflowException)
            {
                AppLog.Warn("后台补做登录自启项同步失败；稍后重试。", exception);
            }
            finally
            {
                Volatile.Write(ref _sessionAgentStartupReconcileInProgress, 0);
            }
        });
    }

    /// <summary>
    /// 外部热键输入（主窗口和分身端代理）只有在功能开启时才允许发起切换。
    /// 关闭动作与代理同步之间可能存在短暂竞态，迟到的消息必须直接丢弃。
    /// </summary>
    internal static bool ShouldAcceptUuSwitchInput(bool enabled) => enabled;

    internal static bool ShouldAttemptDeferredSessionAgentStartupReconcile(
        bool needsReconcile,
        bool deferStartupMutation,
        long nowTicks,
        long lastAttemptTicks,
        long retryIntervalMs)
    {
        if (!needsReconcile || deferStartupMutation)
        {
            return false;
        }

        return lastAttemptTicks == 0
               || nowTicks - lastAttemptTicks >= retryIntervalMs;
    }

    /// <summary>
    /// 分身连上时确保热键代理在跑。
    ///
    /// 代理是否在线由 <see cref="SessionAgentService.IsAgentOnline"/> 判定，
    /// 那里面已经含「刚拉起的 60 秒启动宽限」：分身端冷启动到第一条心跳要
    /// 7～12 秒，没有宽限就会把正在启动的代理误判成「不在线」再拉一个新的，
    /// 新代理又会杀掉旧的（自噬循环）。
    /// </summary>
    private void EnsureSessionAgentRunning()
    {
        if ((!UuViewSwitchEnabled && !McpEnabled)
            || _childSessionService.ConnectedState != 1
            || Interlocked.CompareExchange(ref _sessionAgentHealthProbeInProgress, 1, 0) != 0)
        {
            return;
        }

        // WTS 身份查询、进程枚举和心跳文件读取都放到后台。状态事件来自 500ms
        // 轮询，之前这些同步探针会周期性占住 UI 线程，正好打在新会话的首帧输入上。
        _ = Task.Run(() =>
        {
            try
            {
                // 先记录本次探测所属会话，再检查在线状态；检查期间切换会话时，
                // 快照不会把 A 的结果标到 B 上。
                var probedSessionId = _childSessionService.ChildSessionId;
                if (!_sessionAgent.NeedsRestart && _sessionAgent.IsAgentOnline())
                {
                    Volatile.Write(
                        ref _sessionAgentOnlineSessionId,
                        probedSessionId is { } sessionId ? (int)sessionId : -1);
                    Volatile.Write(ref _sessionAgentOnlineSnapshot, 1);
                    return;
                }

                Volatile.Write(ref _sessionAgentOnlineSnapshot, 0);
                Volatile.Write(ref _sessionAgentOnlineSessionId, -1);

                // 状态事件来自 500ms 轮询，不加节流会反复下发启动任务。
                var now = Environment.TickCount64;
                if (now - Interlocked.Read(ref _lastAgentStartTicks) < 10_000)
                {
                    return;
                }

                Interlocked.Exchange(ref _lastAgentStartTicks, now);

                // 进程还在但控制心跳过期：允许结束旧进程并重启，避免控制线程卡死后
                // 一直跳过重启导致 MCP 永久超时。
                if (!_sessionAgent.NeedsRestart && _sessionAgent.ShouldRestartUnresponsiveAgent())
                {
                    AppLog.Warn("分身端控制心跳过期，准备重启代理。");
                    _sessionAgent.RequestRestart();
                }

                // 进程还在就别再拉一个：新代理抢不到互斥体会立刻退出，除了多一条日志什么也做不到。
                if (!_sessionAgent.NeedsRestart && _sessionAgent.HasLiveAgentProcess())
                {
                    AppLog.Info("分身端进程仍在（心跳停滞），跳过重启以免多开。");
                    return;
                }

                AppLog.Info(_sessionAgent.NeedsRestart
                    ? "分身端脚本已更新，拉起新代理替换旧的。"
                    : "分身端未在运行，重新拉起。");
                QueueSessionAgentStart();
            }
            catch (ObjectDisposedException)
            {
                // 窗口关闭、服务释放时探针自然结束。
            }
            catch (Exception exception) when (exception is not OutOfMemoryException
                                                  and not StackOverflowException)
            {
                AppLog.Warn("后台检查分身端运行状态失败；下轮继续。", exception);
            }
            finally
            {
                Volatile.Write(ref _sessionAgentHealthProbeInProgress, 0);
            }
        });
    }

    /// <summary>
    /// 代理拉起会枚举子会话、等待旧进程退出，必要时还要等任务计划程序完成；
    /// 这些都不是 UI 工作。放到线程池后，连接状态回调仍会立即返回，键盘鼠标不再
    /// 为一次进程替换停顿数秒。服务内部的安装锁会串行保护每次实际检查，避免并发安装冲突。
    /// </summary>
    private void QueueSessionAgentStart()
    {
        _ = Task.Run(() =>
        {
            try
            {
                _sessionAgent.TryStartInChildSession();
            }
            catch (ObjectDisposedException)
            {
                // 窗口正在关闭，代理生命周期已结束。
            }
            catch (Exception exception) when (exception is not OutOfMemoryException
                                                  and not StackOverflowException)
            {
                AppLog.Warn("在后台拉起分身端失败。", exception);
            }
        });
    }

    private void OnChildSessionIsolationFailed(
        object? sender,
        ChildSessionConnectionFailedEventArgs e)
    {
        _ = Application.Current.Dispatcher.BeginInvoke(
            DispatcherPriority.Normal,
            new Action(() =>
            {
                IsSystemShortcutsReconnectPending = false;
                IsAudioReconnectPending = false;
                IsWatchModeEnabled = _childSessionService.WatchModeEnabled;
                UpdateConnectionStatus();

                var isolationMessage = string.IsNullOrWhiteSpace(e.Message)
                    ? "输入或启动项隔离失败。"
                    : e.Message;
                // 隔离失败不再关闭 MCP；保持监听和开关状态，只记录日志。
                AppLog.Warn("输入或启动项隔离失败，MCP 保持运行：" + isolationMessage);
            }));
    }

    private void OnChildSessionConnectionFailed(
        object? sender,
        ChildSessionConnectionFailedEventArgs e)
    {
        _ = Application.Current.Dispatcher.BeginInvoke(
            DispatcherPriority.Normal,
            new Action(() =>
            {
                IsSystemShortcutsReconnectPending = false;
                IsAudioReconnectPending = false;
                UpdateConnectionStatus();
                ShowNotification(
                Locale.Get("Notify.RdpFailed.Title"),
                e.Message + Locale.Get("Notify.RdpFailed.Suffix"),
                    InfoBarSeverity.Error,
                    TimeSpan.FromSeconds(10));

                // 连接失败时自动弹诊断面板：RDP ActiveX 只会回报「发生内部错误」，
                // 真正的原因几乎都在环境检查里，让用户自己去菜单里找太绕。
                // 打上「启动失败」横幅并带上「密码可能不正确」的推断——两者都是这次失败的一部分。
                ShowDiagnostics(
                    showAll: false,
                    startupFailure: true,
                    credentialHint: _childSessionService.CredentialFailureSuspected);
            }));
    }

    /// <summary>
    /// 面板上「设置自动登录…」被点击：输入并验证密码，通过后启用本程序的自动登录。
    ///
    /// 「密码可能不正确」这条结论只有用户把密码重设一次才算处理掉，
    /// 所以成功之后要一并作废推断，让面板上的那条跟着消失。
    /// </summary>
    private async void OnPasswordSetupRequested(object? sender, EventArgs e)
    {
        if (!await TrySaveAndVerifyPasswordAsync())
        {
            return;
        }

        if (!AutoLoginEnabled)
        {
            EnableAppAutoLogin();
        }

        _childSessionService.ClearCredentialFailureSuspected();
        _diagnosticsWindow?.SetCredentialHint(false);
    }

    private void OnSystemShortcutsReconnectCompleted(object? sender, EventArgs e)
    {
        _ = Application.Current.Dispatcher.BeginInvoke(
            DispatcherPriority.Normal,
            new Action(() =>
            {
                IsSystemShortcutsReconnectPending = false;
                UpdateConnectionStatus();
                ShowNotification(
                Locale.Get("Notify.Applied.Title"),
                SendSystemShortcutsToRemote
                    ? Locale.Get("Notify.Applied.ToChild")
                    : Locale.Get("Notify.Applied.ToLocal"),
                    InfoBarSeverity.Success);
            }));
    }

    private void OnAutoLaunchSkipped(object? sender, string message)
    {
        _ = Application.Current.Dispatcher.BeginInvoke(
            DispatcherPriority.Normal,
            new Action(() =>
            {
                ShowNotification(
                    Locale.Get("Startup.AutoLaunchSkipped.Title"),
                    string.IsNullOrWhiteSpace(message)
                        ? Locale.Get("Startup.AutoLaunchSkipped.Message")
                        : message,
                    InfoBarSeverity.Warning,
                    TimeSpan.FromSeconds(12));
            }));
    }

    private void OnAudioReconnectCompleted(object? sender, bool confirmed)
    {
        _ = Application.Current.Dispatcher.BeginInvoke(
            DispatcherPriority.Normal,
            new Action(() =>
            {
                IsAudioReconnectPending = false;
                IsAudioMuted = _childSessionService.AudioMuted;
                UpdateConnectionStatus();
                if (!confirmed)
                {
                    ShowNotification(
                        Locale.Get("Notify.AudioSwitchFailed.Title"),
                        Locale.Get("Svc.Status.AudioUnconfirmed"),
                        InfoBarSeverity.Warning,
                        TimeSpan.FromSeconds(8));
                    return;
                }

                ShowNotification(
                    IsAudioMuted ? Locale.Get("Notify.Muted.Title") : Locale.Get("Notify.SoundOn.Title"),
                    IsAudioMuted
                        ? Locale.Get("Notify.Muted.Message")
                        : Locale.Get("Notify.SoundOn.Message"),
                    InfoBarSeverity.Success);
            }));
    }

    private bool NotifyIfMcpTokenRotated()
    {
        if (!McpTokenStore.ConsumeTokenRotation())
        {
            return false;
        }

        ShowNotification(
            Locale.Get("Notify.McpTokenRotated.Title"),
            Locale.Get("Notify.McpTokenRotated.Message"),
            InfoBarSeverity.Warning,
            TimeSpan.FromSeconds(12));
        return true;
    }

    internal void NotifyRelativeInputReady() =>
        ShowNotification(
            Locale.Get("Menu.RelativeMouseMode"),
            Locale.Get("Notify.RelativeMouse.Requested"),
            InfoBarSeverity.Informational,
            TimeSpan.FromSeconds(8));

    internal void NotifyRelativeInputFailure(string error) =>
        ShowNotification(
            Locale.Get("Menu.RelativeMouseMode"),
            Locale.Format("Notify.RelativeMouse.ChannelFailed", error),
            InfoBarSeverity.Warning,
            TimeSpan.FromSeconds(10));

    internal void NotifyAutomaticResolutionUnavailable() =>
        ShowNotification(
            Locale.Get("Notify.AutomaticResolution.Title"),
            Locale.Get("Notify.AutomaticResolution.Message"),
            InfoBarSeverity.Warning,
            TimeSpan.FromSeconds(10));

    internal void NotifyAutomaticResolutionReconnecting() =>
        ShowNotification(
            Locale.Get("Notify.AutomaticResolution.ReconnectingTitle"),
            Locale.Get("Notify.AutomaticResolution.Reconnecting"),
            InfoBarSeverity.Informational,
            TimeSpan.FromSeconds(10));

    private void ShowNotification(
        string title,
        string message,
        InfoBarSeverity severity,
        TimeSpan? duration = null)
    {
        _notificationTimer.Stop();
        NotificationTitle = title;
        NotificationMessage = message;
        NotificationSeverity = severity;
        IsNotificationOpen = true;
        _notificationTimer.Interval = duration ?? TimeSpan.FromSeconds(5);
        _notificationTimer.Start();
    }

    /// <summary>
    /// 通知是否仍在有效期内（超时定时器还没走完）。
    ///
    /// 窗口隐藏时通知条会被临时关掉，而它是两向绑定的，一关就把 IsNotificationOpen
    /// 写回 false。所以恢复窗口时不能看那个值，只能看定时器还在不在跑。
    /// </summary>
    public bool IsNotificationActive => _notificationTimer.IsEnabled;

    private void OnNotificationTimerTick(object? sender, EventArgs e)
    {
        _notificationTimer.Stop();
        IsNotificationOpen = false;
    }

    private void UpdateConnectionStatus()
    {
        var connectedState = _childSessionService.ConnectedState;
        var childSessionId = _childSessionService.ChildSessionId;
        IsTopmost = _childSessionService.TopmostEnabled;
        IsAdaptive = _childSessionService.SmartSizingEnabled;
        IsLocalGraphicsAccelerationEnabled = _childSessionService.LocalGraphicsAccelerationEnabled;
        SendSystemShortcutsToRemote = _childSessionService.SendSystemShortcutsToRemote;
        IsWatchModeEnabled = _childSessionService.WatchModeEnabled;
        IsAudioMuted = _childSessionService.AudioMuted;
        IsRdpConnected = connectedState == 1;
        IsLoginComplete = !IsSessionClosing && _childSessionService.IsLoginComplete;
        UpdateMcpStatus();
        IsConnectionPromptVisible = IsSessionClosing || (connectedState == 0 && !_startRequested);

        // 连上了说明凭据是对的：这次失败的推断作废，面板上那条提示跟着撤掉。
        // 只在确实还挂着推断时才动手，避免每轮轮询都写一次。
        if (IsRdpConnected && _childSessionService.CredentialFailureSuspected)
        {
            _childSessionService.ClearCredentialFailureSuspected();
            _diagnosticsWindow?.SetCredentialHint(false);
        }

        if (IsSessionClosing)
        {
            ConnectionStatusBrush = Brushes.Orange;
            ConnectionStatusTitle = Locale.Get("Main.Status.Closing");
            ConnectionStatusDescription = Locale.Get("Main.Status.Closing.Description");
            RdpStatusText = connectedState == 0 ? Locale.Get("Main.Rdp.Disconnected") : Locale.Get("Main.Rdp.Disconnecting");
            ChildSessionStatusText = childSessionId is null
                ? Locale.Get("Main.Status.Closing.Confirming")
                : Locale.Format("Main.Status.Closing.LoggingOff", childSessionId.Value);
            ConnectionStatusToolTip = Locale.Get("Main.Status.Closing.ToolTip");
            return;
        }

        if (IsRdpConnected)
        {
            ConnectionStatusBrush = Brushes.LimeGreen;
            ConnectionStatusTitle = Locale.Get("Main.Status.Connected");
            ConnectionStatusDescription = Locale.Get("Main.Status.Connected.Description");
        }
        else if (connectedState == 2)
        {
            ConnectionStatusBrush = childSessionId is null ? Brushes.Red : Brushes.DodgerBlue;
            ConnectionStatusTitle = Locale.Get("Main.Status.Connecting");
            ConnectionStatusDescription = Locale.Get("Main.Status.Connecting.Description");
        }
        else if (childSessionId is not null)
        {
            ConnectionStatusBrush = Brushes.DodgerBlue;
            ConnectionStatusTitle = Locale.Get("Main.Status.Started");
            ConnectionStatusDescription = Locale.Get("Main.Status.Started.Description");
        }
        else
        {
            ConnectionStatusBrush = Brushes.Red;
            ConnectionStatusTitle = Locale.Get("Main.Status.NotStarted");
            ConnectionStatusDescription =
            Locale.Get("Main.Status.Description");
        }

        RdpStatusText = connectedState switch
        {
                0 => Locale.Get("Main.Rdp.NotConnected"),
                1 => Locale.Get("Main.Rdp.Connected"),
                2 => Locale.Get("Main.Rdp.Connecting"),
                _ => Locale.Format("Main.Rdp.Unknown", connectedState)
        };
        ChildSessionStatusText = childSessionId is null
                ? Locale.Get("Main.Session.None")
                : Locale.Format("Main.Session.Number", childSessionId.Value);
        ConnectionStatusToolTip = _childSessionService.StatusText;
    }

    private static void ShowError(Exception exception)
    {
        var actualException = exception.GetBaseException();
        var suggestion = actualException is System.ComponentModel.Win32Exception { NativeErrorCode: 5 }
                ? Locale.Get("Error.AccessDenied.Suffix")
            : string.Empty;

        AppLog.Error("界面操作失败。", actualException);
        Dialogs.ShowError(
            $"{actualException.Message}{suggestion}",
                Locale.Get("Main.Title"));
    }
}
