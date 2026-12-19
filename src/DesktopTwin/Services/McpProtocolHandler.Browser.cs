using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private const int MaxBrowserInstances = 8;
    private static readonly HttpClient BrowserHttp = new(new HttpClientHandler
    {
        // 只访问 127.0.0.1，绝不能走系统代理。
        UseProxy = false
    })
    {
        Timeout = TimeSpan.FromSeconds(3)
    };

    private static readonly JsonSerializerOptions BrowserJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly object _browserLock = new();
    private readonly List<BrowserInstance> _browsers = new();
    private readonly string _browserStatePath;
    private bool _browsersLoaded;
    private string? _browserStateLoadError;

    private sealed class BrowserInstance
    {
        public string BrowserId { get; set; } = string.Empty;

        public string Browser { get; set; } = string.Empty;

        public string ExecutablePath { get; set; } = string.Empty;

        public string ProfileDir { get; set; } = string.Empty;

        public int Pid { get; set; }

        public int Port { get; set; }

        public bool Headless { get; set; }

        public string State { get; set; } = "starting";

        public string? Version { get; set; }

        public string? WebSocketDebuggerUrl { get; set; }

        public DateTimeOffset StartedAt { get; set; }

        public DateTimeOffset? ExitedAt { get; set; }
    }

    private async Task<JsonObject> BrowserToolAsync(
        JsonNode? id,
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            switch (toolName)
            {
                case "desktop_browser_launch":
                    return await BrowserLaunchAsync(id, arguments, cancellationToken)
                        .ConfigureAwait(false);
                case "desktop_browser_list":
                    return await BrowserListAsync(id, cancellationToken)
                        .ConfigureAwait(false);
                case "desktop_browser_close":
                    return await BrowserCloseAsync(id, arguments, cancellationToken)
                        .ConfigureAwait(false);
                default:
                    return Result(id, ToolError(
                        "unknown_operation",
                        "未知的浏览器工具：" + toolName));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn("MCP 浏览器工具执行失败。", exception);
            return Result(id, ToolError("browser_error", exception.Message));
        }
    }

    private async Task<JsonObject> BrowserLaunchAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var restart = arguments["restart"] is not null && ReadBoolean(arguments["restart"]);
        var requestedBrowserId = ReadString(arguments["browserId"]);
        if (restart && string.IsNullOrWhiteSpace(requestedBrowserId))
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "restart=true 需要同时提供 browserId。"));
        }

        BrowserInstance? existing = null;
        lock (_browserLock)
        {
            EnsureBrowsersLoadedLocked();
            if (!string.IsNullOrWhiteSpace(requestedBrowserId))
            {
                existing = _browsers.FirstOrDefault(item => string.Equals(
                    item.BrowserId,
                    requestedBrowserId,
                    StringComparison.Ordinal));
                if (existing is null)
                {
                    return Result(id, ToolError(
                        "browser_not_found",
                        $"找不到浏览器实例：{requestedBrowserId}"));
                }

                if (!restart
                    && existing.State == "running"
                    && IsProcessAlive(existing.Pid))
                {
                    return Result(id, ToolError(
                        "browser_exists",
                        $"浏览器实例正在运行：{requestedBrowserId}；如需重启请传 restart=true。"));
                }
            }
            else if (_browsers.Count(item =>
                         item.State == "running" && IsProcessAlive(item.Pid))
                     >= MaxBrowserInstances)
            {
                return Result(id, ToolError(
                    "browser_limit_reached",
                    $"运行中的浏览器实例已达上限 {MaxBrowserInstances}。"));
            }
        }

        var browserArgument = ReadString(arguments["browser"])?.ToLowerInvariant();
        var browser = browserArgument
                      ?? existing?.Browser
                      ?? "auto";
        if (browser is not ("auto" or "edge" or "chrome"))
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "browser 必须是 auto、edge 或 chrome。"));
        }

        var explicitExecutablePath = ReadString(arguments["executablePath"]);
        var canReuseExistingExecutable = existing is not null
                                         && (browser == "auto"
                                             || string.Equals(
                                                 existing.Browser,
                                                 browser,
                                                 StringComparison.OrdinalIgnoreCase));
        var executablePath = explicitExecutablePath
                             ?? (canReuseExistingExecutable
                                 ? existing!.ExecutablePath
                                 : null);
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            var detected = DetectBrowser(browser);
            if (detected is null)
            {
                return Result(id, ToolError(
                    "browser_not_found",
                    "找不到 Edge 或 Chrome；可传 executablePath。"));
            }

            browser = detected.Value.Browser;
            executablePath = detected.Value.Path;
        }
        else if (!File.Exists(executablePath))
        {
            return Result(id, ToolError(
                "browser_not_found",
                "executablePath 不存在：" + executablePath));
        }

        var headless = arguments["headless"] is null
            ? existing?.Headless ?? false
            : ReadBoolean(arguments["headless"]);
        var browserId = existing?.BrowserId
                        ?? "br-" + Guid.NewGuid().ToString("N")[..12];
        var extraArguments = ReadStringArray(arguments["extraArguments"]);
        var profileFromExtra = FindArgumentValue(extraArguments, "--user-data-dir=");
        var portFromExtra = FindIntArgumentValue(extraArguments, "--remote-debugging-port=");
        var profileDir = ReadString(arguments["profileDir"])
                         ?? profileFromExtra
                         ?? existing?.ProfileDir;
        var profileRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DesktopTwin",
            "browser-profiles");
        if (string.IsNullOrWhiteSpace(profileDir))
        {
            var preferred = Path.Combine(profileRoot, "default-" + browser);
            profileDir = IsProfileInUse(preferred, browserId)
                ? Path.Combine(profileRoot, browserId)
                : preferred;
        }
        else
        {
            // 统一成绝对路径，避免相对路径在分身会话的工作目录下被解析到别处。
            try
            {
                profileDir = Path.GetFullPath(profileDir);
            }
            catch (Exception exception) when (exception is ArgumentException
                                                  or NotSupportedException
                                                  or PathTooLongException)
            {
                return Result(id, ToolError(
                    "invalid_arguments",
                    "profileDir 不是有效路径：" + exception.Message));
            }
        }
        var port = portFromExtra
                   ?? (int)(ReadInteger(arguments["port"]) ?? 0);
        if (port is < 0 or > 65535)
        {
            return Result(id, ToolError("invalid_arguments", "port 必须在 0–65535 之间。"));
        }

        // 这两个参数已经解析到 profileDir/port，避免 extraArguments 再追加一份造成歧义。
        extraArguments = extraArguments
            .Where(argument => !argument.StartsWith(
                                    "--user-data-dir=",
                                    StringComparison.OrdinalIgnoreCase)
                                && !argument.StartsWith(
                                    "--remote-debugging-port=",
                                    StringComparison.OrdinalIgnoreCase))
            .ToList();

        var urls = new List<string>();
        if (arguments["urls"] is JsonArray urlArray)
        {
            foreach (var node in urlArray)
            {
                if (ReadString(node) is { Length: > 0 } url)
                {
                    urls.Add(url);
                }
            }
        }

        if (urls.Count == 0 && ReadString(arguments["url"]) is { Length: > 0 } singleUrl)
        {
            urls.Add(singleUrl);
        }

        if (urls.Count == 0)
        {
            urls.Add("about:blank");
        }

        var reusingExistingPort = restart && existing is not null && existing.Port == port;
        if (port > 0 && !reusingExistingPort && IsPortOpen(port))
        {
            return Result(id, ToolError(
                "browser_port_in_use",
                $"端口 {port} 已被占用；请改用 port=0 自动分配。"));
        }

        if (IsProfileInUse(profileDir, browserId))
        {
            return Result(id, ToolError(
                "browser_profile_in_use",
                $"profile 已被另一个运行中的浏览器占用：{profileDir}"));
        }

        if (!CanUseAsProfileDirectory(profileDir))
        {
            return Result(id, ToolError(
                "invalid_arguments",
                $"profileDir 或其父路径指向已有文件，必须是目录路径：{profileDir}"));
        }

        if (restart && existing is not null)
        {
            // 所有可预校验项都已通过，才关闭现有实例；校验失败时保留原浏览器。
            var close = await BrowserCloseCoreAsync(
                    existing,
                    force: true,
                    deleteProfile: false,
                    cancellationToken)
                .ConfigureAwait(false);
            if (close.Error is not null)
            {
                return Result(id, ToolError("browser_restart_failed", close.Error));
            }

            if (port > 0 && IsPortOpen(port))
            {
                return Result(id, ToolError(
                    "browser_port_in_use",
                    $"端口 {port} 在关闭旧实例后仍被占用；请改用 port=0 自动分配。"));
            }
        }

        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return Result(id, ToolError(
                "agent_unavailable",
                "分身控制通道尚未启动，无法在分身会话里启动浏览器。"));
        }

        var windowSize = ReadString(arguments["windowSize"]);
        Directory.CreateDirectory(profileDir);
        var activePortFile = Path.Combine(profileDir, "DevToolsActivePort");
        try
        {
            // 复用 profile 时，上一次运行遗留的端口文件会误导发现流程。
            File.Delete(activePortFile);
        }
        catch (Exception)
        {
            // 删不掉时等待流程仍会用 /json/version 校验，避免只信任文件内容。
        }

        var argumentLine = BuildBrowserArguments(
            port,
            profileDir,
            headless,
            windowSize,
            urls,
            extraArguments);

        var launch = await ExecuteAgentAsync(
                pipeName,
                "desktop_process_launch",
                new JsonObject
                {
                    ["target"] = executablePath,
                    ["arguments"] = argumentLine,
                    ["workingDirectory"] = Path.GetDirectoryName(executablePath) ?? string.Empty
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (!launch.Ok)
        {
            return Result(id, ToolError(
                launch.ErrorCode ?? "browser_launch_failed",
                launch.ErrorMessage ?? "启动浏览器失败。"));
        }

        var launchPayload = JsonNode.Parse(launch.Result.GetRawText()) as JsonObject;
        var pid = launchPayload is null
            ? 0
            : (int)(ReadInteger(launchPayload["processId"]) ?? 0);
        if (pid <= 0)
        {
            return Result(id, ToolError(
                "browser_launch_failed",
                "浏览器已启动，但没有返回进程 ID。"));
        }

        (int Port, string? Version, string? WebSocketDebuggerUrl)? endpoint;
        try
        {
            endpoint = await WaitForBrowserEndpointAsync(
                    profileDir,
                    port,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消等待时也要清理已经启动的浏览器，不能留下未登记的孤儿进程。
            var canceledCleanup = await CleanupBrowserProcessAsync(pipeName, pid)
                .ConfigureAwait(false);
            AppLog.Warn(
                "浏览器启动被取消，清理进程 "
                + pid
                + "："
                + (canceledCleanup.Succeeded ? "已结束" : canceledCleanup.Warning));
            throw;
        }

        if (endpoint is null)
        {
            // 清理不能无限等待，否则启动失败会一直卡在这里。
            var cleanup = await CleanupBrowserProcessAsync(pipeName, pid)
                .ConfigureAwait(false);
            var failureDetails = new JsonObject
            {
                ["browserId"] = browserId,
                ["pid"] = pid,
                ["cleanupAttempted"] = cleanup.Attempted,
                ["cleanupSucceeded"] = cleanup.Succeeded
            };
            if (!string.IsNullOrWhiteSpace(cleanup.Warning))
            {
                failureDetails["warning"] = cleanup.Warning;
            }

            if (!cleanup.Succeeded)
            {
                // 无法确认终止时保留一条可回收记录，客户端还能用 browser_close 重试。
                var orphan = new BrowserInstance
                {
                    BrowserId = browserId,
                    Browser = browser == "auto"
                        ? Path.GetFileNameWithoutExtension(executablePath)
                        : browser,
                    ExecutablePath = executablePath,
                    ProfileDir = profileDir,
                    Pid = pid,
                    Port = port,
                    Headless = headless,
                    State = "starting",
                    StartedAt = DateTimeOffset.UtcNow
                };
                lock (_browserLock)
                {
                    EnsureBrowsersLoadedLocked();
                    _browsers.RemoveAll(item => string.Equals(
                        item.BrowserId,
                        orphan.BrowserId,
                        StringComparison.Ordinal));
                    _browsers.Add(orphan);
                    SaveBrowsersLocked();
                }
            }

            return Result(id, ToolError(
                "browser_start_failed",
                "浏览器已启动，但 120 秒内没有开放 CDP 调试端口。"
                + " profile=" + profileDir,
                failureDetails));
        }

        var instance = new BrowserInstance
        {
            BrowserId = browserId,
            Browser = browser == "auto" ? Path.GetFileNameWithoutExtension(executablePath) : browser,
            ExecutablePath = executablePath,
            ProfileDir = profileDir,
            Pid = pid,
            Port = endpoint.Value.Port,
            Headless = headless,
            State = "running",
            Version = endpoint.Value.Version,
            WebSocketDebuggerUrl = endpoint.Value.WebSocketDebuggerUrl,
            StartedAt = DateTimeOffset.UtcNow
        };
        string? stateWarning;
        lock (_browserLock)
        {
            EnsureBrowsersLoadedLocked();
            _browsers.RemoveAll(item => string.Equals(
                item.BrowserId,
                instance.BrowserId,
                StringComparison.Ordinal));
            _browsers.Add(instance);
            stateWarning = SaveBrowsersLocked();
        }

        var launchResultPayload = BuildBrowserPayload(instance);
        AddStateSaveWarning(launchResultPayload, stateWarning);
        return Result(id, BuildJsonResult(launchResultPayload));
    }

    private async Task<JsonObject> BrowserListAsync(
        JsonNode? id,
        CancellationToken cancellationToken)
    {
        List<BrowserInstance> snapshot;
        lock (_browserLock)
        {
            EnsureBrowsersLoadedLocked();
            snapshot = _browsers.Select(item => new BrowserInstance
            {
                BrowserId = item.BrowserId,
                Browser = item.Browser,
                ExecutablePath = item.ExecutablePath,
                ProfileDir = item.ProfileDir,
                Pid = item.Pid,
                Port = item.Port,
                Headless = item.Headless,
                State = item.State,
                Version = item.Version,
                WebSocketDebuggerUrl = item.WebSocketDebuggerUrl,
                StartedAt = item.StartedAt,
                ExitedAt = item.ExitedAt
            }).ToList();
        }

        var changed = false;
        foreach (var instance in snapshot)
        {
            if (instance.State == "closed")
            {
                continue;
            }

            var alive = IsProcessAlive(instance.Pid);
            if (!alive)
            {
                if (instance.State != "exited")
                {
                    instance.State = "exited";
                    instance.ExitedAt = DateTimeOffset.UtcNow;
                    changed = true;
                }

                continue;
            }

            if (instance.Port > 0)
            {
                var version = await TryGetBrowserVersionAsync(
                        instance.Port,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (version is not null
                    && IsUsableWebSocketUri(version.Value.WebSocketDebuggerUrl))
                {
                    if (instance.State != "running"
                        || !string.Equals(
                            instance.Version,
                            version.Value.Version,
                            StringComparison.Ordinal)
                        || !string.Equals(
                            instance.WebSocketDebuggerUrl,
                            version.Value.WebSocketDebuggerUrl,
                            StringComparison.Ordinal))
                    {
                        changed = true;
                    }

                    instance.State = "running";
                    instance.Version = version.Value.Version;
                    instance.WebSocketDebuggerUrl = version.Value.WebSocketDebuggerUrl;
                }
            }
        }

        string? stateWarning = null;
        if (changed)
        {
            lock (_browserLock)
            {
                foreach (var instance in snapshot)
                {
                    var target = _browsers.FirstOrDefault(item => string.Equals(
                        item.BrowserId,
                        instance.BrowserId,
                        StringComparison.Ordinal));
                    if (target is null)
                    {
                        continue;
                    }

                    target.State = instance.State;
                    target.Version = instance.Version;
                    target.WebSocketDebuggerUrl = instance.WebSocketDebuggerUrl;
                    target.ExitedAt = instance.ExitedAt;
                }

                stateWarning = SaveBrowsersLocked();
            }
        }
        else
        {
            lock (_browserLock)
            {
                if (!_browsersLoaded)
                {
                    stateWarning = "读取浏览器状态失败："
                                   + (_browserStateLoadError ?? "未知原因");
                }
            }
        }

        var array = new JsonArray();
        foreach (var instance in snapshot.OrderByDescending(item => item.StartedAt))
        {
            array.Add(BuildBrowserPayload(instance));
        }

        var listPayload = new JsonObject
        {
            ["count"] = array.Count,
            ["browsers"] = array
        };
        AddStateSaveWarning(listPayload, stateWarning);
        return Result(id, BuildJsonResult(listPayload));
    }

    private async Task<JsonObject> BrowserCloseAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var browserId = ReadString(arguments["browserId"]);
        if (string.IsNullOrWhiteSpace(browserId))
        {
            return Result(id, ToolError("invalid_arguments", "缺少参数 browserId。"));
        }

        BrowserInstance? instance;
        lock (_browserLock)
        {
            EnsureBrowsersLoadedLocked();
            instance = _browsers.FirstOrDefault(item => string.Equals(
                item.BrowserId,
                browserId,
                StringComparison.Ordinal));
        }

        if (instance is null)
        {
            return Result(id, ToolError(
                "browser_not_found",
                $"找不到浏览器实例：{browserId}"));
        }

        var force = arguments["force"] is not null && ReadBoolean(arguments["force"]);
        var deleteProfile = arguments["deleteProfile"] is not null
                            && ReadBoolean(arguments["deleteProfile"]);
        var close = await BrowserCloseCoreAsync(
                instance,
                force,
                deleteProfile,
                cancellationToken)
            .ConfigureAwait(false);
        if (close.Error is not null)
        {
            return Result(id, ToolError("browser_close_failed", close.Error));
        }

        var closePayload = new JsonObject
        {
            ["browserId"] = instance.BrowserId,
            ["closed"] = true,
            ["state"] = instance.State,
            ["portReleased"] = close.PortReleased,
            ["profileDeleted"] = close.ProfileDeleted,
            ["profileDir"] = instance.ProfileDir
        };
        AddStateSaveWarning(closePayload, close.StateWarning);
        return Result(id, BuildJsonResult(closePayload));
    }

    private async Task<(string? Error, bool PortReleased, bool ProfileDeleted, string? StateWarning)>
        BrowserCloseCoreAsync(
            BrowserInstance instance,
            bool force,
            bool deleteProfile,
            CancellationToken cancellationToken)
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return ("分身控制通道尚未启动，无法关闭浏览器。", false, false, null);
        }

        if (!IsProcessAlive(instance.Pid))
        {
            MarkBrowserClosed(instance, deleteProfile, out var profileDeleted, out var stateWarning);
            return (null, true, profileDeleted, stateWarning);
        }

        if (!force)
        {
            var windows = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_window_list",
                    new JsonObject { ["includeHidden"] = true },
                    cancellationToken)
                .ConfigureAwait(false);
            if (windows.Ok
                && JsonNode.Parse(windows.Result.GetRawText()) is JsonObject windowsRoot
                && windowsRoot["windows"] is JsonArray windowArray)
            {
                foreach (var node in windowArray)
                {
                    if (node is JsonObject window
                        && ReadInteger(window["processId"]) == instance.Pid)
                    {
                        await ExecuteAgentAsync(
                                pipeName,
                                "desktop_window_close",
                                new JsonObject
                                {
                                    ["windowId"] = ReadInteger(window["windowId"]) ?? 0
                                },
                                cancellationToken)
                            .ConfigureAwait(false);
                        break;
                    }
                }
            }

            await WaitForProcessExitAsync(instance.Pid, 3000, cancellationToken)
                .ConfigureAwait(false);
        }

        if (IsProcessAlive(instance.Pid))
        {
            await ExecuteAgentAsync(
                    pipeName,
                    "desktop_process_kill_tree",
                    new JsonObject { ["processId"] = instance.Pid },
                    cancellationToken)
                .ConfigureAwait(false);
            await WaitForProcessExitAsync(instance.Pid, 5000, cancellationToken)
                .ConfigureAwait(false);
        }

        if (IsProcessAlive(instance.Pid))
        {
            return ("浏览器进程仍在运行，无法确认关闭。", false, false, null);
        }

        var portReleased = instance.Port <= 0
                           || await WaitForPortReleaseAsync(
                                   instance.Port,
                                   4000,
                                   cancellationToken)
                               .ConfigureAwait(false);
        MarkBrowserClosed(instance, deleteProfile, out var deleted, out var closeWarning);
        return (null, portReleased, deleted, closeWarning);
    }

    private static async Task<bool> WaitForPortReleaseAsync(
        int port,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!IsPortOpen(port))
            {
                return true;
            }

            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }

        return !IsPortOpen(port);
    }

    private void MarkBrowserClosed(
        BrowserInstance instance,
        bool deleteProfile,
        out bool profileDeleted,
        out string? stateWarning)
    {
        profileDeleted = false;
        stateWarning = null;
        if (deleteProfile && !string.IsNullOrWhiteSpace(instance.ProfileDir))
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (!Directory.Exists(instance.ProfileDir))
                    {
                        profileDeleted = true;
                        break;
                    }

                    Directory.Delete(instance.ProfileDir, recursive: true);
                    profileDeleted = true;
                    break;
                }
                catch (Exception)
                {
                    Thread.Sleep(200);
                }
            }
        }

        lock (_browserLock)
        {
            var target = _browsers.FirstOrDefault(item => string.Equals(
                item.BrowserId,
                instance.BrowserId,
                StringComparison.Ordinal));
            if (target is not null)
            {
                target.State = "closed";
                target.ExitedAt = DateTimeOffset.UtcNow;
                stateWarning = SaveBrowsersLocked();
            }
        }
    }

    private async Task<(bool Attempted, bool Succeeded, string? Warning)>
        CleanupBrowserProcessAsync(string pipeName, int pid)
    {
        try
        {
            using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var cleanup = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_process_kill_tree",
                    new JsonObject { ["processId"] = pid },
                    cleanupCts.Token)
                .ConfigureAwait(false);
            if (!cleanup.Ok)
            {
                return (true, false, cleanup.ErrorCode ?? "cleanup_failed");
            }

            var payload = JsonNode.Parse(cleanup.Result.GetRawText()) as JsonObject;
            var terminated = payload?["terminated"] is JsonValue terminatedValue
                             && terminatedValue.TryGetValue<bool>(out var flag)
                             && flag;
            return (true, terminated, terminated ? null : "浏览器进程可能仍在运行。");
        }
        catch (Exception exception)
        {
            return (true, false, exception is OperationCanceledException
                ? "清理超时。"
                : exception.Message);
        }
    }

    private async Task<(int Port, string? Version, string? WebSocketDebuggerUrl)?>
        WaitForBrowserEndpointAsync(
            string profileDir,
            int requestedPort,
            CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(120);
        var fromFile = requestedPort <= 0;
        int? port = requestedPort > 0 ? requestedPort : null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (port is null)
            {
                port = TryReadDevToolsPort(profileDir);
            }

            if (port is > 0)
            {
                var version = await TryGetBrowserVersionAsync(
                        port.Value,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (version is not null
                    && IsUsableWebSocketUri(version.Value.WebSocketDebuggerUrl))
                {
                    return (port.Value, version.Value.Version, version.Value.WebSocketDebuggerUrl);
                }

                // 文件里的端口可能来自上一次运行；每轮重读，直到 HTTP 校验通过。
                if (fromFile)
                {
                    port = null;
                }
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    internal static bool IsUsableWebSocketUri(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return (string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
               && (string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal)
                   || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(uri.Host, "::1", StringComparison.Ordinal));
    }
    internal static int? TryReadDevToolsPort(string profileDir)
    {
        try
        {
            var path = Path.Combine(profileDir, "DevToolsActivePort");
            if (!File.Exists(path))
            {
                return null;
            }

            var firstLine = File.ReadLines(path).FirstOrDefault();
            return int.TryParse(firstLine, out var port) && port is > 0 and <= 65535
                ? port
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<(string? Version, string? WebSocketDebuggerUrl)?>
        TryGetBrowserVersionAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            var json = await BrowserHttp.GetStringAsync(
                    "http://127.0.0.1:" + port + "/json/version",
                    timeout.Token)
                .ConfigureAwait(false);
            var payload = JsonNode.Parse(json) as JsonObject;
            if (payload is null)
            {
                return null;
            }

            return (
                ReadString(payload["Browser"]),
                ReadString(payload["webSocketDebuggerUrl"]));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsPortOpen(int port)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            var task = client.ConnectAsync("127.0.0.1", port);
            return task.Wait(500) && client.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task WaitForProcessExitAsync(
        int pid,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!IsProcessAlive(pid))
            {
                return;
            }

            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }
    }

    private JsonObject BuildBrowserPayload(BrowserInstance instance)
    {
        var httpBase = instance.Port > 0
            ? "http://127.0.0.1:" + instance.Port
            : null;
        var payload = new JsonObject
        {
            ["browserId"] = instance.BrowserId,
            ["browser"] = instance.Browser,
            ["executablePath"] = instance.ExecutablePath,
            ["state"] = instance.State,
            ["pid"] = instance.Pid,
            ["port"] = instance.Port,
            ["headless"] = instance.Headless,
            ["profileDir"] = instance.ProfileDir,
            ["startedAt"] = instance.StartedAt
        };
        if (instance.ExitedAt is { } exitedAt)
        {
            payload["exitedAt"] = exitedAt;
        }

        if (httpBase is not null)
        {
            payload["httpBase"] = httpBase;
            payload["versionUrl"] = httpBase + "/json/version";
            payload["listUrl"] = httpBase + "/json/list";
        }

        if (!string.IsNullOrWhiteSpace(instance.Version))
        {
            payload["version"] = instance.Version;
        }

        if (!string.IsNullOrWhiteSpace(instance.WebSocketDebuggerUrl))
        {
            payload["webSocketDebuggerUrl"] = instance.WebSocketDebuggerUrl;
        }

        return payload;
    }

    private void TryCleanupBrowserRecoveryFiles()
    {
        try
        {
            var directory = Path.GetDirectoryName(_browserStatePath);
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return;
            }

            var prefix = Path.GetFileName(_browserStatePath) + ".recovery";
            foreach (var file in Directory.EnumerateFiles(directory, prefix + "*"))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception)
                {
                }
            }
        }
        catch (Exception)
        {
        }
    }

    private void EnsureBrowsersLoadedLocked()
    {
        if (_browsersLoaded)
        {
            return;
        }

        if (!File.Exists(_browserStatePath))
        {
            _browsersLoaded = true;
            _browserStateLoadError = null;
            TryCleanupBrowserRecoveryFiles();
            return;
        }

        try
        {
            var json = File.ReadAllText(_browserStatePath);
            var list = JsonSerializer.Deserialize<List<BrowserInstance>>(json, BrowserJson);
            if (list is null)
            {
                _browserStateLoadError = "浏览器状态文件内容为空或格式无效。";
                AppLog.Warn("读取浏览器状态失败：内容为空或格式无效。");
                return;
            }

            foreach (var instance in list)
            {
                if (!string.IsNullOrWhiteSpace(instance.BrowserId)
                    && !string.IsNullOrWhiteSpace(instance.ProfileDir))
                {
                    _browsers.Add(instance);
                }
            }

            _browsersLoaded = true;
            _browserStateLoadError = null;
            TryCleanupBrowserRecoveryFiles();
        }
        catch (Exception exception)
        {
            // 读取失败不能标记为已加载，否则下一次保存会用空列表覆盖原文件。
            _browserStateLoadError = exception.Message;
            AppLog.Warn("读取浏览器状态失败。", exception);
        }
    }

    private string? SaveBrowsersLocked()
    {
        EnsureBrowsersLoadedLocked();
        var loaded = _browsersLoaded;
        var targetPath = loaded
            ? _browserStatePath
            : _browserStatePath + ".recovery";
        try
        {
            const int MaxRecordedInstances = 32;
            if (_browsers.Count > MaxRecordedInstances)
            {
                var removable = _browsers
                    .Where(item => item.State != "running")
                    .OrderBy(item => item.StartedAt)
                    .Take(_browsers.Count - MaxRecordedInstances)
                    .ToList();
                foreach (var item in removable)
                {
                    _browsers.Remove(item);
                }
            }

            var directory = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(_browsers, BrowserJson);
            var temporary = targetPath + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temporary, json);
            File.Move(temporary, targetPath, overwrite: true);
            if (!loaded)
            {
                return "浏览器状态文件读取失败（"
                       + (_browserStateLoadError ?? "未知原因")
                       + "），未覆盖原文件；本次状态已写入 "
                       + targetPath
                       + "。";
            }

            return null;
        }
        catch (Exception exception)
        {
            AppLog.Warn("保存浏览器状态失败。", exception);
            return "保存浏览器状态失败：" + exception.Message;
        }
    }

    private static void AddStateSaveWarning(JsonObject payload, string? warning)
    {
        payload["statePersisted"] = warning is null;
        if (warning is null)
        {
            return;
        }

        var warnings = payload["warnings"] as JsonArray ?? new JsonArray();
        warnings.Add(warning);
        payload["warnings"] = warnings;
    }

    private static (string Browser, string Path)? DetectBrowser(string browser)
    {
        var candidates = new List<(string Browser, string Path)>();
        if (browser is "auto" or "edge")
        {
            candidates.Add(("edge", Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Microsoft", "Edge", "Application", "msedge.exe")));
            candidates.Add(("edge", Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Microsoft", "Edge", "Application", "msedge.exe")));
        }

        if (browser is "auto" or "chrome")
        {
            candidates.Add(("chrome", Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Google", "Chrome", "Application", "chrome.exe")));
            candidates.Add(("chrome", Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Google", "Chrome", "Application", "chrome.exe")));
        }

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate.Path))
            {
                return candidate;
            }
        }

        return null;
    }

    internal static string BuildBrowserArguments(
        int port,
        string profileDir,
        bool headless,
        string? windowSize,
        IReadOnlyList<string> urls,
        IReadOnlyList<string> extraArguments)
    {
        var arguments = new List<string>
        {
            "--remote-debugging-port=" + port,
            "--user-data-dir=" + QuoteBrowserArgument(profileDir),
            "--remote-allow-origins=*",
            "--no-first-run",
            "--no-default-browser-check"
        };
        if (headless)
        {
            arguments.Add("--headless=new");
        }

        if (!string.IsNullOrWhiteSpace(windowSize))
        {
            arguments.Add("--window-size=" + windowSize);
        }

        foreach (var url in urls)
        {
            arguments.Add(QuoteBrowserArgument(url));
        }

        foreach (var argument in extraArguments)
        {
            arguments.Add(QuoteBrowserArgument(argument));
        }

        return string.Join(" ", arguments);
    }

    private static bool CanUseAsProfileDirectory(string profileDir)
    {
        // Directory.CreateDirectory 会在父路径中存在同名文件时失败；这个检查
        // 必须在关闭旧浏览器前完成，避免破坏性操作后才发现 profile 不可用。
        var current = profileDir;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(current))
            {
                return false;
            }

            if (Directory.Exists(current))
            {
                return true;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent)
                || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            current = parent;
        }

        return true;
    }

    private bool IsProfileInUse(string profileDir, string exceptBrowserId)
    {
        var normalized = NormalizeProfileDir(profileDir);
        lock (_browserLock)
        {
            EnsureBrowsersLoadedLocked();
            return _browsers.Any(item =>
                item.State == "running"
                && IsProcessAlive(item.Pid)
                && !string.Equals(item.BrowserId, exceptBrowserId, StringComparison.Ordinal)
                && string.Equals(
                    NormalizeProfileDir(item.ProfileDir),
                    normalized,
                    StringComparison.OrdinalIgnoreCase));
        }
    }

    private static string NormalizeProfileDir(string profileDir)
    {
        if (string.IsNullOrWhiteSpace(profileDir))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(profileDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            return profileDir.Trim();
        }
    }

    private static string QuoteBrowserArgument(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "\"\"";
        }

        if (value.IndexOf(' ') < 0 && value.IndexOf('\t') < 0 && value.IndexOf('"') < 0)
        {
            return value;
        }

        var escaped = new System.Text.StringBuilder();
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                // 引号前的反斜杠必须成对，再额外一个转义引号。
                escaped.Append('\\', backslashes * 2 + 1);
                escaped.Append('"');
                backslashes = 0;
                continue;
            }

            if (backslashes > 0)
            {
                escaped.Append('\\', backslashes);
                backslashes = 0;
            }

            escaped.Append(character);
        }

        if (backslashes > 0)
        {
            // 结尾反斜杠会转义闭合引号，成对补足。
            escaped.Append('\\', backslashes * 2);
        }

        return "\"" + escaped + "\"";
    }

    private static List<string> ReadStringArray(JsonNode? node)
    {
        var result = new List<string>();
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                if (ReadString(item) is { Length: > 0 } text)
                {
                    result.Add(text);
                }
            }
        }

        return result;
    }

    private static string? FindArgumentValue(
        IReadOnlyList<string> arguments,
        string prefix)
    {
        string? value = null;
        foreach (var argument in arguments)
        {
            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                value = argument[prefix.Length..].Trim('"');
            }
        }

        return value;
    }

    private static int? FindIntArgumentValue(
        IReadOnlyList<string> arguments,
        string prefix)
    {
        var value = FindArgumentValue(arguments, prefix);
        return int.TryParse(value, out var parsed) ? parsed : null;
    }
}
