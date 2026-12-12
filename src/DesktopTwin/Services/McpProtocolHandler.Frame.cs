using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private readonly object _frameLock = new();
    private readonly Dictionary<string, FrameState> _frames = new(StringComparer.Ordinal);
    private readonly Queue<string> _frameOrder = new();
    private const int MaxFrames = 32;

    private sealed class FrameState
    {
        public string Id { get; set; } = string.Empty;

        public long? WindowId { get; set; }

        public int ImageLeft { get; set; }

        public int ImageTop { get; set; }

        public int ImageWidth { get; set; }

        public int ImageHeight { get; set; }

        public double ScaleX { get; set; } = 1.0;

        public double ScaleY { get; set; } = 1.0;

        public int CaptureLeft { get; set; }

        public int CaptureTop { get; set; }

        public int CaptureWidth { get; set; }

        public int CaptureHeight { get; set; }

        public int WindowLeft { get; set; }

        public int WindowTop { get; set; }

        public int WindowWidth { get; set; }

        public int WindowHeight { get; set; }

        public int ScreenLeft { get; set; }

        public int ScreenTop { get; set; }

        public int ScreenWidth { get; set; }

        public int ScreenHeight { get; set; }

        public bool Clickable { get; set; }

        public string? Note { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
    }

    private string RememberFrame(
        long? windowId,
        JsonObject screenshotMetadata,
        JsonObject? infoNode,
        bool clickable,
        string? note,
        JsonObject? windowSpace = null)
    {
        var width = (int)(ReadInteger(screenshotMetadata["width"]) ?? 0);
        var height = (int)(ReadInteger(screenshotMetadata["height"]) ?? 0);
        if (width <= 0 || height <= 0)
        {
            return string.Empty;
        }

        var frame = new FrameState
        {
            Id = "fr-" + Guid.NewGuid().ToString("N")[..12],
            WindowId = windowId,
            ImageLeft = (int)(ReadInteger(screenshotMetadata["left"]) ?? 0),
            ImageTop = (int)(ReadInteger(screenshotMetadata["top"]) ?? 0),
            ImageWidth = width,
            ImageHeight = height,
            ScaleX = ReadDouble(screenshotMetadata["scaleX"]) ?? 1.0,
            ScaleY = ReadDouble(screenshotMetadata["scaleY"]) ?? 1.0,
            Clickable = clickable,
            Note = note,
            CreatedAt = DateTimeOffset.UtcNow
        };
        frame.CaptureWidth = (int)Math.Round(frame.ImageWidth * frame.ScaleX);
        frame.CaptureHeight = (int)Math.Round(frame.ImageHeight * frame.ScaleY);
        frame.CaptureLeft = frame.ImageLeft;
        frame.CaptureTop = frame.ImageTop;

        if (windowId is > 0)
        {
            frame.WindowLeft = frame.CaptureLeft;
            frame.WindowTop = frame.CaptureTop;
            frame.WindowWidth = frame.CaptureWidth;
            frame.WindowHeight = frame.CaptureHeight;
            if (windowSpace is not null
                && TryReadScreenRect(windowSpace, out var windowLeft, out var windowTop,
                    out var windowWidth, out var windowHeight))
            {
                // 窗口部分在屏幕外时截图会被裁剪，但窗口几何仍按完整客户区记录。
                frame.WindowLeft = windowLeft;
                frame.WindowTop = windowTop;
                frame.WindowWidth = windowWidth;
                frame.WindowHeight = windowHeight;
            }
        }

        if (infoNode is JsonObject info
            && info["virtualScreen"] is JsonObject virtualScreen)
        {
            frame.ScreenLeft = (int)(ReadInteger(virtualScreen["left"]) ?? 0);
            frame.ScreenTop = (int)(ReadInteger(virtualScreen["top"]) ?? 0);
            frame.ScreenWidth = (int)(ReadInteger(virtualScreen["width"]) ?? 0);
            frame.ScreenHeight = (int)(ReadInteger(virtualScreen["height"]) ?? 0);
        }

        lock (_frameLock)
        {
            _frames[frame.Id] = frame;
            _frameOrder.Enqueue(frame.Id);
            PurgeExpiredFramesLocked();
            while (_frames.Count > MaxFrames && _frameOrder.Count > 0)
            {
                _frames.Remove(_frameOrder.Dequeue());
            }
        }

        return frame.Id;
    }

    private bool TryGetFrame(string id, out FrameState? frame)
    {
        lock (_frameLock)
        {
            PurgeExpiredFramesLocked();
            if (_frames.TryGetValue(id, out frame))
            {
                // 队列顺序可能和创建时间不一致，按时间再校验一次。
                if (frame is not null
                    && DateTimeOffset.UtcNow - frame.CreatedAt <= SnapshotLifetime)
                {
                    return true;
                }

                _frames.Remove(id);
                frame = null;
                return false;
            }

            frame = null;
            return false;
        }
    }

    private void PurgeExpiredFramesLocked()
    {
        var now = DateTimeOffset.UtcNow;
        while (_frameOrder.Count > 0)
        {
            var oldestId = _frameOrder.Peek();
            if (_frames.TryGetValue(oldestId, out var frame)
                && now - frame.CreatedAt <= SnapshotLifetime)
            {
                return;
            }

            _frameOrder.Dequeue();
            _frames.Remove(oldestId);
        }
    }

    private JsonObject BuildFramePayload(FrameState frame)
    {
        var payload = new JsonObject
        {
            ["frameId"] = frame.Id,
            ["frameTtlMs"] = (long)SnapshotLifetime.TotalMilliseconds,
            ["clickable"] = frame.Clickable,
            ["coordinateSpace"] = new JsonObject
            {
                ["image"] = new JsonObject
                {
                    ["left"] = frame.ImageLeft,
                    ["top"] = frame.ImageTop,
                    ["width"] = frame.ImageWidth,
                    ["height"] = frame.ImageHeight
                },
                ["imageToScreenX"] = frame.ScaleX,
                ["imageToScreenY"] = frame.ScaleY,
                ["capture"] = new JsonObject
                {
                    ["left"] = frame.CaptureLeft,
                    ["top"] = frame.CaptureTop,
                    ["width"] = frame.CaptureWidth,
                    ["height"] = frame.CaptureHeight
                }
            }
        };
        if (frame.WindowId is > 0)
        {
            payload["coordinateSpace"]!["window"] = new JsonObject
            {
                ["windowId"] = frame.WindowId.Value,
                ["left"] = frame.WindowLeft,
                ["top"] = frame.WindowTop,
                ["width"] = frame.WindowWidth,
                ["height"] = frame.WindowHeight,
                ["client"] = true,
                ["clickable"] = frame.Clickable
            };
        }

        if (frame.ScreenWidth > 0 && frame.ScreenHeight > 0)
        {
            payload["coordinateSpace"]!["screen"] = new JsonObject
            {
                ["left"] = frame.ScreenLeft,
                ["top"] = frame.ScreenTop,
                ["width"] = frame.ScreenWidth,
                ["height"] = frame.ScreenHeight
            };
        }

        if (!string.IsNullOrWhiteSpace(frame.Note))
        {
            payload["note"] = frame.Note;
        }

        return payload;
    }

    private JsonObject BuildScreenshotResponse(
        JsonObject result,
        JsonObject arguments,
        JsonObject? windowSpace = null)
    {
        var metadata = new JsonObject();
        foreach (var pair in result)
        {
            if (!string.Equals(pair.Key, "data", StringComparison.Ordinal))
            {
                metadata[pair.Key] = pair.Value?.DeepClone();
            }
        }

        var windowId = ReadInteger(arguments["windowId"]);
        var hasRegion = windowSpace is null && HasAnyRegion(arguments);
        var clickable = !hasRegion;
        string? note = null;
        if (hasRegion)
        {
            note = "该截图是显式区域，图像坐标只覆盖该区域；act 仍按屏幕坐标执行。";
        }
        else if (windowSpace?["clipped"] is JsonValue clippedValue
                 && clippedValue.TryGetValue<bool>(out var clipped)
                 && clipped)
        {
            note = "窗口部分位于屏幕外，截图只包含可见部分。";
        }

        var data = ReadNullableString(result["data"]);
        var mimeType = ReadNullableString(result["mimeType"]) ?? "image/png";
        if (string.IsNullOrWhiteSpace(data))
        {
            return ToolError("invalid_screenshot", "截图结果缺少图像数据。");
        }

        var frameId = RememberFrame(
            windowId,
            metadata,
            null,
            clickable,
            note,
            windowSpace);
        if (!string.IsNullOrWhiteSpace(frameId))
        {
            metadata["frameId"] = frameId;
            metadata["frameTtlMs"] = (long)SnapshotLifetime.TotalMilliseconds;
            metadata["clickable"] = clickable;
            if (note is not null)
            {
                metadata["note"] = note;
            }

            if (TryGetFrame(frameId, out var frame) && frame is not null)
            {
                metadata["coordinateSpace"] = BuildFramePayload(frame)["coordinateSpace"]!.DeepClone();
            }
        }

        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "image",
                    ["data"] = data,
                    ["mimeType"] = mimeType
                },
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = metadata.ToJsonString(IndentedJson)
                }
            },
            ["structuredContent"] = metadata,
            ["isError"] = false
        };
    }

    private async Task<JsonObject?> ValidateFrameAsync(
        string pipeName,
        FrameState frame,
        CancellationToken cancellationToken)
    {
        if (frame.ScreenWidth > 0 && frame.ScreenHeight > 0)
        {
            var infoResult = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_get_info",
                    new JsonObject(),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!infoResult.Ok)
            {
                return ToolError(
                    "frame_unverifiable",
                    "无法读取分身桌面几何，旧截图坐标无法校验；请重新 observe 或截图。");
            }

            if (JsonNode.Parse(infoResult.Result.GetRawText()) is not JsonObject info
                || info["virtualScreen"] is not JsonObject currentScreen
                || !TryReadScreenRect(
                    currentScreen,
                    out var screenLeft,
                    out var screenTop,
                    out var screenWidth,
                    out var screenHeight))
            {
                return ToolError(
                    "frame_unverifiable",
                    "分身桌面几何不完整，旧截图坐标无法校验；请重新 observe 或截图。");
            }

            if (screenLeft != frame.ScreenLeft
                || screenTop != frame.ScreenTop
                || screenWidth != frame.ScreenWidth
                || screenHeight != frame.ScreenHeight)
            {
                return FrameStaleError(
                    "分身桌面分辨率或虚拟屏幕位置已变化，请重新 observe 或截图。",
                    frame,
                    screenLeft,
                    screenTop,
                    screenWidth,
                    screenHeight);
            }
        }

        if (frame.WindowId is not > 0)
        {
            return null;
        }

        var windowsResult = await ExecuteAgentAsync(
                pipeName,
                "desktop_window_list",
                new JsonObject
                {
                    ["includeHidden"] = true,
                    ["includeUntitled"] = true
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (!windowsResult.Ok)
        {
            return ToolError(
                "frame_unverifiable",
                "无法读取目标窗口几何，旧截图坐标无法校验；请重新 observe 或截图。");
        }

        var windows = JsonNode.Parse(windowsResult.Result.GetRawText()) as JsonObject;
        if (windows?["windows"] is not JsonArray windowArray)
        {
            return ToolError(
                "frame_unverifiable",
                "窗口列表缺少 windows 数组，旧截图坐标无法校验；请重新 observe 或截图。");
        }

        foreach (var node in windowArray)
        {
            if (node is not JsonObject window
                || ReadInteger(window["windowId"]) != frame.WindowId)
            {
                continue;
            }

            if (window["clientBounds"] is not JsonObject clientBounds
                || !TryReadScreenRect(
                    clientBounds,
                    out var left,
                    out var top,
                    out var width,
                    out var height))
            {
                return ToolError(
                    "frame_unverifiable",
                    $"窗口 {frame.WindowId} 缺少客户区几何，旧截图坐标无法校验；请重新 observe 或截图。");
            }

            if (left != frame.WindowLeft
                || top != frame.WindowTop
                || width != frame.WindowWidth
                || height != frame.WindowHeight)
            {
                return FrameStaleError(
                    "目标窗口已移动或缩放，旧截图坐标已失效；请重新 observe 或截图。",
                    frame,
                    left,
                    top,
                    width,
                    height);
            }

            return null;
        }

        return ToolError(
            "frame_window_gone",
            $"窗口 {frame.WindowId.Value} 已不存在，请重新 observe 或截图。");
    }

    private static JsonObject FrameStaleError(
        string message,
        FrameState frame,
        int left,
        int top,
        int width,
        int height)
    {
        return ToolError("frame_stale", message, new JsonObject
        {
            ["frameId"] = frame.Id,
            ["expected"] = new JsonObject
            {
                ["left"] = frame.WindowId is > 0 ? frame.WindowLeft : frame.ScreenLeft,
                ["top"] = frame.WindowId is > 0 ? frame.WindowTop : frame.ScreenTop,
                ["width"] = frame.WindowId is > 0 ? frame.WindowWidth : frame.ScreenWidth,
                ["height"] = frame.WindowId is > 0 ? frame.WindowHeight : frame.ScreenHeight
            },
            ["actual"] = new JsonObject
            {
                ["left"] = left,
                ["top"] = top,
                ["width"] = width,
                ["height"] = height
            }
        });
    }

    private static bool TryReadScreenRect(
        JsonObject node,
        out int left,
        out int top,
        out int width,
        out int height)
    {
        left = (int)(ReadInteger(node["left"]) ?? 0);
        top = (int)(ReadInteger(node["top"]) ?? 0);
        width = (int)(ReadInteger(node["width"]) ?? 0);
        height = (int)(ReadInteger(node["height"]) ?? 0);
        return width > 0 && height > 0;
    }

    private static bool FrameContains(FrameState frame, long x, long y)
    {
        if (frame.CaptureWidth <= 0 || frame.CaptureHeight <= 0)
        {
            return true;
        }

        return x >= frame.CaptureLeft
               && y >= frame.CaptureTop
               && x < frame.CaptureLeft + frame.CaptureWidth
               && y < frame.CaptureTop + frame.CaptureHeight;
    }

    private static string? ValidateFrameCoordinates(
        FrameState frame,
        string action,
        JsonObject step)
    {
        switch (action)
        {
            case "click":
            case "move":
            case "scroll":
                if (ReadInteger(step["x"]) is { } x
                    && ReadInteger(step["y"]) is { } y
                    && !FrameContains(frame, x, y))
                {
                    return $"坐标 ({x},{y}) 不在截图帧范围内，请使用该帧的坐标映射。";
                }

                break;
            case "drag":
                foreach (var pair in new[]
                         {
                             ("fromX", "fromY"),
                             ("toX", "toY")
                         })
                {
                    if (ReadInteger(step[pair.Item1]) is { } px
                        && ReadInteger(step[pair.Item2]) is { } py
                        && !FrameContains(frame, px, py))
                    {
                        return $"坐标 ({px},{py}) 不在截图帧范围内，请使用该帧的坐标映射。";
                    }
                }

                break;
        }

        return null;
    }
}
