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
    private async Task<JsonObject> StatusAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var operationId = ReadString(arguments["operationId"]);
        if (!string.IsNullOrWhiteSpace(operationId))
        {
            var operation = TryGetOperationOrError(id, operationId, out var error);
            return operation is not null
                ? Result(id, BuildJsonResult(operation))
                : error!;
        }

        var payload = await BuildHealthPayloadAsync(cancellationToken).ConfigureAwait(false);
        payload["operations"] = BuildOperationSummaries();
        return Result(id, BuildJsonResult(payload));
    }

    private async Task<JsonObject> DoctorAsync(
        JsonNode? id,
        CancellationToken cancellationToken)
    {
        var payload = await BuildHealthPayloadAsync(cancellationToken).ConfigureAwait(false);
        payload["version"] = typeof(McpProtocolHandler).Assembly.GetName().Version?.ToString()
                             ?? "unknown";
        payload["logDirectory"] = AppLog.LogDirectory;
        if (payload["agent"] is JsonObject agent
            && agent["apiVersion"] is { } apiVersion)
        {
            payload["agentApiVersion"] = apiVersion.DeepClone();
        }

        var metrics = new JsonObject();
        var recentCalls = new JsonArray();
        lock (_metricsLock)
        {
            if (_lastScreenshot is not null)
            {
                metrics["lastScreenshot"] = _lastScreenshot.DeepClone();
            }

            if (_lastUia is not null)
            {
                metrics["lastUia"] = _lastUia.DeepClone();
            }

            foreach (var call in _recentCalls)
            {
                recentCalls.Add(call.DeepClone());
            }
        }

        metrics["recentCalls"] = recentCalls;

        var toolStats = new JsonArray();
        long totalCount = 0;
        long totalFailures = 0;
        long totalTimeouts = 0;
        long totalMs = 0;
        long maxMs = 0;
        lock (_metricsLock)
        {
            foreach (var pair in _toolStats
                         .OrderByDescending(item => item.Value.Count)
                         .ThenBy(item => item.Key, StringComparer.Ordinal))
            {
                var stat = pair.Value;
                toolStats.Add(new JsonObject
                {
                    ["tool"] = pair.Key,
                    ["count"] = stat.Count,
                    ["failures"] = stat.Failures,
                    ["timeouts"] = stat.Timeouts,
                    ["avgMs"] = stat.Count == 0
                        ? 0
                        : Math.Round((double)stat.TotalMs / stat.Count, 1),
                    ["maxMs"] = stat.MaxMs
                });
                totalCount += stat.Count;
                totalFailures += stat.Failures;
                totalTimeouts += stat.Timeouts;
                totalMs += stat.TotalMs;
                maxMs = Math.Max(maxMs, stat.MaxMs);
            }
        }

        metrics["tools"] = toolStats;
        metrics["totals"] = new JsonObject
        {
            ["count"] = totalCount,
            ["failures"] = totalFailures,
            ["timeouts"] = totalTimeouts,
            ["avgMs"] = totalCount == 0 ? 0 : Math.Round((double)totalMs / totalCount, 1),
            ["maxMs"] = maxMs
        };
        payload["metrics"] = metrics;
        return Result(id, BuildJsonResult(payload));
    }

    private async Task<JsonObject> BuildHealthPayloadAsync(CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["textOnly"] = IsTextOnly,
            ["allowRdpScreenshot"] = IsRdpScreenshotAllowed
        };
        var warnings = new JsonArray();

        if (_hostController is not null
            && _hostController.Handles("desktop_session_status"))
        {
            var session = await _hostController
                .ExecuteAsync("desktop_session_status", new JsonObject(), cancellationToken)
                .ConfigureAwait(false);
            if (session.Ok)
            {
                payload["session"] = session.Payload.DeepClone();
            }
            else
            {
                warnings.Add($"desktop_session_status: {session.ErrorCode}: {session.ErrorMessage}");
            }
        }

        var pipeName = _pipeNameProvider();
        payload["agentAvailable"] = !string.IsNullOrWhiteSpace(pipeName);
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            warnings.Add("agent: 分身控制通道尚未启动。");
        }
        else
        {
            try
            {
                var info = await ExecuteAgentAsync(
                        pipeName,
                        "desktop_get_info",
                        new JsonObject(),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (info.Ok)
                {
                    var agentInfo = JsonNode.Parse(info.Result.GetRawText()) as JsonObject;
                    payload["agent"] = agentInfo;
                    payload["requiredAgentApiVersion"] = RequiredAgentApiVersion;
                    var apiVersion = agentInfo is null
                        ? null
                        : ReadInteger(agentInfo["apiVersion"]);
                    var compatible = apiVersion is { } version
                                     && version >= RequiredAgentApiVersion;
                    payload["agentCompatible"] = compatible;
                    if (!compatible)
                    {
                        warnings.Add(
                            $"agent_version_mismatch: 代理 API {apiVersion?.ToString() ?? "unknown"}，"
                            + $"需要 {RequiredAgentApiVersion}；请重启分身代理或重新连接会话。");
                    }
                }
                else
                {
                    payload["agentAvailable"] = false;
                    warnings.Add(DescribeAgentError("desktop_get_info", info));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                payload["agentAvailable"] = false;
                warnings.Add("desktop_get_info: " + exception.Message);
            }
        }

        if (warnings.Count > 0)
        {
            payload["warnings"] = warnings;
        }

        return payload;
    }

}
