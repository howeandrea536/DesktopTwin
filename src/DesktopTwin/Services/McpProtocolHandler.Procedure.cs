using System.IO;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private static readonly HashSet<string> ProcedureIgnoredTools = new(StringComparer.Ordinal)
    {
        "desktop_observe",
        "desktop_screenshot",
        "desktop_status",
        "desktop_doctor",
        "desktop_window_list",
        "desktop_process_list",
        "desktop_uia_find",
        "desktop_uia_get",
        "desktop_uia_focused",
        "desktop_clipboard_read",
        "desktop_clipboard_write",
        "desktop_session_start",
        "desktop_session_logoff",
        "desktop_session_disconnect",
        "desktop_session_reconnect",
        "desktop_session_set_muted",
        "desktop_session_set_resolution",
        "desktop_session_set_input_mode",
        "desktop_terminal_exec",
        "desktop_window_close",
        "desktop_process_kill"
    };

    private static readonly Regex PlaceholderPattern = new(
        "\\{\\{([A-Za-z0-9_-]{1,64})\\}\\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions ProcedureJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    /// <summary>
    /// 单次 desktop_act 调用内解析出的内联元素信息，仅供完成后的流程录制使用；
    /// 不写入工具参数，也不把临时 elementId 持久化到流程文件。
    /// </summary>
    private sealed class ActRecordingContext
    {
        public Dictionary<int, JsonObject> InlineElements { get; } = new();
    }

    private async Task<JsonObject> CompleteToolAsync(
        string toolName,
        JsonObject? arguments,
        JsonObject response,
        CancellationToken cancellationToken,
        ActRecordingContext? actRecording = null)
    {
        if (!_replaying && arguments is not null && !IsToolError(response))
        {
            await RecordToolCallIfActiveAsync(
                    toolName,
                    arguments,
                    cancellationToken,
                    actRecording)
                .ConfigureAwait(false);
        }

        return response;
    }

    private async Task<JsonObject> ProcedureToolAsync(
        JsonNode? id,
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            switch (toolName)
            {
                case "desktop_procedure_record_start":
                    return ProcedureRecordStart(id, arguments);
                case "desktop_procedure_record_stop":
                    return ProcedureRecordStop(id, arguments);
                case "desktop_procedure_list":
                    return ProcedureList(id);
                case "desktop_procedure_get":
                    return ProcedureGet(id, arguments);
                case "desktop_procedure_delete":
                    return ProcedureDelete(id, arguments);
                case "desktop_procedure_run":
                    return await ProcedureRunAsync(id, arguments, cancellationToken)
                        .ConfigureAwait(false);
                default:
                    return Result(id, ToolError("unknown_operation", "未知的流程工具：" + toolName));
            }
        }
        catch (McpProcedureException exception)
        {
            return Result(id, ToolError(exception.Code, exception.Message));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn("MCP 流程工具执行失败。", exception);
            return Result(id, ToolError("procedure_error", exception.Message));
        }
    }

    private JsonObject ProcedureRecordStart(JsonNode? id, JsonObject arguments)
    {
        var name = ReadString(arguments["name"]);
        if (string.IsNullOrWhiteSpace(name))
        {
            return Result(id, ToolError("invalid_arguments", "缺少参数 name。"));
        }

        var overwrite = arguments["overwrite"] is not null && ReadBoolean(arguments["overwrite"]);
        var captureText = ReadString(arguments["captureText"])?.ToLowerInvariant() ?? "full";
        if (captureText is not ("full" or "redact"))
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "captureText 必须是 full 或 redact。"));
        }

            var redactPasswords = arguments["redactPasswords"] is not null
                                  && ReadBoolean(arguments["redactPasswords"]);

        // Exists 会先校验名称；即使用 overwrite=true 也必须走一次，避免非法名称
        // 拖到停止录制时才在保存阶段失败。
        var exists = _procedureStore.Exists(name);
        if (!overwrite && exists)
        {
            return Result(id, ToolError(
                "procedure_exists",
                $"流程已存在：{name}。传 overwrite=true 覆盖。"));
        }

        lock (_procedureLock)
        {
            if (_recording is not null)
            {
                return Result(id, ToolError(
                    "procedure_recording_in_progress",
                    "已有流程正在录制，请先停止。"));
            }

            _recording = new McpProcedure
            {
                Name = name,
                Description = ReadString(arguments["description"]),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Options = new McpProcedureOptions
                {
                    CaptureText = captureText,
                    RedactPasswords = redactPasswords
                }
            };
            _recordingOverwrite = overwrite;
        }

        return Result(id, BuildJsonResult(new JsonObject
        {
            ["recording"] = true,
            ["name"] = name,
            ["captureText"] = captureText,
            ["redactPasswords"] = redactPasswords
        }));
    }

    private JsonObject ProcedureRecordStop(JsonNode? id, JsonObject arguments)
    {
        McpProcedure? procedure;
        bool overwrite;
        lock (_procedureLock)
        {
            // 先保留录制，保存成功后再清除；保存失败时调用方可以重试或放弃。
            procedure = _recording;
            overwrite = _recordingOverwrite;
        }

        if (procedure is null)
        {
            return Result(id, ToolError(
                "procedure_not_recording",
                "当前没有正在录制的流程。"));
        }

        var discard = arguments["discard"] is not null && ReadBoolean(arguments["discard"]);
        if (discard)
        {
            lock (_procedureLock)
            {
                if (ReferenceEquals(_recording, procedure))
                {
                    _recording = null;
                    _recordingOverwrite = false;
                }
            }

            return Result(id, BuildJsonResult(new JsonObject
            {
                ["discarded"] = true,
                ["name"] = procedure.Name,
                ["stepCount"] = procedure.Steps.Count
            }));
        }

        if (procedure.Steps.Count == 0)
        {
            // 空录制没有保存价值，直接清除，避免之后无法开始新录制。
            lock (_procedureLock)
            {
                if (ReferenceEquals(_recording, procedure))
                {
                    _recording = null;
                    _recordingOverwrite = false;
                }
            }

            return Result(id, ToolError(
                "procedure_empty",
                "没有录到任何可重放步骤。"));
        }

        try
        {
            _procedureStore.Save(procedure, overwrite);
        }
        catch (McpProcedureException exception) when (exception.Code == "procedure_exists")
        {
            return Result(id, ToolError(
                "procedure_exists",
                exception.Message,
                new JsonObject
                {
                    ["canDiscard"] = true,
                    ["name"] = procedure.Name
                }));
        }
        catch (Exception exception) when (exception is McpProcedureException
                                              or IOException
                                              or UnauthorizedAccessException)
        {
            return Result(id, ToolError(
                "procedure_save_failed",
                "保存流程失败：" + exception.Message,
                new JsonObject
                {
                    ["canDiscard"] = true,
                    ["name"] = procedure.Name
                }));
        }

        lock (_procedureLock)
        {
            // 保存期间可能已开始新的录制，只清除仍然属于本次停止的实例。
            if (ReferenceEquals(_recording, procedure))
            {
                _recording = null;
                _recordingOverwrite = false;
            }
        }

        return Result(id, BuildJsonResult(new JsonObject
        {
            ["saved"] = true,
            ["name"] = procedure.Name,
            ["stepCount"] = procedure.Steps.Count,
            ["warnings"] = new JsonArray(
                procedure.Warnings.Select(item => (JsonNode?)JsonValue.Create(item)).ToArray()),
            ["path"] = _procedureStore.DirectoryPath
        }));
    }

    private JsonObject ProcedureList(JsonNode? id)
    {
        var items = new JsonArray();
        foreach (var summary in _procedureStore.List())
        {
            items.Add(new JsonObject
            {
                ["name"] = summary.Name,
                ["description"] = summary.Description,
                ["createdAt"] = summary.CreatedAt,
                ["updatedAt"] = summary.UpdatedAt,
                ["stepCount"] = summary.StepCount,
                ["warningCount"] = summary.WarningCount
            });
        }

        return Result(id, BuildJsonResult(new JsonObject
        {
            ["count"] = items.Count,
            ["procedures"] = items
        }));
    }

    private JsonObject ProcedureGet(JsonNode? id, JsonObject arguments)
    {
        var name = ReadString(arguments["name"]);
        if (string.IsNullOrWhiteSpace(name))
        {
            return Result(id, ToolError("invalid_arguments", "缺少参数 name。"));
        }

        var procedure = _procedureStore.LoadOrThrow(name);
        if (JsonSerializer.SerializeToNode(procedure, ProcedureJson) is not JsonObject json)
        {
            return Result(id, ToolError("procedure_invalid", "流程无法序列化。"));
        }

        return Result(id, BuildJsonResult(json));
    }

    private JsonObject ProcedureDelete(JsonNode? id, JsonObject arguments)
    {
        var name = ReadString(arguments["name"]);
        if (string.IsNullOrWhiteSpace(name))
        {
            return Result(id, ToolError("invalid_arguments", "缺少参数 name。"));
        }

        var force = arguments["force"] is not null && ReadBoolean(arguments["force"]);
        if (force)
        {
            string? warning = null;
            try
            {
                _procedureStore.Load(name);
            }
            catch (McpProcedureException)
            {
                warning = "流程文件无法按名称加载，已按文件名强制删除。";
            }

            var forcedDeleted = _procedureStore.Delete(name, force: true);
            var forcedPayload = new JsonObject
            {
                ["deleted"] = forcedDeleted,
                ["name"] = name,
                ["forced"] = true
            };
            if (warning is not null)
            {
                forcedPayload["warning"] = warning;
            }

            return Result(id, BuildJsonResult(forcedPayload));
        }

        var deleted = _procedureStore.Delete(name);
        return Result(id, BuildJsonResult(new JsonObject
        {
            ["deleted"] = deleted,
            ["name"] = name
        }));
    }

    private async Task<JsonObject> ProcedureRunAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var name = ReadString(arguments["name"]);
        if (string.IsNullOrWhiteSpace(name))
        {
            return Result(id, ToolError("invalid_arguments", "缺少参数 name。"));
        }

        var procedure = _procedureStore.LoadOrThrow(name);
        if (procedure.Version != 1)
        {
            return Result(id, ToolError(
                "procedure_version_unsupported",
                $"不支持的流程版本：{procedure.Version}。"));
        }

        var dryRun = arguments["dryRun"] is not null && ReadBoolean(arguments["dryRun"]);
        var stopOnUnverified = arguments["stopOnUnverified"] is null
                               || ReadBoolean(arguments["stopOnUnverified"]);
        var ensureVisible = arguments["ensureVisible"] is not null
                            && ReadBoolean(arguments["ensureVisible"]);
        var speed = ReadDouble(arguments["speed"]) ?? 1.0;
        if (speed is < 0.5 or > 2.0)
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "speed 必须在 0.5–2.0 之间。"));
        }

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        if (arguments["parameters"] is JsonObject parameterObject)
        {
            foreach (var pair in parameterObject)
            {
                if (pair.Value is not JsonValue value
                    || !value.TryGetValue<string>(out var text))
                {
                    return Result(id, ToolError(
                        "invalid_arguments",
                        "parameters 中每个值都必须是字符串。"));
                }

                parameters[pair.Key] = text;
            }
        }

        var missing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in procedure.Steps)
        {
            SubstitutePlaceholders(step.Arguments, parameters, missing);
        }

        if (missing.Count > 0)
        {
            return Result(id, ToolError(
                "procedure_parameter_missing",
                "缺少参数：" + string.Join(", ", missing.OrderBy(item => item, StringComparer.Ordinal))));
        }

        var started = Stopwatch.StartNew();
        var stepResults = new JsonArray();
        _replaying = true;
        try
        {
            for (var index = 0; index < procedure.Steps.Count; index++)
            {
                var step = procedure.Steps[index];
                var resolution = await ResolveProcedureStepAsync(
                        step,
                        ensureVisible,
                        dryRun,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (resolution.Error is not null)
                {
                    stepResults.Add(new JsonObject
                    {
                        ["index"] = index,
                        ["type"] = step.Type,
                        ["ok"] = false,
                        ["error"] = resolution.Error
                    });
                    return ProcedureRunFailure(
                        id,
                        procedure.Name,
                        stepResults,
                        index,
                        "procedure_resolve_failed",
                        resolution.Error,
                        started.ElapsedMilliseconds);
                }

                var stepEntry = new JsonObject
                {
                    ["index"] = index,
                    ["type"] = step.Type,
                    ["ok"] = true
                };
                if (!string.IsNullOrWhiteSpace(resolution.Description))
                {
                    stepEntry["resolved"] = resolution.Description;
                }

                if (dryRun)
                {
                    if (resolution.Deferred)
                    {
                        stepEntry["deferred"] = true;
                    }

                    stepResults.Add(stepEntry);
                    continue;
                }

                var toolName = step.Type switch
                {
                    "launch" => "desktop_process_launch",
                    "wait" => "desktop_wait_until",
                    "focus" => "desktop_window_focus",
                    "act" => "desktop_act",
                    _ => null
                };
                if (toolName is null)
                {
                    return ProcedureRunFailure(
                        id,
                        procedure.Name,
                        stepResults,
                        index,
                        "procedure_step_invalid",
                        $"不支持的步骤类型：{step.Type}",
                        started.ElapsedMilliseconds);
                }

                var toolArguments = resolution.Arguments ?? new JsonObject();
                var envelope = await InvokeToolAsync(
                        null,
                        new JsonObject
                        {
                            ["name"] = toolName,
                            ["arguments"] = toolArguments
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                var payload = TryReadToolPayload(envelope);
                var rpcError = ReadRpcError(envelope);
                var isError = IsToolError(envelope) || rpcError is not null;
                stepEntry["ok"] = !isError;
                if (payload is not null)
                {
                    stepEntry["result"] = payload.DeepClone();
                }

                var effect = GetProcedureEffect(payload);
                if (effect is not null)
                {
                    stepEntry["effect"] = effect;
                }

                stepResults.Add(stepEntry);
                if (isError)
                {
                    return ProcedureRunFailure(
                        id,
                        procedure.Name,
                        stepResults,
                        index,
                        "procedure_step_failed",
                        ReadProcedureError(payload) ?? rpcError ?? "步骤执行失败。",
                        started.ElapsedMilliseconds);
                }

                if (stopOnUnverified
                    && effect is "unverifiable" or "suspected_noop")
                {
                    var suspected = string.Equals(effect, "suspected_noop", StringComparison.Ordinal);
                    return ProcedureRunFailure(
                        id,
                        procedure.Name,
                        stepResults,
                        index,
                        suspected ? "procedure_step_suspected_noop" : "procedure_step_unverifiable",
                        suspected ? "步骤已发送，但目标状态没有变化。" : "步骤未能验证为生效。",
                        started.ElapsedMilliseconds);
                }

                if (index + 1 < procedure.Steps.Count)
                {
                    await Task.Delay(
                            Math.Max(20, (int)(150 / speed)),
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _replaying = false;
        }

        return Result(id, BuildJsonResult(new JsonObject
        {
            ["name"] = procedure.Name,
            ["ok"] = true,
            ["dryRun"] = dryRun,
            ["elapsedMs"] = started.ElapsedMilliseconds,
            ["steps"] = stepResults
        }));
    }

    private static JsonObject ProcedureRunFailure(
        JsonNode? id,
        string name,
        JsonArray steps,
        int failedStep,
        string code,
        string message,
        long elapsedMs)
    {
        return Result(id, BuildCompositeResult(
            new JsonObject
            {
                ["name"] = name,
                ["ok"] = false,
                ["failedStep"] = failedStep,
                ["errorCode"] = code,
                ["steps"] = steps,
                ["elapsedMs"] = elapsedMs
            },
            null,
            null,
            0,
            0,
            isError: true,
            errorText: code + ": " + message));
    }

    private static string? GetProcedureEffect(JsonObject? payload)
    {
        if (payload?["steps"] is JsonArray steps
            && steps.Count > 0
            && steps[0] is JsonObject first)
        {
            return ReadNullableString(first["effect"]);
        }

        return null;
    }

    private static string? ReadRpcError(JsonObject envelope)
    {
        if (envelope["error"] is not JsonObject error)
        {
            return null;
        }

        var message = ReadNullableString(error["message"]);
        var code = ReadInteger(error["code"]);
        if (string.IsNullOrWhiteSpace(message))
        {
            return code is { } value
                ? $"JSON-RPC 错误 {value}。"
                : "JSON-RPC 调用失败。";
        }

        return code is { } errorCode ? $"{message}（JSON-RPC {errorCode}）" : message;
    }

    private static string? ReadProcedureError(JsonObject? payload)
    {
        if (payload is null)
        {
            return null;
        }

        if (ReadNullableString(payload["error"]) is { } error)
        {
            return error;
        }

        if (ReadNullableString(payload["message"]) is { } message)
        {
            var code = ReadNullableString(payload["code"]);
            return string.IsNullOrWhiteSpace(code) ? message : $"{code}: {message}";
        }

        if (payload["steps"] is JsonArray steps)
        {
            foreach (var node in steps)
            {
                if (node is JsonObject step
                    && ReadNullableString(step["error"]) is { } stepError)
                {
                    return stepError;
                }
            }
        }

        return null;
    }

    private sealed class ProcedureResolution
    {
        public JsonObject? Arguments { get; init; }

        public string? Description { get; init; }

        public string? Error { get; init; }

        public bool Deferred { get; init; }
    }

    private async Task<ProcedureResolution> ResolveProcedureStepAsync(
        McpProcedureStep step,
        bool ensureVisible,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        long? windowId = null;
        if (step.Window is not null)
        {
            var window = await ResolveWindowAnchorAsync(step.Window, cancellationToken)
                .ConfigureAwait(false);
            if (window.Id is null)
            {
                if (dryRun)
                {
                    return new ProcedureResolution
                    {
                        Deferred = true,
                        Description = "窗口尚不存在，将在前面的 launch 步骤后解析。"
                    };
                }

                return new ProcedureResolution { Error = window.Error };
            }

            windowId = window.Id;
        }

        long? elementId = null;
        if (step.Element is not null)
        {
            if (windowId is null)
            {
                if (dryRun)
                {
                    return new ProcedureResolution
                    {
                        Deferred = true,
                        Description = "元素所属窗口尚不存在，将在 launch 后解析。"
                    };
                }

                return new ProcedureResolution
                {
                    Error = "元素锚点缺少窗口锚点，无法重新定位。"
                };
            }

            var element = await ResolveElementAnchorAsync(
                    step.Element,
                    windowId.Value,
                    cancellationToken)
                .ConfigureAwait(false);
            if (element.Id is null)
            {
                return new ProcedureResolution { Error = element.Error };
            }

            elementId = element.Id;
        }

        switch (step.Type)
        {
            case "launch":
                return new ProcedureResolution
                {
                    Arguments = (JsonObject)step.Arguments.DeepClone()
                };
            case "wait":
                return new ProcedureResolution
                {
                    Arguments = (JsonObject)step.Arguments.DeepClone()
                };
            case "focus":
                if (windowId is null)
                {
                    return new ProcedureResolution { Error = "focus 步骤缺少窗口锚点。" };
                }

                return new ProcedureResolution
                {
                    Arguments = new JsonObject
                    {
                        ["windowId"] = windowId.Value,
                        ["ensureVisible"] = ensureVisible
                                           || ReadBoolean(step.Arguments["ensureVisible"])
                    },
                    Description = $"windowId={windowId.Value}"
                };
            case "act":
                if (step.Element is not null && elementId is null)
                {
                    return new ProcedureResolution { Error = "元素未能重新定位。" };
                }

                var actStep = (JsonObject)step.Arguments.DeepClone();
                if (elementId is { } resolvedElement)
                {
                    actStep["elementId"] = resolvedElement;
                }

                var actArguments = new JsonObject
                {
                    ["steps"] = new JsonArray { actStep },
                    ["verify"] = "auto",
                    ["ensureVisible"] = ensureVisible
                };
                if (windowId is { } resolvedWindow)
                {
                    actArguments["windowId"] = resolvedWindow;
                }

                return new ProcedureResolution
                {
                    Arguments = actArguments,
                    Description = DescribeResolution(windowId, elementId)
                };
            default:
                return new ProcedureResolution
                {
                    Error = "不支持的步骤类型：" + step.Type
                };
        }
    }

    private static string DescribeResolution(long? windowId, long? elementId)
    {
        var parts = new List<string>();
        if (windowId.HasValue)
        {
            parts.Add("windowId=" + windowId.Value);
        }

        if (elementId.HasValue)
        {
            parts.Add("elementId=" + elementId.Value);
        }

        return string.Join(", ", parts);
    }

    private async Task<(long? Id, string? Error)> ResolveWindowAnchorAsync(
        McpWindowAnchor anchor,
        CancellationToken cancellationToken)
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return (null, "agent_unavailable: 分身控制通道尚未启动。");
        }

        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_window_list",
                new JsonObject { ["includeHidden"] = false },
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok)
        {
            return (null, DescribeAgentError("desktop_window_list", result));
        }

        var root = JsonNode.Parse(result.Result.GetRawText());
        var windows = root is JsonObject rootObject
            ? rootObject["windows"] as JsonArray
            : root as JsonArray;
        if (windows is null)
        {
            return (null, "窗口列表格式无效。");
        }

        var matches = new List<JsonObject>();
        foreach (var node in windows)
        {
            if (node is not JsonObject window)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(anchor.ClassName)
                && !string.Equals(
                    ReadString(window["className"]),
                    anchor.ClassName,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matches.Add(window);
        }

        if (matches.Count == 0)
        {
            return (null,
                $"找不到匹配窗口（className={anchor.ClassName}, title={anchor.Title}）。");
        }

        var normalizedAnchorTitle = NormalizeWindowTitle(anchor.Title);
        if (!string.IsNullOrWhiteSpace(normalizedAnchorTitle))
        {
            var titleMatches = matches
                .Where(window => NormalizeWindowTitle(ReadString(window["title"]))
                    .IndexOf(normalizedAnchorTitle, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();
            if (titleMatches.Count == 1)
            {
                matches = titleMatches;
            }
            else if (titleMatches.Count > 1)
            {
                return (null, $"窗口锚点匹配到 {titleMatches.Count} 个窗口，拒绝猜测。");
            }
            else
            {
                // 已记录标题但没有命中时不能退回“唯一的同类窗口”：同一应用的
                // 另一份文档也可能类名相同、标题不同，继续执行会把输入发给错误目标。
                return (null, $"窗口锚点标题未匹配（title={anchor.Title}），拒绝猜测。");
            }
        }

        if (matches.Count > 1)
        {
            return (null, $"窗口锚点匹配到 {matches.Count} 个窗口，拒绝猜测。");
        }

        var windowId = ReadInteger(matches[0]["windowId"]);
        return windowId is > 0
            ? (windowId, null)
            : (null, "匹配窗口缺少 windowId。");
    }

    private async Task<(long? Id, string? Error)> ResolveElementAnchorAsync(
        McpElementAnchor anchor,
        long windowId,
        CancellationToken cancellationToken)
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return (null, "agent_unavailable: 分身控制通道尚未启动。");
        }

        var findArguments = new JsonObject
        {
            ["windowId"] = windowId,
            ["maxResults"] = 20
        };
        if (!string.IsNullOrWhiteSpace(anchor.AutomationId))
        {
            findArguments["automationId"] = anchor.AutomationId;
        }

        if (!string.IsNullOrWhiteSpace(anchor.Name))
        {
            findArguments["name"] = anchor.Name;
        }

        if (!string.IsNullOrWhiteSpace(anchor.ClassName))
        {
            findArguments["className"] = anchor.ClassName;
        }

        if (!string.IsNullOrWhiteSpace(anchor.ControlType))
        {
            findArguments["controlType"] = anchor.ControlType;
        }

        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_uia_find",
                findArguments,
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok)
        {
            return (null, DescribeAgentError("desktop_uia_find", result));
        }

        var root = JsonNode.Parse(result.Result.GetRawText());
        var elements = root is JsonObject rootObject
            ? rootObject["elements"] as JsonArray
            : null;
        if (elements is null || elements.Count == 0)
        {
            return (null, "找不到记录的元素锚点。");
        }

        if (elements.Count > 1)
        {
            return (null, $"元素锚点匹配到 {elements.Count} 个元素，拒绝猜测。");
        }

        var elementId = elements[0] is JsonObject element
            ? ReadInteger(element["elementId"])
            : null;
        return elementId is > 0
            ? (elementId, null)
            : (null, "匹配元素缺少 elementId。");
    }

    private async Task RecordToolCallIfActiveAsync(
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken,
        ActRecordingContext? actRecording = null)
    {
        McpProcedure? procedure;
        lock (_procedureLock)
        {
            procedure = _recording;
        }

        if (procedure is null
            || ProcedureIgnoredTools.Contains(toolName)
            || toolName.StartsWith("desktop_procedure_", StringComparison.Ordinal))
        {
            return;
        }

        List<McpProcedureStep> recorded;
        try
        {
            recorded = toolName switch
            {
                "desktop_process_launch" => RecordLaunch(arguments),
                "desktop_wait_until" => RecordWait(arguments),
                "desktop_window_focus" => await RecordFocusAsync(arguments, cancellationToken)
                    .ConfigureAwait(false),
                "desktop_act" => await RecordActAsync(
                        arguments,
                        procedure,
                        cancellationToken,
                        actRecording)
                    .ConfigureAwait(false),
                _ => new List<McpProcedureStep>()
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn("录制 MCP 流程步骤失败。", exception);
            lock (_procedureLock)
            {
                if (ReferenceEquals(_recording, procedure))
                {
                    procedure.Warnings.Add($"录制 {toolName} 失败：{exception.Message}");
                }
            }

            return;
        }

        if (recorded.Count == 0)
        {
            return;
        }

        lock (_procedureLock)
        {
            if (!ReferenceEquals(_recording, procedure))
            {
                return;
            }

            foreach (var step in recorded)
            {
                if (procedure.Steps.Count >= 200)
                {
                    procedure.Warnings.Add("流程超过 200 步，后续步骤未记录。");
                    break;
                }

                procedure.Steps.Add(step);
            }
        }
    }

    private static List<McpProcedureStep> RecordLaunch(JsonObject arguments)
    {
        var copied = (JsonObject)arguments.DeepClone();
        return new List<McpProcedureStep>
        {
            new()
            {
                Type = "launch",
                Arguments = copied
            }
        };
    }

    private static List<McpProcedureStep> RecordWait(JsonObject arguments)
    {
        return new List<McpProcedureStep>
        {
            new()
            {
                Type = "wait",
                Arguments = (JsonObject)arguments.DeepClone()
            }
        };
    }

    private async Task<List<McpProcedureStep>> RecordFocusAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var steps = new List<McpProcedureStep>();
        var windowId = ReadInteger(arguments["windowId"]);
        if (windowId is not > 0)
        {
            return steps;
        }

        var anchor = await TryGetWindowAnchorAsync(windowId.Value, cancellationToken)
            .ConfigureAwait(false);
        if (anchor is null)
        {
            return steps;
        }

        var stepArguments = new JsonObject();
        if (arguments["ensureVisible"] is { } ensureVisible)
        {
            stepArguments["ensureVisible"] = ensureVisible.DeepClone();
        }

        steps.Add(new McpProcedureStep
        {
            Type = "focus",
            Window = anchor,
            Arguments = stepArguments
        });
        return steps;
    }

    private async Task<List<McpProcedureStep>> RecordActAsync(
        JsonObject arguments,
        McpProcedure procedure,
        CancellationToken cancellationToken,
        ActRecordingContext? actRecording)
    {
        var steps = new List<McpProcedureStep>();
        if (arguments["steps"] is not JsonArray actSteps)
        {
            return steps;
        }

        long? windowId = ReadInteger(arguments["windowId"]);
        McpWindowAnchor? windowAnchor = null;
        if (windowId is > 0)
        {
            windowAnchor = await TryGetWindowAnchorAsync(windowId.Value, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var focus = await TryReadActFocusAsync(
                    _pipeNameProvider() ?? string.Empty,
                    cancellationToken)
                .ConfigureAwait(false);
            if (focus.State?.ForegroundWindowId is > 0)
            {
                windowId = focus.State.ForegroundWindowId;
                windowAnchor = await TryGetWindowAnchorAsync(windowId.Value, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        for (var stepIndex = 0; stepIndex < actSteps.Count; stepIndex++)
        {
            if (actSteps[stepIndex] is not JsonObject actStep)
            {
                continue;
            }

            var action = ReadString(actStep["action"]);
            if (string.IsNullOrWhiteSpace(action))
            {
                continue;
            }

            var step = new McpProcedureStep
            {
                Type = "act",
                Window = windowAnchor
            };
            var copied = new JsonObject
            {
                ["action"] = action
            };
            long? elementId = ReadInteger(actStep["elementId"]);
            McpElementAnchor? elementAnchor = null;
            if (elementId is > 0)
            {
                elementAnchor = await TryGetElementAnchorAsync(
                        elementId.Value,
                        procedure.Options.RedactPasswords,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (elementAnchor is null)
                {
                    procedure.Warnings.Add($"无法解析元素 {elementId.Value}，该步骤未录制。");
                    continue;
                }

                step.Element = elementAnchor;
            }
            else if (actRecording?.InlineElements.TryGetValue(stepIndex, out var inlineElement) == true)
            {
                // 执行时由内联定位条件解析出的真实元素；回放会重新解析锚点，
                // 不保存本次调用中的临时 elementId。
                elementAnchor = BuildElementAnchorFromInfo(
                    inlineElement,
                    procedure.Options.RedactPasswords);
                step.Element = elementAnchor;
            }

            switch (action)
            {
                case "move":
                    CopyIfPresent(actStep, copied, "x");
                    CopyIfPresent(actStep, copied, "y");
                    CopyIfPresent(actStep, copied, "durationMs");
                    break;
                case "click":
                    if (elementAnchor is null)
                    {
                        CopyIfPresent(actStep, copied, "x");
                        CopyIfPresent(actStep, copied, "y");
                    }

                    CopyIfPresent(actStep, copied, "button");
                    CopyIfPresent(actStep, copied, "clicks");
                    CopyIfPresent(actStep, copied, "holdMs");
                    break;
                case "type":
                    var typeText = ReadNullableString(actStep["text"]) ?? string.Empty;
                    copied["text"] = RedactText(typeText, procedure.Options, elementAnchor);
                    CopyIfPresent(actStep, copied, "mode");
                    break;
                case "key":
                    CopyIfPresent(actStep, copied, "key");
                    CopyIfPresent(actStep, copied, "keyAction");
                    CopyIfPresent(actStep, copied, "repeat");
                    CopyIfPresent(actStep, copied, "holdMs");
                    break;
                case "hotkey":
                    CopyIfPresent(actStep, copied, "keys");
                    CopyIfPresent(actStep, copied, "holdMs");
                    break;
                case "scroll":
                    CopyIfPresent(actStep, copied, "x");
                    CopyIfPresent(actStep, copied, "y");
                    CopyIfPresent(actStep, copied, "delta");
                    CopyIfPresent(actStep, copied, "horizontal");
                    break;
                case "drag":
                    foreach (var key in new[]
                             {
                                 "fromX", "fromY", "toX", "toY", "button",
                                 "durationMs", "steps", "holdMs"
                             })
                    {
                        CopyIfPresent(actStep, copied, key);
                    }

                    break;
                case "mouse_button":
                    CopyIfPresent(actStep, copied, "actionName");
                    CopyIfPresent(actStep, copied, "button");
                    break;
                case "invoke":
                    CopyIfPresent(actStep, copied, "action");
                    break;
                case "set_value":
                    var valueText = ReadNullableString(actStep["text"]) ?? string.Empty;
                    copied["text"] = RedactText(valueText, procedure.Options, elementAnchor);
                    break;
                case "focus":
                    var focusWindow = ReadInteger(actStep["windowId"]) ?? windowId;
                    if (focusWindow is > 0)
                    {
                        step.Window = await TryGetWindowAnchorAsync(
                                focusWindow.Value,
                                cancellationToken)
                            .ConfigureAwait(false) ?? step.Window;
                    }

                    CopyIfPresent(actStep, copied, "ensureVisible");
                    break;
                case "wait":
                    CopyIfPresent(actStep, copied, "milliseconds");
                    break;
                default:
                    procedure.Warnings.Add($"不支持的录制动作：{action}，已跳过。");
                    continue;
            }

            // 录制实际生效的 delivery（步骤值优先，其次顶层值，默认 foreground）。
            var effectiveDelivery = ReadString(actStep["delivery"])
                                    ?? ReadString(arguments["delivery"])
                                    ?? "foreground";
            copied["delivery"] = effectiveDelivery;

            step.Arguments = copied;
            steps.Add(step);
        }

        return steps;
    }

    private static string RedactText(
        string text,
        McpProcedureOptions options,
        McpElementAnchor? element)
    {
        if (options.RedactPasswords && element is { IsPassword: true })
        {
            return "{{password}}";
        }

        if (string.Equals(options.CaptureText, "redact", StringComparison.OrdinalIgnoreCase))
        {
            return "{{text}}";
        }

        return text;
    }

    private async Task<McpWindowAnchor?> TryGetWindowAnchorAsync(
        long windowId,
        CancellationToken cancellationToken)
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return null;
        }

        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_window_list",
                new JsonObject { ["includeHidden"] = false },
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok)
        {
            return null;
        }

        var root = JsonNode.Parse(result.Result.GetRawText());
        var windows = root is JsonObject rootObject
            ? rootObject["windows"] as JsonArray
            : root as JsonArray;
        if (windows is null)
        {
            return null;
        }

        foreach (var node in windows)
        {
            if (node is not JsonObject window
                || ReadInteger(window["windowId"]) != windowId)
            {
                continue;
            }

            return new McpWindowAnchor
            {
                Title = NormalizeWindowTitle(ReadString(window["title"])),
                ClassName = ReadString(window["className"]),
                ProcessId = (int)(ReadInteger(window["processId"]) ?? 0)
            };
        }

        return null;
    }

    private static string NormalizeWindowTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        return title.Trim().TrimStart('*').TrimStart();
    }

    private async Task<McpElementAnchor?> TryGetElementAnchorAsync(
        long elementId,
        bool readPassword,
        CancellationToken cancellationToken)
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return null;
        }

        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_uia_get",
                new JsonObject { ["elementId"] = elementId },
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok)
        {
            return null;
        }

        var info = JsonNode.Parse(result.Result.GetRawText()) as JsonObject;
        if (info is null)
        {
            return null;
        }

        return BuildElementAnchorFromInfo(info, readPassword);
    }

    private static McpElementAnchor BuildElementAnchorFromInfo(
        JsonObject info,
        bool readPassword)
    {
        var isPassword = readPassword
                         && info["isPassword"] is not null
                         && ReadBoolean(info["isPassword"]);
        return new McpElementAnchor
        {
            AutomationId = ReadString(info["automationId"]),
            Name = ReadString(info["name"]),
            ClassName = ReadString(info["className"]),
            ControlType = ReadString(info["controlType"]),
            IsPassword = isPassword
        };
    }

    private static void SubstitutePlaceholders(
        JsonNode? node,
        IReadOnlyDictionary<string, string> parameters,
        ISet<string> missing)
    {
        if (node is JsonObject obj)
        {
            foreach (var pair in obj.ToList())
            {
                SubstitutePlaceholders(pair.Value, parameters, missing);
            }

            return;
        }

        if (node is JsonArray array)
        {
            foreach (var item in array.ToList())
            {
                SubstitutePlaceholders(item, parameters, missing);
            }

            return;
        }

        if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
        {
            return;
        }

        var replaced = PlaceholderPattern.Replace(text, match =>
        {
            var name = match.Groups[1].Value;
            if (parameters.TryGetValue(name, out var parameter))
            {
                return parameter;
            }

            missing.Add(name);
            return match.Value;
        });
        if (!string.Equals(replaced, text, StringComparison.Ordinal))
        {
            var parent = node.Parent;
            if (parent is JsonObject parentObject)
            {
                var key = parentObject.FirstOrDefault(
                    pair => ReferenceEquals(pair.Value, node)).Key;
                if (key is not null)
                {
                    parentObject[key] = replaced;
                }
            }
            else if (parent is JsonArray parentArray)
            {
                for (var index = 0; index < parentArray.Count; index++)
                {
                    if (ReferenceEquals(parentArray[index], node))
                    {
                        parentArray[index] = replaced;
                        break;
                    }
                }
            }
        }
    }
}
