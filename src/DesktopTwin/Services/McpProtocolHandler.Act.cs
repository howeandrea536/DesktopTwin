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
    private async Task<JsonObject> ActAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return Result(id, ToolError("agent_unavailable", "分身控制通道尚未启动。"));
        }

        if (arguments["steps"] is not JsonArray steps || steps.Count == 0)
        {
            return Result(id, ToolError("invalid_arguments", "steps 必须包含至少一个动作。"));
        }

        var targetWindowId = ReadInteger(arguments["windowId"]);
        var snapshotId = ReadString(arguments["snapshotId"]);
        if (!string.IsNullOrWhiteSpace(snapshotId))
        {
            if (!TryGetSnapshot(snapshotId!, out var snapshot) || snapshot is null)
            {
                return Result(id, ToolError(
                    "snapshot_expired",
                    "snapshotId 不在缓存中或已过期，请重新调用 desktop_observe。"));
            }

            if (!targetWindowId.HasValue)
            {
                targetWindowId = snapshot.WindowId;
            }
        }

        var delivery = ReadString(arguments["delivery"])?.ToLowerInvariant() ?? "auto";
        if (delivery is not ("auto" or "background" or "foreground"))
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "delivery 必须是 auto、background 或 foreground。"));
        }

        var evidenceMode = ReadString(arguments["evidence"])?.ToLowerInvariant() ?? "auto";
        if (evidenceMode is not ("none" or "auto" or "full"))
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "evidence 必须是 none、auto 或 full。"));
        }

        FrameState? frame = null;
        var frameId = ReadString(arguments["frameId"]);
        if (!string.IsNullOrWhiteSpace(frameId))
        {
            if (!TryGetFrame(frameId!, out frame) || frame is null)
            {
                return Result(id, ToolError(
                    "frame_expired",
                    "frameId 不在缓存中或已过期，请重新调用 desktop_observe 或 desktop_screenshot。"));
            }

            if (targetWindowId.HasValue
                && frame.WindowId.HasValue
                && targetWindowId.Value != frame.WindowId.Value)
            {
                return Result(id, ToolError(
                    "frame_window_mismatch",
                    $"frameId 属于窗口 {frame.WindowId.Value}，与 windowId={targetWindowId.Value} 不一致。"));
            }

            if (!targetWindowId.HasValue && frame.WindowId is > 0)
            {
                targetWindowId = frame.WindowId;
            }

            var frameError = await ValidateFrameAsync(pipeName, frame, cancellationToken)
                .ConfigureAwait(false);
            if (frameError is not null)
            {
                return Result(id, frameError);
            }
        }

        var hasBackgroundStep = steps
            .OfType<JsonObject>()
            .Any(step => string.Equals(
                ReadString(step["delivery"]),
                "background",
                StringComparison.OrdinalIgnoreCase));
        var focusFirst = arguments["focusFirst"] is null
                             ? !string.Equals(delivery, "background", StringComparison.Ordinal)
                               && !hasBackgroundStep
                             : ReadBoolean(arguments["focusFirst"]);
        var ensureVisible = arguments["ensureVisible"] is not null
                            && ReadBoolean(arguments["ensureVisible"]);
        var ensureForeground = arguments["ensureForeground"] is null
                               || ReadBoolean(arguments["ensureForeground"]);

        var verifyMode = ReadString(arguments["verify"])?.ToLowerInvariant() ?? "auto";
        if (verifyMode is not ("none" or "auto" or "strict"))
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "verify 必须是 none、auto 或 strict。"));
        }

        var settleMs = (int)(ReadInteger(arguments["settleMs"]) ?? 0);
        if (settleMs is < 0 or > 5000)
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "settleMs 必须在 0–5000 之间。"));
        }

        var stepResults = new JsonArray();

        var detectWindows = arguments["detectWindows"] is null
                            || ReadBoolean(arguments["detectWindows"]);
        HashSet<long>? knownWindows = null;
        long? targetProcessId = null;
        if (detectWindows
            && evidenceMode != "none"
            && targetWindowId is > 0
            && HasWindowAction(steps))
        {
            var baseline = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_window_list",
                    new JsonObject { ["includeHidden"] = false },
                    cancellationToken)
                .ConfigureAwait(false);
            if (baseline.Ok
                && JsonNode.Parse(baseline.Result.GetRawText()) is JsonObject baselinePayload
                && baselinePayload["windows"] is JsonArray baselineWindows)
            {
                knownWindows = new HashSet<long>();
                foreach (var node in baselineWindows)
                {
                    if (node is not JsonObject window
                        || ReadInteger(window["windowId"]) is not { } windowId)
                    {
                        continue;
                    }

                    knownWindows.Add(windowId);
                    if (windowId == targetWindowId.Value
                        && ReadInteger(window["processId"]) is { } processId)
                    {
                        targetProcessId = processId;
                    }
                }
            }
        }

        JsonObject? evidenceScreen = null;

        if (targetWindowId is > 0 && focusFirst)
        {
            var focusArguments = new JsonObject
            {
                ["windowId"] = targetWindowId.Value
            };
            if (ensureVisible)
            {
                focusArguments["ensureVisible"] = true;
            }

            var focus = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_window_focus",
                    focusArguments,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!focus.Ok)
            {
                return Result(id, BuildCompositeResult(
                    new JsonObject
                    {
                        ["steps"] = stepResults,
                        ["failedStep"] = "focus"
                    },
                    null,
                    null,
                    0,
                    0,
                    isError: true,
                    errorText: DescribeAgentError("desktop_window_focus", focus)));
            }
        }

        for (var index = 0; index < steps.Count; index++)
        {
            if (steps[index] is not JsonObject step)
            {
                return Result(id, ToolError("invalid_arguments", $"第 {index} 个动作必须是对象。"));
            }

            var action = ReadString(step["action"]);
            if (string.IsNullOrWhiteSpace(action))
            {
                return Result(id, ToolError("invalid_arguments", $"第 {index} 个动作缺少 action。"));
            }

            if (string.Equals(action, "wait", StringComparison.Ordinal))
            {
                var milliseconds = (int)(ReadInteger(step["milliseconds"]) ?? 0);
                if (milliseconds is < 0 or > 10000)
                {
                    return Result(id, ActValidationFailure(
                        stepResults,
                        index,
                        "invalid_arguments",
                        $"第 {index} 个动作：wait.milliseconds 必须在 0–10000 之间。"));
                }

                if (milliseconds > 0)
                {
                    await Task.Delay(milliseconds, cancellationToken).ConfigureAwait(false);
                }

                stepResults.Add(new JsonObject
                {
                    ["index"] = index,
                    ["action"] = action,
                    ["ok"] = true,
                    ["effect"] = "completed",
                    ["milliseconds"] = milliseconds
                });
                continue;
            }

            var stepDelivery = ReadString(step["delivery"])?.ToLowerInvariant() ?? delivery;
            if (stepDelivery is not ("auto" or "background" or "foreground"))
            {
                return Result(id, ToolError(
                    "invalid_arguments",
                    $"第 {index} 个动作：delivery 必须是 auto、background 或 foreground。"));
            }

            var stepEvidence = ReadString(step["evidence"])?.ToLowerInvariant() ?? evidenceMode;
            if (stepEvidence is not ("none" or "auto" or "full"))
            {
                return Result(id, ToolError(
                    "invalid_arguments",
                    $"第 {index} 个动作：evidence 必须是 none、auto 或 full。"));
            }

            if (frame is not null)
            {
                var coordinateError = ValidateFrameCoordinates(frame, action, step);
                if (coordinateError is not null)
                {
                    stepResults.Add(new JsonObject
                    {
                        ["index"] = index,
                        ["action"] = action,
                        ["ok"] = false,
                        ["effect"] = "failed",
                        ["error"] = coordinateError
                    });
                    return Result(id, BuildCompositeResult(
                        new JsonObject
                        {
                            ["steps"] = stepResults,
                            ["failedStep"] = index,
                            ["errorCode"] = "coordinate_outside_frame"
                        },
                        null,
                        null,
                        0,
                        0,
                        isError: true,
                        errorText: coordinateError));
                }
            }

            var inline = await ResolveInlineElementAsync(
                    pipeName,
                    step,
                    action,
                    targetWindowId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (inline.ErrorCode is not null)
            {
                stepResults.Add(new JsonObject
                {
                    ["index"] = index,
                    ["action"] = action,
                    ["ok"] = false,
                    ["effect"] = "failed",
                    ["error"] = inline.ErrorMessage,
                    ["candidates"] = inline.Candidates?.DeepClone()
                });
                return Result(id, BuildCompositeResult(
                    new JsonObject
                    {
                        ["steps"] = stepResults,
                        ["failedStep"] = index,
                        ["errorCode"] = inline.ErrorCode,
                        ["candidates"] = inline.Candidates?.DeepClone()
                    },
                    null,
                    null,
                    0,
                    0,
                    isError: true,
                    errorText: inline.ErrorMessage));
            }

            if (inline.Step is not null)
            {
                step = inline.Step;
            }

            var (operation, stepArguments, error) = BuildActStep(action, step, targetWindowId);
            if (error is not null)
            {
                return Result(id, ActValidationFailure(
                    stepResults,
                    index,
                    "invalid_arguments",
                    $"第 {index} 个动作：{error}"));
            }

            if (string.Equals(stepDelivery, "background", StringComparison.Ordinal))
            {
                if (string.Equals(action, "type", StringComparison.Ordinal)
                    && step["elementId"] is null)
                {
                    return Result(id, ActValidationFailure(
                        stepResults,
                        index,
                        "invalid_arguments",
                        $"第 {index} 个动作：background 文本输入需要 elementId。"));
                }

                if (action is "key" or "hotkey")
                {
                    return Result(id, ActValidationFailure(
                        stepResults,
                        index,
                        "background_not_supported",
                        $"第 {index} 个动作：键和热键暂不支持 background，请使用 UIA 或前台输入。"));
                }

                if (string.Equals(action, "focus", StringComparison.Ordinal))
                {
                    return Result(id, ActValidationFailure(
                        stepResults,
                        index,
                        "background_not_supported",
                        $"第 {index} 个动作：focus 需要前台激活，不支持 background。"));
                }

                if (action is "drag" or "move" or "scroll" or "mouse_button")
                {
                    // 这些动作没有后台实现，代理会退化成全局鼠标输入。
                    return Result(id, ActValidationFailure(
                        stepResults,
                        index,
                        "background_not_supported",
                        $"第 {index} 个动作：{action} 暂不支持 background。"));
                }

                if (string.Equals(action, "click", StringComparison.Ordinal)
                    && step["elementId"] is null
                    && targetWindowId is null
                    && step["windowId"] is null)
                {
                    return Result(id, ActValidationFailure(
                        stepResults,
                        index,
                        "invalid_arguments",
                        $"第 {index} 个动作：background 点击需要 elementId 或 windowId。"));
                }
            }

            if (stepArguments is not null && stepDelivery != "auto")
            {
                stepArguments["delivery"] = stepDelivery;
            }

            if (stepArguments is not null
                && string.Equals(action, "click", StringComparison.Ordinal)
                && string.Equals(stepDelivery, "background", StringComparison.Ordinal)
                && step["elementId"] is null
                && stepArguments["windowId"] is null)
            {
                // 代理的后台坐标点击必须带 windowId，否则会直接拒绝；此时 x/y 按
                // 该窗口的客户区坐标解释。
                var clickWindowId = ReadInteger(step["windowId"]) ?? targetWindowId;
                if (clickWindowId is > 0)
                {
                    if (frame?.WindowId is > 0
                        && frame.WindowId.Value != clickWindowId.Value)
                    {
                        return Result(id, ActValidationFailure(
                            stepResults,
                            index,
                            "frame_window_mismatch",
                            $"第 {index} 个动作：后台点击窗口 {clickWindowId.Value} 与帧窗口 {frame.WindowId.Value} 不一致。"));
                    }

                    stepArguments["windowId"] = clickWindowId.Value;
                }
            }

            var keyboardStep = IsKeyboardStep(action, step);
            ActFocusState? beforeFocus = null;
            string? verifyWarning = null;
            string? beforeText = null;

            if (keyboardStep
                && targetWindowId is > 0
                && !string.Equals(stepDelivery, "background", StringComparison.Ordinal))
            {
                var guard = await EnsureKeyboardTargetAsync(
                        pipeName,
                        targetWindowId.Value,
                        ensureForeground,
                        cancellationToken)
                    .ConfigureAwait(false);
                beforeFocus = guard.State;
                verifyWarning = guard.Warning;
                if (guard.Error is not null)
                {
                    stepResults.Add(new JsonObject
                    {
                        ["index"] = index,
                        ["action"] = action,
                        ["ok"] = false,
                        ["effect"] = "failed",
                        ["error"] = guard.Error
                    });
                    return Result(id, BuildCompositeResult(
                        new JsonObject
                        {
                            ["steps"] = stepResults,
                            ["failedStep"] = index,
                            ["errorCode"] = "focus_lost"
                        },
                        null,
                        null,
                        0,
                        0,
                        isError: true,
                        errorText: guard.Error));
                }
            }
            else if (!string.Equals(verifyMode, "none", StringComparison.Ordinal)
                     && !string.Equals(stepDelivery, "background", StringComparison.Ordinal)
                     && string.Equals(action, "click", StringComparison.Ordinal))
            {
                var read = await TryReadActFocusAsync(pipeName, cancellationToken)
                    .ConfigureAwait(false);
                beforeFocus = read.State;
                verifyWarning = read.Warning;
            }

            var typeElementId = string.Equals(action, "type", StringComparison.Ordinal)
                ? ReadInteger(step["elementId"])
                : null;
            if (verifyMode != "none" && typeElementId is { } targetElementId)
            {
                beforeText = await TryReadElementTextAsync(
                        pipeName,
                        targetElementId,
                        100000,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (verifyMode != "none"
                     && string.Equals(action, "type", StringComparison.Ordinal)
                     && beforeFocus?.ElementId is { } focusedElementId)
            {
                beforeText = await TryReadElementTextAsync(
                        pipeName,
                        focusedElementId,
                        100000,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            JsonObject? evidenceBeforeState = null;
            JsonObject? evidenceVisualBefore = null;
            (int Left, int Top, int Width, int Height)? evidenceRect = null;
            var wantsEvidence = stepEvidence != "none"
                && !string.Equals(stepDelivery, "background", StringComparison.Ordinal)
                && (stepEvidence == "full"
                    || (stepEvidence == "auto"
                        && !string.Equals(verifyMode, "none", StringComparison.Ordinal)
                        && (action is "click" or "invoke")));
            if (wantsEvidence)
            {
                var evidenceElementId = ReadInteger(step["elementId"]);
                if (evidenceElementId is { } elementIdValue)
                {
                    evidenceBeforeState = await ReadElementStateAsync(
                            pipeName,
                            elementIdValue,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (stepEvidence == "full"
                        || !HasComparableState(evidenceBeforeState))
                    {
                        evidenceRect = GetElementCropRect(evidenceBeforeState);
                    }
                }
                else if (action is "click" or "scroll")
                {
                    evidenceRect = GetPointCropRect(step);
                }

                if (evidenceRect is not null && frame is null && evidenceScreen is null)
                {
                    var infoResult = await ExecuteAgentAsync(
                            pipeName,
                            "desktop_get_info",
                            new JsonObject(),
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (infoResult.Ok)
                    {
                        evidenceScreen = JsonNode.Parse(infoResult.Result.GetRawText())
                            as JsonObject;
                    }
                }

                if (evidenceRect is { } rect)
                {
                    evidenceVisualBefore = await CaptureVisualSampleAsync(
                            pipeName,
                            rect.Left,
                            rect.Top,
                            rect.Width,
                            rect.Height,
                            cancellationToken,
                            frame,
                            evidenceScreen)
                        .ConfigureAwait(false);
                }
            }

            var result = await ExecuteAgentAsync(
                    pipeName,
                    operation!,
                    stepArguments!,
                    cancellationToken)
                .ConfigureAwait(false);

            var entry = new JsonObject
            {
                ["index"] = index,
                ["action"] = action,
                ["operation"] = operation,
                ["delivery"] = stepDelivery,
                ["ok"] = result.Ok
            };
            if (inline.ResolvedElement is not null)
            {
                entry["resolvedElement"] = inline.ResolvedElement.DeepClone();
            }
            if (result.Ok)
            {
                entry["result"] = JsonNode.Parse(result.Result.GetRawText());
                if (entry["result"] is JsonObject stepResult
                    && ReadNullableString(stepResult["warning"]) is { } stepWarning)
                {
                    entry["warning"] = stepWarning;
                }
                entry["effect"] = "dispatched";
                if (verifyWarning is not null)
                {
                    entry["verifyWarning"] = verifyWarning;
                }

                if (verifyMode != "none")
                {
                    if (settleMs > 0)
                    {
                        await SettleAsync(pipeName, settleMs, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (string.Equals(action, "set_value", StringComparison.Ordinal))
                    {
                        entry["effect"] = await VerifySetValueAsync(
                                pipeName,
                                step,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else if (string.Equals(action, "type", StringComparison.Ordinal)
                             && typeElementId is { } typeElement)
                    {
                        entry["effect"] = await VerifyTypeElementAsync(
                                pipeName,
                                typeElement,
                                ReadNullableString(step["text"]) ?? string.Empty,
                                beforeText,
                                requireChange: !string.Equals(
                                    stepDelivery,
                                    "background",
                                    StringComparison.Ordinal),
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else if (string.Equals(action, "click", StringComparison.Ordinal)
                             && !string.Equals(stepDelivery, "background", StringComparison.Ordinal))
                    {
                        entry["effect"] = await VerifyClickEffectAsync(
                                pipeName,
                                beforeFocus,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else if (keyboardStep)
                    {
                        entry["effect"] = await VerifyTypingEffectAsync(
                                pipeName,
                                beforeFocus,
                                beforeText,
                                string.Equals(action, "type", StringComparison.Ordinal)
                                    ? ReadNullableString(step["text"])
                                    : null,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                JsonObject? evidence = null;
                if (wantsEvidence)
                {
                    JsonObject? evidenceAfterState = null;
                    if (ReadInteger(step["elementId"]) is { } afterElementId)
                    {
                        evidenceAfterState = await ReadElementStateAsync(
                                pipeName,
                                afterElementId,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    JsonObject? evidenceVisualAfter = null;
                    if (evidenceRect is { } afterRect)
                    {
                        evidenceVisualAfter = await CaptureVisualSampleAsync(
                                pipeName,
                                afterRect.Left,
                                afterRect.Top,
                                afterRect.Width,
                                afterRect.Height,
                                cancellationToken,
                                frame,
                                evidenceScreen)
                            .ConfigureAwait(false);
                    }

                    evidence = new JsonObject();
                    if (evidenceBeforeState is not null || evidenceAfterState is not null)
                    {
                        evidence["element"] = BuildElementEvidence(
                            evidenceBeforeState,
                            evidenceAfterState);
                    }

                    if (evidenceRect is { } rectInfo)
                    {
                        var visual = CompareVisualSamples(
                            evidenceVisualBefore,
                            evidenceVisualAfter);
                        if (visual is null)
                        {
                            visual = new JsonObject
                            {
                                ["available"] = false,
                                ["reason"] = "screenshot_unavailable"
                            };
                        }
                        else
                        {
                            visual["rect"] = new JsonObject
                            {
                                ["left"] = rectInfo.Left,
                                ["top"] = rectInfo.Top,
                                ["width"] = rectInfo.Width,
                                ["height"] = rectInfo.Height
                            };
                            visual["beforeHash"] = evidenceVisualBefore?["hash"]?.DeepClone();
                            visual["afterHash"] = evidenceVisualAfter?["hash"]?.DeepClone();
                        }

                        evidence["visual"] = visual;
                    }

                    entry["evidence"] = evidence;

                    var effectText = ReadNullableString(entry["effect"]) ?? "dispatched";
                    var elementEvidence = evidence["element"] as JsonObject;
                    var visualEvidence = evidence["visual"] as JsonObject;
                    var elementVerified = elementEvidence?["verified"] is JsonValue elementVerifiedValue
                                          && elementVerifiedValue.TryGetValue<bool>(out var elementVerifiedFlag)
                                          && elementVerifiedFlag;
                    var visualVerified = visualEvidence?["changed"] is JsonValue visualChangedValue
                                         && visualChangedValue.TryGetValue<bool>(out var visualChangedFlag)
                                         && visualChangedFlag;
                    var elementAvailable = elementEvidence?["available"] is JsonValue elementAvailableValue
                                           && elementAvailableValue.TryGetValue<bool>(out var elementAvailableFlag)
                                           && elementAvailableFlag;
                    var visualAvailable = visualEvidence?["available"] is JsonValue visualAvailableValue
                                          && visualAvailableValue.TryGetValue<bool>(out var visualAvailableFlag)
                                          && visualAvailableFlag;
                    if ((elementVerified || visualVerified)
                        && effectText is "dispatched" or "unverified" or "unknown")
                    {
                        entry["effect"] = "verified";
                    }
                    else if (!elementVerified
                             && !visualVerified
                             && (elementAvailable || visualAvailable)
                             && effectText is "dispatched" or "unverified")
                    {
                        entry["effect"] = "unknown";
                        entry["unknownReason"] =
                            "动作已发送，但目标状态和局部画面都没有变化；结果可能发生在采样范围之外。";
                    }
                }

                if (verifyMode == "strict"
                    && ReadNullableString(entry["effect"]) is "unverified" or "unknown")
                {
                    var unknown = string.Equals(
                        ReadNullableString(entry["effect"]),
                        "unknown",
                        StringComparison.Ordinal);
                    stepResults.Add(entry);
                    return Result(id, BuildCompositeResult(
                        new JsonObject
                        {
                            ["steps"] = stepResults,
                            ["failedStep"] = index,
                            ["errorCode"] = unknown ? "step_unknown" : "step_unverified"
                        },
                        null,
                        null,
                        0,
                        0,
                        isError: true,
                        errorText: unknown
                            ? $"step_unknown: 第 {index} 个动作结果不确定。"
                            : $"step_unverified: 第 {index} 个动作未能验证为生效。"));
                }

                if (knownWindows is not null
                    && targetProcessId is > 0
                    && action is "click" or "invoke")
                {
                    var candidates = await CollectNewWindowCandidatesAsync(
                            pipeName,
                            targetWindowId,
                            targetProcessId.Value,
                            knownWindows,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (candidates.Count > 0)
                    {
                        entry["newWindowCandidates"] = candidates;
                    }
                }

                stepResults.Add(entry);
                continue;
            }

            entry["error"] = DescribeAgentError(operation!, result);
            stepResults.Add(entry);
            return Result(id, BuildCompositeResult(
                new JsonObject
                {
                    ["steps"] = stepResults,
                    ["failedStep"] = index
                },
                null,
                null,
                0,
                0,
                isError: true,
                errorText: null));
        }

        var payload = new JsonObject { ["steps"] = stepResults };
        string? screenshotData = null;
        var screenshotWidth = 0;
        var screenshotHeight = 0;
        string? screenshotMimeType = null;

        if (arguments["screenshotAfter"] is not null && ReadBoolean(arguments["screenshotAfter"]))
        {
            var screenshotArguments = new JsonObject();
            foreach (var key in new[]
                     {
                         "left", "top", "width", "height", "format", "quality",
                         "maxWidth", "maxHeight", "maxBytes", "includeCursor", "zoom", "grid", "transport", "scale"
                     })
            {
                CopyIfPresent(arguments, screenshotArguments, key);
            }

            var screenshot = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_screenshot",
                    screenshotArguments,
                    cancellationToken)
                .ConfigureAwait(false);
            if (screenshot.Ok)
            {
                var screenshotNode = JsonNode.Parse(screenshot.Result.GetRawText());
                if (screenshotNode is JsonObject screenshotObject)
                {
                    screenshotData = ReadNullableString(screenshotObject["data"]);
                    screenshotWidth = (int)(ReadInteger(screenshotObject["width"]) ?? 0);
                    screenshotHeight = (int)(ReadInteger(screenshotObject["height"]) ?? 0);
                    screenshotMimeType = ReadNullableString(screenshotObject["mimeType"]) ?? "image/png";
                    var shot = new JsonObject
                    {
                        ["width"] = screenshotWidth,
                        ["height"] = screenshotHeight,
                        ["mimeType"] = screenshotMimeType
                    };
                    foreach (var key in new[]
                             {
                                 "left", "top", "format", "quality", "screenWidth", "screenHeight",
                                 "scaleX", "scaleY", "downscaled", "cursor", "warning",
                                 "bytes", "maxBytes", "budgetMet", "budgetScaled"
                             })
                    {
                        if (screenshotObject[key] is { } value)
                        {
                            shot[key] = value.DeepClone();
                        }
                    }

                    payload["screenshot"] = shot;
                }
            }
            else
            {
                payload["warnings"] = new JsonArray
                {
                    DescribeAgentError("desktop_screenshot", screenshot)
                };
            }
        }

        return Result(id, BuildCompositeResult(
            payload,
            screenshotData,
            screenshotMimeType,
            screenshotWidth,
            screenshotHeight));
    }


    private async Task<string> VerifySetValueAsync(
        string pipeName,
        JsonObject step,
        CancellationToken cancellationToken)
    {
        if (ReadInteger(step["elementId"]) is not { } elementId
            || ReadNullableString(step["text"]) is not { } expected)
        {
            return "dispatched";
        }

        var verification = await ExecuteAgentAsync(
                pipeName,
                "desktop_uia_get_text",
                new JsonObject
                {
                    ["elementId"] = elementId,
                    ["maxLength"] = Math.Min(1_000_000, Math.Max(1, expected.Length + 1))
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (!verification.Ok)
        {
            return "unverified";
        }

        var verificationNode = JsonNode.Parse(verification.Result.GetRawText());
        var actual = verificationNode is JsonObject verificationObject
            ? ReadNullableString(verificationObject["text"])
            : null;
        return string.Equals(actual, expected, StringComparison.Ordinal)
            ? "verified"
            : "unverified";
    }

    /// <summary>
    /// 多步动作在运行中才发现的参数错误：返回已完成步骤，客户端才能判断
    /// 是否已经产生了点击/输入，避免重试时重复执行。
    /// </summary>
    private static JsonObject ActValidationFailure(
        JsonArray completedSteps,
        int failedIndex,
        string errorCode,
        string message)
    {
        return BuildCompositeResult(
            new JsonObject
            {
                ["steps"] = completedSteps,
                ["failedStep"] = failedIndex,
                ["errorCode"] = errorCode,
                ["message"] = message
            },
            null,
            null,
            0,
            0,
            isError: true,
            errorText: message);
    }

    private static (string? Operation, JsonObject? Arguments, string? Error) BuildActStep(
        string action,
        JsonObject step,
        long? targetWindowId)
    {
        switch (action)
        {
            case "move":
            {
                if (ReadInteger(step["x"]) is not { } moveX
                    || ReadInteger(step["y"]) is not { } moveY)
                {
                    return (null, null, "move 需要 x 和 y。");
                }

                var moveArguments = new JsonObject
                {
                    ["x"] = moveX,
                    ["y"] = moveY
                };
                CopyIfPresent(step, moveArguments, "durationMs");
                return ("desktop_mouse_move", moveArguments, null);
            }

            case "click":
            {
                if (ReadInteger(step["elementId"]) is { } elementId)
                {
                    return ("desktop_uia_invoke", new JsonObject
                    {
                        ["elementId"] = elementId,
                        ["action"] = "click"
                    }, null);
                }

                if (ReadInteger(step["x"]) is not { } x || ReadInteger(step["y"]) is not { } y)
                {
                    return (null, null, "click 需要 x、y 或 elementId。");
                }

                var arguments = new JsonObject { ["x"] = x, ["y"] = y };
                CopyIfPresent(step, arguments, "button");
                CopyIfPresent(step, arguments, "clicks");
                CopyIfPresent(step, arguments, "holdMs");
                return ("desktop_mouse_click", arguments, null);
            }

            case "type":
            {
                var text = ReadNullableString(step["text"]);
                if (text is null)
                {
                    return (null, null, "type 需要 text。");
                }

                var arguments = new JsonObject { ["text"] = text };
                CopyIfPresent(step, arguments, "mode");
                CopyIfPresent(step, arguments, "elementId");
                return ("desktop_keyboard_type", arguments, null);
            }

            case "key":
            {
                var key = ReadString(step["key"]);
                if (string.IsNullOrWhiteSpace(key))
                {
                    return (null, null, "key 需要 key。");
                }

                var arguments = new JsonObject { ["key"] = key };
                // act 步骤里叫 keyAction，代理只读 action；这里做一次映射，
                // 省略时保持代理默认的 press。
                if (ReadString(step["keyAction"]) is { } keyAction)
                {
                    arguments["action"] = keyAction;
                }

                CopyIfPresent(step, arguments, "repeat");
                CopyIfPresent(step, arguments, "holdMs");
                return ("desktop_keyboard_key", arguments, null);
            }

            case "hotkey":
            {
                if (step["keys"] is not JsonArray keys || keys.Count == 0)
                {
                    return (null, null, "hotkey 需要非空 keys 数组。");
                }

                var arguments = new JsonObject
                {
                    ["keys"] = keys.DeepClone()
                };
                CopyIfPresent(step, arguments, "holdMs");
                return ("desktop_keyboard_hotkey", arguments, null);
            }

            case "scroll":
            {
                if (ReadInteger(step["x"]) is not { } x
                    || ReadInteger(step["y"]) is not { } y
                    || ReadInteger(step["delta"]) is not { } delta)
                {
                    return (null, null, "scroll 需要 x、y 和 delta。");
                }

                var arguments = new JsonObject { ["x"] = x, ["y"] = y, ["delta"] = delta };
                CopyIfPresent(step, arguments, "horizontal");
                return ("desktop_mouse_scroll", arguments, null);
            }

            case "drag":
            {
                if (ReadInteger(step["fromX"]) is not { } fromX
                    || ReadInteger(step["fromY"]) is not { } fromY
                    || ReadInteger(step["toX"]) is not { } toX
                    || ReadInteger(step["toY"]) is not { } toY)
                {
                    return (null, null, "drag 需要 fromX、fromY、toX 和 toY。");
                }

                var arguments = new JsonObject
                {
                    ["fromX"] = fromX,
                    ["fromY"] = fromY,
                    ["toX"] = toX,
                    ["toY"] = toY
                };
                CopyIfPresent(step, arguments, "button");
                CopyIfPresent(step, arguments, "durationMs");
                CopyIfPresent(step, arguments, "steps");
                CopyIfPresent(step, arguments, "holdMs");
                return ("desktop_mouse_drag", arguments, null);
            }

            case "mouse_button":
            {
                var buttonAction = ReadString(step["actionName"]) ?? ReadString(step["buttonAction"]);
                if (string.IsNullOrWhiteSpace(buttonAction))
                {
                    return (null, null, "mouse_button 需要 actionName=down|up。");
                }

                var arguments = new JsonObject { ["action"] = buttonAction };
                CopyIfPresent(step, arguments, "button");
                return ("desktop_mouse_button", arguments, null);
            }

            case "invoke":
            {
                if (ReadInteger(step["elementId"]) is not { } elementId)
                {
                    return (null, null, "invoke 需要 elementId。");
                }

                var arguments = new JsonObject { ["elementId"] = elementId };
                CopyIfPresent(step, arguments, "action");
                return ("desktop_uia_invoke", arguments, null);
            }

            case "set_value":
            {
                if (ReadInteger(step["elementId"]) is not { } elementId)
                {
                    return (null, null, "set_value 需要 elementId。");
                }

                var text = ReadNullableString(step["text"]);
                if (text is null)
                {
                    return (null, null, "set_value 需要 text。");
                }

                return ("desktop_uia_set_value", new JsonObject
                {
                    ["elementId"] = elementId,
                    ["text"] = text
                }, null);
            }

            case "focus":
            {
                var windowId = ReadInteger(step["windowId"]) ?? targetWindowId;
                if (windowId is not > 0)
                {
                    return (null, null, "focus 需要 windowId。");
                }

                var arguments = new JsonObject { ["windowId"] = windowId.Value };
                CopyIfPresent(step, arguments, "ensureVisible");
                return ("desktop_window_focus", arguments, null);
            }

            default:
                return (null, null, $"不支持的动作：{action}。");
        }
    }

    private static bool HasWindowAction(JsonArray steps)
    {
        foreach (var node in steps)
        {
            if (node is JsonObject step
                && ReadString(step["action"]) is "click" or "invoke")
            {
                return true;
            }
        }

        return false;
    }

    private async Task<JsonArray> CollectNewWindowCandidatesAsync(
        string pipeName,
        long? targetWindowId,
        long targetProcessId,
        HashSet<long> knownWindows,
        CancellationToken cancellationToken)
    {
        var candidates = new JsonArray();
        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_window_list",
                new JsonObject { ["includeHidden"] = false },
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok
            || JsonNode.Parse(result.Result.GetRawText()) is not JsonObject payload
            || payload["windows"] is not JsonArray windows)
        {
            return candidates;
        }

        foreach (var node in windows)
        {
            if (node is not JsonObject window
                || ReadInteger(window["windowId"]) is not { } windowId)
            {
                continue;
            }

            if (knownWindows.Contains(windowId))
            {
                continue;
            }

            knownWindows.Add(windowId);
            var processId = ReadInteger(window["processId"]) ?? 0;
            var ownerWindowId = ReadInteger(window["ownerWindowId"]) ?? 0;
            if (processId != targetProcessId
                && (targetWindowId is not > 0 || ownerWindowId != targetWindowId.Value))
            {
                continue;
            }

            candidates.Add(new JsonObject
            {
                ["windowId"] = windowId,
                ["title"] = window["title"]?.DeepClone(),
                ["className"] = window["className"]?.DeepClone(),
                ["processId"] = processId,
                ["ownerWindowId"] = ownerWindowId
            });
        }

        return candidates;
    }

    private sealed class InlineElementResolution
    {
        public JsonObject? Step { get; set; }

        public JsonObject? ResolvedElement { get; set; }

        public JsonArray? Candidates { get; set; }

        public string? ErrorCode { get; set; }

        public string? ErrorMessage { get; set; }
    }

    private async Task<InlineElementResolution> ResolveInlineElementAsync(
        string pipeName,
        JsonObject step,
        string action,
        long? targetWindowId,
        CancellationToken cancellationToken)
    {
        var resolution = new InlineElementResolution();
        if (action is not ("click" or "invoke" or "set_value" or "type"))
        {
            return resolution;
        }

        if (step["elementId"] is not null)
        {
            return resolution;
        }

        if (string.Equals(action, "click", StringComparison.Ordinal)
            && step["x"] is not null)
        {
            // 显式坐标优先，保持原有坐标点击语义。
            return resolution;
        }

        var hasCriteria = step["name"] is not null
                          || step["automationId"] is not null
                          || step["className"] is not null
                          || step["controlType"] is not null;
        if (!hasCriteria)
        {
            return resolution;
        }

        var index = (int)(ReadInteger(step["index"]) ?? 0);
        if (index is < 0 or > 99)
        {
            resolution.ErrorCode = "invalid_arguments";
            resolution.ErrorMessage = "index 必须在 0–99 之间。";
            return resolution;
        }

        var findArguments = new JsonObject
        {
            ["maxResults"] = Math.Max(20, index + 1)
        };
        if (targetWindowId is > 0)
        {
            findArguments["windowId"] = targetWindowId.Value;
        }

        foreach (var key in new[] { "name", "automationId", "className", "controlType" })
        {
            CopyIfPresent(step, findArguments, key);
        }

        var find = await ExecuteAgentAsync(
                pipeName,
                "desktop_uia_find",
                findArguments,
                cancellationToken)
            .ConfigureAwait(false);
        if (!find.Ok)
        {
            resolution.ErrorCode = find.ErrorCode ?? "element_not_found";
            resolution.ErrorMessage = DescribeAgentError("desktop_uia_find", find);
            return resolution;
        }

        if (JsonNode.Parse(find.Result.GetRawText()) is not JsonObject payload
            || payload["elements"] is not JsonArray elements)
        {
            resolution.ErrorCode = "element_not_found";
            resolution.ErrorMessage = "没有匹配的元素。";
            return resolution;
        }

        resolution.Candidates = BuildCandidateList(elements);
        if (elements.Count == 0)
        {
            resolution.ErrorCode = "element_not_found";
            resolution.ErrorMessage = "没有匹配的元素；请放宽名称或控件类型。";
            return resolution;
        }

        if (index >= elements.Count)
        {
            resolution.ErrorCode = "element_index_out_of_range";
            resolution.ErrorMessage =
                $"index={index} 超出匹配数量 {elements.Count}；候选见 candidates。";
            return resolution;
        }

        if (elements[index] is not JsonObject selected)
        {
            resolution.ErrorCode = "element_not_found";
            resolution.ErrorMessage = "匹配结果格式无效。";
            return resolution;
        }

        var elementId = ReadInteger(selected["elementId"]);
        if (elementId is not > 0)
        {
            resolution.ErrorCode = "element_not_found";
            resolution.ErrorMessage = "匹配结果缺少 elementId。";
            return resolution;
        }

        var clone = (JsonObject)step.DeepClone();
        clone["elementId"] = elementId.Value;
        resolution.Step = clone;
        resolution.ResolvedElement = (JsonObject)selected.DeepClone();
        return resolution;
    }

    private static JsonArray BuildCandidateList(JsonArray elements)
    {
        var candidates = new JsonArray();
        var limit = Math.Min(elements.Count, 20);
        for (var index = 0; index < limit; index++)
        {
            if (elements[index] is not JsonObject element)
            {
                continue;
            }

            candidates.Add(new JsonObject
            {
                ["index"] = index,
                ["elementId"] = element["elementId"]?.DeepClone(),
                ["name"] = element["name"]?.DeepClone(),
                ["controlType"] = element["controlType"]?.DeepClone(),
                ["bounds"] = element["bounds"]?.DeepClone()
            });
        }

        return candidates;
    }

}

