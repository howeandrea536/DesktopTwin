using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private async Task<JsonObject> InvokeToolAsync(
        JsonNode? id,
        JsonObject parameters,
        CancellationToken cancellationToken)
    {
        var toolName = ReadString(parameters["name"]) ?? "unknown";
        var started = Stopwatch.GetTimestamp();
        var actRecording = new ActRecordingContext();
        var response = await CallToolAsync(id, parameters, cancellationToken, actRecording)
            .ConfigureAwait(false);

        async Task<JsonObject> FinishAsync(JsonObject? arguments, JsonObject finalResponse)
        {
            var completed = await CompleteToolAsync(
                    toolName,
                    arguments,
                    finalResponse,
                    cancellationToken,
                    actRecording)
                .ConfigureAwait(false);
            RecordToolCall(
                toolName,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                completed);
            return completed;
        }

        if (!string.Equals(toolName, "desktop_process_launch", StringComparison.Ordinal)
            || parameters["arguments"] is not JsonObject launchArguments
            || launchArguments["waitForWindow"] is not JsonObject windowCondition
            || IsToolError(response))
        {
            return await FinishAsync(
                    parameters["arguments"] as JsonObject,
                    response)
                .ConfigureAwait(false);
        }

        var timeoutMs = (int)(ReadInteger(launchArguments["waitTimeoutMs"]) ?? 10000);
        if (timeoutMs is < 100 or > 120000)
        {
            timeoutMs = 10000;
        }

        var stabilityMs = (int)(ReadInteger(launchArguments["stabilityMs"]) ?? 0);
        if (stabilityMs is < 0 or > 5000)
        {
            stabilityMs = 0;
        }

        var payload = TryReadToolPayload(response);
        if (payload is null)
        {
            return await FinishAsync(launchArguments, response).ConfigureAwait(false);
        }

        var launchedProcessId = (int)(ReadInteger(payload["processId"]) ?? 0);
        var wait = await WaitForLaunchedWindowAsync(
                windowCondition,
                timeoutMs,
                stabilityMs,
                launchedProcessId,
                cancellationToken)
            .ConfigureAwait(false);

        if (wait.Window is not null && wait.Stable)
        {
            payload["window"] = wait.Window.DeepClone();
            payload["waitElapsedMs"] = wait.ElapsedMs;
            payload["windowStable"] = true;
            return await FinishAsync(
                    launchArguments,
                    RebuildToolResponse(response, payload, isError: false, errorText: null))
                .ConfigureAwait(false);
        }

        payload["waitTimedOut"] = true;
        var ambiguous = wait.Window is null
                        && string.Equals(wait.Error, "ambiguous_window_target", StringComparison.Ordinal);
        var unverifiedTarget = wait.Window is null
                               && string.Equals(wait.Error, "window_target_unverified", StringComparison.Ordinal);
        var queryFailed = wait.Window is null
                          && wait.Error is not null
                          && !ambiguous
                          && !unverifiedTarget;
        payload["waitErrorCode"] = ambiguous
            ? "ambiguous_window_target"
            : unverifiedTarget
                ? "window_target_unverified"
                : queryFailed
                    ? "window_query_failed"
                    : wait.Window is null
                        ? "window_not_found"
                        : "window_not_stable";
        if (wait.Window is not null)
        {
            // 匹配到窗口但没达到 stabilityMs：保留窗口信息，但明确标记未稳定。
            payload["window"] = wait.Window.DeepClone();
            payload["waitElapsedMs"] = wait.ElapsedMs;
            payload["windowStable"] = false;
        }

        if (wait.Error is not null)
        {
            payload["waitError"] = wait.Error;
        }

        var waitMessage = unverifiedTarget
            ? "window_target_unverified: 程序已启动，但未返回可用于绑定窗口的 PID，无法确认等待到的窗口属于本次启动；请显式提供 processId 或使用可返回 PID 的启动方式。"
            : ambiguous
                ? "ambiguous_window_target: 启动后匹配到多个窗口，无法确定目标；请用 processId 或更精确的 className/titleContains。"
                : queryFailed
                    ? "window_query_failed: 程序已启动，但读取窗口列表失败。"
                    : wait.Window is null
                        ? "window_not_found: 程序已启动，但等待窗口超时。"
                        : "window_not_stable: 程序已启动，但窗口未在超时前达到稳定时长。";
        return await FinishAsync(
                launchArguments,
                RebuildToolResponse(
                    response,
                    payload,
                    isError: true,
                    errorText: waitMessage
                               + (wait.Error is null ? string.Empty : " " + wait.Error)))
            .ConfigureAwait(false);
    }

    private async Task<(JsonObject? Window, long ElapsedMs, string? Error, bool Stable)>
        WaitForLaunchedWindowAsync(
            JsonObject condition,
            int timeoutMs,
            int stabilityMs,
            int launchedProcessId,
            CancellationToken cancellationToken)
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return (null, 0, "agent_unavailable: 分身控制通道尚未启动。", false);
        }

        var titleContains = ReadString(condition["titleContains"]);
        var className = ReadString(condition["className"]);
        var processId = ReadInteger(condition["processId"]);
        if (processId is null && launchedProcessId <= 0)
        {
            // 启动成功但拿不到 PID 且调用方也未提供 processId 时，无法证明任何
            // 同名窗口属于本次启动；不能把已存在的窗口当作启动结果返回。
            return (null, 0, "window_target_unverified", false);
        }

        var stopwatch = Stopwatch.StartNew();
        JsonObject? candidate = null;
        string? candidateKey = null;
        long candidateSince = 0;

        // 窗口等待预算同时约束轮询和代理调用；外层调用方取消仍单独区分。
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waitCts.CancelAfter(timeoutMs);
        var waitToken = waitCts.Token;

        try
        {
            while (true)
            {
            var windowsResult = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_window_list",
                    new JsonObject { ["includeHidden"] = false },
                    waitToken)
                .ConfigureAwait(false);
            if (!windowsResult.Ok)
            {
                return (null, stopwatch.ElapsedMilliseconds,
                    DescribeAgentError("desktop_window_list", windowsResult), false);
            }

            JsonObject? match = null;
            var matches = new List<JsonObject>();
            var windowsNode = JsonNode.Parse(windowsResult.Result.GetRawText());
            if (windowsNode is JsonObject windowsObject
                && windowsObject["windows"] is JsonArray windows)
            {
                foreach (var windowNode in windows)
                {
                    if (windowNode is JsonObject window
                        && MatchesWindow(window, titleContains, className, processId))
                    {
                        matches.Add((JsonObject)window.DeepClone());
                    }
                }
            }

            if (matches.Count > 0)
            {
                if (processId is null && launchedProcessId > 0)
                {
                    // 优先绑定本次启动的进程；多个候选但都不属于它时拒绝，
                    // 避免误认一个已存在的同名窗口。
                    match = matches.FirstOrDefault(item =>
                        ReadInteger(item["processId"]) == launchedProcessId);
                    if (match is null && matches.Count > 1)
                    {
                        return (null, stopwatch.ElapsedMilliseconds,
                            "ambiguous_window_target", false);
                    }

                    // 只有一个同名窗口但不属于本次启动进程时也不能接受旧窗口；
                    // 继续等待本次进程创建窗口，超时后按 window_not_found 返回。
                }
                else
                {
                    match = matches[0];
                }
            }

            var elapsed = stopwatch.ElapsedMilliseconds;
            if (match is not null)
            {
                if (elapsed > timeoutMs)
                {
                    // 已经超过等待预算：不再接受为成功，但保留匹配到的窗口，
                    // 让调用方报告“未稳定/超时”而不是“没找到”。
                    return (match, elapsed, null, false);
                }

                if (stabilityMs <= 0)
                {
                    // 默认不做稳定性等待：匹配到即返回，和旧行为一致。
                    return (match, elapsed, null, true);
                }

                var key = WindowIdentityKey(match);
                if (!string.Equals(candidateKey, key, StringComparison.Ordinal))
                {
                    candidate = match;
                    candidateKey = key;
                    candidateSince = elapsed;
                }

                if (elapsed - candidateSince >= stabilityMs)
                {
                    return (candidate ?? match, elapsed, null, true);
                }
            }
            else
            {
                candidate = null;
                candidateKey = null;
            }

            if (elapsed >= timeoutMs)
            {
                return (candidate, elapsed, null, false);
            }

            var remaining = Math.Max(1, timeoutMs - (int)elapsed);
            await Task.Delay(Math.Min(150, remaining), waitToken)
                .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (candidate, stopwatch.ElapsedMilliseconds, null, false);
        }
    }

    private static string WindowIdentityKey(JsonObject window)
    {
        var windowId = ReadInteger(window["windowId"]) ?? 0;
        var bounds = window["bounds"] is JsonObject rect
            ? ReadInteger(rect["left"]) + ":" + ReadInteger(rect["top"])
              + ":" + ReadInteger(rect["width"]) + ":" + ReadInteger(rect["height"])
            : string.Empty;
        return windowId + "|" + bounds;
    }

    private static bool IsToolError(JsonObject response) =>
        response["error"] is not null
        || (response["result"] is JsonObject result
            && result["isError"] is JsonValue value
            && value.TryGetValue<bool>(out var isError)
            && isError);

    private static JsonObject? TryReadToolPayload(JsonObject response)
    {
        if (response["result"] is not JsonObject result)
        {
            return null;
        }

        if (result["structuredContent"] is JsonObject structured)
        {
            return structured.DeepClone() as JsonObject;
        }

        if (result["content"] is not JsonArray content)
        {
            return null;
        }

        foreach (var item in content)
        {
            if (item is not JsonObject contentItem
                || !string.Equals(ReadString(contentItem["type"]), "text", StringComparison.Ordinal)
                || ReadNullableString(contentItem["text"]) is not { } text)
            {
                continue;
            }

            try
            {
                return JsonNode.Parse(text) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return null;
    }

    private static JsonObject RebuildToolResponse(
        JsonObject response,
        JsonObject payload,
        bool isError,
        string? errorText)
    {
        if (response["result"] is not JsonObject result)
        {
            return response;
        }

        if (result["content"] is JsonArray content)
        {
            foreach (var item in content)
            {
                if (item is JsonObject contentItem
                    && string.Equals(
                        ReadString(contentItem["type"]),
                        "text",
                        StringComparison.Ordinal))
                {
                    contentItem["text"] = payload.ToJsonString(IndentedJson)
                                          + (string.IsNullOrWhiteSpace(errorText)
                                              ? string.Empty
                                              : Environment.NewLine + errorText);
                    break;
                }
            }
        }

        result["isError"] = isError;
        result["structuredContent"] = payload.DeepClone();
        return response;
    }

    private void RecordToolCall(string toolName, long elapsedMs, JsonObject response)
    {
        if (!McpToolCatalog.Tools.Any(
                tool => string.Equals(tool.Name, toolName, StringComparison.Ordinal)))
        {
            // 无效名称归入固定项，避免客户端持续发送随机名称时字典无限增长。
            toolName = "invalid_tool";
        }

        var failed = IsToolError(response);
        var errorCode = response["result"] is JsonObject result
                        && result["structuredContent"] is JsonObject structured
            ? ReadNullableString(structured["code"])
            : null;
        var timedOut = errorCode is not null
                       && errorCode.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0;
        var entry = new JsonObject
        {
            ["tool"] = toolName,
            ["elapsedMs"] = elapsedMs,
            ["ok"] = !failed
        };
        if (errorCode is not null)
        {
            entry["errorCode"] = errorCode;
        }

        lock (_metricsLock)
        {
            _recentCalls.Enqueue(entry);
            while (_recentCalls.Count > 20)
            {
                _recentCalls.Dequeue();
            }

            if (!_toolStats.TryGetValue(toolName, out var stat))
            {
                stat = new ToolStat();
                _toolStats[toolName] = stat;
            }

            stat.Count++;
            stat.TotalMs += Math.Max(0, elapsedMs);
            stat.MaxMs = Math.Max(stat.MaxMs, elapsedMs);
            if (failed)
            {
                stat.Failures++;
            }

            if (timedOut)
            {
                stat.Timeouts++;
            }
        }
    }

    private async Task<JsonObject> CallToolAsync(
        JsonNode? id,
        JsonObject parameters,
        CancellationToken cancellationToken,
        ActRecordingContext? actRecording = null)
    {
        var toolName = ReadString(parameters["name"]);
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return Error(id, -32602, "tools/call 缺少 name。");
        }

        if (!McpToolCatalog.Contains(toolName))
        {
            return Error(id, -32602, $"未知工具：{toolName}");
        }

        var argumentsNode = parameters["arguments"];
        if (argumentsNode is not null && argumentsNode is not JsonObject)
        {
            return Error(id, -32602, "tools/call 的 arguments 必须是 JSON 对象。");
        }

        var arguments = argumentsNode as JsonObject ?? new JsonObject();
        var tool = McpToolCatalog.Tools.First(item => item.Name == toolName);
        var argumentError = ValidateArguments(tool.InputSchema, arguments);
        if (argumentError is not null)
        {
            return Error(id, -32602, argumentError);
        }

        if (IsTextOnly && string.Equals(toolName, "desktop_screenshot", StringComparison.Ordinal))
        {
            return Result(id, BuildJsonResult(new JsonObject
            {
                ["textOnly"] = true,
                ["message"] = "text-only 模式已禁用截图；请使用 observe 的窗口和 UIA 信息。"
            }));
        }

        if (McpHostController.ScreenshotTools.Contains(toolName)
            && !IsRdpScreenshotAllowed
            && string.Equals(ReadString(arguments["transport"]), "rdp", StringComparison.OrdinalIgnoreCase))
        {
            return Result(id, ToolError(
                "rdp_screenshot_disabled",
                "MCP 桌面控制菜单未允许 RDP 截图；请改用 transport=agent，或在菜单中开启「允许RDP截图」。"));
        }

        if (string.Equals(toolName, "desktop_observe", StringComparison.Ordinal))
        {
            return await ObserveAsync(id, arguments, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(toolName, "desktop_act", StringComparison.Ordinal))
        {
            return await ActAsync(id, arguments, cancellationToken, actRecording).ConfigureAwait(false);
        }

        if (string.Equals(toolName, "desktop_wait_until", StringComparison.Ordinal))
        {
            return await WaitAsync(id, arguments, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(toolName, "desktop_status", StringComparison.Ordinal))
        {
            return await StatusAsync(id, arguments, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(toolName, "desktop_doctor", StringComparison.Ordinal))
        {
            return await DoctorAsync(id, cancellationToken).ConfigureAwait(false);
        }

        if (toolName.StartsWith("desktop_procedure_", StringComparison.Ordinal))
        {
            return await ProcedureToolAsync(id, toolName, arguments, cancellationToken)
                .ConfigureAwait(false);
        }

        if (string.Equals(toolName, "desktop_terminal_exec", StringComparison.Ordinal)
            && IsAsyncTerminalRequest(arguments))
        {
            return await StartTerminalOperationAsync(id, arguments, cancellationToken)
                .ConfigureAwait(false);
        }

        if (string.Equals(toolName, "desktop_terminal_stop", StringComparison.Ordinal))
        {
            return await StopTerminalOperationAsync(id, arguments, cancellationToken)
                .ConfigureAwait(false);
        }

        if (toolName.StartsWith("desktop_browser_", StringComparison.Ordinal))
        {
            return await BrowserToolAsync(id, toolName, arguments, cancellationToken)
                .ConfigureAwait(false);
        }

        JsonObject? screenshotWindowSpace = null;
        if (string.Equals(toolName, "desktop_screenshot", StringComparison.Ordinal)
            && ReadInteger(arguments["windowId"]) is > 0
            && !HasAnyRegion(arguments))
        {
            var windowResult = await ApplyScreenshotWindowRegionAsync(
                    arguments,
                    cancellationToken)
                .ConfigureAwait(false);
            screenshotWindowSpace = windowResult.WindowSpace;
            if (windowResult.Error is not null)
            {
                return Result(id, windowResult.Error);
            }
        }

        var transport = ReadString(arguments["transport"]);
        var rdpTransport = string.Equals(transport, "rdp", StringComparison.OrdinalIgnoreCase);
        var autoTransport = string.Equals(transport, "auto", StringComparison.OrdinalIgnoreCase);
        var screenshotTool = McpHostController.ScreenshotTools.Contains(toolName);
        if (screenshotTool
            && rdpTransport
            && (ReadInteger(arguments["zoom"]) is > 1 || ReadBoolean(arguments["grid"])))
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "zoom/grid 只支持分身代理截图；请去掉 transport=rdp。"));
        }
        var screenshotNative = screenshotTool
                               && string.Equals(
                                   ReadString(arguments["scale"]),
                                   "native",
                                   StringComparison.OrdinalIgnoreCase);
        var elevatableTool = McpHostController.ElevatableTools.Contains(toolName);
        var elevated = ReadBoolean(arguments["elevated"]);

        // 会话管理工具由主进程直接执行，不依赖分身端代理是否在线。
        // 截图只有 transport=rdp 时走 WGC；进程工具只有 elevated=true 时走主进程。
        if (_hostController is not null
            && _hostController.Handles(toolName)
            && (!screenshotTool || rdpTransport)
            && (!elevatableTool || elevated))
        {
            return await ExecuteHostToolAsync(
                    id,
                    toolName,
                    arguments,
                    cancellationToken,
                    screenshotWindowSpace)
                .ConfigureAwait(false);
        }

        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            // 分身代理不在线时，auto/rdp 截图仍可改走主进程的 RDP 捕获通道。
            if (screenshotTool
                && autoTransport
                && screenshotNative
                && IsRdpScreenshotAllowed
                && _hostController is not null
                && ReadInteger(arguments["zoom"]) is not > 1
                && !ReadBoolean(arguments["grid"]))
            {
                return await ExecuteHostToolAsync(
                        id,
                        toolName,
                        arguments,
                        cancellationToken,
                        screenshotWindowSpace)
                    .ConfigureAwait(false);
            }

            return Result(id, ToolError("agent_unavailable", "分身控制通道尚未启动。"));
        }

        McpAgentResult agentResult;
        try
        {
            using var document = JsonDocument.Parse(arguments.ToJsonString());
            var argumentsElement = document.RootElement.Clone();
            agentResult = await _agentBridge.ExecuteAsync(
                pipeName,
                toolName,
                argumentsElement,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn($"MCP 工具 {toolName} 执行失败。", exception);
            return Result(id, ToolError("agent_error", exception.Message));
        }

        if (!agentResult.Ok)
        {
            // auto 模式：代理截图失败时尝试主进程 RDP 捕获，给调用方一次
            // 透明的回退机会。
            if (_hostController is not null
                && screenshotTool
                && autoTransport
                && screenshotNative
                && IsRdpScreenshotAllowed
                && ReadInteger(arguments["zoom"]) is not > 1
                && !ReadBoolean(arguments["grid"]))
            {
                var fallback = await _hostController
                    .ExecuteAsync(toolName, arguments, cancellationToken)
                    .ConfigureAwait(false);
                if (fallback.Ok)
                {
                    return Result(
                        id,
                        screenshotTool
                            ? BuildScreenshotResponse(fallback.Payload, arguments, screenshotWindowSpace)
                            : BuildJsonResult(fallback.Payload));
                }

                AppLog.Warn(
                    "MCP auto 模式回退 RDP 失败："
                    + (fallback.ErrorMessage ?? "未知原因"));
            }

            return Result(id, ToolError(
                agentResult.ErrorCode ?? "agent_error",
                agentResult.ErrorMessage ?? "分身代理执行失败。"));
        }

        if (agentResult.Result.ValueKind != JsonValueKind.Object)
        {
            return Result(id, ToolError("invalid_agent_response", "分身代理返回的结果不是 JSON 对象。"));
        }

        // 有些程序会让 GDI 截图返回纯黑；auto 模式再试一次 RDP 画面。
        if (screenshotTool
            && autoTransport
            && screenshotNative
            && IsRdpScreenshotAllowed
            && _hostController is not null
            && ReadInteger(arguments["zoom"]) is not > 1
            && !ReadBoolean(arguments["grid"])
            && IsLikelyBlankScreenshot(agentResult.Result))
        {
            var fallback = await _hostController
                .ExecuteAsync(toolName, arguments, cancellationToken)
                .ConfigureAwait(false);
            if (fallback.Ok)
            {
                return Result(id, BuildScreenshotResponse(fallback.Payload, arguments, screenshotWindowSpace));
            }

            AppLog.Warn(
                "MCP auto 截图回退 RDP 失败："
                + (fallback.ErrorMessage ?? "未知原因"));
        }

        if (screenshotTool)
        {
            if (JsonNode.Parse(agentResult.Result.GetRawText()) is not JsonObject screenshotPayload)
            {
                return Result(id, ToolError(
                    "invalid_agent_response",
                    "分身代理返回的截图结果不是 JSON 对象。"));
            }

            return Result(id, BuildScreenshotResponse(screenshotPayload, arguments, screenshotWindowSpace));
        }

        return Result(id, BuildJsonResult(agentResult.Result));
    }

}
