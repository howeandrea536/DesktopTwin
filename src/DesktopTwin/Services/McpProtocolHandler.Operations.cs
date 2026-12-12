using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private const int MaxRunningTerminalOperations = 10;
    private const int MaxRetainedTerminalOperations = 32;
    private static readonly TimeSpan TerminalOperationLifetime = TimeSpan.FromMinutes(10);

    private readonly object _operationLock = new();
    private readonly Dictionary<string, TerminalOperation> _terminalOperations =
        new(StringComparer.Ordinal);
    private readonly Queue<string> _terminalOperationOrder = new();

    private sealed class TerminalOperation
    {
        public string Id { get; init; } = string.Empty;

        public string Command { get; init; } = string.Empty;

        public int TimeoutMs { get; init; }

        public DateTimeOffset CreatedAt { get; init; }

        public DateTimeOffset? CompletedAt { get; set; }

        public string State { get; set; } = "running";

        public string? ErrorCode { get; set; }

        public string? ErrorMessage { get; set; }

        public JsonObject? Result { get; set; }

        public CancellationTokenSource Cancellation { get; } = new();

        public Task? Task { get; set; }
    }

    private bool IsAsyncTerminalRequest(JsonObject arguments) =>
        arguments["async"] is not null && ReadBoolean(arguments["async"]);

    private async Task<JsonObject> StartTerminalOperationAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (_hostController is null)
        {
            return Result(id, ToolError(
                "operation_unavailable",
                "主进程终端执行不可用，无法启动后台操作。"));
        }

        var command = ReadString(arguments["command"]);
        if (string.IsNullOrWhiteSpace(command))
        {
            return Result(id, ToolError("invalid_arguments", "缺少参数 command。"));
        }

        var timeoutMs = (int)(ReadInteger(arguments["timeoutMs"]) ?? 30_000);
        if (timeoutMs is < 100 or > 120_000)
        {
            timeoutMs = 30_000;
        }

        var operationArguments = (JsonObject)arguments.DeepClone();
        operationArguments.Remove("async");
        var operation = new TerminalOperation
        {
            Id = "op-" + Guid.NewGuid().ToString("N")[..12],
            Command = command,
            TimeoutMs = timeoutMs,
            CreatedAt = DateTimeOffset.UtcNow
        };

        lock (_operationLock)
        {
            PurgeTerminalOperationsLocked();
            var running = _terminalOperations.Values.Count(item => item.State == "running");
            if (running >= MaxRunningTerminalOperations)
            {
                return Result(id, ToolError(
                    "operation_limit_reached",
                    $"已有 {running} 个终端操作在运行，上限 {MaxRunningTerminalOperations}。"));
            }

            _terminalOperations[operation.Id] = operation;
            _terminalOperationOrder.Enqueue(operation.Id);
        }

        operation.Task = Task.Run(
            async () =>
            {
                try
                {
                    var hostResult = await _hostController
                        .ExecuteAsync(
                            "desktop_terminal_exec",
                            operationArguments,
                            operation.Cancellation.Token)
                        .ConfigureAwait(false);
                    lock (_operationLock)
                    {
                        operation.CompletedAt = DateTimeOffset.UtcNow;
                        if (operation.Cancellation.IsCancellationRequested && !hostResult.Ok)
                        {
                            operation.State = "cancelled";
                            operation.ErrorCode = "cancelled";
                            operation.ErrorMessage = "操作已取消。";
                            return;
                        }

                        if (hostResult.Ok)
                        {
                            operation.State = "completed";
                            operation.Result = (JsonObject)hostResult.Payload.DeepClone();
                        }
                        else
                        {
                            operation.State = "failed";
                            operation.ErrorCode = hostResult.ErrorCode;
                            operation.ErrorMessage = hostResult.ErrorMessage;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    lock (_operationLock)
                    {
                        operation.State = "cancelled";
                        operation.CompletedAt = DateTimeOffset.UtcNow;
                        operation.ErrorCode = "cancelled";
                        operation.ErrorMessage = "操作已取消。";
                    }
                }
                catch (Exception exception)
                {
                    lock (_operationLock)
                    {
                        operation.State = "failed";
                        operation.CompletedAt = DateTimeOffset.UtcNow;
                        operation.ErrorCode = "terminal_operation_failed";
                        operation.ErrorMessage = exception.Message;
                    }
                }
            },
            CancellationToken.None);

        return Result(id, BuildJsonResult(new JsonObject
        {
            ["operationId"] = operation.Id,
            ["state"] = operation.State,
            ["command"] = operation.Command,
            ["timeoutMs"] = operation.TimeoutMs,
            ["startedAt"] = operation.CreatedAt
        }));
    }

    private JsonObject BuildOperationStatus(TerminalOperation operation)
    {
        var payload = new JsonObject
        {
            ["operationId"] = operation.Id,
            ["state"] = operation.State,
            ["command"] = operation.Command,
            ["timeoutMs"] = operation.TimeoutMs,
            ["createdAt"] = operation.CreatedAt,
            ["elapsedMs"] = (long)((operation.CompletedAt ?? DateTimeOffset.UtcNow)
                                   - operation.CreatedAt).TotalMilliseconds
        };
        if (operation.CompletedAt is { } completedAt)
        {
            payload["completedAt"] = completedAt;
        }

        if (!string.IsNullOrWhiteSpace(operation.ErrorCode))
        {
            payload["errorCode"] = operation.ErrorCode;
        }

        if (!string.IsNullOrWhiteSpace(operation.ErrorMessage))
        {
            payload["errorMessage"] = operation.ErrorMessage;
        }

        if (operation.Result is not null)
        {
            foreach (var pair in operation.Result)
            {
                payload[pair.Key] = pair.Value?.DeepClone();
            }
        }

        payload["cancelled"] = string.Equals(operation.State, "cancelled", StringComparison.Ordinal);
        return payload;
    }

    private JsonObject BuildOperationSummary(TerminalOperation operation)
    {
        var summary = new JsonObject
        {
            ["operationId"] = operation.Id,
            ["state"] = operation.State,
            ["command"] = operation.Command,
            ["elapsedMs"] = (long)((operation.CompletedAt ?? DateTimeOffset.UtcNow)
                                   - operation.CreatedAt).TotalMilliseconds
        };
        if (operation.Result?["exitCode"] is { } exitCode)
        {
            summary["exitCode"] = exitCode.DeepClone();
        }

        return summary;
    }

    private JsonArray BuildOperationSummaries()
    {
        lock (_operationLock)
        {
            PurgeTerminalOperationsLocked();
            var array = new JsonArray();
            foreach (var operation in _terminalOperations.Values
                         .OrderByDescending(item => item.CreatedAt))
            {
                array.Add(BuildOperationSummary(operation));
            }

            return array;
        }
    }

    private JsonObject? TryGetOperationOrError(
        JsonNode? id,
        string operationId,
        out JsonObject? error)
    {
        lock (_operationLock)
        {
            PurgeTerminalOperationsLocked();
            if (_terminalOperations.TryGetValue(operationId, out var operation))
            {
                error = null;
                return BuildOperationStatus(operation);
            }
        }

        error = Result(id, ToolError(
            "operation_not_found",
            $"找不到操作：{operationId}。"));
        return null;
    }

    private async Task<JsonObject> StopTerminalOperationAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var operationId = ReadString(arguments["operationId"]);
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return Result(id, ToolError("invalid_arguments", "缺少参数 operationId。"));
        }

        var waitMs = (int)(ReadInteger(arguments["waitMs"]) ?? 2000);
        if (waitMs is < 0 or > 10_000)
        {
            waitMs = 2000;
        }

        TerminalOperation? operation;
        lock (_operationLock)
        {
            PurgeTerminalOperationsLocked();
            _terminalOperations.TryGetValue(operationId, out operation);
        }

        if (operation is null)
        {
            return Result(id, ToolError(
                "operation_not_found",
                $"找不到操作：{operationId}。"));
        }

        if (!string.Equals(operation.State, "running", StringComparison.Ordinal))
        {
            return Result(id, BuildJsonResult(BuildOperationStatus(operation)));
        }

        operation.Cancellation.Cancel();
        if (waitMs > 0 && operation.Task is not null)
        {
            try
            {
                await Task.WhenAny(
                        operation.Task,
                        Task.Delay(waitMs, cancellationToken))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 客户端等待被取消不影响已经发出的停止请求。
            }
        }

        var status = BuildOperationStatus(operation);
        status["stopped"] = true;
        status["cleanup"] = string.Equals(
            operation.State,
            "cancelled",
            StringComparison.Ordinal)
            ? "requested"
            : "pending";
        return Result(id, BuildJsonResult(status));
    }

    private void PurgeTerminalOperationsLocked()
    {
        var now = DateTimeOffset.UtcNow;
        while (_terminalOperationOrder.Count > 0)
        {
            var oldestId = _terminalOperationOrder.Peek();
            if (!_terminalOperations.TryGetValue(oldestId, out var oldest))
            {
                _terminalOperationOrder.Dequeue();
                continue;
            }

            if (string.Equals(oldest.State, "running", StringComparison.Ordinal))
            {
                break;
            }

            if (now - (oldest.CompletedAt ?? oldest.CreatedAt) <= TerminalOperationLifetime
                && _terminalOperations.Count <= MaxRetainedTerminalOperations)
            {
                break;
            }

            _terminalOperationOrder.Dequeue();
            _terminalOperations.Remove(oldestId);
        }
    }

    private void CancelAllTerminalOperations()
    {
        lock (_operationLock)
        {
            foreach (var operation in _terminalOperations.Values)
            {
                if (string.Equals(operation.State, "running", StringComparison.Ordinal))
                {
                    operation.Cancellation.Cancel();
                }
            }
        }
    }
}
