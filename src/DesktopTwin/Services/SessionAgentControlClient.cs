using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

/// <summary>
/// 主进程到分身代理的控制通道。
///
/// 只有这个客户端负责跨会话通信；键鼠 Win32 调用全部发生在分身端代理进程里，
/// 主桌面会话不会收到自动化输入。
/// </summary>
internal interface IMcpAgentBridge
{
    Task<McpAgentResult> ExecuteAsync(
        string pipeName,
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken);
}

/// <summary>
/// 代理操作结果。协议错误和工具执行错误分开，便于 MCP 正确标记 <c>isError</c>。
/// </summary>
internal sealed class McpAgentResult
{
    private McpAgentResult(bool ok, JsonElement result, string? errorCode, string? errorMessage)
    {
        Ok = ok;
        Result = result;
        ErrorCode = errorCode;
        ErrorMessage = errorMessage;
    }

    public bool Ok { get; }

    public JsonElement Result { get; }

    public string? ErrorCode { get; }

    public string? ErrorMessage { get; }

    public static McpAgentResult Success(JsonElement result) =>
        new(true, result, null, null);

    public static McpAgentResult Failure(string code, string message) =>
        new(false, default, code, message);
}

/// <summary>
/// 通过长度前缀 JSON 帧访问分身代理的命名管道。
/// </summary>
internal sealed class SessionAgentControlClient : IMcpAgentBridge
{
    private const int MaxRequestBytes = 8 * 1024 * 1024;
    private const int MaxResponseBytes = 64 * 1024 * 1024;
    private const int ChallengeBytes = 32;
    private const string CancelPipeSuffix = ".cancel";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    /// <inheritdoc />
    public async Task<McpAgentResult> ExecuteAsync(
        string pipeName,
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var deadlineMs = DeadlineMillisecondsFor(operation);
        var request = new JsonObject
        {
            ["id"] = requestId,
            ["op"] = operation,
            ["args"] = arguments.ValueKind == JsonValueKind.Object
                ? JsonNode.Parse(arguments.GetRawText())
                : new JsonObject(),
            ["deadlineMs"] = deadlineMs
        };

        var payload = JsonSerializer.SerializeToUtf8Bytes(request);
        if (payload.Length > MaxRequestBytes)
        {
            return McpAgentResult.Failure("request_too_large", "工具参数超过 8 MiB 限制。");
        }

        using var requestDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestDeadline.CancelAfter(deadlineMs);
        var requestWriteStarted = false;
        try
        {
            using var pipe = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectTimeout.CancelAfter(ConnectTimeout);
            await pipe.ConnectAsync(connectTimeout.Token).ConfigureAwait(false);
            await AuthenticateAsync(pipe, pipeName, connectTimeout.Token).ConfigureAwait(false);

            var frame = new byte[4 + payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
            payload.CopyTo(frame.AsSpan(4));
            requestWriteStarted = true;
            await pipe.WriteAsync(frame, requestDeadline.Token).ConfigureAwait(false);
            await pipe.FlushAsync(requestDeadline.Token).ConfigureAwait(false);

            var lengthBuffer = new byte[4];
            await ReadExactAsync(pipe, lengthBuffer, requestDeadline.Token).ConfigureAwait(false);
            var responseLength = BinaryPrimitives.ReadInt32LittleEndian(lengthBuffer);
            if (responseLength <= 0 || responseLength > MaxResponseBytes)
            {
                return McpAgentResult.Failure(
                    "invalid_agent_response",
                    $"分身代理返回了无效的响应长度：{responseLength}。");
            }

            var responseBytes = new byte[responseLength];
            await ReadExactAsync(pipe, responseBytes, requestDeadline.Token).ConfigureAwait(false);

            var envelope = JsonSerializer.Deserialize<AgentResponseEnvelope>(responseBytes);
            if (envelope is null)
            {
                return McpAgentResult.Failure("invalid_agent_response", "分身代理返回了空响应。");
            }

            if (!envelope.Ok)
            {
                return McpAgentResult.Failure(
                    envelope.Error?.Code ?? "agent_error",
                    envelope.Error?.Message ?? "分身代理执行失败。");
            }

            if (envelope.Result.ValueKind != JsonValueKind.Object)
            {
                // ok:true 但没有 result（或 result 不是对象）不是有效成功帧。
                // 不能补一个 {} 让上层误以为操作成功。
                return McpAgentResult.Failure(
                    "invalid_agent_response",
                    "分身代理返回了缺少 result 对象的成功响应。");
            }

            return McpAgentResult.Success(envelope.Result.Clone());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested
                                                  && !requestDeadline.IsCancellationRequested)
        {
            return McpAgentResult.Failure(
                "agent_timeout",
                "连接分身代理超时。请确认分身已登录，且代理正在运行。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (!requestWriteStarted)
            {
                return McpAgentResult.Failure(
                    "agent_timeout",
                    "分身代理执行超时，请求尚未发送。");
            }

            var cancelSent = await TryCancelRemoteAsync(pipeName, requestId).ConfigureAwait(false);
            return McpAgentResult.Failure(
                "agent_timeout",
                cancelSent
                    ? "分身代理执行超时，已发送取消通知。"
                    : "分身代理执行超时，未能发送取消通知。");
        }
        catch (OperationCanceledException)
        {
            // 宿主取消/超时时尽力通知代理停止当前操作；请求尚未开始写入时
            // 代理端没有可取消的请求，也不额外等待取消连接。
            if (requestWriteStarted)
            {
                await TryCancelRemoteAsync(pipeName, requestId).ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception exception) when (exception is IOException
                                              or TimeoutException
                                              or UnauthorizedAccessException
                                              or JsonException)
        {
            AppLog.Warn("MCP 控制通道调用失败。", exception);
            return McpAgentResult.Failure(
                "agent_unavailable",
                "无法连接分身代理。请确认分身已登录并保持运行。");
        }
    }

    private static int DeadlineMillisecondsFor(string operation)
    {
        switch (operation)
        {
            case "desktop_keyboard_key":
            case "desktop_keyboard_hotkey":
            case "desktop_keyboard_type":
            case "desktop_mouse_click":
            case "desktop_mouse_button":
            case "desktop_mouse_scroll":
            case "desktop_window_focus":
            case "desktop_window_close":
            case "desktop_clipboard_read":
            case "desktop_clipboard_write":
                return 25000;
            case "desktop_mouse_drag":
            case "desktop_mouse_move":
            case "desktop_process_launch":
            case "desktop_process_kill":
            case "desktop_process_kill_tree":
                return 20000;
            case "desktop_uia_tree":
            case "desktop_uia_focused":
            case "desktop_uia_find":
            case "desktop_uia_get":
            case "desktop_uia_invoke":
            case "desktop_uia_set_value":
            case "desktop_uia_get_text":
            case "desktop_uia_state":
            case "desktop_get_focus_state":
                return 15000;
            default:
                return 120000;
        }
    }

    private static async Task<bool> TryCancelRemoteAsync(string pipeName, string requestId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            // 取消请求走独立监听管道，不受主控制管道的 16 个普通请求
            // 连接/执行名额影响；认证仍使用原控制管道名作为 HMAC 密钥。
            using var pipe = new NamedPipeClientStream(
                ".",
                pipeName + CancelPipeSuffix,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            await AuthenticateAsync(pipe, pipeName, timeout.Token).ConfigureAwait(false);
            var request = new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString("N"),
                ["op"] = "desktop_cancel_request",
                ["args"] = new JsonObject { ["id"] = requestId },
                ["deadlineMs"] = 2000
            };
            var payload = JsonSerializer.SerializeToUtf8Bytes(request);
            var frame = new byte[4 + payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
            payload.CopyTo(frame.AsSpan(4));
            await pipe.WriteAsync(frame, timeout.Token).ConfigureAwait(false);
            await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            // 取消通知是 best-effort，不覆盖原始取消异常。
            return false;
        }
    }

    private static async Task AuthenticateAsync(
        Stream pipe,
        string pipeName,
        CancellationToken cancellationToken)
    {
        var lengthBuffer = new byte[4];
        await ReadExactAsync(pipe, lengthBuffer, cancellationToken).ConfigureAwait(false);
        var challengeLength = BinaryPrimitives.ReadInt32LittleEndian(lengthBuffer);
        if (challengeLength != ChallengeBytes)
        {
            throw new IOException("分身代理返回了无效的认证挑战。");
        }

        var challenge = new byte[ChallengeBytes];
        await ReadExactAsync(pipe, challenge, cancellationToken).ConfigureAwait(false);

        byte[] response;
        using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(pipeName)))
        {
            response = hmac.ComputeHash(challenge);
        }

        var frame = new byte[4 + response.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, response.Length);
        response.CopyTo(frame.AsSpan(4));
        await pipe.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ReadExactAsync(
        Stream stream,
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("分身代理在响应结束前关闭了管道。");
            }

            offset += read;
        }
    }

    private sealed class AgentResponseEnvelope
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("result")]
        public JsonElement Result { get; set; }

        [JsonPropertyName("error")]
        public AgentError? Error { get; set; }
    }

    private sealed class AgentError
    {
        [JsonPropertyName("code")]
        public string? Code { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }
    }
}
