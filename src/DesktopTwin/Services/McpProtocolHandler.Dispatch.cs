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
        var response = await CallToolAsync(id, parameters, cancellationToken)
            .ConfigureAwait(false);
        RecordToolCall(
            toolName,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            response);

        if (!string.Equals(toolName, "desktop_process_launch", StringComparison.Ordinal)
            || parameters["arguments"] is not JsonObject launchArguments
            || launchArguments["waitForWindow"] is not JsonObject windowCondition
            || IsToolError(response))
        {
            return await CompleteToolAsync(
                    toolName,
                    parameters["arguments"] as JsonObject,
                    response,
                    cancellationToken)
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

        var wait = await WaitForLaunchedWindowAsync(
                windowCondition,
                timeoutMs,
                stabilityMs,
                cancellationToken)
            .ConfigureAwait(false);
        var payload = TryReadToolPayload(response);
        if (payload is null)
        {
            return await CompleteToolAsync(
                    toolName,
                    launchArguments,
                    response,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (wait.Window is not null && wait.Stable)
        {
            payload["window"] = wait.Window.DeepClone();
            payload["waitElapsedMs"] = wait.ElapsedMs;
            payload["windowStable"] = true;
            return await CompleteToolAsync(
                    toolName,
                    launchArguments,
                    RebuildToolResponse(response, payload, isError: false, errorText: null),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        payload["waitTimedOut"] = true;
        var queryFailed = wait.Window is null && wait.Error is not null;
        payload["waitErrorCode"] = queryFailed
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

        var waitMessage = queryFailed
            ? "window_query_failed: 程序已启动，但读取窗口列表失败。"
            : wait.Window is null
                ? "window_not_found: 程序已启动，但等待窗口超时。"
                : "window_not_stable: 程序已启动，但窗口未在超时前达到稳定时长。";
        return await CompleteToolAsync(
                toolName,
                launchArguments,
                RebuildToolResponse(
                    response,
                    payload,
                    isError: true,
                    errorText: waitMessage
                               + (wait.Error is null ? string.Empty : " " + wait.Error)),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<(JsonObject? Window, long ElapsedMs, string? Error, bool Stable)>
        WaitForLaunchedWindowAsync(
            JsonObject condition,
            int timeoutMs,
            int stabilityMs,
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
            var windowsNode = JsonNode.Parse(windowsResult.Result.GetRawText());
            if (windowsNode is JsonObject windowsObject
                && windowsObject["windows"] is JsonArray windows)
            {
                foreach (var windowNode in windows)
                {
                    if (windowNode is JsonObject window
                        && MatchesWindow(window, titleContains, className, processId))
                    {
                        match = (JsonObject)window.DeepClone();
                        break;
                    }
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
        if (response["result"] is not JsonObject result
            || result["content"] is not JsonArray content)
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
        CancellationToken cancellationToken)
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

        if (string.Equals(toolName, "desktop_observe", StringComparison.Ordinal))
        {
            return await ObserveAsync(id, arguments, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(toolName, "desktop_act", StringComparison.Ordinal))
        {
            return await ActAsync(id, arguments, cancellationToken).ConfigureAwait(false);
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
                && _hostController is not null)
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
                && screenshotNative)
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
            && _hostController is not null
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

