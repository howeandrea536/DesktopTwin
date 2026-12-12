using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using DesktopTwin.Interop;
using DesktopTwin.Localization;

namespace DesktopTwin.Services;

/// <summary>
/// MCP 工具在主进程一侧的执行结果。会话类工具不经过分身代理，直接操作
/// <see cref="ChildSessionService"/>，因此复用同一套成功/错误结构。
/// </summary>
internal sealed class McpHostResult
{
    private McpHostResult(bool ok, JsonObject? payload, string? errorCode, string? errorMessage)
    {
        Ok = ok;
        Payload = payload ?? new JsonObject();
        ErrorCode = errorCode;
        ErrorMessage = errorMessage;
    }

    public bool Ok { get; }

    public JsonObject Payload { get; }

    public string? ErrorCode { get; }

    public string? ErrorMessage { get; }

    public static McpHostResult Success(JsonObject payload) =>
        new(true, payload, null, null);

    public static McpHostResult Failure(string code, string message) =>
        new(false, null, code, message);
}

/// <summary>
/// 由主进程直接实现的 MCP 工具。与走命名管道的分身代理工具分开，
/// 这样会话管理、RDP 输入回退和终端在分身未连接时也能给出明确错误。
/// </summary>
internal interface IMcpHostController
{
    bool Handles(string toolName);

    Task<McpHostResult> ExecuteAsync(
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken);
}

/// <summary>
/// 会话管理工具的实现：启动、注销、断开、重连、静音、分辨率、观看/控制模式。
///
/// 所有触碰 WPF/RDP 控件的方法都切回 UI 线程执行；MCP 的 HTTP 线程只负责等待，
/// 不会在这里同步阻塞 UI。启动与注销复用 <see cref="MainWindowViewModel"/> 的
/// 完整流程（启动项恢复、代理同步、UU 收尾），避免和界面按钮的行为分叉。
/// </summary>
internal sealed class McpHostController : IMcpHostController
{
    private static readonly HashSet<string> SessionTools = new(StringComparer.Ordinal)
    {
        "desktop_session_status",
        "desktop_session_start",
        "desktop_session_logoff",
        "desktop_session_disconnect",
        "desktop_session_reconnect",
        "desktop_session_set_muted",
        "desktop_session_set_resolution",
        "desktop_session_set_input_mode",
        "desktop_terminal_exec"
    };

    /// <summary>支持 <c>transport=rdp</c> 的截图工具。</summary>
    public static readonly HashSet<string> ScreenshotTools = new(StringComparer.Ordinal)
    {
        "desktop_screenshot"
    };

    /// <summary>支持 <c>elevated=true</c> 的进程工具。</summary>
    public static readonly HashSet<string> ElevatableTools = new(StringComparer.Ordinal)
    {
        "desktop_process_launch",
        "desktop_process_kill"
    };

    private readonly ChildSessionService _session;
    private readonly Func<CancellationToken, Task<bool>> _startSession;
    private readonly Func<CancellationToken, Task> _logoffSession;
    private readonly Dispatcher? _dispatcher;
    private readonly Func<bool> _allowElevated;
    private readonly Func<McpElevationRequest, CancellationToken, Task<bool>>? _requestElevation;
    private int _noLimitedTokenLogged;
    private static readonly JsonSerializerOptions ConsentJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public McpHostController(
        ChildSessionService session,
        Func<CancellationToken, Task<bool>> startSession,
        Func<CancellationToken, Task> logoffSession,
        Dispatcher? dispatcher,
        Func<bool>? allowElevated = null,
        Func<McpElevationRequest, CancellationToken, Task<bool>>? requestElevation = null)
    {
        _session = session;
        _startSession = startSession;
        _logoffSession = logoffSession;
        _dispatcher = dispatcher;
        _allowElevated = allowElevated ?? (static () => false);
        _requestElevation = requestElevation;
    }

    public bool Handles(string toolName) =>
        SessionTools.Contains(toolName)
        || ScreenshotTools.Contains(toolName)
        || ElevatableTools.Contains(toolName);

    public async Task<McpHostResult> ExecuteAsync(
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            return toolName switch
            {
                "desktop_session_status" => await StatusAsync(cancellationToken).ConfigureAwait(false),
                "desktop_session_start" => await StartAsync(cancellationToken).ConfigureAwait(false),
                "desktop_session_logoff" => await LogoffAsync(cancellationToken).ConfigureAwait(false),
                "desktop_session_disconnect" => await DisconnectAsync(cancellationToken).ConfigureAwait(false),
                "desktop_session_reconnect" => await ReconnectAsync(cancellationToken).ConfigureAwait(false),
                "desktop_session_set_muted" => await SetMutedAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_session_set_resolution" => await SetResolutionAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_session_set_input_mode" => await SetInputModeAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_terminal_exec" => await TerminalExecAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_screenshot" => await RdpScreenshotAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_process_launch" => await ElevatedLaunchAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_process_kill" => await ElevatedKillAsync(arguments, cancellationToken).ConfigureAwait(false),
                _ => McpHostResult.Failure("unknown_operation", "未知的主进程工具：" + toolName)
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn($"MCP 会话工具 {toolName} 执行失败。", exception);
            return McpHostResult.Failure("session_error", exception.Message);
        }
    }

    private async Task<McpHostResult> StatusAsync(CancellationToken cancellationToken)
    {
        var status = await OnUiAsync(BuildStatus, cancellationToken).ConfigureAwait(false);
        return McpHostResult.Success(status);
    }

    private async Task<McpHostResult> StartAsync(CancellationToken cancellationToken)
    {
        var connected = await _startSession(cancellationToken).ConfigureAwait(false);
        var status = await OnUiAsync(BuildStatus, cancellationToken).ConfigureAwait(false);
        if (!connected)
        {
            return McpHostResult.Failure(
                "start_failed",
                "启动分身失败或已取消。可通过日志查看原因，或调用 desktop_status 检查当前状态。");
        }

        return McpHostResult.Success(status);
    }

    private async Task<McpHostResult> LogoffAsync(CancellationToken cancellationToken)
    {
        await _logoffSession(cancellationToken).ConfigureAwait(false);
        var status = await OnUiAsync(BuildStatus, cancellationToken).ConfigureAwait(false);
        return McpHostResult.Success(status);
    }

    private async Task<McpHostResult> DisconnectAsync(CancellationToken cancellationToken)
    {
        var disconnected = await OnUiAsync(
            () => _session.DisconnectDesktopForSwitch(cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var status = await OnUiAsync(BuildStatus, cancellationToken).ConfigureAwait(false);
        if (!disconnected && IsConnected(status))
        {
            return McpHostResult.Failure(
                "disconnect_failed",
                "无法断开会话桌面；当前连接仍然存在。请稍后重试或查看日志。");
        }

        return McpHostResult.Success(status);
    }

    private static bool IsConnected(JsonObject status) =>
        status["connected"] is JsonValue value
        && value.TryGetValue<bool>(out var connected)
        && connected;

    private async Task<McpHostResult> ReconnectAsync(CancellationToken cancellationToken)
    {
        var sessionExists = await OnUiAsync(
            () =>
            {
                _session.RefreshState();
                return _session.ChildSessionId is not null;
            },
            cancellationToken).ConfigureAwait(false);

        if (!sessionExists)
        {
            return McpHostResult.Failure(
                "no_session",
                "当前没有可重连的分身会话。请先调用 desktop_session_start 启动。");
        }

        var connected = await _session
            .EnsureDesktopConnectedAsync(cancellationToken, showWindow: false, existingSessionOnly: true)
            .ConfigureAwait(false);
        var status = await OnUiAsync(BuildStatus, cancellationToken).ConfigureAwait(false);
        if (!connected)
        {
            return McpHostResult.Failure(
                "reconnect_failed",
                "重连分身超时或失败。会话可能已被注销，可调用 desktop_status 检查。");
        }

        return McpHostResult.Success(status);
    }

    private async Task<McpHostResult> SetMutedAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (!TryReadBool(arguments, "muted", out var muted))
        {
            return McpHostResult.Failure("invalid_arguments", "参数 muted 必须是布尔值。");
        }

        var status = await OnUiAsync(
            async () =>
            {
                // 状态必须和这次操作在同一个 UI 回调里取，否则另一请求
                // 可能已改变静音状态，导致 applied 描述 A、muted 描述 B。
                var audioResult = await _session
                    .SetAudioMutedAsync(muted, cancellationToken)
                    .ConfigureAwait(true);
                var snapshot = BuildStatus();
                snapshot["applying"] = audioResult.ReconnectStarted;
                snapshot["applied"] = audioResult.AppliedImmediately;
                return snapshot;
            },
            cancellationToken).ConfigureAwait(false);
        return McpHostResult.Success(status);
    }

    private async Task<McpHostResult> SetResolutionAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (!TryReadInt(arguments, "width", out var width)
            || !TryReadInt(arguments, "height", out var height))
        {
            return McpHostResult.Failure(
                "invalid_arguments",
                "参数 width 与 height 必须是整数。");
        }

        try
        {
            var status = await OnUiAsync(
                () =>
                {
                    // SetDesktopSize、BuildStatus 和操作标志必须在同一个
                    // UI 回调里完成，避免另一个请求插入后状态错配。
                    var result = _session.SetDesktopSize(width, height);
                    var snapshot = BuildStatus();
                    snapshot["applying"] = result.Applying;
                    snapshot["reconnecting"] = result.ReconnectStarted;
                    return snapshot;
                },
                cancellationToken).ConfigureAwait(false);
            return McpHostResult.Success(status);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            return McpHostResult.Failure("invalid_resolution", exception.Message);
        }
    }

    private async Task<McpHostResult> SetInputModeAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var mode = ReadString(arguments, "mode");
        bool watch;
        if (string.Equals(mode, "watch", StringComparison.OrdinalIgnoreCase))
        {
            watch = true;
        }
        else if (string.Equals(mode, "control", StringComparison.OrdinalIgnoreCase))
        {
            watch = false;
        }
        else
        {
            return McpHostResult.Failure(
                "invalid_arguments",
                "参数 mode 必须是 watch 或 control。");
        }

        await OnUiAsync(
            () =>
            {
                _session.SetWatchModeEnabled(watch);
                return true;
            },
            cancellationToken).ConfigureAwait(false);

        var status = await OnUiAsync(BuildStatus, cancellationToken).ConfigureAwait(false);
        return McpHostResult.Success(status);
    }

    private async Task<McpHostResult> RdpScreenshotAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var left = ReadOptionalInt(arguments, "left");
        var top = ReadOptionalInt(arguments, "top");
        var width = ReadOptionalInt(arguments, "width");
        var height = ReadOptionalInt(arguments, "height");
        var scale = ReadString(arguments, "scale") ?? "viewport";
        bool native;
        if (string.Equals(scale, "native", StringComparison.OrdinalIgnoreCase))
        {
            native = true;
        }
        else if (string.Equals(scale, "viewport", StringComparison.OrdinalIgnoreCase))
        {
            native = false;
        }
        else
        {
            return McpHostResult.Failure(
                "invalid_arguments",
                "参数 scale 必须是 viewport 或 native。");
        }

        var result = await _session
            .CaptureRdpScreenshotAsync(left, top, width, height, native, cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success || result.PngBytes is null)
        {
            return McpHostResult.Failure(
                "screenshot_failed",
                result.Error ?? "RDP 画面捕获失败。");
        }

        var transformed = TransformScreenshot(
            result.PngBytes,
            arguments,
            result.Width,
            result.Height);
        if (transformed.Error is { } transformError)
        {
            return McpHostResult.Failure("invalid_arguments", transformError);
        }

        var warning = result.TemporarilyShown
            ? string.IsNullOrWhiteSpace(result.Warning)
                ? "窗口已临时显示后恢复。"
                : result.Warning + " 窗口已临时显示后恢复。"
            : result.Warning;
        var cursorRequested = TryReadBool(arguments, "includeCursor", out var includeCursor)
                              && includeCursor;
        if (cursorRequested)
        {
            warning = string.IsNullOrWhiteSpace(warning)
                ? "RDP 画面捕获不包含光标标记；需要光标叠加时请使用 transport=agent。"
                : warning + " RDP 画面捕获不包含光标标记；需要光标叠加时请使用 transport=agent。";
        }

        var maxBytes = ReadOptionalInt(arguments, "maxBytes") ?? 0;
        var budgetMet = maxBytes <= 0 || transformed.Bytes.Length <= maxBytes;
        if (!budgetMet)
        {
            warning = string.IsNullOrWhiteSpace(warning)
                ? "maxBytes 未满足：RDP 截图无法进一步压缩，请降低 maxWidth/maxHeight 或改用 transport=agent。"
                : warning + " maxBytes 未满足：RDP 截图无法进一步压缩，请降低 maxWidth/maxHeight 或改用 transport=agent。";
        }

        var payload = new JsonObject
        {
            ["data"] = Convert.ToBase64String(transformed.Bytes),
            ["mimeType"] = transformed.MimeType,
            ["width"] = transformed.Width,
            ["height"] = transformed.Height,
            ["format"] = transformed.Format,
            ["bytes"] = transformed.Bytes.Length,
            ["transport"] = "rdp",
            ["scale"] = native ? "native" : "viewport",
            ["temporarilyShown"] = result.TemporarilyShown,
            ["nativeApplied"] = result.NativeApplied,
            ["usedCachedFrame"] = result.UsedCachedFrame,
            ["warning"] = warning
        };

        // 显式区域截图时把区域原点带回，否则帧会把裁剪后的图像误当成从 (0,0) 开始，
        // 客户端换算出的屏幕坐标会整体偏移。
        if (left is { } regionLeft)
        {
            payload["left"] = regionLeft;
        }

        if (top is { } regionTop)
        {
            payload["top"] = regionTop;
        }

        if (maxBytes > 0)
        {
            payload["maxBytes"] = maxBytes;
            payload["budgetMet"] = budgetMet;
        }

        if (transformed.Quality is { } quality)
        {
            payload["quality"] = quality;
        }

        if (transformed.Width != transformed.ScreenWidth
            || transformed.Height != transformed.ScreenHeight)
        {
            payload["downscaled"] = true;
            payload["screenWidth"] = transformed.ScreenWidth;
            payload["screenHeight"] = transformed.ScreenHeight;
            payload["scaleX"] = Math.Round(
                (double)transformed.ScreenWidth / transformed.Width,
                4);
            payload["scaleY"] = Math.Round(
                (double)transformed.ScreenHeight / transformed.Height,
                4);
        }

        return McpHostResult.Success(payload);
    }

    private static (
        byte[] Bytes,
        string MimeType,
        int Width,
        int Height,
        int ScreenWidth,
        int ScreenHeight,
        string Format,
        int? Quality,
        string? Error) TransformScreenshot(
        byte[] pngBytes,
        JsonObject arguments,
        int sourceWidth,
        int sourceHeight)
    {
        var format = ReadString(arguments, "format")?.ToLowerInvariant() ?? "png";
        if (string.Equals(format, "jpg", StringComparison.Ordinal))
        {
            format = "jpeg";
        }

        if (!string.Equals(format, "png", StringComparison.Ordinal)
            && !string.Equals(format, "jpeg", StringComparison.Ordinal))
        {
            return (Array.Empty<byte>(), "image/png", 0, 0, 0, 0, "png", null,
                "参数 format 必须是 png 或 jpeg。");
        }

        var quality = ReadOptionalInt(arguments, "quality") ?? 80;
        if (quality is < 1 or > 100)
        {
            return (Array.Empty<byte>(), "image/png", 0, 0, 0, 0, "png", null,
                "参数 quality 必须在 1–100 之间。");
        }

        var maxWidth = ReadOptionalInt(arguments, "maxWidth");
        var maxHeight = ReadOptionalInt(arguments, "maxHeight");
        if (maxWidth is < 1 or > 16384 || maxHeight is < 1 or > 16384)
        {
            return (Array.Empty<byte>(), "image/png", 0, 0, 0, 0, "png", null,
                "参数 maxWidth/maxHeight 必须在 1–16384 之间。");
        }

        var resample = maxWidth is > 0 || maxHeight is > 0;
        if (!resample && string.Equals(format, "png", StringComparison.Ordinal))
        {
            return (pngBytes, "image/png", sourceWidth, sourceHeight,
                sourceWidth, sourceHeight, "png", null, null);
        }

        try
        {
            using var source = new System.Drawing.Bitmap(new MemoryStream(pngBytes));
            var screenWidth = source.Width;
            var screenHeight = source.Height;
            System.Drawing.Bitmap? scaled = null;
            try
            {
                var scale = 1.0;
                if (maxWidth is > 0)
                {
                    scale = Math.Min(scale, (double)maxWidth.Value / source.Width);
                }

                if (maxHeight is > 0)
                {
                    scale = Math.Min(scale, (double)maxHeight.Value / source.Height);
                }

                var output = source;
                if (scale < 1.0)
                {
                    var width = Math.Max(1, (int)Math.Round(source.Width * scale));
                    var height = Math.Max(1, (int)Math.Round(source.Height * scale));
                    scaled = new System.Drawing.Bitmap(
                        width,
                        height,
                        System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    using (var graphics = System.Drawing.Graphics.FromImage(scaled))
                    {
                        graphics.InterpolationMode =
                            System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        graphics.PixelOffsetMode =
                            System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                        graphics.DrawImage(
                            source,
                            new System.Drawing.Rectangle(0, 0, width, height));
                    }

                    output = scaled;
                }

                using var memory = new MemoryStream();
                if (string.Equals(format, "jpeg", StringComparison.Ordinal))
                {
                    SaveJpeg(output, memory, quality);
                    return (memory.ToArray(), "image/jpeg", output.Width, output.Height,
                        screenWidth, screenHeight, "jpeg", quality, null);
                }

                output.Save(memory, System.Drawing.Imaging.ImageFormat.Png);
                return (memory.ToArray(), "image/png", output.Width, output.Height,
                    screenWidth, screenHeight, "png", null, null);
            }
            finally
            {
                scaled?.Dispose();
            }
        }
        catch (Exception exception)
        {
            return (Array.Empty<byte>(), "image/png", 0, 0, 0, 0, "png", null,
                "截图转码失败: " + exception.Message);
        }
    }

    private static void SaveJpeg(
        System.Drawing.Bitmap bitmap,
        Stream stream,
        int quality)
    {
        System.Drawing.Imaging.ImageCodecInfo? codec = null;
        foreach (var candidate in System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders())
        {
            if (candidate.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid)
            {
                codec = candidate;
                break;
            }
        }

        if (codec is null)
        {
            bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Jpeg);
            return;
        }

        using var parameters = new System.Drawing.Imaging.EncoderParameters(1);
        parameters.Param[0] = new System.Drawing.Imaging.EncoderParameter(
            System.Drawing.Imaging.Encoder.Quality,
            (long)quality);
        bitmap.Save(stream, codec, parameters);
    }

    private async Task<McpHostResult> ElevatedLaunchAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var target = ReadString(arguments, "target");
        if (string.IsNullOrWhiteSpace(target))
        {
            return McpHostResult.Failure("invalid_arguments", "缺少参数 target。");
        }

        var launchArguments = ReadString(arguments, "arguments") ?? string.Empty;
        var workingDirectory = ReadString(arguments, "workingDirectory");
        var elevated = TryReadBool(arguments, "elevated", out var requestedElevated)
                       && requestedElevated;
        var childSessionId = await OnUiAsync(
            () =>
            {
                _session.RefreshState();
                return _session.ChildSessionId;
            },
            cancellationToken).ConfigureAwait(false);
        if (childSessionId is null)
        {
            return McpHostResult.Failure(
                "no_session",
                "当前没有已登录的分身会话。请先调用 desktop_session_start。");
        }

        if (elevated)
        {
            var denied = await AuthorizeElevatedAsync(
                new McpElevationRequest(
                    "desktop_process_launch",
                    FormatLaunchRequest(target, launchArguments, workingDirectory)),
                cancellationToken).ConfigureAwait(false);
            if (denied is not null)
            {
                return denied;
            }
        }

        int? processId;
        try
        {
            processId = await ChildSessionProcessLauncher
                .LaunchAndGetProcessIdAsync(
                    childSessionId.Value,
                    target,
                    launchArguments,
                    elevated,
                    workingDirectory,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn("MCP 主进程启动程序失败。", exception);
            return McpHostResult.Failure("launch_failed", exception.Message);
        }

        var actualElevated = processId is { } launchedPid
            ? ChildSessionProcessLauncher.IsProcessElevated(launchedPid)
            : null;
        string? warning = null;
        if (processId is null)
        {
            warning = "程序已启动，但未能在 10 秒内确认 PID；请用 desktop_process_list 查找。";
        }
        else if (actualElevated is null)
        {
            warning = "程序已启动，但无法确认实际权限；请勿把请求权限当作已确认结果。";
        }
        else if (!elevated && actualElevated == true)
        {
            warning = "当前账户没有可用的普通权限令牌（内置管理员或 UAC 未启用），"
                      + "实际以管理员权限启动。";
        }

        return McpHostResult.Success(new JsonObject
        {
            ["started"] = true,
            ["processId"] = processId is { } pid ? pid : null,
            ["elevated"] = actualElevated,
            ["requestedElevated"] = elevated,
            ["target"] = target,
            ["workingDirectory"] = workingDirectory,
            ["warning"] = warning
        });
    }

    private async Task<McpHostResult> ElevatedKillAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (!TryReadInt(arguments, "processId", out var processId) || processId <= 0)
        {
            return McpHostResult.Failure("invalid_arguments", "参数 processId 必须是正整数。");
        }

        var childSessionId = await OnUiAsync(
            () =>
            {
                _session.RefreshState();
                return _session.ChildSessionId;
            },
            cancellationToken).ConfigureAwait(false);
        if (childSessionId is null)
        {
            return McpHostResult.Failure(
                "no_session",
                "当前没有已登录的分身会话，无法确认目标进程属于分身。");
        }

        try
        {
            if (!ProcessNativeMethods.TryGetProcessIdentity(
                    processId,
                    out var identity,
                    out var identityError))
            {
                return McpHostResult.Failure(
                    "invalid_process",
                    new System.ComponentModel.Win32Exception(identityError).Message);
            }

            if (identity.SessionId != (uint)childSessionId.Value)
            {
                return McpHostResult.Failure(
                    "invalid_process",
                    "目标进程不属于当前分身会话。");
            }

            var imageName = Path.GetFileName(identity.ImagePath);
            if (processId == Environment.ProcessId
                || string.Equals(
                    imageName,
                    "DesktopTwin.Agent.exe",
                    StringComparison.OrdinalIgnoreCase))
            {
                return McpHostResult.Failure(
                    "protected_process",
                    "拒绝结束 DesktopTwin 自身或分身控制代理。");
            }

            var denied = await AuthorizeElevatedAsync(
                new McpElevationRequest(
                    "desktop_process_kill",
                    FormatKillRequest(processId, imageName)),
                cancellationToken).ConfigureAwait(false);
            if (denied is not null)
            {
                return denied;
            }

            const int errorInvalidData = 13;
            const int errorTimeout = 1460;
            cancellationToken.ThrowIfCancellationRequested();
            if (!ProcessNativeMethods.TryTerminateProcessExact(
                    processId,
                    identity.SessionId,
                    identity.CreationTimeUtc,
                    identity.ImagePath,
                    timeoutMilliseconds: 5000,
                    out var terminated,
                    out var errorCode))
            {
                if (errorCode == errorInvalidData)
                {
                    return McpHostResult.Failure(
                        "invalid_process",
                        "目标进程在授权期间已退出或 PID 已被复用，拒绝结束进程。");
                }

                if (errorCode == errorTimeout)
                {
                    return McpHostResult.Failure(
                        "terminate_timeout",
                        "已发出结束进程请求，但 5 秒内未确认进程退出。");
                }

                return McpHostResult.Failure(
                    "kill_failed",
                    new System.ComponentModel.Win32Exception(errorCode).Message);
            }

            var response = new JsonObject
            {
                ["processId"] = processId,
                ["terminated"] = true,
                ["elevated"] = true,
                ["requestedElevated"] = true,
                ["via"] = "host"
            };
            if (!terminated)
            {
                response["note"] = "进程已经退出。";
            }

            return McpHostResult.Success(response);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn("MCP 主进程结束进程失败。", exception);
            return McpHostResult.Failure("kill_failed", exception.Message);
        }
    }

    private static int? ReadOptionalInt(JsonObject arguments, string name) =>
        TryReadInt(arguments, name, out var value) ? value : null;

    private async Task<McpHostResult> TerminalExecAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var command = ReadString(arguments, "command");
        if (string.IsNullOrWhiteSpace(command))
        {
            return McpHostResult.Failure("invalid_arguments", "缺少参数 command。");
        }

        var workingDirectory = ReadString(arguments, "workingDirectory");
        var timeoutMs = TryReadInt(arguments, "timeoutMs", out var parsedTimeout)
            ? parsedTimeout
            : 30_000;
        var elevated = TryReadBool(arguments, "elevated", out var parsedElevated) && parsedElevated;

        if (elevated)
        {
            var denied = await AuthorizeElevatedAsync(
                new McpElevationRequest(
                    "desktop_terminal_exec",
                    FormatCommandRequest(command, workingDirectory)),
                cancellationToken).ConfigureAwait(false);
            if (denied is not null)
            {
                return denied;
            }
        }

        try
        {
            var result = await ChildSessionTerminalRunner.ExecuteAsync(
                command,
                workingDirectory,
                timeoutMs,
                elevated,
                cancellationToken).ConfigureAwait(false);
            var response = new JsonObject
            {
                ["exitCode"] = result.ExitCode,
                ["timedOut"] = result.TimedOut,
                ["truncated"] = result.Truncated,
                ["elevated"] = elevated,
                ["output"] = result.Output
            };
            if (!string.IsNullOrEmpty(result.Warning))
            {
                // 超时后清理未能确认时必须让调用方知道命令可能仍在运行。
                response["warning"] = result.Warning;
            }

            return McpHostResult.Success(response);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn("MCP 终端命令执行失败。", exception);
            return McpHostResult.Failure("terminal_failed", exception.Message);
        }
    }

    private async Task<McpHostResult?> AuthorizeElevatedAsync(
        McpElevationRequest request,
        CancellationToken cancellationToken)
    {
        if (_allowElevated())
        {
            return null;
        }

        var boundary = McpElevationBoundaryDetector.Evaluate();
        if (boundary == McpElevationBoundary.NoLimitedToken)
        {
            if (Interlocked.Exchange(ref _noLimitedTokenLogged, 1) == 0)
            {
                AppLog.Info("当前账户没有 linked limited token，MCP 提权操作无需逐次授权。");
            }

            return null;
        }

        if (_requestElevation is null)
        {
            return McpHostResult.Failure(
                "elevation_denied",
                Locale.Get("Mcp.Error.ElevationDenied"));
        }

        return await _requestElevation(request, cancellationToken).ConfigureAwait(false)
            ? null
            : McpHostResult.Failure(
                "elevation_denied",
                Locale.Get("Mcp.Error.ElevationDenied"));
    }

    private static string FormatCommandRequest(
        string command,
        string? workingDirectory) =>
        FormatField("command", command)
        + (string.IsNullOrWhiteSpace(workingDirectory)
            ? string.Empty
            : "\n\n" + FormatField("workingDirectory", workingDirectory));

    private static string FormatLaunchRequest(
        string target,
        string arguments,
        string? workingDirectory) =>
        FormatField("target", target)
        + (string.IsNullOrWhiteSpace(arguments)
            ? string.Empty
            : "\n\n" + FormatField("arguments", arguments))
        + (string.IsNullOrWhiteSpace(workingDirectory)
            ? string.Empty
            : "\n\n" + FormatField("workingDirectory", workingDirectory));

    private static string FormatKillRequest(int processId, string? processName) =>
        "processId:\n"
        + processId.ToString(System.Globalization.CultureInfo.InvariantCulture)
        + (string.IsNullOrWhiteSpace(processName)
            ? string.Empty
            : "\n\n" + FormatField("process", processName));

    // 用 JSON 编码字段值，避免命令/参数里的换行伪造另一个字段标签。
    private static string FormatField(string name, string value) =>
        name + ":\n" + JsonSerializer.Serialize(value, ConsentJsonOptions);

    private JsonObject BuildStatus()
    {
        var sessionId = _session.ChildSessionId;
        var size = _session.DesktopSize;
        return new JsonObject
        {
            ["connected"] = _session.ConnectedState == 1,
            ["connectedState"] = _session.ConnectedState,
            ["sessionId"] = sessionId is { } id ? JsonValue.Create(id) : null,
            ["sessionExists"] = sessionId is not null,
            ["desktopVisible"] = _session.IsDesktopVisible,
            ["watchMode"] = _session.WatchModeVerified,
            ["muted"] = _session.AudioMuted,
            ["width"] = size.Width,
            ["height"] = size.Height
        };
    }

    private async Task<T> OnUiAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            cancellationToken.ThrowIfCancellationRequested();
            return action();
        }

        return await _dispatcher
            .InvokeAsync(action, DispatcherPriority.Normal, cancellationToken)
            .Task
            .ConfigureAwait(false);
    }

    private async Task<T> OnUiAsync<T>(
        Func<Task<T>> action,
        CancellationToken cancellationToken)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await action().ConfigureAwait(false);
        }

        return await await _dispatcher
            .InvokeAsync(action, DispatcherPriority.Normal, cancellationToken)
            .Task
            .ConfigureAwait(false);
    }

    private static string? ReadString(JsonObject arguments, string name) =>
        arguments[name] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static bool TryReadBool(JsonObject arguments, string name, out bool value)
    {
        value = false;
        return arguments[name] is JsonValue node
               && node.TryGetValue(out value)
               && node.GetValueKind() is System.Text.Json.JsonValueKind.True
                   or System.Text.Json.JsonValueKind.False;
    }

    private static bool TryReadInt(JsonObject arguments, string name, out int value)
    {
        value = 0;
        if (arguments[name] is not JsonValue node
            || node.GetValueKind() != System.Text.Json.JsonValueKind.Number)
        {
            return false;
        }

        // 参数校验阶段会把整数统一规范成 long 的 JsonValue；这里不能直接
        // TryGetValue<int>，否则合法的 12 会被误判成非整数。
        if (node.TryGetValue<long>(out var parsed))
        {
            if (parsed < int.MinValue || parsed > int.MaxValue)
            {
                return false;
            }

            value = (int)parsed;
            return true;
        }

        return node.TryGetValue(out value);
    }
}
