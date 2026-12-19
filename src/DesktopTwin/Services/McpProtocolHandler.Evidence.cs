using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private static readonly string[] ElementStateKeys =
    {
        "value", "toggleState", "selected", "expandState", "rangeValue",
        "isEnabled", "isOffscreen", "hasKeyboardFocus"
    };

    private async Task<JsonObject?> ReadElementStateAsync(
        string pipeName,
        long elementId,
        CancellationToken cancellationToken)
    {
        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_uia_state",
                new JsonObject { ["elementId"] = elementId },
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok)
        {
            return null;
        }

        return JsonNode.Parse(result.Result.GetRawText()) as JsonObject;
    }

    private static bool HasComparableState(JsonObject? state)
    {
        return state is not null
               && ReadBoolean(state["hasComparableState"]);
    }

    private static JsonObject BuildElementEvidence(
        JsonObject? before,
        JsonObject? after)
    {
        var changed = new JsonArray();
        if (before is not null && after is not null)
        {
            foreach (var key in ElementStateKeys)
            {
                var beforeValue = before[key];
                var afterValue = after[key];
                // 只有前后都成功读取的字段才能比较；读取失败（缺字段）不算变化。
                if (beforeValue is null || afterValue is null)
                {
                    continue;
                }

                if (!JsonNode.DeepEquals(beforeValue, afterValue))
                {
                    changed.Add(key);
                }
            }
        }

        return new JsonObject
        {
            ["available"] = before is not null || after is not null,
            ["comparable"] = before is not null
                             && after is not null
                             && (HasComparableState(before) || HasComparableState(after)),
            ["verified"] = changed.Count > 0,
            ["changed"] = changed,
            ["before"] = before?.DeepClone(),
            ["after"] = after?.DeepClone()
        };
    }

    private static (int Left, int Top, int Width, int Height)? GetElementCropRect(
        JsonObject? state)
    {
        if (state?["bounds"] is not JsonObject bounds)
        {
            return null;
        }

        var left = (int)(ReadInteger(bounds["left"]) ?? 0);
        var top = (int)(ReadInteger(bounds["top"]) ?? 0);
        var width = (int)(ReadInteger(bounds["width"]) ?? 0);
        var height = (int)(ReadInteger(bounds["height"]) ?? 0);
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        const int margin = 8;
        left -= margin;
        top -= margin;
        width += margin * 2;
        height += margin * 2;
        return (left, top, Math.Min(width, 640), Math.Min(height, 480));
    }

    private static (int Left, int Top, int Width, int Height)? GetPointCropRect(
        JsonObject step)
    {
        if (ReadInteger(step["x"]) is not { } x || ReadInteger(step["y"]) is not { } y)
        {
            return null;
        }

        const int width = 160;
        const int height = 120;
        return ((int)x - width / 2, (int)y - height / 2, width, height);
    }

    private async Task<JsonObject?> CaptureVisualSampleAsync(
        string pipeName,
        int left,
        int top,
        int width,
        int height,
        CancellationToken cancellationToken,
        FrameState? frame = null,
        JsonObject? screenInfo = null)
    {
        var clamped = ClampVisualRect(left, top, width, height, frame, screenInfo);
        if (clamped is not { } rect)
        {
            return null;
        }

        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_screenshot",
                new JsonObject
                {
                    ["left"] = rect.Left,
                    ["top"] = rect.Top,
                    ["width"] = rect.Width,
                    ["height"] = rect.Height,
                    ["format"] = "png",
                    ["maxWidth"] = 320,
                    ["maxHeight"] = 240
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok)
        {
            return null;
        }

        if (JsonNode.Parse(result.Result.GetRawText()) is not JsonObject screenshot)
        {
            return null;
        }

        var data = ReadNullableString(screenshot["data"]);
        if (string.IsNullOrWhiteSpace(data))
        {
            return null;
        }

        screenshot["hash"] = "sha256:" + Convert.ToHexString(
            SHA256.HashData(Convert.FromBase64String(data)));
        return screenshot;
    }

    private static (int Left, int Top, int Width, int Height)? ClampVisualRect(
        int left,
        int top,
        int width,
        int height,
        FrameState? frame,
        JsonObject? screenInfo)
    {
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        int screenLeft = 0;
        int screenTop = 0;
        int screenWidth = 0;
        int screenHeight = 0;
        if (frame is not null && frame.ScreenWidth > 0 && frame.ScreenHeight > 0)
        {
            screenLeft = frame.ScreenLeft;
            screenTop = frame.ScreenTop;
            screenWidth = frame.ScreenWidth;
            screenHeight = frame.ScreenHeight;
        }
        else if (screenInfo?["virtualScreen"] is JsonObject virtualScreen)
        {
            screenLeft = (int)(ReadInteger(virtualScreen["left"]) ?? 0);
            screenTop = (int)(ReadInteger(virtualScreen["top"]) ?? 0);
            screenWidth = (int)(ReadInteger(virtualScreen["width"]) ?? 0);
            screenHeight = (int)(ReadInteger(virtualScreen["height"]) ?? 0);
        }

        if (screenWidth > 0 && screenHeight > 0)
        {
            var right = Math.Min(left + width, screenLeft + screenWidth);
            var bottom = Math.Min(top + height, screenTop + screenHeight);
            left = Math.Max(left, screenLeft);
            top = Math.Max(top, screenTop);
            width = right - left;
            height = bottom - top;
        }

        return width >= 8 && height >= 8
            ? (left, top, width, height)
            : null;
    }

    private static JsonObject? CompareVisualSamples(
        JsonObject? before,
        JsonObject? after)
    {
        var beforeData = ReadNullableString(before?["data"]);
        var afterData = ReadNullableString(after?["data"]);
        if (string.IsNullOrWhiteSpace(beforeData) || string.IsNullOrWhiteSpace(afterData))
        {
            return null;
        }

        try
        {
            using var beforeBitmap = new Bitmap(new MemoryStream(
                Convert.FromBase64String(beforeData)));
            using var afterBitmap = new Bitmap(new MemoryStream(
                Convert.FromBase64String(afterData)));
            if (beforeBitmap.Width != afterBitmap.Width
                || beforeBitmap.Height != afterBitmap.Height)
            {
                return new JsonObject
                {
                    ["available"] = true,
                    ["changed"] = true,
                    ["changedRatio"] = 1.0,
                    ["reason"] = "size_changed"
                };
            }

            var beforeBytes = ReadBitmapBytes(beforeBitmap);
            var afterBytes = ReadBitmapBytes(afterBitmap);
            var total = beforeBitmap.Width * beforeBitmap.Height;
            var changedPixels = 0;
            for (var offset = 0; offset + 3 < beforeBytes.Length; offset += 4)
            {
                var delta = Math.Abs(beforeBytes[offset] - afterBytes[offset])
                            + Math.Abs(beforeBytes[offset + 1] - afterBytes[offset + 1])
                            + Math.Abs(beforeBytes[offset + 2] - afterBytes[offset + 2]);
                if (delta > 24)
                {
                    changedPixels++;
                }
            }

            var ratio = total == 0 ? 0.0 : (double)changedPixels / total;
            return new JsonObject
            {
                ["available"] = true,
                ["changed"] = ratio >= 0.002,
                ["changedRatio"] = Math.Round(ratio, 4),
                ["changedPixels"] = changedPixels
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static byte[] ReadBitmapBytes(Bitmap bitmap)
    {
        var rectangle = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(
            rectangle,
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[Math.Abs(data.Stride) * bitmap.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }
}
