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
    private async Task<McpAgentResult> ExecuteAgentAsync(
        string pipeName,
        string operation,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(arguments.ToJsonString());
        return await _agentBridge.ExecuteAsync(
                pipeName,
                operation,
                document.RootElement.Clone(),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private sealed class ActFocusState
    {
        public long ForegroundWindowId { get; init; }

        public long? ElementId { get; init; }

        public string? Name { get; init; }

        public string? Value { get; init; }
    }

    private sealed class ActFocusRead
    {
        public ActFocusState? State { get; init; }

        public string? Warning { get; init; }
    }

    private sealed class FocusGuardResult
    {
        public ActFocusState? State { get; init; }

        public string? Error { get; init; }

        public string? Warning { get; init; }
    }

    private static bool IsKeyboardStep(string action, JsonObject step) =>
        action is "key" or "hotkey"
        || (string.Equals(action, "type", StringComparison.Ordinal)
            && step["elementId"] is null);

    private async Task<ActFocusRead> TryReadActFocusAsync(
        string pipeName,
        CancellationToken cancellationToken)
    {
        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_get_focus_state",
                new JsonObject(),
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok)
        {
            return new ActFocusRead
            {
                Warning = DescribeAgentError("desktop_get_focus_state", result)
            };
        }

        var node = JsonNode.Parse(result.Result.GetRawText()) as JsonObject;
        var info = node?["info"] as JsonObject;
        var focus = node?["focus"] as JsonObject;
        JsonObject? element = null;
        if (focus?["found"] is JsonValue foundValue
            && foundValue.TryGetValue<bool>(out var found)
            && found
            && focus["element"] is JsonObject focusedElement)
        {
            element = focusedElement;
        }

        return new ActFocusRead
        {
            State = new ActFocusState
            {
                ForegroundWindowId = info is null
                    ? 0
                    : ReadInteger(info["foregroundWindowId"]) ?? 0,
                ElementId = element is null
                    ? null
                    : ReadInteger(element["elementId"]),
                Name = element is null
                    ? null
                    : ReadNullableString(element["name"]),
                Value = element is null
                    ? null
                    : ReadNullableString(element["value"])
            }
        };
    }

    private async Task<FocusGuardResult> EnsureKeyboardTargetAsync(
        string pipeName,
        long windowId,
        bool ensureForeground,
        CancellationToken cancellationToken)
    {
        var read = await TryReadActFocusAsync(pipeName, cancellationToken)
            .ConfigureAwait(false);
        if (read.State is null)
        {
            if (!ensureForeground)
            {
                return new FocusGuardResult
                {
                    Warning = read.Warning,
                    Error = $"focus_lost: 无法确认目标窗口 {windowId} 在前台，且 ensureForeground=false。"
                };
            }

            // 读不到焦点时重新激活目标窗口，并且必须确认它确实到了前台。
            var activate = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_window_focus",
                    new JsonObject { ["windowId"] = windowId },
                    cancellationToken)
                .ConfigureAwait(false);
            if (!activate.Ok)
            {
                return new FocusGuardResult
                {
                    Error = DescribeAgentError("desktop_window_focus", activate)
                };
            }

            var confirm = await TryReadActFocusAsync(pipeName, cancellationToken)
                .ConfigureAwait(false);
            if (confirm.State is null || confirm.State.ForegroundWindowId != windowId)
            {
                return new FocusGuardResult
                {
                    State = confirm.State,
                    Error = $"focus_lost: 已尝试激活窗口 {windowId}，但无法确认它在前台。"
                };
            }

            return new FocusGuardResult
            {
                State = confirm.State,
                Warning = read.Warning ?? "无法读取焦点状态，已重新激活并确认目标窗口。"
            };
        }

        if (read.State.ForegroundWindowId == windowId)
        {
            return new FocusGuardResult { State = read.State };
        }

        if (!ensureForeground)
        {
            return new FocusGuardResult
            {
                State = read.State,
                Error = $"focus_lost: 目标窗口 {windowId} 不是前台窗口，且 ensureForeground=false。"
            };
        }

        var focus = await ExecuteAgentAsync(
                pipeName,
                "desktop_window_focus",
                new JsonObject { ["windowId"] = windowId },
                cancellationToken)
            .ConfigureAwait(false);
        if (!focus.Ok)
        {
            return new FocusGuardResult
            {
                State = read.State,
                Error = DescribeAgentError("desktop_window_focus", focus)
            };
        }

        var verify = await TryReadActFocusAsync(pipeName, cancellationToken)
            .ConfigureAwait(false);
        if (verify.State is null || verify.State.ForegroundWindowId != windowId)
        {
            return new FocusGuardResult
            {
                State = verify.State ?? read.State,
                Error = $"focus_lost: 已尝试激活窗口 {windowId}，但它仍不是前台窗口。"
            };
        }

        return new FocusGuardResult { State = verify.State };
    }

    private async Task<string> VerifyClickEffectAsync(
        string pipeName,
        ActFocusState? before,
        CancellationToken cancellationToken)
    {
        if (before is null)
        {
            return "unverifiable";
        }

        var after = await TryReadActFocusAsync(pipeName, cancellationToken)
            .ConfigureAwait(false);
        if (after.State is null)
        {
            return "unverifiable";
        }

        if (after.State.ForegroundWindowId != before.ForegroundWindowId
            || after.State.ElementId != before.ElementId)
        {
            return "confirmed";
        }

        return "unverifiable";
    }

    private async Task<string> VerifyTypeElementAsync(
        string pipeName,
        long elementId,
        string expectedText,
        string? beforeText,
        bool requireChange,
        CancellationToken cancellationToken)
    {
        return await WaitForElementTextAsync(
                pipeName,
                elementId,
                expectedText,
                beforeText,
                requireChange,
                cancellationToken)
            .ConfigureAwait(false)
            ? "confirmed"
            : "unverifiable";
    }

    private async Task<bool> WaitForElementTextAsync(
        string pipeName,
        long elementId,
        string expectedText,
        string? beforeText,
        bool requireChange,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var afterText = await TryReadElementTextAsync(
                    pipeName,
                    elementId,
                    200000,
                    cancellationToken)
                .ConfigureAwait(false);
            // 前台输入要求观察到变化；没有输入前基线时无法证明本次输入生效。
            if (afterText is not null
                && ContainsExpectedText(afterText, expectedText)
                && (!requireChange
                    || (beforeText is not null
                        && !string.Equals(afterText, beforeText, StringComparison.Ordinal))))
            {
                return true;
            }

            if (attempt < 5)
            {
                await Task.Delay(80, cancellationToken).ConfigureAwait(false);
            }
        }

        return false;
    }

    private async Task<string> VerifyTypingEffectAsync(
        string pipeName,
        ActFocusState? before,
        string? beforeText,
        string? expectedText,
        CancellationToken cancellationToken)
    {
        if (before is null)
        {
            return "unverifiable";
        }

        if (expectedText is not null)
        {
            if (string.IsNullOrEmpty(expectedText))
            {
                return "unverifiable";
            }

            if (before.ElementId is { } elementId)
            {
                return await WaitForElementTextAsync(
                        pipeName,
                        elementId,
                        expectedText,
                        beforeText,
                        requireChange: true,
                        cancellationToken)
                    .ConfigureAwait(false)
                    ? "confirmed"
                    : "unverifiable";
            }

            return "unverifiable";
        }

        var after = await TryReadActFocusAsync(pipeName, cancellationToken)
            .ConfigureAwait(false);
        if (after.State is null)
        {
            return "unverifiable";
        }

        // 只有焦点仍在同一窗口、同一元素上，文本变化才能归因于本次输入；
        // 焦点切到其他输入框时值不同并不代表本次按键生效。
        var sameTarget = after.State.ForegroundWindowId == before.ForegroundWindowId
                         && after.State.ElementId is not null
                         && after.State.ElementId == before.ElementId;
        if (!sameTarget)
        {
            return "unverifiable";
        }

        if (before.Value is not null && after.State.Value is not null)
        {
            return string.Equals(before.Value, after.State.Value, StringComparison.Ordinal)
                ? "unverifiable"
                : "confirmed";
        }

        return "unverifiable";
    }

    private static bool ContainsExpectedText(string actual, string expected)
    {
        if (string.IsNullOrEmpty(expected))
        {
            return true;
        }

        return NormalizeNewlines(actual)
            .IndexOf(NormalizeNewlines(expected), StringComparison.Ordinal) >= 0;
    }

    private static string NormalizeNewlines(string value) =>
        value.Replace("\r\n", "\n");

    private async Task SettleAsync(
        string pipeName,
        int settleMs,
        CancellationToken cancellationToken)
    {
        if (settleMs <= 0)
        {
            return;
        }

        var deadline = Environment.TickCount64 + settleMs;
        string? lastSignature = null;
        var stableSamples = 0;
        while (Environment.TickCount64 < deadline)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                break;
            }

            ActFocusRead read;
            try
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readCts.CancelAfter((int)Math.Min(remaining, int.MaxValue));
                read = await TryReadActFocusAsync(pipeName, readCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // settle 预算耗尽，按稳定等待结束处理。
                break;
            }

            if (read.State is null)
            {
                // 读取失败不能算作稳定样本。
                stableSamples = 0;
                lastSignature = null;
            }
            else
            {
                var signature =
                    $"{read.State.ForegroundWindowId}|{read.State.ElementId}|{read.State.Name}|{read.State.Value}";
                if (string.Equals(signature, lastSignature, StringComparison.Ordinal))
                {
                    stableSamples++;
                    if (stableSamples >= 1)
                    {
                        return;
                    }
                }
                else
                {
                    stableSamples = 0;
                    lastSignature = signature;
                }
            }

            var delay = deadline - Environment.TickCount64;
            if (delay <= 0)
            {
                break;
            }

            await Task.Delay((int)Math.Min(100, delay), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<string?> TryReadElementTextAsync(
        string pipeName,
        long elementId,
        int maxLength,
        CancellationToken cancellationToken)
    {
        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_uia_get_text",
                new JsonObject
                {
                    ["elementId"] = elementId,
                    ["maxLength"] = maxLength
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok)
        {
            return null;
        }

        return JsonNode.Parse(result.Result.GetRawText()) is JsonObject payload
            ? ReadNullableString(payload["text"])
            : null;
    }

}
