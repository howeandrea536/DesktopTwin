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
    private async Task<JsonObject> WaitAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return Result(id, ToolError("agent_unavailable", "分身控制通道尚未启动。"));
        }

        var windowCondition = arguments["window"] as JsonObject;
        var elementCondition = arguments["element"] as JsonObject;
        var processCondition = arguments["process"] as JsonObject;
        var processId = ReadInteger(arguments["processId"]);
        var processAbsent = false;
        if (processCondition is not null)
        {
            processId = ReadInteger(processCondition["processId"]);
            processAbsent = processCondition["absent"] is not null
                            && ReadBoolean(processCondition["absent"]);
            if (!processId.HasValue)
            {
                return Result(id, ToolError(
                    "invalid_arguments",
                    "process 需要 processId。"));
            }
        }

        if (windowCondition is null && elementCondition is null && !processId.HasValue)
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "window、element、process 或 processId 至少提供一个。"));
        }

        var windowTitle = windowCondition is null ? null : ReadString(windowCondition["titleContains"]);
        var windowClass = windowCondition is null ? null : ReadString(windowCondition["className"]);
        var windowProcessId = windowCondition is null
            ? null
            : ReadInteger(windowCondition["processId"]);
        if (windowCondition is not null
            && string.IsNullOrWhiteSpace(windowTitle)
            && string.IsNullOrWhiteSpace(windowClass)
            && !windowProcessId.HasValue)
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "window 需要 titleContains、className 或 processId。"));
        }

        var elementArguments = new JsonObject();
        if (elementCondition is not null)
        {
            foreach (var key in new[]
                     {
                         "windowId", "name", "automationId", "className", "controlType"
                     })
            {
                CopyIfPresent(elementCondition, elementArguments, key);
            }

            var hasElementCondition = elementCondition["name"] is not null
                                      || elementCondition["automationId"] is not null
                                      || elementCondition["className"] is not null
                                      || elementCondition["controlType"] is not null;
            if (!hasElementCondition)
            {
                return Result(id, ToolError(
                    "invalid_arguments",
                    "element 需要 name、automationId、className 或 controlType。"));
            }

            elementArguments["maxResults"] = 10;
        }

        var valueContains = elementCondition is null
            ? null
            : ReadString(elementCondition["valueContains"]);
        var valueEquals = elementCondition is null
            ? null
            : ReadString(elementCondition["valueEquals"]);

        var timeoutMs = (int)(ReadInteger(arguments["timeoutMs"]) ?? 10000);
        var intervalMs = (int)(ReadInteger(arguments["intervalMs"]) ?? 250);
        var stopwatch = Stopwatch.StartNew();
        string? lastError = null;

        // 等待预算同时约束轮询间隔和每轮代理调用，避免一次慢调用拖过 deadline。
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waitCts.CancelAfter(timeoutMs);
        var waitToken = waitCts.Token;

        try
        {
            while (true)
            {
            JsonObject? matchedWindow = null;
            JsonObject? matchedElement = null;
            JsonObject? matchedProcess = null;
            var processMatched = true;

            if (windowCondition is not null)
            {
                var windowsResult = await ExecuteAgentAsync(
                        pipeName,
                        "desktop_window_list",
                        new JsonObject { ["includeHidden"] = false },
                        waitToken)
                    .ConfigureAwait(false);
                if (windowsResult.Ok)
                {
                    var windowsNode = JsonNode.Parse(windowsResult.Result.GetRawText());
                    var windows = windowsNode is JsonObject windowsObject
                        ? windowsObject["windows"] as JsonArray
                        : windowsNode as JsonArray;
                    if (windows is not null)
                    {
                        foreach (var windowNode in windows)
                        {
                            if (windowNode is JsonObject window
                                && MatchesWindow(
                                    window,
                                    windowTitle,
                                    windowClass,
                                    windowProcessId))
                            {
                                matchedWindow = (JsonObject)window.DeepClone();
                                break;
                            }
                        }
                    }
                }
                else
                {
                    lastError = DescribeAgentError("desktop_window_list", windowsResult);
                }
            }

            if (elementCondition is not null)
            {
                var findResult = await ExecuteAgentAsync(
                        pipeName,
                        "desktop_uia_find",
                        (JsonObject)elementArguments.DeepClone(),
                        waitToken)
                    .ConfigureAwait(false);
                if (findResult.Ok)
                {
                    var findNode = JsonNode.Parse(findResult.Result.GetRawText());
                    if (findNode is JsonObject findObject
                        && findObject["elements"] is JsonArray elements)
                    {
                        // 同名元素可能不止一个；有文本条件时要逐个检查，不能只看第一个，
                        // 否则第二个元素已经满足条件时仍会一直等到超时。
                        var needValue = valueContains is not null || valueEquals is not null;
                        foreach (var candidate in elements)
                        {
                            if (candidate is not JsonObject element)
                            {
                                continue;
                            }

                            if (!needValue)
                            {
                                matchedElement = (JsonObject)element.DeepClone();
                                break;
                            }

                            var elementId = ReadInteger(element["elementId"]);
                            var text = elementId is > 0
                                ? await TryReadElementTextAsync(
                                        pipeName,
                                        elementId.Value,
                                        100000,
                                        waitToken)
                                    .ConfigureAwait(false)
                                : null;
                            var valueOk = text is not null
                                          && (valueEquals is null
                                              || string.Equals(
                                                  text,
                                                  valueEquals,
                                                  StringComparison.Ordinal))
                                          && (valueContains is null
                                              || text.IndexOf(
                                                  valueContains,
                                                  StringComparison.Ordinal) >= 0);
                            if (valueOk)
                            {
                                matchedElement = (JsonObject)element.DeepClone();
                                break;
                            }
                        }

                        if (matchedElement is null
                            && ReadBoolean(findObject["truncated"]))
                        {
                            lastError = "uia_find 结果被截断，可能还有未检查的候选元素。";
                        }
                    }
                }
                else
                {
                    lastError = DescribeAgentError("desktop_uia_find", findResult);
                }
            }

            if (processId.HasValue)
            {
                var processesResult = await ExecuteAgentAsync(
                        pipeName,
                        "desktop_process_list",
                        new JsonObject(),
                        waitToken)
                    .ConfigureAwait(false);
                if (processesResult.Ok)
                {
                    var processesNode = JsonNode.Parse(processesResult.Result.GetRawText());
                    if (processesNode is JsonObject processesObject
                        && processesObject["processes"] is JsonArray processes)
                    {
                        foreach (var processNode in processes)
                        {
                            if (processNode is JsonObject process
                                && ReadInteger(process["processId"]) == processId)
                            {
                                matchedProcess = (JsonObject)process.DeepClone();
                                break;
                            }
                        }
                    }
                }
                else
                {
                    lastError = DescribeAgentError("desktop_process_list", processesResult);
                }

                // 查询失败时不能把“没看到进程”当成已退出。
                processMatched = processesResult.Ok
                    && (processAbsent
                        ? matchedProcess is null
                        : matchedProcess is not null);
            }

            var windowOk = windowCondition is null || matchedWindow is not null;
            var elementOk = elementCondition is null || matchedElement is not null;
            var processOk = !processId.HasValue || processMatched;
            if (windowOk && elementOk && processOk && stopwatch.ElapsedMilliseconds <= timeoutMs)
            {
                var payload = new JsonObject
                {
                    ["elapsedMs"] = stopwatch.ElapsedMilliseconds
                };
                var matched = new JsonArray();
                if (matchedWindow is not null)
                {
                    payload["window"] = matchedWindow;
                    matched.Add("window");
                }

                if (matchedElement is not null)
                {
                    payload["element"] = matchedElement;
                    matched.Add("element");
                }

                if (processId.HasValue)
                {
                    if (processAbsent)
                    {
                        payload["processId"] = processId.Value;
                        payload["processAbsent"] = true;
                        matched.Add("process_absent");
                    }
                    else if (matchedProcess is not null)
                    {
                        payload["process"] = matchedProcess;
                        matched.Add("process");
                    }
                }

                payload["matched"] = matched;
                return Result(id, BuildJsonResult(payload));
            }

            if (stopwatch.ElapsedMilliseconds >= timeoutMs)
            {
                break;
            }

            var remaining = Math.Max(1, timeoutMs - (int)stopwatch.ElapsedMilliseconds);
            await Task.Delay(Math.Min(intervalMs, remaining), waitToken)
                .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 等待预算耗尽；按超时返回。
        }

        var message = $"在 {timeoutMs} 毫秒内没有满足等待条件。";
        if (!string.IsNullOrWhiteSpace(lastError))
        {
            message += " 最近一次错误：" + lastError;
        }

        return Result(id, ToolError("wait_timeout", message));
    }


    private static bool MatchesWindow(
        JsonObject window,
        string? titleContains,
        string? className,
        long? processId)
    {
        if (processId.HasValue
            && (!ReadInteger(window["processId"]).HasValue
                || ReadInteger(window["processId"]) != processId))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(titleContains)
            && (ReadString(window["title"]) is not { } title
                || title.IndexOf(titleContains, StringComparison.OrdinalIgnoreCase) < 0))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(className)
            && (ReadString(window["className"]) is not { } windowClass
                || windowClass.IndexOf(className, StringComparison.OrdinalIgnoreCase) < 0))
        {
            return false;
        }

        return true;
    }

    private static string DescribeAgentError(string operation, McpAgentResult result)
    {
        return $"{operation}: {result.ErrorCode ?? "agent_error"}: "
               + (result.ErrorMessage ?? "分身代理执行失败。");
    }

}

