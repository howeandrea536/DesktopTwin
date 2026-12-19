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
    private async Task<JsonObject> ObserveAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return Result(id, ToolError("agent_unavailable", "分身控制通道尚未启动。"));
        }

        if (IsTextOnly)
        {
            arguments["includeImage"] = "never";
            arguments["includeScreenshot"] = false;
        }

        var includeUia = arguments["includeUia"] is null
                         || ReadBoolean(arguments["includeUia"]);
        var includeWindows = arguments["includeWindows"] is null
                             || ReadBoolean(arguments["includeWindows"]);
        var includeFocus = arguments["includeFocus"] is null
                           || ReadBoolean(arguments["includeFocus"]);
        var diffFromSnapshotId = ReadString(arguments["diffFromSnapshotId"]);
        var diffOnly = arguments["diffOnly"] is null
                       || ReadBoolean(arguments["diffOnly"]);
        var query = ReadString(arguments["query"]);
        if (query is not null && query.EnumerateRunes().Count() > 200)
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "query 最多 200 个字符（Unicode 码点）。"));
        }

        if (!string.IsNullOrWhiteSpace(query)
            && !string.IsNullOrWhiteSpace(diffFromSnapshotId))
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "query 和 diffFromSnapshotId 不能同时使用。"));
        }

        var collapse = arguments["collapse"] is null || ReadBoolean(arguments["collapse"]);
        var collapseThreshold = (int)(ReadInteger(arguments["collapseThreshold"]) ?? 12);
        if (collapseThreshold is < 2 or > 50)
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "collapseThreshold 必须在 2–50 之间。"));
        }

        var includeImage = ReadString(arguments["includeImage"])?.ToLowerInvariant();
        if (includeImage is not (null or "auto" or "always" or "never"))
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "includeImage 必须是 auto、always 或 never。"));
        }

        var includeScreenshot = arguments["includeScreenshot"] is null
            ? includeImage switch
            {
                "never" => false,
                "always" => true,
                "auto" => string.IsNullOrWhiteSpace(diffFromSnapshotId)
                          && string.IsNullOrWhiteSpace(query),
                _ => true
            }
            : ReadBoolean(arguments["includeScreenshot"]);
        var warnings = new JsonArray();

        JsonNode? infoNode;
        JsonObject? focusedElement = null;
        var stateResult = await ExecuteAgentAsync(
                pipeName,
                includeFocus ? "desktop_get_focus_state" : "desktop_get_info",
                new JsonObject(),
                cancellationToken)
            .ConfigureAwait(false);
        if (stateResult.Ok)
        {
            var stateNode = JsonNode.Parse(stateResult.Result.GetRawText());
            if (includeFocus && stateNode is JsonObject stateObject)
            {
                infoNode = stateObject["info"]?.DeepClone();
                if (stateObject["focus"] is JsonObject focusObject
                    && focusObject["found"] is JsonValue foundValue
                    && foundValue.TryGetValue<bool>(out var found)
                    && found
                    && focusObject["element"] is JsonObject element)
                {
                    focusedElement = (JsonObject)element.DeepClone();
                }
            }
            else
            {
                infoNode = stateNode;
            }
        }
        else if (includeFocus)
        {
            warnings.Add(DescribeAgentError("desktop_get_focus_state", stateResult));
            var fallback = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_get_info",
                    new JsonObject(),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!fallback.Ok)
            {
                return Result(id, ToolError(
                    fallback.ErrorCode ?? "agent_error",
                    fallback.ErrorMessage ?? "读取分身桌面信息失败。"));
            }

            infoNode = JsonNode.Parse(fallback.Result.GetRawText());
        }
        else
        {
            return Result(id, ToolError(
                stateResult.ErrorCode ?? "agent_error",
                stateResult.ErrorMessage ?? "读取分身桌面信息失败。"));
        }

        if (infoNode is null)
        {
            warnings.Add(
                "desktop_get_focus_state 返回缺少 info，已回退到 desktop_get_info。");
            var fallbackInfo = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_get_info",
                    new JsonObject(),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!fallbackInfo.Ok)
            {
                return Result(id, ToolError(
                    fallbackInfo.ErrorCode ?? "agent_error",
                    fallbackInfo.ErrorMessage ?? "读取分身桌面信息失败。"));
            }

            infoNode = JsonNode.Parse(fallbackInfo.Result.GetRawText());
            if (infoNode is null)
            {
                return Result(id, ToolError(
                    "invalid_agent_response",
                    "分身代理返回的桌面信息不是 JSON 对象。"));
            }
        }

        var snapshotId = Guid.NewGuid().ToString("N")[..12];
        var payload = new JsonObject
        {
            ["snapshotId"] = snapshotId,
            ["snapshotTtlMs"] = (long)SnapshotLifetime.TotalMilliseconds,
            ["session"] = infoNode
        };
        long? foregroundWindowId = null;
        if (infoNode is JsonObject sessionObject
            && ReadInteger(sessionObject["foregroundWindowId"]) is { } foregroundId)
        {
            foregroundWindowId = foregroundId;
            payload["foregroundWindowId"] = foregroundId;
        }

        if (includeFocus)
        {
            payload["focusedElement"] = focusedElement;
        }

        var targetWindowId = ReadInteger(arguments["windowId"]);
        var explicitWindowId = targetWindowId;
        if (!targetWindowId.HasValue && foregroundWindowId is > 0)
        {
            targetWindowId = foregroundWindowId;
        }

        JsonObject? windowsPayload = null;
        if (includeWindows || explicitWindowId is > 0)
        {
            var windows = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_window_list",
                    new JsonObject
                    {
                        ["includeHidden"] = false,
                        // 显式 windowId 截图时，无标题窗口也必须能被定位和裁剪。
                        ["includeUntitled"] = explicitWindowId is > 0
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (windows.Ok)
            {
                windowsPayload = JsonNode.Parse(windows.Result.GetRawText()) as JsonObject;
                if (includeWindows)
                {
                    payload["windows"] = windowsPayload?.DeepClone();
                }
            }
            else
            {
                warnings.Add(DescribeAgentError("desktop_window_list", windows));
            }
        }

        if (windowsPayload is not null
            && explicitWindowId is > 0
            && windowsPayload["windows"] is JsonArray allWindows)
        {
            var popups = new JsonArray();
            foreach (var node in allWindows)
            {
                if (node is JsonObject popup
                    && ReadInteger(popup["ownerWindowId"]) == explicitWindowId
                    && ReadBoolean(popup["visible"]))
                {
                    popups.Add(popup.DeepClone());
                }
            }

            if (popups.Count > 0)
            {
                payload["popups"] = popups;
            }
        }

        JsonObject? currentUia = null;
        var projectedUia = false;
        if (includeUia)
        {
            var uiaArguments = new JsonObject
            {
                ["maxDepth"] = (int)(ReadInteger(arguments["maxDepth"]) ?? 6),
                ["maxNodes"] = (int)(ReadInteger(arguments["maxNodes"]) ?? 300)
            };
            if (targetWindowId is > 0)
            {
                uiaArguments["windowId"] = targetWindowId.Value;
            }

            var uiaStarted = Stopwatch.GetTimestamp();
            var uia = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_uia_tree",
                    uiaArguments,
                    cancellationToken)
                .ConfigureAwait(false);
            var uiaElapsedMs =
                (long)Stopwatch.GetElapsedTime(uiaStarted).TotalMilliseconds;
            if (uia.Ok)
            {
                currentUia = JsonNode.Parse(uia.Result.GetRawText()) as JsonObject;
                if (currentUia is not null)
                {
                    var displayedUia = currentUia;
                    if (!string.IsNullOrWhiteSpace(query))
                    {
                        displayedUia = ApplyUiaQuery(currentUia, query!, out _);
                        projectedUia = true;
                    }
                    else if (collapse && string.IsNullOrWhiteSpace(diffFromSnapshotId))
                    {
                        displayedUia = ApplyUiaCollapse(
                            currentUia,
                            collapseThreshold,
                            out var collapsedSiblings);
                        // 只有实际折叠了节点才需要禁用增量基准。
                        projectedUia = collapsedSiblings > 0;
                    }

                    payload["uia"] = displayedUia.DeepClone();
                    RecordUia(displayedUia, uiaElapsedMs);
                }
            }
            else
            {
                warnings.Add(DescribeAgentError("desktop_uia_tree", uia));
            }
        }

        if (currentUia is not null && !string.IsNullOrWhiteSpace(diffFromSnapshotId))
        {
            if (TryGetSnapshot(diffFromSnapshotId!, out var baseSnapshot)
                && baseSnapshot is not null
                && baseSnapshot.Uia is not null)
            {
                if (baseSnapshot.Projected || projectedUia)
                {
                    // 任何一侧经过折叠/查询投影，客户端看到的树都不是完整树；
                    // 返回当前显示树并让客户端替换本地基准，避免 diff 覆盖查询结果。
                    warnings.Add(
                        "snapshot_projected: 基础或当前观察经过折叠或查询，已返回当前显示树，请替换本地基准。");
                }
                else
                {
                    payload["uiaDiff"] = BuildUiaDiff(baseSnapshot.Uia, currentUia);
                    if (diffOnly)
                    {
                        payload["uia"] = new JsonObject
                        {
                            ["count"] = currentUia["count"]?.DeepClone() ?? 0,
                            ["truncated"] = currentUia["truncated"]?.DeepClone() ?? false,
                            ["diff"] = true,
                            ["baseSnapshotId"] = diffFromSnapshotId
                        };
                    }
                }
            }
            else
            {
                warnings.Add(
                    "snapshot_expired: diffFromSnapshotId 不在缓存中或已过期，已返回完整 UIA。");
            }
        }

        string? screenshotData = null;
        var screenshotWidth = 0;
        var screenshotHeight = 0;
        string? screenshotMimeType = null;
        if (includeScreenshot)
        {
            var screenshotArguments = new JsonObject();
            CopyIfPresent(arguments, screenshotArguments, "left");
            CopyIfPresent(arguments, screenshotArguments, "top");
            CopyIfPresent(arguments, screenshotArguments, "width");
            CopyIfPresent(arguments, screenshotArguments, "height");
            CopyIfPresent(arguments, screenshotArguments, "format");
            CopyIfPresent(arguments, screenshotArguments, "quality");
            CopyIfPresent(arguments, screenshotArguments, "maxWidth");
            CopyIfPresent(arguments, screenshotArguments, "maxHeight");
            CopyIfPresent(arguments, screenshotArguments, "maxBytes");
            CopyIfPresent(arguments, screenshotArguments, "includeCursor");
            CopyIfPresent(arguments, screenshotArguments, "zoom");
            CopyIfPresent(arguments, screenshotArguments, "grid");

            JsonObject? windowSpace = null;
            var windowCropSkipped = false;
            if (explicitWindowId is > 0
                && !HasAnyRegion(arguments)
                && windowsPayload is not null
                && TryGetWindowClientBounds(
                    windowsPayload,
                    explicitWindowId.Value,
                    out var windowLeft,
                    out var windowTop,
                    out var windowWidth,
                    out var windowHeight)
                && windowWidth > 0
                && windowHeight > 0)
            {
                // 指定 windowId 且没有显式区域时，截图裁剪到窗口客户区，
                // 图像坐标与 windowId 输入使用的客户区坐标一致。
                var cropLeft = windowLeft;
                var cropTop = windowTop;
                var cropRight = windowLeft + windowWidth;
                var cropBottom = windowTop + windowHeight;
                var clipped = false;
                if (TryGetScreenBounds(
                    infoNode,
                    out var screenLeft,
                    out var screenTop,
                    out var screenWidth,
                    out var screenHeight))
                {
                    var clampedLeft = Math.Max(cropLeft, screenLeft);
                    var clampedTop = Math.Max(cropTop, screenTop);
                    var clampedRight = Math.Min(cropRight, screenLeft + screenWidth);
                    var clampedBottom = Math.Min(cropBottom, screenTop + screenHeight);
                    clipped = clampedLeft != cropLeft
                              || clampedTop != cropTop
                              || clampedRight != cropRight
                              || clampedBottom != cropBottom;
                    cropLeft = clampedLeft;
                    cropTop = clampedTop;
                    cropRight = clampedRight;
                    cropBottom = clampedBottom;
                }

                if (cropRight > cropLeft && cropBottom > cropTop)
                {
                    var cropWidth = cropRight - cropLeft;
                    var cropHeight = cropBottom - cropTop;
                    screenshotArguments["left"] = cropLeft;
                    screenshotArguments["top"] = cropTop;
                    screenshotArguments["width"] = cropWidth;
                    screenshotArguments["height"] = cropHeight;
                    windowSpace = new JsonObject
                    {
                        ["windowId"] = explicitWindowId.Value,
                        ["left"] = windowLeft,
                        ["top"] = windowTop,
                        ["width"] = windowWidth,
                        ["height"] = windowHeight,
                        ["imageLeft"] = cropLeft,
                        ["imageTop"] = cropTop,
                        ["imageWidth"] = cropWidth,
                        ["imageHeight"] = cropHeight,
                        ["client"] = true,
                        ["clipped"] = clipped
                    };
                }
                else
                {
                    windowCropSkipped = true;
                    warnings.Add(
                        "window_offscreen: 窗口客户区完全位于分身虚拟屏幕之外，未裁剪截图。");
                }
            }

            var screenshotStarted = Stopwatch.GetTimestamp();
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

                    var metadata = new JsonObject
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
                            metadata[key] = value.DeepClone();
                        }
                    }

                    payload["screenshot"] = metadata;
                    RecordScreenshot(
                        metadata,
                        screenshotData,
                        (long)Stopwatch.GetElapsedTime(screenshotStarted).TotalMilliseconds);

                    var imageLeft = ReadInteger(metadata["left"]) ?? 0;
                    var imageTop = ReadInteger(metadata["top"]) ?? 0;
                    var coordinateSpace = new JsonObject
                    {
                        ["image"] = new JsonObject
                        {
                            ["left"] = imageLeft,
                            ["top"] = imageTop,
                            ["width"] = screenshotWidth,
                            ["height"] = screenshotHeight
                        },
                        ["imageToScreenX"] = ReadDouble(metadata["scaleX"]) ?? 1.0,
                        ["imageToScreenY"] = ReadDouble(metadata["scaleY"]) ?? 1.0
                    };
                    if (infoNode is JsonObject screenInfo
                        && screenInfo["virtualScreen"] is JsonObject virtualScreen)
                    {
                        coordinateSpace["screen"] = virtualScreen.DeepClone();
                    }

                    if (windowSpace is not null)
                    {
                        coordinateSpace["window"] = windowSpace;
                    }

                    var hasRegion = HasAnyRegion(arguments);
                    // 指定了窗口但没拿到裁剪几何时，图像仍是整张桌面，不能标为可点击。
                    var frameClickable = !hasRegion
                                         && !windowCropSkipped
                                         && (explicitWindowId is not > 0
                                             || windowSpace is not null);
                    string? frameNote = null;
                    if (hasRegion)
                    {
                        frameNote = "该截图是显式区域，图像坐标只覆盖该区域；act 仍按屏幕坐标执行。";
                    }
                    else if (windowCropSkipped)
                    {
                        frameNote = "窗口完全在屏幕外，未裁剪截图；图像是整张桌面，不能按窗口坐标点击。";
                    }
                    else if (windowSpace?["clipped"] is JsonValue clippedValue
                             && clippedValue.TryGetValue<bool>(out var clipped)
                             && clipped)
                    {
                        frameNote = "窗口部分位于屏幕外，截图只包含可见部分。";
                    }

                    if (frameClickable && windowSpace is not null)
                    {
                        windowSpace["clickable"] = true;
                    }

                    var frameId = RememberFrame(
                        explicitWindowId,
                        metadata,
                        infoNode as JsonObject,
                        frameClickable,
                        frameNote,
                        windowSpace);
                    if (!string.IsNullOrWhiteSpace(frameId))
                    {
                        payload["frameId"] = frameId;
                        payload["frameTtlMs"] = (long)SnapshotLifetime.TotalMilliseconds;
                        payload["clickable"] = frameClickable;
                        coordinateSpace["clickable"] = frameClickable;
                        if (frameNote is not null)
                        {
                            payload["note"] = frameNote;
                        }
                    }

                    payload["coordinateSpace"] = coordinateSpace;
                }
            }
            else
            {
                warnings.Add(DescribeAgentError("desktop_screenshot", screenshot));
            }
        }

        RememberSnapshot(snapshotId, targetWindowId, currentUia, projectedUia);

        if (warnings.Count > 0)
        {
            payload["warnings"] = warnings;
        }

        return Result(id, BuildCompositeResult(
            payload,
            screenshotData,
            screenshotMimeType,
            screenshotWidth,
            screenshotHeight));
    }

    private async Task<(JsonObject? Error, JsonObject? WindowSpace)>
        ApplyScreenshotWindowRegionAsync(
            JsonObject arguments,
            CancellationToken cancellationToken)
    {
        JsonObject? windowSpace = null;
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return (ToolError("agent_unavailable", "分身控制通道尚未启动。"), null);
        }

        var windowId = ReadInteger(arguments["windowId"]);
        if (windowId is not > 0)
        {
            return (null, null);
        }

        var windowsResult = await ExecuteAgentAsync(
                pipeName,
                "desktop_window_list",
                new JsonObject
                {
                    ["includeHidden"] = false,
                    ["includeUntitled"] = true
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (!windowsResult.Ok)
        {
            return (ToolError(
                windowsResult.ErrorCode ?? "agent_error",
                windowsResult.ErrorMessage ?? "读取分身窗口列表失败。"), null);
        }

        var windowsPayload = JsonNode.Parse(windowsResult.Result.GetRawText()) as JsonObject;
        if (windowsPayload is null
            || !TryGetWindowClientBounds(
                windowsPayload,
                windowId.Value,
                out var left,
                out var top,
                out var width,
                out var height))
        {
            return (ToolError("invalid_window", $"找不到窗口 {windowId.Value} 的客户区。"), null);
        }

        var clientLeft = left;
        var clientTop = top;
        var clientWidth = width;
        var clientHeight = height;
        var clipped = false;

        var infoResult = await ExecuteAgentAsync(
                pipeName,
                "desktop_get_info",
                new JsonObject(),
                cancellationToken)
            .ConfigureAwait(false);
        var infoNode = infoResult.Ok
            ? JsonNode.Parse(infoResult.Result.GetRawText())
            : null;
        if (TryGetScreenBounds(infoNode, out var screenLeft, out var screenTop,
                out var screenWidth, out var screenHeight))
        {
            var right = Math.Min(left + width, screenLeft + screenWidth);
            var bottom = Math.Min(top + height, screenTop + screenHeight);
            var clampedLeft = Math.Max(left, screenLeft);
            var clampedTop = Math.Max(top, screenTop);
            clipped = clampedLeft != left
                      || clampedTop != top
                      || right != left + width
                      || bottom != top + height;
            left = clampedLeft;
            top = clampedTop;
            width = right - left;
            height = bottom - top;
        }

        if (width <= 0 || height <= 0)
        {
            return (ToolError(
                "window_offscreen",
                "窗口客户区完全位于分身虚拟屏幕之外。"
                + "可先调用 desktop_window_focus(ensureVisible=true) 把它移回可见区域。"), null);
        }

        windowSpace = new JsonObject
        {
            ["windowId"] = windowId.Value,
            ["left"] = clientLeft,
            ["top"] = clientTop,
            ["width"] = clientWidth,
            ["height"] = clientHeight,
            ["clipped"] = clipped,
            ["imageLeft"] = left,
            ["imageTop"] = top,
            ["imageWidth"] = width,
            ["imageHeight"] = height
        };
        arguments["left"] = left;
        arguments["top"] = top;
        arguments["width"] = width;
        arguments["height"] = height;
        return (null, windowSpace);
    }

}
