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

/// <summary>
/// 无状态 Streamable HTTP MCP 的 JSON-RPC 处理核心。
/// </summary>
internal sealed partial class McpProtocolHandler
{
    public const string LatestProtocolVersion = "2025-06-18";
    internal const int MaxBatchItems = 16;
    private static readonly HashSet<string> SupportedProtocolVersions = new(StringComparer.Ordinal)
    {
        "2024-11-05",
        "2025-03-26",
        LatestProtocolVersion
    };

    internal static bool IsSupportedProtocolVersion(string version) =>
        SupportedProtocolVersions.Contains(version);

    private readonly IMcpAgentBridge _agentBridge;
    private readonly Func<string?> _pipeNameProvider;
    private readonly IMcpHostController? _hostController;

    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true
    };

    internal const int RequiredAgentApiVersion = 2;

    private readonly object _snapshotLock = new();
    private readonly Dictionary<string, SnapshotState> _snapshots = new(StringComparer.Ordinal);
    private readonly Queue<string> _snapshotOrder = new();
    private const int MaxSnapshots = 16;
    private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromMinutes(5);

    private readonly object _metricsLock = new();
    private readonly Queue<JsonObject> _recentCalls = new();
    private readonly Dictionary<string, ToolStat> _toolStats = new(StringComparer.Ordinal);
    private JsonObject? _lastScreenshot;
    private JsonObject? _lastUia;

    private sealed class ToolStat
    {
        public long Count { get; set; }

        public long Failures { get; set; }

        public long Timeouts { get; set; }

        public long TotalMs { get; set; }

        public long MaxMs { get; set; }
    }

    private readonly McpProcedureStore _procedureStore;
    private readonly object _procedureLock = new();
    private readonly bool _textOnly;
    private readonly Func<bool>? _textOnlyProvider;
    private readonly bool _allowRdpScreenshot;
    private readonly Func<bool>? _allowRdpScreenshotProvider;
    private McpProcedure? _recording;
    private bool _recordingOverwrite;
    private bool _replaying;

    private sealed class SnapshotState
    {
        public SnapshotState(long? windowId, JsonObject? uia, bool projected)
        {
            WindowId = windowId;
            Uia = uia;
            Projected = projected;
            CreatedAt = DateTimeOffset.UtcNow;
        }

        public long? WindowId { get; }

        public JsonObject? Uia { get; }

        /// <summary>保存的树是否经过折叠/查询投影，与客户端收到的树一致。</summary>
        public bool Projected { get; }

        public DateTimeOffset CreatedAt { get; }
    }

    public McpProtocolHandler(
        IMcpAgentBridge agentBridge,
        Func<string?> pipeNameProvider,
        IMcpHostController? hostController = null,
        McpProcedureStore? procedureStore = null,
        string? browserStatePath = null,
        bool textOnly = false,
        Func<bool>? textOnlyProvider = null,
        bool allowRdpScreenshot = true,
        Func<bool>? allowRdpScreenshotProvider = null)
    {
        _agentBridge = agentBridge;
        _pipeNameProvider = pipeNameProvider;
        _hostController = hostController;
        _textOnly = textOnly;
        _textOnlyProvider = textOnlyProvider;
        _allowRdpScreenshot = allowRdpScreenshot;
        _allowRdpScreenshotProvider = allowRdpScreenshotProvider;
        _procedureStore = procedureStore ?? new McpProcedureStore();
        _browserStatePath = browserStatePath
                            ?? Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                "DesktopTwin",
                                "browsers.json");
    }

    /// <summary>运行时从设置读取，界面开关切换后无需重启 MCP 服务。</summary>
    private bool IsTextOnly => _textOnlyProvider?.Invoke() ?? _textOnly;

    /// <summary>是否允许宿主侧 RDP 截图及 auto 模式的 RDP 回退。</summary>
    private bool IsRdpScreenshotAllowed =>
        _allowRdpScreenshotProvider?.Invoke() ?? _allowRdpScreenshot;

    public async Task<JsonNode?> HandleAsync(
        JsonNode? message,
        CancellationToken cancellationToken,
        string? protocolVersion = null)
    {
        if (message is JsonArray batch)
        {
            // MCP 2025-06-18 起每个 POST 只能有一条 JSON-RPC 消息；
            // 未带版本头的旧客户端继续按 2025-03-26 的批处理兼容。
            if (string.Equals(protocolVersion, LatestProtocolVersion, StringComparison.Ordinal))
            {
                return Error(null, -32600, "Batch requests are not supported by this protocol version.");
            }

            if (batch.Count == 0 || batch.Count > MaxBatchItems)
            {
                return Error(null, -32600, "Invalid Request");
            }

            var responses = new JsonArray();
            foreach (var item in batch)
            {
                if (item is not JsonObject request)
                {
                    responses.Add(Error(null, -32600, "Invalid Request"));
                    continue;
                }

                var response = await HandleObjectAsync(request, cancellationToken).ConfigureAwait(false);
                if (response is not null)
                {
                    responses.Add(response);
                }
            }

            return responses.Count == 0 ? null : responses;
        }

        return message is JsonObject requestObject
            ? await HandleObjectAsync(requestObject, cancellationToken).ConfigureAwait(false)
            : Error(null, -32600, "Invalid Request");
    }

    private async Task<JsonObject?> HandleObjectAsync(
        JsonObject request,
        CancellationToken cancellationToken)
    {
        var hasId = request.TryGetPropertyValue("id", out var idNode);
        JsonNode? id = null;
        if (hasId)
        {
            // JSON-RPC 的 id 只允许字符串或整数。显式 null、对象、数组等
            // 仍然算一次「带 id 的请求」，不能当通知静默吞掉，也不能先执行
            // 桌面操作再返回一个没有有效 id 的响应。
            if (idNode is not JsonValue idValue
                || (idValue.GetValueKind() is not JsonValueKind.String
                    && !IsInteger(idValue)))
            {
                return Error(null, -32600, "Invalid Request");
            }

            id = idValue.DeepClone();
        }

        if (!string.Equals(ReadString(request["jsonrpc"]), "2.0", StringComparison.Ordinal))
        {
            return Error(id, -32600, "Invalid Request");
        }

        var method = ReadString(request["method"]);
        if (string.IsNullOrWhiteSpace(method))
        {
            return Error(id, -32600, "Invalid Request");
        }

        // JSON-RPC 通知没有响应；MCP 的 notifications/initialized 就属于这一类。
        if (!hasId)
        {
            return null;
        }

        var parametersNode = request["params"];
        if (parametersNode is not null && parametersNode is not JsonObject)
        {
            return Error(id, -32602, "Invalid params");
        }

        var parameters = parametersNode as JsonObject ?? new JsonObject();
        var response = method switch
        {
            "initialize" => Result(id, BuildInitializeResult(parameters)),
            "ping" => Result(id, new JsonObject()),
            "tools/list" => Result(id, new JsonObject
            {
                ["tools"] = McpToolCatalog.ToJsonArray()
            }),
            "tools/call" => await InvokeToolAsync(id, parameters, cancellationToken).ConfigureAwait(false),
            "resources/list" => Result(id, new JsonObject { ["resources"] = new JsonArray() }),
            "prompts/list" => Result(id, new JsonObject { ["prompts"] = new JsonArray() }),
            _ => Error(id, -32601, "Method not found")
        };
        return response is null ? null : ApplyTextOnly(response);
    }

    /// <summary>
    /// text-only 模式下移除所有图片内容块，避免纯文本模型收到 base64。
    /// 截图工具在调用入口已经短路，这里兜底 observe/act 的残留图片。
    /// </summary>
    private JsonObject ApplyTextOnly(JsonObject response)
    {
        if (!IsTextOnly
            || response["result"] is not JsonObject result
            || result["content"] is not JsonArray content)
        {
            return response;
        }

        var removed = false;
        for (var index = content.Count - 1; index >= 0; index--)
        {
            if (content[index] is JsonObject item
                && string.Equals(ReadString(item["type"]), "image", StringComparison.Ordinal))
            {
                content.RemoveAt(index);
                removed = true;
            }
        }

        if (removed)
        {
            content.Add(new JsonObject
            {
                ["type"] = "text",
                ["text"] = "[image omitted: MCP text-only mode]"
            });
        }

        return response;
    }

    private JsonObject BuildInitializeResult(JsonObject parameters)
    {
        var requested = ReadString(parameters["protocolVersion"]);
        var protocolVersion = requested is not null && SupportedProtocolVersions.Contains(requested)
            ? requested
            : LatestProtocolVersion;

        return new JsonObject
        {
            ["protocolVersion"] = protocolVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "DesktopTwin",
                ["version"] = "1.0.0"
            },
            ["instructions"] =
                "Controls the isolated Windows child-session desktop hosted by DesktopTwin. "
                + "Start with desktop_observe to get session geometry, windows, UIA elements and a screenshot in one call. "
                + "Use desktop_act for one or more actions and desktop_wait_until instead of sleeping and polling. "
                + "Use the lower-level desktop_mouse_*, desktop_keyboard_*, desktop_uia_* and desktop_screenshot tools only when an explicit single action is needed. "
                + "Use desktop_session_* to start, log off, disconnect, reconnect, mute, resize or switch input mode. "
                + "Use desktop_terminal_exec for shell commands (elevated=true for administrator). "
                + "Mouse and keyboard tools inject inside the child session only. "
                + "Coordinates are child-desktop screen coordinates; mouse and keyboard input never target the host desktop."
        };
    }

    private static void CopyIfPresent(JsonObject source, JsonObject destination, string key)
    {
        if (source[key] is { } value)
        {
            destination[key] = value.DeepClone();
        }
    }

    private static string? ReadNullableString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    private static double? ReadDouble(JsonNode? node)
    {
        if (node is not JsonValue jsonValue
            || jsonValue.GetValueKind() != JsonValueKind.Number)
        {
            return null;
        }

        return jsonValue.TryGetValue<double>(out var value) ? value : null;
    }

    private static bool HasAnyRegion(JsonObject arguments) =>
        arguments["left"] is not null
        || arguments["top"] is not null
        || arguments["width"] is not null
        || arguments["height"] is not null;

    private static bool TryGetWindowClientBounds(
        JsonObject windowsPayload,
        long windowId,
        out int left,
        out int top,
        out int width,
        out int height)
    {
        left = 0;
        top = 0;
        width = 0;
        height = 0;
        var windows = windowsPayload["windows"] as JsonArray;
        if (windows is null)
        {
            return false;
        }

        foreach (var node in windows)
        {
            if (node is not JsonObject window
                || ReadInteger(window["windowId"]) != windowId)
            {
                continue;
            }

            var bounds = window["clientBounds"] as JsonObject
                         ?? window["bounds"] as JsonObject;
            if (bounds is null)
            {
                return false;
            }

            left = (int)(ReadInteger(bounds["left"]) ?? 0);
            top = (int)(ReadInteger(bounds["top"]) ?? 0);
            width = (int)(ReadInteger(bounds["width"]) ?? 0);
            height = (int)(ReadInteger(bounds["height"]) ?? 0);
            return width > 0 && height > 0;
        }

        return false;
    }

    private static bool TryGetScreenBounds(
        JsonNode? infoNode,
        out int left,
        out int top,
        out int width,
        out int height)
    {
        left = 0;
        top = 0;
        width = 0;
        height = 0;
        if (infoNode is not JsonObject info
            || info["virtualScreen"] is not JsonObject screen)
        {
            return false;
        }

        left = (int)(ReadInteger(screen["left"]) ?? 0);
        top = (int)(ReadInteger(screen["top"]) ?? 0);
        width = (int)(ReadInteger(screen["width"]) ?? 0);
        height = (int)(ReadInteger(screen["height"]) ?? 0);
        return width > 0 && height > 0;
    }

    private void RememberSnapshot(string id, long? windowId, JsonObject? uia, bool projected = false)
    {
        lock (_snapshotLock)
        {
            _snapshots[id] = new SnapshotState(windowId, uia, projected);
            _snapshotOrder.Enqueue(id);
            PurgeExpiredSnapshotsLocked();
            while (_snapshots.Count > MaxSnapshots && _snapshotOrder.Count > 0)
            {
                _snapshots.Remove(_snapshotOrder.Dequeue());
            }
        }
    }

    private bool TryGetSnapshot(string id, out SnapshotState? state)
    {
        lock (_snapshotLock)
        {
            PurgeExpiredSnapshotsLocked();
            if (_snapshots.TryGetValue(id, out state))
            {
                return true;
            }

            state = null;
            return false;
        }
    }

    private void PurgeExpiredSnapshotsLocked()
    {
        var now = DateTimeOffset.UtcNow;
        while (_snapshotOrder.Count > 0)
        {
            var oldestId = _snapshotOrder.Peek();
            if (_snapshots.TryGetValue(oldestId, out var snapshot)
                && now - snapshot.CreatedAt <= SnapshotLifetime)
            {
                return;
            }

            _snapshotOrder.Dequeue();
            _snapshots.Remove(oldestId);
        }
    }

    private static JsonObject BuildUiaDiff(JsonObject previous, JsonObject current)
    {
        var previousElements = CollectUiaElements(previous);
        var currentElements = CollectUiaElements(current);
        var added = new JsonArray();
        var changed = new JsonArray();
        foreach (var pair in currentElements)
        {
            if (!previousElements.TryGetValue(pair.Key, out var oldElement))
            {
                added.Add(pair.Value.DeepClone());
            }
            else if (!JsonNode.DeepEquals(oldElement, pair.Value))
            {
                changed.Add(pair.Value.DeepClone());
            }
        }

        var removed = new JsonArray();
        foreach (var pair in previousElements)
        {
            if (!currentElements.ContainsKey(pair.Key))
            {
                removed.Add(pair.Key);
            }
        }

        return new JsonObject
        {
            ["baseCount"] = previousElements.Count,
            ["count"] = currentElements.Count,
            ["added"] = added,
            ["changed"] = changed,
            ["removed"] = removed
        };
    }

    private static Dictionary<long, JsonObject> CollectUiaElements(JsonObject uia)
    {
        var elements = new Dictionary<long, JsonObject>();
        if (uia["nodes"] is JsonArray nodes)
        {
            foreach (var node in nodes)
            {
                if (node is JsonObject element
                    && ReadInteger(element["elementId"]) is { } elementId)
                {
                    elements[elementId] = element;
                }
            }
        }

        return elements;
    }

    private void RecordUia(JsonObject uia, long elapsedMs)
    {
        var entry = new JsonObject
        {
            ["count"] = uia["count"]?.DeepClone() ?? 0,
            ["truncated"] = uia["truncated"]?.DeepClone() ?? false,
            ["elapsedMs"] = elapsedMs
        };
        lock (_metricsLock)
        {
            _lastUia = entry;
        }
    }

    private void RecordScreenshot(JsonObject metadata, string? data, long elapsedMs)
    {
        var bytes = 0L;
        if (!string.IsNullOrEmpty(data))
        {
            var padding = data.EndsWith("==", StringComparison.Ordinal)
                ? 2
                : data.EndsWith("=", StringComparison.Ordinal) ? 1 : 0;
            bytes = (long)data.Length * 3 / 4 - padding;
        }

        var entry = new JsonObject
        {
            ["source"] = "observe",
            ["width"] = metadata["width"]?.DeepClone() ?? 0,
            ["height"] = metadata["height"]?.DeepClone() ?? 0,
            ["mimeType"] = metadata["mimeType"]?.DeepClone() ?? string.Empty,
            ["bytes"] = bytes,
            ["elapsedMs"] = elapsedMs
        };
        if (metadata["format"] is { } format)
        {
            entry["format"] = format.DeepClone();
        }

        lock (_metricsLock)
        {
            _lastScreenshot = entry;
        }
    }

    private static JsonObject BuildCompositeResult(
        JsonObject payload,
        string? imageData,
        string? imageMimeType,
        int imageWidth,
        int imageHeight,
        bool isError = false,
        string? errorText = null)
    {
        var content = new JsonArray();
        if (!string.IsNullOrWhiteSpace(imageData))
        {
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["data"] = imageData,
                ["mimeType"] = string.IsNullOrWhiteSpace(imageMimeType)
                    ? "image/png"
                    : imageMimeType
            });
        }

        content.Add(new JsonObject
        {
            ["type"] = "text",
            ["text"] = payload.ToJsonString(IndentedJson)
                       + (string.IsNullOrWhiteSpace(errorText) ? string.Empty : Environment.NewLine + errorText)
        });

        var response = new JsonObject
        {
            ["content"] = content,
            ["structuredContent"] = payload.DeepClone(),
            ["isError"] = isError
        };
        if (isError && !string.IsNullOrWhiteSpace(errorText))
        {
            response["structuredContent"]!["error"] = errorText;
        }

        return response;
    }

    private async Task<JsonObject> ExecuteHostToolAsync(
        JsonNode? id,
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken,
        JsonObject? screenshotWindowSpace = null)
    {
        var hostResult = await _hostController!
            .ExecuteAsync(toolName, arguments, cancellationToken)
            .ConfigureAwait(false);
        if (!hostResult.Ok)
        {
            return Result(id, ToolError(
                hostResult.ErrorCode ?? "session_error",
                hostResult.ErrorMessage ?? "会话操作失败。"));
        }

        return Result(
            id,
            toolName == "desktop_screenshot"
                ? BuildScreenshotResponse(hostResult.Payload, arguments, screenshotWindowSpace)
                : BuildJsonResult(hostResult.Payload));
    }

    private static string? ValidateArguments(JsonObject schema, JsonObject arguments)
    {
        var allowsAdditional = !(schema["additionalProperties"] is JsonValue additional
            && additional.TryGetValue<bool>(out var allowed)
            && !allowed);
        var properties = schema["properties"] as JsonObject;
        if (properties is null)
        {
            return arguments.Count == 0 || allowsAdditional ? null : "工具不接受参数。";
        }

        if (schema["required"] is JsonArray required)
        {
            foreach (var requiredNode in required)
            {
                var name = ReadString(requiredNode);
                if (String.IsNullOrEmpty(name) || !arguments.ContainsKey(name))
                {
                    return $"缺少必填参数：{name}。";
                }
            }
        }

        foreach (var key in arguments.Select(pair => pair.Key).ToList())
        {
            if (!properties.TryGetPropertyValue(key, out var propertyNode))
            {
                if (allowsAdditional)
                {
                    continue;
                }

                return $"未知参数：{key}。";
            }

            if (propertyNode is not JsonObject propertySchema)
            {
                return $"参数 {key} 的 schema 无效。";
            }

            var argumentValue = arguments[key];
            var error = ValidateValue(argumentValue, propertySchema, key);
            if (error is not null)
            {
                return error;
            }

            // 数值合法的 12.0 在这里规范化成 12，代理只处理真正的整数。
            if (ReadString(propertySchema["type"]) == "integer"
                && ReadInteger(argumentValue) is { } integer)
            {
                arguments[key] = JsonValue.Create(integer);
            }
        }

        return null;
    }

    private static string? ValidateValue(JsonNode? value, JsonObject schema, string path)
    {
        var expectedType = ReadString(schema["type"]);
        if (String.IsNullOrEmpty(expectedType))
        {
            return null;
        }

        if (value is null || !MatchesType(value, expectedType))
        {
            return $"参数 {path} 必须是 {expectedType}。";
        }

        if (schema["enum"] is JsonArray allowedValues
            && !allowedValues.Any(item => JsonNode.DeepEquals(item, value)))
        {
            return $"参数 {path} 的值不在允许范围内。";
        }

        if (expectedType is "integer" or "number")
        {
            var numericValue = ReadInteger(value);
            if (ReadInteger(schema["minimum"]) is { } minimum
                && numericValue is { } belowCandidate
                && belowCandidate < minimum)
            {
                return $"参数 {path} 不能小于 {minimum}。";
            }

            if (ReadInteger(schema["maximum"]) is { } maximum
                && numericValue is { } aboveCandidate
                && aboveCandidate > maximum)
            {
                return $"参数 {path} 不能大于 {maximum}。";
            }
        }

        if (expectedType == "string"
            && value is JsonValue stringValue
            && stringValue.TryGetValue<string>(out var text))
        {
            // JSON Schema 的长度单位是 Unicode 字符（code point），不是
            // UTF-16 code unit；补充平面字符不能被算成两个。
            var length = text.EnumerateRunes().Count();
            if (ReadInteger(schema["minLength"]) is { } minimumLength
                && length < minimumLength)
            {
                return $"参数 {path} 的长度不能小于 {minimumLength}。";
            }

            if (ReadInteger(schema["maxLength"]) is { } maximumLength
                && length > maximumLength)
            {
                return $"参数 {path} 的长度不能超过 {maximumLength}。";
            }
        }

        if (value is JsonArray array)
        {
            if (ReadInteger(schema["minItems"]) is { } minimumItems
                && array.Count < minimumItems)
            {
                return $"参数 {path} 至少需要 {minimumItems} 项。";
            }

            if (ReadInteger(schema["maxItems"]) is { } maximumItems
                && array.Count > maximumItems)
            {
                return $"参数 {path} 最多只能包含 {maximumItems} 项。";
            }

            if (schema["items"] is JsonObject itemSchema)
            {
                for (var index = 0; index < array.Count; index++)
                {
                    var error = ValidateValue(array[index], itemSchema, $"{path}[{index}]");
                    if (error is not null)
                    {
                        return error;
                    }
                }
            }
        }

        if (value is JsonObject objectValue
            && schema["properties"] is JsonObject objectProperties)
        {
            var allowsAdditional = !(schema["additionalProperties"] is JsonValue additional
                && additional.TryGetValue<bool>(out var additionalAllowed)
                && !additionalAllowed);
            if (schema["required"] is JsonArray requiredProperties)
            {
                foreach (var requiredNode in requiredProperties)
                {
                    var name = ReadString(requiredNode);
                    if (string.IsNullOrEmpty(name) || !objectValue.ContainsKey(name))
                    {
                        return $"缺少必填参数：{path}.{name}。";
                    }
                }
            }

            foreach (var pair in objectValue)
            {
                if (!objectProperties.TryGetPropertyValue(pair.Key, out var propertyNode))
                {
                    if (allowsAdditional)
                    {
                        continue;
                    }

                    return $"未知参数：{path}.{pair.Key}。";
                }

                if (propertyNode is not JsonObject propertySchema)
                {
                    continue;
                }

                var error = ValidateValue(pair.Value, propertySchema, $"{path}.{pair.Key}");
                if (error is not null)
                {
                    return error;
                }
            }
        }

        return null;
    }

    private static bool MatchesType(JsonNode value, string expectedType)
    {
        return expectedType switch
        {
            "object" => value is JsonObject,
            "array" => value is JsonArray,
            "string" => value is JsonValue && value.GetValueKind() == JsonValueKind.String,
            "boolean" => value is JsonValue && value.GetValueKind() == JsonValueKind.True
                || value is JsonValue && value.GetValueKind() == JsonValueKind.False,
            "integer" => IsInteger(value),
            "number" => value.GetValueKind() == JsonValueKind.Number,
            _ => false
        };
    }

    private static bool IsInteger(JsonNode value) => ReadInteger(value) is not null;

    private static long? ReadInteger(JsonNode? node)
    {
        if (node is not JsonValue jsonValue
            || jsonValue.GetValueKind() != JsonValueKind.Number)
        {
            return null;
        }

        if (jsonValue.TryGetValue<long>(out var direct))
        {
            return direct;
        }

        // 按原始 JSON 数字文本精确判断整数性：转成 double/decimal 都可能
        // 把超出精度的尾数舍入掉。这里只做字符串级别的有效数字/指数判断。
        var raw = jsonValue.TryGetValue<JsonElement>(out var element)
                  && element.ValueKind == JsonValueKind.Number
            ? element.GetRawText()
            : jsonValue.ToJsonString();
        return TryParseJsonInteger(raw, out var parsed) ? parsed : null;
    }

    private static bool TryParseJsonInteger(string raw, out long value)
    {
        value = 0;
        if (string.IsNullOrEmpty(raw) || raw.Length > 128)
        {
            return false;
        }

        var text = raw;
        var negative = false;
        if (text[0] == '-')
        {
            negative = true;
            text = text[1..];
        }

        if (text.Length == 0)
        {
            return false;
        }

        var exponent = 0;
        var exponentIndex = text.IndexOfAny(['e', 'E']);
        if (exponentIndex >= 0)
        {
            if (!int.TryParse(
                    text[(exponentIndex + 1)..],
                    NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture,
                    out exponent)
                || exponent is < -1000 or > 1000)
            {
                return false;
            }

            text = text[..exponentIndex];
        }

        var dotIndex = text.IndexOf('.');
        string integerPart;
        string fractionPart;
        if (dotIndex >= 0)
        {
            integerPart = text[..dotIndex];
            fractionPart = text[(dotIndex + 1)..];
        }
        else
        {
            integerPart = text;
            fractionPart = string.Empty;
        }

        if (integerPart.Length == 0 && fractionPart.Length == 0)
        {
            return false;
        }

        foreach (var character in integerPart)
        {
            if (character is < '0' or > '9')
            {
                return false;
            }
        }

        foreach (var character in fractionPart)
        {
            if (character is < '0' or > '9')
            {
                return false;
            }
        }

        var digits = (integerPart + fractionPart).TrimStart('0');
        if (digits.Length == 0)
        {
            // 所有有效数字都是 0；无论指数多大，值都是 0。
            return true;
        }

        var scale = exponent - fractionPart.Length;
        if (scale >= 0)
        {
            // long 最多 19 位十进制数字；再补零必然越界。
            if (scale > 19 || digits.Length + scale > 19)
            {
                return false;
            }

            digits += new string('0', scale);
        }
        else
        {
            var remove = -scale;
            if (remove >= digits.Length)
            {
                return false;
            }

            for (var index = digits.Length - remove; index < digits.Length; index++)
            {
                if (digits[index] != '0')
                {
                    return false;
                }
            }

            digits = digits[..(digits.Length - remove)];
        }

        if (digits.Length > 19)
        {
            return false;
        }

        return long.TryParse(
            (negative ? "-" : string.Empty) + digits,
            NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out value);
    }

    private static JsonObject BuildScreenshotResult(JsonObject result)
    {
        using var document = JsonDocument.Parse(result.ToJsonString());
        return BuildScreenshotResult(document.RootElement.Clone());
    }

    /// <summary>
    /// 判断代理截图是否几乎全黑。auto 模式据此回退到 RDP 画面；
    /// 只采样 16×16 个点，避免对大图逐像素解码。
    /// </summary>
    private static bool IsLikelyBlankScreenshot(JsonElement result)
    {
        if (!result.TryGetProperty("data", out var dataElement)
            || dataElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        try
        {
            var bytes = Convert.FromBase64String(dataElement.GetString() ?? string.Empty);
            using var stream = new MemoryStream(bytes);
            using var bitmap = new System.Drawing.Bitmap(stream);
            var stepX = Math.Max(1, bitmap.Width / 16);
            var stepY = Math.Max(1, bitmap.Height / 16);
            for (var y = 0; y < bitmap.Height; y += stepY)
            {
                for (var x = 0; x < bitmap.Width; x += stepX)
                {
                    var color = bitmap.GetPixel(x, y);
                    if (color.R > 8 || color.G > 8 || color.B > 8)
                    {
                        return false;
                    }
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is ArgumentException
                                              or IOException
                                              or FormatException)
        {
            return false;
        }
    }

    private static JsonObject BuildScreenshotResult(JsonElement result)
    {
        var data = result.TryGetProperty("data", out var dataElement) && dataElement.ValueKind == JsonValueKind.String
            ? dataElement.GetString()
            : null;
        var mimeType = result.TryGetProperty("mimeType", out var mimeElement) && mimeElement.ValueKind == JsonValueKind.String
            ? mimeElement.GetString()
            : "image/png";
        var width = result.TryGetProperty("width", out var widthElement) && widthElement.TryGetInt32(out var parsedWidth)
            ? parsedWidth
            : 0;
        var height = result.TryGetProperty("height", out var heightElement) && heightElement.TryGetInt32(out var parsedHeight)
            ? parsedHeight
            : 0;
        var warning = result.TryGetProperty("warning", out var warningElement)
                      && warningElement.ValueKind == JsonValueKind.String
            ? warningElement.GetString()
            : null;

        if (string.IsNullOrWhiteSpace(data))
        {
            return ToolError("invalid_screenshot", "截图结果缺少 PNG 数据。");
        }

        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "image",
                    ["data"] = data,
                    ["mimeType"] = string.IsNullOrWhiteSpace(mimeType) ? "image/png" : mimeType
                },
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"Child desktop screenshot captured ({width} x {height})."
                               + (string.IsNullOrWhiteSpace(warning) ? string.Empty : " " + warning)
                }
            },
            ["isError"] = false
        };
    }

    private static JsonObject BuildJsonResult(JsonObject result) =>
        BuildJsonResultText(result.ToJsonString(IndentedJson), result);

    private static JsonObject BuildJsonResult(JsonElement result)
    {
        var node = JsonNode.Parse(result.GetRawText());
        return BuildJsonResultText(
            JsonSerializer.Serialize(result, IndentedJson),
            node);
    }

    private static JsonObject BuildJsonResultText(string text, JsonNode? structured = null)
    {
        var response = new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text
                }
            },
            ["isError"] = false
        };
        if (structured is not null)
        {
            response["structuredContent"] = structured.DeepClone();
        }

        return response;
    }

    private static JsonObject ToolError(
        string code,
        string message,
        JsonObject? details = null)
    {
        var retryable = code is "agent_unavailable"
            or "agent_timeout"
            or "uia_timeout"
            or "uia_busy"
            or "input_busy"
            or "input_timeout"
            or "operation_timeout"
            or "window_not_found"
            or "wait_timeout"
            or "snapshot_expired"
            or "frame_expired"
            or "frame_stale"
            or "frame_window_gone"
            or "frame_window_mismatch"
            or "focus_lost"
            or "window_offscreen"
            or "background_occluded"
            or "click_obscured"
            or "drag_obscured"
            or "scroll_obscured"
            or "invalid_coordinates"
            or "element_not_found"
            or "screenshot_failed";
        var structured = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
            ["retryable"] = retryable
        };

        var (hint, nextCall) = code switch
        {
            "background_unavailable" => (
                "改用 delivery=foreground，或在支持 ValuePattern 的元素上使用 UIA。",
                (JsonObject?)null),
            "background_occluded" => (
                "目标窗口被其他窗口遮挡；改用 delivery=foreground 或先前置目标窗口。",
                (JsonObject?)null),
            "background_not_supported" => (
                "该动作没有后台实现；改用 delivery=foreground，或改用 UIA 元素操作。",
                (JsonObject?)null),
            "click_obscured" or "drag_obscured" or "scroll_obscured" => (
                "先聚焦目标窗口，或改用后台点击/滚动。",
                (JsonObject?)null),
            "blocked_by_modal_dialog" => (
                "先处理目标窗口的模态对话框，再重试；details.dialog 给出对话框信息。",
                (JsonObject?)null),
            "frame_stale" or "frame_expired" or "frame_window_gone"
                or "frame_unverifiable" or "snapshot_expired" => (
                "重新 observe 或截图后再操作。",
                new JsonObject
                {
                    ["tool"] = "desktop_observe",
                    ["arguments"] = new JsonObject()
                }),
            "ambiguous_window_target" => (
                "用 processId 或更精确的 className/titleContains 指定窗口。",
                (JsonObject?)null),
            "focus_lost" => (
                "先调用 desktop_window_focus 激活目标窗口。",
                (JsonObject?)null),
            "window_offscreen" => (
                "先 desktop_window_focus，或设置 ensureVisible=true 把窗口移回可见区域。",
                (JsonObject?)null),
            "element_not_found" => (
                "元素可能已失效；重新 observe 获取新的 elementId。",
                new JsonObject
                {
                    ["tool"] = "desktop_observe",
                    ["arguments"] = new JsonObject()
                }),
            "step_unverifiable" or "step_suspected_noop"
                or "procedure_step_unverifiable" or "procedure_step_suspected_noop" => (
                "先用 desktop_observe 确认当前状态，再决定是否重试该步骤。",
                new JsonObject
                {
                    ["tool"] = "desktop_observe",
                    ["arguments"] = new JsonObject()
                }),
            "agent_unavailable" or "agent_timeout" or "uia_timeout" or "uia_busy" => (
                "调用 desktop_doctor 检查代理状态；代理不可用时先重新部署。",
                new JsonObject
                {
                    ["tool"] = "desktop_doctor",
                    ["arguments"] = new JsonObject()
                }),
            "wait_timeout" => (
                "放宽 timeoutMs，或检查 condition 是否与当前状态匹配。",
                new JsonObject
                {
                    ["tool"] = "desktop_observe",
                    ["arguments"] = new JsonObject()
                }),
            "rdp_screenshot_disabled" => (
                "在 DesktopTwin 的「MCP 桌面控制」菜单开启「允许RDP截图」，或改用 transport=agent。",
                (JsonObject?)null),
            "procedure_save_failed" => (
                "检查磁盘空间和目录权限后重试，或传 discard=true 放弃本次录制。",
                (JsonObject?)null),
            "input_busy" => (
                "当前有输入正在执行，请等待当前输入完成后重试。",
                (JsonObject?)null),
            "input_timeout" or "operation_timeout" => (
                "操作超过代理截止时间；请重新 observe 当前状态后再决定是否重试或减小输入量。",
                (JsonObject?)null),
            "cancelled" => (
                "操作已取消；请重新 observe 当前状态后再决定是否重试。",
                (JsonObject?)null),
            _ => (null, (JsonObject?)null)
        };
        if (hint is not null)
        {
            structured["hint"] = hint;
        }

        if (nextCall is not null)
        {
            structured["next_call"] = nextCall;
        }

        if (details is not null)
        {
            foreach (var pair in details)
            {
                if (!structured.ContainsKey(pair.Key))
                {
                    structured[pair.Key] = pair.Value?.DeepClone();
                }
            }
        }

        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"{code}: {message}"
                }
            },
            ["structuredContent"] = structured,
            ["isError"] = true
        };
    }

    private static string? ReadString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    private static bool ReadBoolean(JsonNode? node) =>
        node is JsonValue value
        && value.TryGetValue<bool>(out var result)
        && result;

    private static JsonObject Result(JsonNode? id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result
    };

    internal static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };
}
