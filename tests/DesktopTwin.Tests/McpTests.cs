using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DesktopTwin.Interop;
using DesktopTwin.Models;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class McpProtocolHandlerTests
{
    [Fact]
    public async Task 非字符串字段返回无效请求而不是抛异常()
    {
        var handler = CreateHandler();
        var message = JsonNode.Parse("""
            {"jsonrpc":2,"id":1,"method":"ping","params":{}}
            """);

        var response = await handler.HandleAsync(message, CancellationToken.None);

        Assert.Equal(-32600, response!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task 通知不产生响应()
    {
        var handler = CreateHandler();
        var message = JsonNode.Parse("""
            {"jsonrpc":"2.0","method":"notifications/initialized","params":{}}
            """);

        var response = await handler.HandleAsync(message, CancellationToken.None);

        Assert.Null(response);
    }

    [Fact]
    public async Task 初始化协商已知版本并回退未知版本()
    {
        var handler = CreateHandler();
        var known = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}
            """), CancellationToken.None);
        var unknown = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"1900-01-01"}}
            """), CancellationToken.None);

        Assert.Equal("2025-03-26", known!["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal(McpProtocolHandler.LatestProtocolVersion, unknown!["result"]!["protocolVersion"]!.GetValue<string>());
    }

    [Fact]
    public async Task 工具清单包含完整桌面控制能力()
    {
        var handler = CreateHandler();
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/list"}
            """), CancellationToken.None);
        var tools = response!["result"]!["tools"]!.AsArray();

        Assert.Equal(44, tools.Count);
        Assert.Contains(tools, node => node!["name"]!.GetValue<string>() == "desktop_screenshot");
        Assert.Contains(tools, node => node!["name"]!.GetValue<string>() == "desktop_observe");
        Assert.Contains(tools, node => node!["name"]!.GetValue<string>() == "desktop_act");
        Assert.Contains(tools, node => node!["name"]!.GetValue<string>() == "desktop_wait_until");
        Assert.Contains(tools, node => node!["name"]!.GetValue<string>() == "desktop_keyboard_hotkey");
        Assert.Contains(tools, node => node!["name"]!.GetValue<string>() == "desktop_clipboard_write");
        Assert.Contains(tools, node => node!["name"]!.GetValue<string>() == "desktop_session_start");
        Assert.Contains(tools, node => node!["name"]!.GetValue<string>() == "desktop_session_set_resolution");
        Assert.Contains(tools, node => node!["name"]!.GetValue<string>() == "desktop_uia_invoke");

        var screenshot = tools.First(node => node!["name"]!.GetValue<string>() == "desktop_screenshot")!;
        Assert.False(screenshot["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.False(screenshot["annotations"]!["destructiveHint"]!.GetValue<bool>());

        var terminal = tools.First(node => node!["name"]!.GetValue<string>() == "desktop_terminal_exec")!;
        Assert.False(terminal["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.True(terminal["annotations"]!["destructiveHint"]!.GetValue<bool>());
        Assert.True(terminal["annotations"]!["openWorldHint"]!.GetValue<bool>());

        var browserList = tools.First(node => node!["name"]!.GetValue<string>() == "desktop_browser_list")!;
        Assert.False(browserList["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.False(browserList["annotations"]!["destructiveHint"]!.GetValue<bool>());

        var browserLaunch = tools.First(node => node!["name"]!.GetValue<string>() == "desktop_browser_launch")!;
        Assert.False(browserLaunch["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.True(browserLaunch["annotations"]!["destructiveHint"]!.GetValue<bool>());
        Assert.True(browserLaunch["annotations"]!["openWorldHint"]!.GetValue<bool>());

        var browserClose = tools.First(node => node!["name"]!.GetValue<string>() == "desktop_browser_close")!;
        Assert.True(browserClose["annotations"]!["destructiveHint"]!.GetValue<bool>());
    }

    [Fact]
    public async Task 浏览器启动在没有分身代理时返回明确错误()
    {
        var profileDir = Path.Combine(
            Path.GetTempPath(),
            "dt-browser-test-" + Guid.NewGuid().ToString("N"));
        var statePath = Path.Combine(
            Path.GetTempPath(),
            "dt-browser-state-" + Guid.NewGuid().ToString("N") + ".json");
        var handler = new McpProtocolHandler(
            new RecordingBridge(),
            () => null,
            new RecordingHostController(),
            procedureStore: null,
            browserStatePath: statePath);
        try
        {
            var arguments = new JsonObject
            {
                ["browser"] = "edge",
                ["executablePath"] = Environment.ProcessPath!,
                ["profileDir"] = profileDir
            };
            var request = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "desktop_browser_launch",
                    ["arguments"] = arguments
                }
            };
            var response = await handler.HandleAsync(request, CancellationToken.None);

            Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
            Assert.Equal(
                "agent_unavailable",
                response["result"]!["structuredContent"]!["code"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(profileDir))
            {
                Directory.Delete(profileDir, recursive: true);
            }

            if (File.Exists(statePath))
            {
                File.Delete(statePath);
            }
        }
    }

    [Fact]
    public async Task browser_restart在profile指向文件时不关闭旧浏览器()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-browser-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var statePath = Path.Combine(directory, "browsers.json");
        var profileFile = Path.Combine(directory, "profile-file");
        File.WriteAllText(profileFile, "not a directory");
        File.WriteAllText(statePath, """
            [
              {
                "browserId": "br-restart-profile",
                "browser": "edge",
                "executablePath": "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe",
                "profileDir": "C:\\profiles\\restart-profile",
                "pid": 2147483000,
                "port": 0,
                "headless": true,
                "state": "running",
                "startedAt": "2026-01-01T00:00:00+00:00"
              }
            ]
            """);
        try
        {
            var bridge = new RecordingBridge();
            var handler = new McpProtocolHandler(
                bridge,
                () => "DesktopTwin.AgentControl.test",
                browserStatePath: statePath);
            var arguments = new JsonObject
            {
                ["browserId"] = "br-restart-profile",
                ["restart"] = true,
                ["browser"] = "edge",
                ["executablePath"] = Environment.ProcessPath!,
                ["profileDir"] = profileFile
            };
            var request = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "desktop_browser_launch",
                    ["arguments"] = arguments
                }
            };

            var response = await handler.HandleAsync(request, CancellationToken.None);

            Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
            var payload = response["result"]!["structuredContent"]!;
            Assert.Equal("invalid_arguments", payload["code"]!.GetValue<string>());
            Assert.Contains("profileDir", payload["message"]!.GetValue<string>());
            Assert.Empty(bridge.Operations);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task 浏览器列表读取持久化状态并标记已退出实例()
    {
        var statePath = Path.Combine(
            Path.GetTempPath(),
            "dt-browser-state-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(statePath, """
            [
              {
                "browserId": "br-persisted01",
                "browser": "edge",
                "executablePath": "C:\\edge.exe",
                "profileDir": "C:\\profiles\\persisted01",
                "pid": 2147483000,
                "port": 9333,
                "headless": true,
                "state": "running",
                "startedAt": "2026-01-01T00:00:00+00:00"
              }
            ]
            """);
        try
        {
            var handler = new McpProtocolHandler(
                new RecordingBridge(),
                () => null,
                new RecordingHostController(),
                procedureStore: null,
                browserStatePath: statePath);
            var response = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_browser_list","arguments":{}}}
                """), CancellationToken.None);

            var payload = response!["result"]!["structuredContent"]!;
            Assert.Equal(1, payload["count"]!.GetValue<int>());
            var browser = payload["browsers"]!.AsArray()[0]!;
            Assert.Equal("br-persisted01", browser["browserId"]!.GetValue<string>());
            Assert.Equal("exited", browser["state"]!.GetValue<string>());
            Assert.NotNull(browser["exitedAt"]);
        }
        finally
        {
            if (File.Exists(statePath))
            {
                File.Delete(statePath);
            }
        }
    }

    [Fact]
    public async Task 会话工具由主进程处理且不需要分身代理在线()
    {
        var bridge = new RecordingBridge();
        var host = new RecordingHostController();
        var handler = new McpProtocolHandler(bridge, () => null, host);

        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_status","arguments":{}}}
            """), CancellationToken.None);

        Assert.Equal("desktop_session_status", host.LastToolName);
        Assert.Null(bridge.LastOperation);
        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("connected", response["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task 会话工具失败返回工具错误而不是协议错误()
    {
        var host = new RecordingHostController
        {
            Result = McpHostResult.Failure("no_session", "当前没有可重连的分身会话。")
        };
        var handler = new McpProtocolHandler(new RecordingBridge(), () => null, host);

        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_session_reconnect","arguments":{}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("no_session", response["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task rdp截图由主进程处理并返回图片内容()
    {
        var bridge = new RecordingBridge();
        var host = new RecordingHostController
        {
            Result = McpHostResult.Success(new JsonObject
            {
                ["data"] = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==",
                ["mimeType"] = "image/png",
                ["width"] = 1,
                ["height"] = 1
            })
        };
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test", host);

        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{"transport":"rdp","scale":"native"}}}
            """), CancellationToken.None);

        Assert.Equal("desktop_screenshot", host.LastToolName);
        Assert.Null(bridge.LastOperation);
        Assert.Equal("image", response!["result"]!["content"]![0]!["type"]!.GetValue<string>());
        Assert.False(response["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task auto截图在代理返回纯黑时回退rdp()
    {
        var black = CreateSolidPng(System.Drawing.Color.Black);
        var red = CreateSolidPng(System.Drawing.Color.Red);
        var bridge = new RecordingBridge
        {
            ResultOverride = JsonSerializer.SerializeToElement(new
            {
                data = black,
                mimeType = "image/png",
                width = 4,
                height = 4
            })
        };
        var host = new RecordingHostController
        {
            Result = McpHostResult.Success(new JsonObject
            {
                ["data"] = red,
                ["mimeType"] = "image/png",
                ["width"] = 4,
                ["height"] = 4
            })
        };
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test", host);

        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{"transport":"auto","scale":"native"}}}
            """), CancellationToken.None);

        Assert.Equal("desktop_screenshot", bridge.LastOperation);
        Assert.Equal("desktop_screenshot", host.LastToolName);
        Assert.Equal("image", response!["result"]!["content"]![0]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task auto视口截图纯黑时不回退rdp()
    {
        var black = CreateSolidPng(System.Drawing.Color.Black);
        var bridge = new RecordingBridge
        {
            ResultOverride = JsonSerializer.SerializeToElement(new
            {
                data = black,
                mimeType = "image/png",
                width = 4,
                height = 4
            })
        };
        var host = new RecordingHostController();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test", host);

        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{"transport":"auto","scale":"viewport"}}}
            """), CancellationToken.None);

        Assert.Equal("desktop_screenshot", bridge.LastOperation);
        Assert.Null(host.LastToolName);
        Assert.Equal("image", response!["result"]!["content"]![0]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task 禁用rdp截图时显式rdp被拒绝且不调用主进程()
    {
        var bridge = new RecordingBridge();
        var host = new RecordingHostController();
        var handler = new McpProtocolHandler(
            bridge,
            () => "DesktopTwin.AgentControl.test",
            host,
            allowRdpScreenshot: false);

        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{"transport":"rdp","scale":"native"}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = response["result"]!["structuredContent"]!;
        Assert.Equal("rdp_screenshot_disabled", payload["code"]!.GetValue<string>());
        Assert.Contains("允许RDP截图", payload["hint"]!.GetValue<string>());
        Assert.Null(host.LastToolName);
        Assert.Null(bridge.LastOperation);
    }

    [Fact]
    public async Task 禁用rdp截图时auto纯黑不回退主进程()
    {
        var black = CreateSolidPng(System.Drawing.Color.Black);
        var red = CreateSolidPng(System.Drawing.Color.Red);
        var bridge = new RecordingBridge
        {
            ResultOverride = JsonSerializer.SerializeToElement(new
            {
                data = black,
                mimeType = "image/png",
                width = 4,
                height = 4
            })
        };
        var host = new RecordingHostController
        {
            Result = McpHostResult.Success(new JsonObject
            {
                ["data"] = red,
                ["mimeType"] = "image/png",
                ["width"] = 4,
                ["height"] = 4
            })
        };
        var handler = new McpProtocolHandler(
            bridge,
            () => "DesktopTwin.AgentControl.test",
            host,
            allowRdpScreenshot: false);

        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{"transport":"auto","scale":"native"}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("desktop_screenshot", bridge.LastOperation);
        Assert.Null(host.LastToolName);
        Assert.Equal("image", response["result"]!["content"]![0]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task mcp菜单开关通过提供器即时生效()
    {
        var allowRdp = true;
        var textOnly = false;
        var hostCalls = 0;
        var bridge = new RecordingBridge();
        var host = new RecordingHostController
        {
            Executor = (toolName, _, _) =>
            {
                if (toolName != "desktop_screenshot")
                {
                    return Task.FromResult(McpHostResult.Success(new JsonObject
                    {
                        ["connected"] = true,
                        ["sessionId"] = 3
                    }));
                }

                hostCalls++;
                return Task.FromResult(McpHostResult.Success(new JsonObject
                {
                    ["data"] = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==",
                    ["mimeType"] = "image/png",
                    ["width"] = 1,
                    ["height"] = 1
                }));
            }
        };
        var handler = new McpProtocolHandler(
            bridge,
            () => "DesktopTwin.AgentControl.test",
            host,
            textOnlyProvider: () => textOnly,
            allowRdpScreenshotProvider: () => allowRdp);

        var allowed = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{"transport":"rdp"}}}
            """), CancellationToken.None);
        Assert.False(allowed!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(1, hostCalls);

        allowRdp = false;
        var denied = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{"transport":"rdp"}}}
            """), CancellationToken.None);
        Assert.True(denied!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            "rdp_screenshot_disabled",
            denied["result"]!["structuredContent"]!["code"]!.GetValue<string>());
        Assert.Equal(1, hostCalls);

        textOnly = true;
        var textOnlyShot = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{}}}
            """), CancellationToken.None);
        Assert.False(textOnlyShot!["result"]!["isError"]!.GetValue<bool>());
        Assert.True(GetToolPayloadFromResponse(textOnlyShot)["textOnly"]!.GetValue<bool>());
        Assert.Null(bridge.LastOperation);

        var status = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"desktop_status","arguments":{}}}
            """), CancellationToken.None);
        var statusPayload = GetToolPayloadFromResponse(status!);
        Assert.True(statusPayload["textOnly"]!.GetValue<bool>());
        Assert.False(statusPayload["allowRdpScreenshot"]!.GetValue<bool>());
        Assert.Equal(1, hostCalls);
    }

    [Fact]
    public async Task 普通结束进程失败时不回退主进程()
    {
        var bridge = new RecordingBridge { FailureCode = "access_denied" };
        var host = new RecordingHostController();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test", host);

        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_process_kill","arguments":{"processId":1234}}}
            """), CancellationToken.None);

        Assert.Equal("desktop_process_kill", bridge.LastOperation);
        Assert.Null(host.LastToolName);
        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
    }

    private static string CreateSolidPng(System.Drawing.Color color)
    {
        using var bitmap = new System.Drawing.Bitmap(4, 4);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            graphics.Clear(color);
        }

        using var stream = new MemoryStream();
        bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        return Convert.ToBase64String(stream.ToArray());
    }

    [Fact]
    public async Task 提权启动和结束时走主进程()
    {
        var bridge = new RecordingBridge();
        var host = new RecordingHostController();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test", host);

        var launch = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_process_launch","arguments":{"target":"C:\\Windows\\System32\\notepad.exe","elevated":true}}}
            """), CancellationToken.None);
        Assert.Equal("desktop_process_launch", host.LastToolName);
        Assert.Null(bridge.LastOperation);

        host.Result = McpHostResult.Success(new JsonObject { ["terminated"] = true });
        var kill = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desktop_process_kill","arguments":{"processId":1234,"elevated":true}}}
            """), CancellationToken.None);
        Assert.Equal("desktop_process_kill", host.LastToolName);
        Assert.False(launch!["result"]!["isError"]!.GetValue<bool>());
        Assert.False(kill!["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task 普通启动仍走分身代理()
    {
        var bridge = new RecordingBridge();
        var host = new RecordingHostController();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test", host);

        await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_process_launch","arguments":{"target":"C:\\Windows\\System32\\notepad.exe"}}}
            """), CancellationToken.None);

        Assert.Equal("desktop_process_launch", bridge.LastOperation);
        Assert.Null(host.LastToolName);
    }

    [Fact]
    public async Task 会话分辨率参数在分发前校验边界()
    {
        var host = new RecordingHostController();
        var handler = new McpProtocolHandler(new RecordingBridge(), () => null, host);

        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_session_set_resolution","arguments":{"width":100,"height":1080}}}
            """), CancellationToken.None);

        Assert.Equal(-32602, response!["error"]!["code"]!.GetValue<int>());
        Assert.Null(host.LastToolName);
    }

    [Fact]
    public async Task 工具调用转发管道和对象参数()
    {
        var bridge = new RecordingBridge();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");

        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_mouse_move","arguments":{"x":12,"y":34}}}
            """), CancellationToken.None);

        Assert.Equal("DesktopTwin.AgentControl.test", bridge.LastPipeName);
        Assert.Equal("desktop_mouse_move", bridge.LastOperation);
        Assert.Equal(12, bridge.LastArguments.GetProperty("x").GetInt32());
        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task 非法工具参数返回工具错误()
    {
        var bridge = new RecordingBridge();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");

        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_mouse_move","arguments":[1,2]}}
            """), CancellationToken.None);

        Assert.Equal(-32602, response!["error"]!["code"]!.GetValue<int>());
        Assert.Null(bridge.LastOperation);
    }

    [Theory]
    [InlineData("""{"x":12}""")]
    [InlineData("""{"x":12,"y":34,"unknown":true}""")]
    [InlineData("""{"x":"12","y":34}""")]
    [InlineData("""{"x":12.5,"y":34}""")]
    [InlineData("""{"x":null,"y":34}""")]
    public async Task 工具参数按输入模式拒绝缺失字段未知字段和错误类型(string argumentsJson)
    {
        var bridge = new RecordingBridge();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "desktop_mouse_move",
                ["arguments"] = JsonNode.Parse(argumentsJson)
            }
        };

        var response = await handler.HandleAsync(request, CancellationToken.None);

        Assert.Equal(-32602, response!["error"]!["code"]!.GetValue<int>());
        Assert.False(string.IsNullOrWhiteSpace(response["error"]!["message"]!.GetValue<string>()));
        Assert.Null(bridge.LastOperation);
    }

    [Theory]
    [InlineData("desktop_mouse_click", """{"x":1,"y":1,"clicks":0}""", "不能小于 1")]
    [InlineData("desktop_mouse_drag", """{"fromX":1,"fromY":1,"toX":2,"toY":2,"durationMs":10001}""", "不能大于 10000")]
    [InlineData("desktop_keyboard_key", """{"key":"A","repeat":101}""", "不能大于 100")]
    [InlineData("desktop_keyboard_hotkey", """{"keys":[]}""", "至少需要 1")]
    [InlineData("desktop_keyboard_hotkey", """{"keys":["A","B","C","D","E","F","G","H","I"]}""", "最多只能包含 8")]
    [InlineData("desktop_screenshot", """{"width":0,"height":10}""", "不能小于 1")]
    [InlineData("desktop_process_launch", """{"target":""}""", "长度不能小于 1")]
    [InlineData("desktop_process_kill", """{"processId":0}""", "不能小于 1")]
    public async Task 工具参数执行声明中的数值长度和数组边界(string toolName, string argumentsJson, string expectedText)
    {
        var bridge = new RecordingBridge();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = toolName,
                ["arguments"] = JsonNode.Parse(argumentsJson)
            }
        };

        var response = await handler.HandleAsync(request, CancellationToken.None);

        Assert.Equal(-32602, response!["error"]!["code"]!.GetValue<int>());
        Assert.Contains(expectedText, response["error"]!["message"]!.GetValue<string>());
        Assert.Null(bridge.LastOperation);
    }

    [Fact]
    public async Task 工具参数字符串长度上限在分发前执行()
    {
        var bridge = new RecordingBridge();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");

        var keyboardResponse = await handler.HandleAsync(CreateToolCall(
            "desktop_keyboard_type",
            new JsonObject { ["text"] = new string('x', 100001) }), CancellationToken.None);
        var clipboardResponse = await handler.HandleAsync(CreateToolCall(
            "desktop_clipboard_write",
            new JsonObject { ["text"] = new string('x', 1000001) }), CancellationToken.None);

        Assert.Equal(-32602, keyboardResponse!["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32602, clipboardResponse!["error"]!["code"]!.GetValue<int>());
        Assert.Contains("100000", keyboardResponse["error"]!["message"]!.GetValue<string>());
        Assert.Contains("1000000", clipboardResponse["error"]!["message"]!.GetValue<string>());
        Assert.Null(bridge.LastOperation);
    }

    [Fact]
    public async Task 工具参数边界上的合法值仍会分发()
    {
        var bridge = new RecordingBridge();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");

        var response = await handler.HandleAsync(CreateToolCall(
            "desktop_keyboard_hotkey",
            new JsonObject
            {
                ["keys"] = new JsonArray("A", "B", "C", "D", "E", "F", "G", "H")
            }), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("desktop_keyboard_hotkey", bridge.LastOperation);
    }

    [Fact]
    public async Task 带零小数部分的整数按数值接受并规范化为整数()
    {
        var bridge = new RecordingBridge();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "desktop_mouse_move",
                ["arguments"] = JsonNode.Parse("""{"x":12.0,"y":34.0}""")
            }
        };

        var response = await handler.HandleAsync(request, CancellationToken.None);

        Assert.Null(response!["error"]);
        Assert.Equal("desktop_mouse_move", bridge.LastOperation);
        Assert.Equal(12, bridge.LastArguments.GetProperty("x").GetInt64());
        Assert.Equal(34, bridge.LastArguments.GetProperty("y").GetInt64());
    }

    [Fact]
    public async Task 无效的请求_ID_不会执行工具()
    {
        var bridge = new RecordingBridge();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");

        foreach (var idJson in new[] { "null", "{}", "[]", "true", "1.5" })
        {
            var request = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(idJson),
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "desktop_mouse_move",
                    ["arguments"] = new JsonObject { ["x"] = 1, ["y"] = 1 }
                }
            };

            var response = await handler.HandleAsync(request, CancellationToken.None);

            Assert.Equal(-32600, response!["error"]!["code"]!.GetValue<int>());
            Assert.Null(bridge.LastOperation);
        }
    }

    private static JsonObject CreateToolCall(string toolName, JsonObject arguments) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = 1,
        ["method"] = "tools/call",
        ["params"] = new JsonObject
        {
            ["name"] = toolName,
            ["arguments"] = arguments
        }
    };

    [Fact]
    public async Task 批量请求超过上限时整体拒绝()
    {
        var bridge = new RecordingBridge();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var batch = new JsonArray();
        for (var index = 0; index <= McpProtocolHandler.MaxBatchItems; index++)
        {
            batch.Add(index == 0
                ? CreateToolCall("desktop_mouse_move", new JsonObject { ["x"] = 1, ["y"] = 1 })
                : new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = index,
                    ["method"] = "ping"
                });
        }

        var response = await handler.HandleAsync(batch, CancellationToken.None);

        Assert.Equal(-32600, response!["error"]!["code"]!.GetValue<int>());
        Assert.Null(bridge.LastOperation);
    }

    [Fact]
    public async Task 整数按原始数字文本校验而不是先转double()
    {
        var bridge = new RecordingBridge();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");

        var inexact = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "desktop_mouse_move",
                ["arguments"] = JsonNode.Parse("""{"x":12.0000000000000001,"y":34}""")
            }
        };
        var rejected = await handler.HandleAsync(inexact, CancellationToken.None);
        Assert.Equal(-32602, rejected!["error"]!["code"]!.GetValue<int>());
        Assert.Null(bridge.LastOperation);

        var exponent = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "desktop_mouse_move",
                ["arguments"] = JsonNode.Parse("""{"x":1.2e1,"y":34.0}""")
            }
        };
        var accepted = await handler.HandleAsync(exponent, CancellationToken.None);
        Assert.Null(accepted!["error"]);
        Assert.Equal(12, bridge.LastArguments.GetProperty("x").GetInt64());
        Assert.Equal(34, bridge.LastArguments.GetProperty("y").GetInt64());

        var rounded = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 3,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "desktop_mouse_move",
                ["arguments"] = JsonNode.Parse("""{"x":12.000000000000000000000000000001,"y":34}""")
            }
        };
        var roundedResponse = await handler.HandleAsync(rounded, CancellationToken.None);
        Assert.Equal(-32602, roundedResponse!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task 字符串长度按Unicode字符而不是UTF16单元计算()
    {
        var bridge = new RecordingBridge();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        // 100000 个补充平面字符 = 200000 个 UTF-16 code unit，但仍是 100000 个字符。
        var text = string.Concat(Enumerable.Repeat("😀", 100000));

        var response = await handler.HandleAsync(
            CreateToolCall("desktop_keyboard_type", new JsonObject { ["text"] = text }),
            CancellationToken.None);

        Assert.Null(response!["error"]);
        Assert.Equal("desktop_keyboard_type", bridge.LastOperation);
    }

    [Fact]
    public async Task 新版协议拒绝批量请求()
    {
        var handler = CreateHandler();
        var batch = new JsonArray(
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "ping" },
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "ping" });

        var rejected = await handler.HandleAsync(
            batch.DeepClone(),
            CancellationToken.None,
            McpProtocolHandler.LatestProtocolVersion);
        Assert.Equal(-32600, rejected!["error"]!["code"]!.GetValue<int>());

        var legacy = await handler.HandleAsync(
            batch,
            CancellationToken.None,
            "2025-03-26");
        Assert.Equal(2, legacy!.AsArray().Count);
    }

    [Fact]
    public async Task observe组合会话窗口UIA和截图()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            sessionId = 3,
            foregroundWindowId = 10,
            virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 },
            cursor = new { x = 1, y = 2 },
            dpi = 96
        });
        bridge.Results["desktop_get_focus_state"] = JsonSerializer.SerializeToElement(new
        {
            info = new
            {
                sessionId = 3,
                foregroundWindowId = 10,
                virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 },
                cursor = new { x = 1, y = 2 },
                dpi = 96
            },
            focus = new
            {
                found = true,
                element = new { elementId = 1, name = "Edit", controlType = "Edit" }
            }
        });
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 10,
                    processId = 42,
                    title = "Notepad",
                    className = "Notepad",
                    visible = true,
                    bounds = new { left = 0, top = 0, width = 100, height = 100 }
                }
            },
            count = 1
        });
        bridge.Results["desktop_uia_tree"] = JsonSerializer.SerializeToElement(new
        {
            windowId = 10,
            nodes = new[] { new { elementId = 1, name = "Edit", controlType = "Edit" } },
            count = 1
        });
        bridge.Results["desktop_screenshot"] = JsonSerializer.SerializeToElement(new
        {
            width = 100,
            height = 50,
            mimeType = "image/png",
            data = Convert.ToBase64String(new byte[] { 1, 2, 3 })
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_observe","arguments":{}}}
            """), CancellationToken.None);

        Assert.True(response!["result"] is not null, response!.ToJsonString());
        Assert.False(response["result"]!["isError"]!.GetValue<bool>(), response.ToJsonString());
        Assert.Equal("image", response["result"]!["content"]![0]!["type"]!.GetValue<string>());
        var payload = JsonNode.Parse(response["result"]!["content"]![1]!["text"]!.GetValue<string>())!;
        Assert.NotNull(payload["snapshotId"]);
        Assert.Equal(10, payload["session"]!["foregroundWindowId"]!.GetValue<int>());
        Assert.Equal(1, payload["focusedElement"]!["elementId"]!.GetValue<int>());
        Assert.Equal(1, payload["windows"]!["count"]!.GetValue<int>());
        Assert.Equal(1, payload["uia"]!["count"]!.GetValue<int>());
        Assert.Equal(100, payload["screenshot"]!["width"]!.GetValue<int>());
        Assert.Equal(
            new[]
            {
                "desktop_get_focus_state", "desktop_window_list",
                "desktop_uia_tree", "desktop_screenshot"
            },
            bridge.Operations.ToArray());
    }

    [Fact]
    public async Task act按顺序执行聚焦点击和输入()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_window_focus"] = JsonSerializer.SerializeToElement(new
        {
            windowId = 10,
            title = "Notepad"
        });
        bridge.Results["desktop_mouse_click"] = JsonSerializer.SerializeToElement(new
        {
            x = 1,
            y = 2,
            button = "left",
            clicks = 1
        });
        bridge.Results["desktop_keyboard_type"] = JsonSerializer.SerializeToElement(new { length = 2 });
        bridge.Results["desktop_get_focus_state"] = JsonSerializer.SerializeToElement(new
        {
            info = new { foregroundWindowId = 10, virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 } },
            focus = new { found = false }
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"windowId":10,"steps":[{"action":"click","x":1,"y":2},{"action":"type","text":"hi"}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = JsonNode.Parse(response["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(2, payload["steps"]!.AsArray().Count);
        Assert.Contains("desktop_window_focus", bridge.Operations);
        Assert.Contains("desktop_mouse_click", bridge.Operations);
        Assert.Contains("desktop_keyboard_type", bridge.Operations);
        Assert.Contains("desktop_get_focus_state", bridge.Operations);
    }

    [Fact]
    public async Task wait按标题匹配并返回窗口()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 10,
                    processId = 42,
                    title = "Untitled - Notepad",
                    className = "Notepad",
                    visible = true,
                    bounds = new { left = 0, top = 0, width = 100, height = 100 }
                }
            },
            count = 1
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_wait_until","arguments":{"window":{"titleContains":"notepad"},"timeoutMs":500}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = JsonNode.Parse(response["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(10, payload["window"]!["windowId"]!.GetValue<int>());
        Assert.Contains("window", payload["matched"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Equal("desktop_window_list", bridge.LastOperation);
    }

    [Fact]
    public async Task wait等待UIA元素()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_uia_find"] = JsonSerializer.SerializeToElement(new
        {
            elements = new[]
            {
                new
                {
                    elementId = 7,
                    name = "编辑",
                    controlType = "Edit"
                }
            },
            count = 1,
            truncated = false
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_wait_until","arguments":{"element":{"windowId":10,"name":"编辑"},"timeoutMs":500}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = JsonNode.Parse(response["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(7, payload["element"]!["elementId"]!.GetValue<int>());
        var findArguments = bridge.ArgumentsByOperation["desktop_uia_find"];
        Assert.Equal(10, findArguments.GetProperty("windowId").GetInt32());
        Assert.Equal("编辑", findArguments.GetProperty("name").GetString());
    }

    [Fact]
    public async Task wait的element缺少查找条件时返回工具错误()
    {
        var handler = new McpProtocolHandler(new RecordingBridge(), () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_wait_until","arguments":{"element":{"windowId":10}}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("name", response["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task wait缺少条件时返回工具错误()
    {
        var handler = new McpProtocolHandler(new RecordingBridge(), () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_wait_until","arguments":{}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("至少提供一个", response["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task observe按windowId裁剪截图并传递图片参数()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            sessionId = 3,
            foregroundWindowId = 10,
            virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
        });
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 10,
                    processId = 42,
                    title = "Notepad",
                    className = "Notepad",
                    visible = true,
                    bounds = new { left = 40, top = 50, width = 300, height = 200 },
                    clientBounds = new { left = 44, top = 58, width = 292, height = 184 }
                }
            },
            count = 1
        });
        bridge.Results["desktop_uia_tree"] = JsonSerializer.SerializeToElement(new
        {
            windowId = 10,
            nodes = Array.Empty<object>(),
            count = 0
        });
        bridge.Results["desktop_screenshot"] = JsonSerializer.SerializeToElement(new
        {
            width = 150,
            height = 100,
            left = 44,
            top = 58,
            scaleX = 2,
            scaleY = 2,
            screenWidth = 292,
            screenHeight = 184,
            downscaled = true,
            format = "jpeg",
            mimeType = "image/jpeg",
            data = Convert.ToBase64String(new byte[] { 1, 2, 3 })
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_observe","arguments":{"windowId":10,"format":"jpeg","quality":70,"maxWidth":150,"maxBytes":50000}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var shotArguments = bridge.ArgumentsByOperation["desktop_screenshot"];
        Assert.Equal(44, shotArguments.GetProperty("left").GetInt32());
        Assert.Equal(58, shotArguments.GetProperty("top").GetInt32());
        Assert.Equal(292, shotArguments.GetProperty("width").GetInt32());
        Assert.Equal(184, shotArguments.GetProperty("height").GetInt32());
        Assert.Equal("jpeg", shotArguments.GetProperty("format").GetString());
        Assert.Equal(70, shotArguments.GetProperty("quality").GetInt32());
        Assert.Equal(150, shotArguments.GetProperty("maxWidth").GetInt32());
        Assert.Equal(50000, shotArguments.GetProperty("maxBytes").GetInt32());

        var payload = JsonNode.Parse(response["result"]!["content"]![1]!["text"]!.GetValue<string>())!;
        Assert.Equal("image/jpeg", payload["screenshot"]!["mimeType"]!.GetValue<string>());
        Assert.Equal(10, payload["coordinateSpace"]!["window"]!["windowId"]!.GetValue<int>());
        Assert.True(payload["coordinateSpace"]!["window"]!["client"]!.GetValue<bool>());
        Assert.Equal(44, payload["coordinateSpace"]!["window"]!["imageLeft"]!.GetValue<int>());
        Assert.Equal(2.0, payload["coordinateSpace"]!["imageToScreenX"]!.GetValue<double>());
        Assert.Equal(1280, payload["coordinateSpace"]!["screen"]!["width"]!.GetValue<int>());
    }

    [Fact]
    public async Task observe裁剪窗口超出屏幕时钳制到可见区域()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            sessionId = 3,
            foregroundWindowId = 10,
            virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
        });
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 10,
                    processId = 42,
                    title = "Notepad",
                    className = "Notepad",
                    visible = true,
                    bounds = new { left = -14, top = 700, width = 1308, height = 60 },
                    clientBounds = new { left = 0, top = 711, width = 1280, height = 102 }
                }
            },
            count = 1
        });
        bridge.Results["desktop_screenshot"] = JsonSerializer.SerializeToElement(new
        {
            width = 1280,
            height = 9,
            left = 0,
            top = 711,
            mimeType = "image/png",
            data = Convert.ToBase64String(new byte[] { 1, 2, 3 })
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_observe","arguments":{"windowId":10,"includeUia":false,"includeWindows":false}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var shotArguments = bridge.ArgumentsByOperation["desktop_screenshot"];
        Assert.Equal(0, shotArguments.GetProperty("left").GetInt32());
        Assert.Equal(711, shotArguments.GetProperty("top").GetInt32());
        Assert.Equal(1280, shotArguments.GetProperty("width").GetInt32());
        Assert.Equal(9, shotArguments.GetProperty("height").GetInt32());

        var payload = JsonNode.Parse(response["result"]!["content"]![1]!["text"]!.GetValue<string>())!;
        Assert.True(payload["coordinateSpace"]!["window"]!["clipped"]!.GetValue<bool>());
        Assert.Equal(1280, payload["coordinateSpace"]!["window"]!["imageWidth"]!.GetValue<int>());
        Assert.Equal(9, payload["coordinateSpace"]!["window"]!["imageHeight"]!.GetValue<int>());
        Assert.Null(payload["windows"]);
    }

    [Fact]
    public async Task act的type步骤转发模式和元素()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_keyboard_type"] = JsonSerializer.SerializeToElement(new
        {
            length = 2,
            mode = "uia"
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"steps":[{"action":"type","text":"你好","mode":"uia","elementId":5}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_keyboard_type"];
        Assert.Equal("你好", arguments.GetProperty("text").GetString());
        Assert.Equal("uia", arguments.GetProperty("mode").GetString());
        Assert.Equal(5, arguments.GetProperty("elementId").GetInt32());
    }

    [Fact]
    public async Task act的set_value读回文本后标记验证结果()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_uia_set_value"] = JsonSerializer.SerializeToElement(new
        {
            elementId = 5,
            ok = true
        });
        bridge.Results["desktop_uia_get_text"] = JsonSerializer.SerializeToElement(new
        {
            text = "你好",
            source = "valuePattern"
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"steps":[{"action":"set_value","elementId":5,"text":"你好"}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = JsonNode.Parse(response["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal("confirmed", payload["steps"]![0]!["effect"]!.GetValue<string>());
        Assert.Equal("uia", payload["steps"]![0]!["route"]!.GetValue<string>());
        Assert.Equal("satisfied", payload["steps"]![0]!["verification"]!["status"]!.GetValue<string>());
        Assert.Contains(
            "value_readback",
            payload["steps"]![0]!["verification"]!["checks"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal(
            new[] { "desktop_uia_set_value", "desktop_uia_get_text" },
            bridge.Operations.ToArray());
    }

    [Fact]
    public async Task status合并会话状态与代理信息()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            sessionId = 3,
            foregroundWindowId = 10,
            virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
        });
        var host = new RecordingHostController
        {
            Result = McpHostResult.Success(new JsonObject
            {
                ["connected"] = true,
                ["sessionId"] = 3
            })
        };

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test", host);
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_status","arguments":{}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = JsonNode.Parse(response["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.True(payload["session"]!["connected"]!.GetValue<bool>());
        Assert.True(payload["agentAvailable"]!.GetValue<bool>());
        Assert.Equal(3, payload["agent"]!["sessionId"]!.GetValue<int>());
        Assert.Equal("desktop_session_status", host.LastToolName);
    }

    [Fact]
    public async Task doctor返回版本日志目录和代理信息()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            apiVersion = 2,
            sessionId = 3,
            foregroundWindowId = 10
        });
        var host = new RecordingHostController
        {
            Result = McpHostResult.Success(new JsonObject
            {
                ["connected"] = true,
                ["sessionId"] = 3
            })
        };

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test", host);
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_doctor","arguments":{}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = JsonNode.Parse(response["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.False(string.IsNullOrWhiteSpace(payload["version"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(payload["logDirectory"]!.GetValue<string>()));
        Assert.True(payload["session"]!["connected"]!.GetValue<bool>());
        Assert.True(payload["agentAvailable"]!.GetValue<bool>());
        Assert.True(payload["agentCompatible"]!.GetValue<bool>());
        Assert.Equal(2, payload["requiredAgentApiVersion"]!.GetValue<int>());
    }

    [Fact]
    public async Task act的click步骤支持元素标识()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_uia_invoke"] = JsonSerializer.SerializeToElement(new
        {
            elementId = 5,
            action = "click",
            ok = true
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"steps":[{"action":"click","elementId":5}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_uia_invoke"];
        Assert.Equal(5, arguments.GetProperty("elementId").GetInt32());
        Assert.Equal("click", arguments.GetProperty("action").GetString());
    }

    [Fact]
    public async Task observe支持UIA增量快照()
    {
        var bridge = new RecordingBridge();
        ConfigureFocus(bridge, 10);
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = Array.Empty<object>(),
            count = 0
        });
        bridge.Results["desktop_uia_tree"] = JsonSerializer.SerializeToElement(new
        {
            nodes = new[] { new { elementId = 1, name = "A", controlType = "Edit" } },
            count = 1,
            truncated = false
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var first = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_observe","arguments":{"includeScreenshot":false,"includeWindows":false,"collapse":false}}}
            """), CancellationToken.None);
        var firstPayload = GetToolPayloadFromResponse(first!);
        var snapshotId = firstPayload["snapshotId"]!.GetValue<string>();

        bridge.Results["desktop_uia_tree"] = JsonSerializer.SerializeToElement(new
        {
            nodes = new[]
            {
                new { elementId = 1, name = "A2", controlType = "Edit" },
                new { elementId = 2, name = "B", controlType = "Button" }
            },
            count = 2,
            truncated = false
        });

        var second = await handler.HandleAsync(JsonNode.Parse(
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"desktop_observe\",\"arguments\":{\"includeScreenshot\":false,\"includeWindows\":false,\"diffFromSnapshotId\":\""
            + snapshotId + "\"}}}"), CancellationToken.None);
        var secondPayload = GetToolPayloadFromResponse(second!);

        Assert.True(secondPayload["uia"]!["diff"]!.GetValue<bool>());
        Assert.Null(secondPayload["uia"]!["nodes"]);
        Assert.Single(secondPayload["uiaDiff"]!["added"]!.AsArray());
        Assert.Single(secondPayload["uiaDiff"]!["changed"]!.AsArray());
        Assert.Empty(secondPayload["uiaDiff"]!["removed"]!.AsArray());
    }

    [Fact]
    public async Task observe折叠快照的diff返回完整树()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_uia_tree"] = JsonSerializer.SerializeToElement(new
        {
            nodes = Enumerable.Range(1, 15)
                .Select(i => new { elementId = i, name = "A" + i, controlType = "Edit" })
                .ToArray(),
            count = 15,
            truncated = false
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var first = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_observe","arguments":{"includeScreenshot":false,"includeWindows":false,"includeFocus":false}}}
            """), CancellationToken.None);
        var snapshotId = GetToolPayloadFromResponse(first!)["snapshotId"]!.GetValue<string>();

        bridge.Results["desktop_uia_tree"] = JsonSerializer.SerializeToElement(new
        {
            nodes = Enumerable.Range(1, 16)
                .Select(i => new { elementId = i, name = "A" + i, controlType = "Edit" })
                .ToArray(),
            count = 16,
            truncated = false
        });

        var second = await handler.HandleAsync(JsonNode.Parse(
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"desktop_observe\",\"arguments\":{\"includeScreenshot\":false,\"includeWindows\":false,\"includeFocus\":false,\"diffFromSnapshotId\":\""
            + snapshotId + "\",\"diffOnly\":true}}}"), CancellationToken.None);
        var payload = GetToolPayloadFromResponse(second!);

        Assert.Null(payload["uiaDiff"]);
        Assert.NotNull(payload["uia"]!["nodes"]);
        Assert.Contains(
            payload["warnings"]!.AsArray(),
            node => node!.GetValue<string>().Contains("snapshot_projected"));
    }

    [Fact]
    public async Task observe拒绝同时使用query和diffFromSnapshotId()
    {
        var bridge = new RecordingBridge();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");

        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_observe","arguments":{"includeScreenshot":false,"includeWindows":false,"includeFocus":false,"diffFromSnapshotId":"snapshot-1","query":"确定","diffOnly":true}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            "invalid_arguments",
            response["result"]!["structuredContent"]!["code"]!.GetValue<string>());
        Assert.Contains("不能同时使用", response["result"]!["structuredContent"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task act快照过期时返回工具错误()
    {
        var handler = new McpProtocolHandler(new RecordingBridge(), () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"snapshotId":"missing","steps":[{"action":"wait","milliseconds":1}]}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("snapshot_expired", response["result"]!["structuredContent"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task act焦点丢失时返回focus_lost()
    {
        var bridge = new RecordingBridge();
        ConfigureFocus(bridge, 99);
        bridge.Results["desktop_window_focus"] = JsonSerializer.SerializeToElement(new
        {
            windowId = 10,
            title = "Notepad"
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"windowId":10,"ensureForeground":false,"steps":[{"action":"type","text":"x"}]}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = response["result"]!["structuredContent"]!;
        Assert.Equal("focus_lost", payload["errorCode"]!.GetValue<string>());
        Assert.DoesNotContain("desktop_keyboard_type", bridge.Operations);
    }

    [Fact]
    public async Task process_launch支持等待窗口()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_process_launch"] = JsonSerializer.SerializeToElement(new
        {
            started = true,
            processId = 42,
            target = "notepad.exe"
        });
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 10,
                    processId = 42,
                    title = "Notepad",
                    className = "Notepad",
                    visible = true,
                    bounds = new { left = 0, top = 0, width = 100, height = 100 }
                }
            },
            count = 1
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_process_launch","arguments":{"target":"notepad.exe","waitForWindow":{"processId":42},"waitTimeoutMs":1000}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = GetToolPayloadFromResponse(response);
        Assert.Equal(10, payload["window"]!["windowId"]!.GetValue<int>());
        Assert.NotNull(payload["waitElapsedMs"]);
        Assert.True(payload["windowStable"]!.GetValue<bool>());
        Assert.Equal(
            1,
            bridge.Operations.Count(operation => operation == "desktop_window_list"));
    }

    [Fact]
    public async Task doctor包含最近调用和截图指标()
    {
        var bridge = new RecordingBridge();
        ConfigureFocus(bridge, 10);
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = Array.Empty<object>(),
            count = 0
        });
        bridge.Results["desktop_uia_tree"] = JsonSerializer.SerializeToElement(new
        {
            nodes = new[] { new { elementId = 1, name = "A", controlType = "Edit" } },
            count = 1,
            truncated = false
        });
        bridge.Results["desktop_screenshot"] = JsonSerializer.SerializeToElement(new
        {
            width = 100,
            height = 50,
            mimeType = "image/jpeg",
            format = "jpeg",
            data = Convert.ToBase64String(new byte[1000])
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var observeResponse = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_observe","arguments":{"includeWindows":false}}}
            """), CancellationToken.None);
        var observePayload = GetToolPayloadFromResponse(observeResponse!);
        Assert.True(
            observePayload["screenshot"] is not null,
            observePayload.ToJsonString());
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desktop_doctor","arguments":{}}}
            """), CancellationToken.None);

        var payload = GetToolPayloadFromResponse(response!);
        var metrics = payload["metrics"] as JsonObject;
        Assert.NotNull(metrics);
        Assert.True(metrics!["lastScreenshot"] is JsonObject, metrics!.ToJsonString());
        var screenshotMetric = (JsonObject)metrics["lastScreenshot"]!;
        Assert.True(
            screenshotMetric["bytes"]!.GetValue<long>() > 0,
            screenshotMetric.ToJsonString());
        Assert.Equal(1, metrics["lastUia"]!["count"]!.GetValue<int>());
        Assert.Contains(
            metrics["recentCalls"]!.AsArray(),
            node => node!["tool"]!.GetValue<string>() == "desktop_observe");
    }

    [Fact]
    public async Task act严格模式在未验证时停止()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_get_focus_state"] = JsonSerializer.SerializeToElement(new
        {
            info = new { foregroundWindowId = 10, virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 } },
            focus = new
            {
                found = true,
                element = new { elementId = 1, name = "Edit", controlType = "Edit", value = "same" }
            }
        });
        bridge.Results["desktop_uia_get_text"] = JsonSerializer.SerializeToElement(new
        {
            text = "same",
            source = "valuePattern"
        });
        bridge.Results["desktop_keyboard_type"] = JsonSerializer.SerializeToElement(new { length = 1 });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"windowId":10,"focusFirst":false,"verify":"strict","steps":[{"action":"type","text":"X"}]}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = response["result"]!["structuredContent"]!;
        Assert.Equal("step_unverifiable", payload["errorCode"]!.GetValue<string>());
        Assert.Equal("unverifiable", payload["steps"]![0]!["effect"]!.GetValue<string>());
    }

    [Fact]
    public async Task screenshot支持windowId客户区()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 10,
                    processId = 42,
                    title = "Notepad",
                    className = "Notepad",
                    visible = true,
                    bounds = new { left = 0, top = 0, width = 500, height = 400 },
                    clientBounds = new { left = 5, top = 30, width = 480, height = 350 }
                }
            },
            count = 1
        });
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
        });
        bridge.Results["desktop_screenshot"] = JsonSerializer.SerializeToElement(new
        {
            width = 480,
            height = 350,
            left = 5,
            top = 30,
            mimeType = "image/png",
            data = Convert.ToBase64String(new byte[] { 1, 2, 3 })
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{"windowId":10}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_screenshot"];
        Assert.Equal(5, arguments.GetProperty("left").GetInt32());
        Assert.Equal(30, arguments.GetProperty("top").GetInt32());
        Assert.Equal(480, arguments.GetProperty("width").GetInt32());
        Assert.Equal(350, arguments.GetProperty("height").GetInt32());
        Assert.Equal("image", response["result"]!["content"]![0]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task window_focus转发ensureVisible()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_window_focus"] = JsonSerializer.SerializeToElement(new
        {
            windowId = 10,
            title = "Notepad",
            visibility = "moved"
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_window_focus","arguments":{"windowId":10,"ensureVisible":true}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_window_focus"];
        Assert.True(arguments.GetProperty("ensureVisible").GetBoolean());
    }

    [Fact]
    public async Task wait支持元素值条件()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_uia_find"] = JsonSerializer.SerializeToElement(new
        {
            elements = new[] { new { elementId = 7, name = "Edit" } },
            count = 1,
            truncated = false
        });
        bridge.Results["desktop_uia_get_text"] = JsonSerializer.SerializeToElement(new
        {
            text = "ready",
            source = "valuePattern"
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_wait_until","arguments":{"element":{"windowId":10,"name":"Edit","valueEquals":"ready"},"timeoutMs":1000}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = GetToolPayloadFromResponse(response!);
        Assert.Equal(7, payload["element"]!["elementId"]!.GetValue<int>());
    }

    [Fact]
    public async Task wait在同名元素中匹配值条件()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_uia_find"] = JsonSerializer.SerializeToElement(new
        {
            elements = new[]
            {
                new { elementId = 7, name = "Status" },
                new { elementId = 8, name = "Status" }
            },
            count = 2,
            truncated = false
        });
        bridge.ResultQueues["desktop_uia_get_text"] = new Queue<JsonElement>(new[]
        {
            JsonSerializer.SerializeToElement(new { text = "Pending" }),
            JsonSerializer.SerializeToElement(new { text = "Ready" })
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_wait_until","arguments":{"element":{"windowId":10,"name":"Status","valueEquals":"Ready"},"timeoutMs":1000}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = GetToolPayloadFromResponse(response!);
        Assert.Equal(8, payload["element"]!["elementId"]!.GetValue<int>());
    }

    [Fact]
    public void procedure拒绝包含空步骤的文件()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-proc-bad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "bad.json"),
                """{"version":1,"name":"bad","steps":[null]}""");
            var store = new McpProcedureStore(directory);

            var exception = Assert.Throws<McpProcedureException>(() => store.Load("bad"));
            Assert.Equal("procedure_invalid", exception.Code);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task act的keyAction映射为代理action()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_keyboard_key"] = JsonSerializer.SerializeToElement(new { ok = true });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"steps":[{"action":"key","key":"a","keyAction":"up"}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_keyboard_key"];
        Assert.Equal("up", arguments.GetProperty("action").GetString());
        Assert.False(arguments.TryGetProperty("keyAction", out _));
    }

    [Fact]
    public async Task act后台坐标点击转发windowId()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_mouse_click"] = JsonSerializer.SerializeToElement(new
        {
            ok = true,
            x = 10,
            y = 20
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"windowId":42,"delivery":"background","steps":[{"action":"click","x":10,"y":20}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_mouse_click"];
        Assert.Equal(42, arguments.GetProperty("windowId").GetInt64());
        Assert.Equal("background", arguments.GetProperty("delivery").GetString());
        var payload = GetToolPayloadFromResponse(response!);
        Assert.Equal("postmessage", payload["steps"]![0]!["route"]!.GetValue<string>());
        Assert.Equal("unverifiable", payload["steps"]![0]!["effect"]!.GetValue<string>());
    }

    [Fact]
    public async Task act默认前台并返回sendinput路线()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_keyboard_type"] = JsonSerializer.SerializeToElement(new
        {
            length = 2,
            mode = "unicode"
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"steps":[{"action":"type","text":"ok"}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_keyboard_type"];
        Assert.Equal("foreground", arguments.GetProperty("delivery").GetString());
        var payload = GetToolPayloadFromResponse(response!);
        Assert.Equal("sendinput", payload["steps"]![0]!["route"]!.GetValue<string>());
        var checks = payload["steps"]![0]!["verification"]!["checks"]!.AsArray()
            .Select(item => item!.GetValue<string>())
            .ToArray();
        Assert.Contains("focus_change", checks);
    }

    [Fact]
    public async Task act拒绝已删除的auto_delivery()
    {
        var handler = new McpProtocolHandler(new RecordingBridge(), () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"delivery":"auto","steps":[{"action":"click","elementId":5}]}}}
            """), CancellationToken.None);

        Assert.NotNull(response!["error"]);
        Assert.Contains(
            "delivery",
            response["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task act中途无效delivery保留已完成步骤()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_uia_invoke"] = JsonSerializer.SerializeToElement(new
        {
            elementId = 5,
            action = "click",
            ok = true
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"steps":[{"action":"click","elementId":5},{"action":"click","elementId":6,"delivery":"auto"}]}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = response["result"]!["structuredContent"]!;
        Assert.Equal("invalid_arguments", payload["errorCode"]!.GetValue<string>());
        Assert.Equal(1, payload["failedStep"]!.GetValue<int>());
        Assert.Single(payload["steps"]!.AsArray());
        Assert.Equal(0, payload["steps"]![0]!["index"]!.GetValue<int>());
    }

    [Fact]
    public async Task act步骤windowId的模态对话框阻止后台动作()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new object[]
            {
                new
                {
                    windowId = 10,
                    processId = 123,
                    title = "主窗口",
                    className = "MainWindow",
                    visible = true,
                    bounds = new { left = 0, top = 0, width = 800, height = 600 }
                },
                new
                {
                    windowId = 11,
                    processId = 123,
                    title = "另存为",
                    className = "#32770",
                    visible = true,
                    ownerWindowId = 10,
                    bounds = new { left = 50, top = 50, width = 300, height = 200 }
                }
            },
            count = 2
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"delivery":"background","steps":[{"action":"click","elementId":5,"windowId":10}]}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = response["result"]!["structuredContent"]!;
        Assert.Equal("blocked_by_modal_dialog", payload["errorCode"]!.GetValue<string>());
        Assert.Equal(0, payload["failedStep"]!.GetValue<int>());
        Assert.DoesNotContain("desktop_uia_invoke", bridge.Operations);
    }

    [Fact]
    public async Task doctor把未知工具归入固定指标项()
    {
        var handler = new McpProtocolHandler(new RecordingBridge(), () => "DesktopTwin.AgentControl.test");
        await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"bogus_one","arguments":{}}}
            """), CancellationToken.None);
        await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"bogus_two","arguments":{}}}
            """), CancellationToken.None);

        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"desktop_doctor","arguments":{}}}
            """), CancellationToken.None);

        var payload = GetToolPayloadFromResponse(response!);
        var tools = payload["metrics"]!["tools"]!.AsArray();
        Assert.Contains(tools, node => node!["tool"]!.GetValue<string>() == "invalid_tool");
        Assert.DoesNotContain(
            tools,
            node => node!["tool"]!.GetValue<string>().StartsWith("bogus", StringComparison.Ordinal));
    }

    [Fact]
    public async Task window_list透传可控制性与后台投递字段()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new object[]
            {
                new
                {
                    windowId = 10,
                    processId = 123,
                    title = "Chat",
                    className = "Chrome_WidgetWin_1",
                    visible = true,
                    appKind = "chromium",
                    controllable = "no",
                    backgroundDelivery = new
                    {
                        click = "unsupported",
                        text = "unsupported"
                    },
                    bounds = new { left = 0, top = 0, width = 800, height = 600 }
                }
            },
            count = 1
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_window_list","arguments":{}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = GetToolPayloadFromResponse(response!);
        var window = payload["windows"]![0]!;
        Assert.Equal("chromium", window["appKind"]!.GetValue<string>());
        Assert.Equal("no", window["controllable"]!.GetValue<string>());
        Assert.Equal("unsupported", window["backgroundDelivery"]!["click"]!.GetValue<string>());
        Assert.Equal("unsupported", window["backgroundDelivery"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task act按键焦点切换时不会误判为已验证()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_keyboard_key"] = JsonSerializer.SerializeToElement(new { ok = true });
        var before = JsonSerializer.SerializeToElement(new
        {
            info = new
            {
                foregroundWindowId = 10,
                virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
            },
            focus = new
            {
                found = true,
                element = new { elementId = 5, name = "A", value = "a" }
            }
        });
        var after = JsonSerializer.SerializeToElement(new
        {
            info = new
            {
                foregroundWindowId = 10,
                virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
            },
            focus = new
            {
                found = true,
                element = new { elementId = 6, name = "B", value = "b" }
            }
        });
        bridge.ResultQueues["desktop_get_focus_state"] = new Queue<JsonElement>(new[] { before, after });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"windowId":10,"ensureForeground":false,"steps":[{"action":"key","key":"a"}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = GetToolPayloadFromResponse(response);
        Assert.Equal("unverifiable", payload["steps"]![0]!["effect"]!.GetValue<string>());
    }

    [Fact]
    public async Task procedure删除校验内容名称且force可清理损坏文件()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dt-proc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "foo.json");
            File.WriteAllText(path, """{"name":"bar","version":1,"steps":[]}""");
            var store = new McpProcedureStore(directory);
            var handler = new McpProtocolHandler(
                new RecordingBridge(),
                () => "DesktopTwin.AgentControl.test",
                procedureStore: store);

            var response = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_procedure_delete","arguments":{"name":"foo"}}}
                """), CancellationToken.None);
            Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
            Assert.Equal(
                "procedure_invalid",
                response["result"]!["structuredContent"]!["code"]!.GetValue<string>());
            Assert.True(File.Exists(path));

            var forced = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desktop_procedure_delete","arguments":{"name":"foo","force":true}}}
                """), CancellationToken.None);
            Assert.False(forced!["result"]!["isError"]!.GetValue<bool>());
            var payload = GetToolPayloadFromResponse(forced);
            Assert.True(payload["deleted"]!.GetValue<bool>());
            Assert.True(payload["forced"]!.GetValue<bool>());
            Assert.False(File.Exists(path));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task procedure录制无法保存时可放弃()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dt-rec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var blocker = Path.Combine(directory, "blocked");
        File.WriteAllText(blocker, "x");
        try
        {
            var store = new McpProcedureStore(blocker);
            var handler = new McpProtocolHandler(
                new RecordingBridge(),
                () => "DesktopTwin.AgentControl.test",
                procedureStore: store);

            var start = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_procedure_record_start","arguments":{"name":"demo"}}}
                """), CancellationToken.None);
            Assert.False(start!["result"]!["isError"]!.GetValue<bool>());

            var recordedAct = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"desktop_act","arguments":{"steps":[{"action":"wait","milliseconds":1}]}}}
                """), CancellationToken.None);
            Assert.False(recordedAct!["result"]!["isError"]!.GetValue<bool>());

            var stop = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desktop_procedure_record_stop","arguments":{}}}
                """), CancellationToken.None);
            Assert.True(stop!["result"]!["isError"]!.GetValue<bool>());
            Assert.Equal(
                "procedure_save_failed",
                stop["result"]!["structuredContent"]!["code"]!.GetValue<string>());
            Assert.True(stop["result"]!["structuredContent"]!["canDiscard"]!.GetValue<bool>());

            var discard = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"desktop_procedure_record_stop","arguments":{"discard":true}}}
                """), CancellationToken.None);
            Assert.False(discard!["result"]!["isError"]!.GetValue<bool>());
            Assert.True(GetToolPayloadFromResponse(discard)["discarded"]!.GetValue<bool>());

            var restart = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"desktop_procedure_record_start","arguments":{"name":"demo2"}}}
                """), CancellationToken.None);
            Assert.False(restart!["result"]!["isError"]!.GetValue<bool>());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task observe按Unicode码点限制query长度()
    {
        var handler = new McpProtocolHandler(new RecordingBridge(), () => "DesktopTwin.AgentControl.test");
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "desktop_observe",
                ["arguments"] = new JsonObject
                {
                    ["query"] = string.Concat(Enumerable.Repeat("😀", 201))
                }
            }
        };

        var response = await handler.HandleAsync(request, CancellationToken.None);
        Assert.NotNull(response!["error"]);
        Assert.Contains(
            "200",
            response["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task browser_list读取状态失败时不覆盖原文件()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dt-br-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var statePath = Path.Combine(directory, "browsers.json");
        File.WriteAllText(statePath, "{ invalid json");
        try
        {
            var handler = new McpProtocolHandler(
                new RecordingBridge(),
                () => "DesktopTwin.AgentControl.test",
                browserStatePath: statePath);
            var response = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_browser_list","arguments":{}}}
                """), CancellationToken.None);

            Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
            var payload = GetToolPayloadFromResponse(response);
            Assert.False(payload["statePersisted"]!.GetValue<bool>());
            Assert.Contains(
                "读取浏览器状态失败",
                payload["warnings"]![0]!.GetValue<string>());
            Assert.Equal("{ invalid json", File.ReadAllText(statePath));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task browser_list读取成功后清理旧恢复文件()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dt-br2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var statePath = Path.Combine(directory, "browsers.json");
        var recovery = statePath + ".recovery-old";
        var currentRecovery = statePath + ".recovery";
        File.WriteAllText(statePath, "[]");
        File.WriteAllText(recovery, "old");
        File.WriteAllText(currentRecovery, "old");
        try
        {
            var handler = new McpProtocolHandler(
                new RecordingBridge(),
                () => "DesktopTwin.AgentControl.test",
                browserStatePath: statePath);
            var response = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_browser_list","arguments":{}}}
                """), CancellationToken.None);

            Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
            Assert.False(File.Exists(recovery));
            Assert.False(File.Exists(currentRecovery));
            Assert.Equal("[]", File.ReadAllText(statePath));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task process_launch等待超时后指标记为失败()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_process_launch"] = JsonSerializer.SerializeToElement(new { processId = 99 });
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = Array.Empty<object>(),
            count = 0
        });
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");

        var launch = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_process_launch","arguments":{"target":"C:\\Windows\\System32\\notepad.exe","waitForWindow":{"titleContains":"x"},"waitTimeoutMs":100}}}
            """), CancellationToken.None);
        Assert.True(launch!["result"]!["isError"]!.GetValue<bool>());

        var doctor = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desktop_doctor","arguments":{}}}
            """), CancellationToken.None);
        var payload = GetToolPayloadFromResponse(doctor!);
        var stat = payload["metrics"]!["tools"]!.AsArray()
            .First(node => node!["tool"]!.GetValue<string>() == "desktop_process_launch");
        Assert.True(stat!["failures"]!.GetValue<long>() >= 1);
    }

    [Fact]
    public async Task act后台帧点击把屏幕坐标换算为客户区坐标()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
        });
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 10,
                    title = "测试",
                    bounds = new { left = 0, top = 0, width = 500, height = 400 },
                    clientBounds = new { left = 5, top = 30, width = 480, height = 350 }
                }
            },
            count = 1
        });
        bridge.Results["desktop_screenshot"] = JsonSerializer.SerializeToElement(new
        {
            width = 480,
            height = 350,
            left = 5,
            top = 30,
            mimeType = "image/png",
            data = Convert.ToBase64String(new byte[] { 1, 2, 3 })
        });
        bridge.Results["desktop_mouse_click"] = JsonSerializer.SerializeToElement(new { ok = true });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var shot = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{"windowId":10}}}
            """), CancellationToken.None);
        var frameId = shot!["result"]!["structuredContent"]!["frameId"]!.GetValue<string>();

        var act = await handler.HandleAsync(JsonNode.Parse(
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"desktop_act\",\"arguments\":{\"frameId\":\""
            + frameId
            + "\",\"delivery\":\"background\",\"steps\":[{\"action\":\"click\",\"x\":105,\"y\":130}]}}}"),
            CancellationToken.None);

        Assert.False(act!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_mouse_click"];
        Assert.Equal(100, arguments.GetProperty("x").GetInt32());
        Assert.Equal(100, arguments.GetProperty("y").GetInt32());
        Assert.Equal(10, arguments.GetProperty("windowId").GetInt64());
    }

    [Fact]
    public async Task wait进程查询失败时不会误判已退出()
    {
        var bridge = new RecordingBridge { FailureCode = "agent_timeout" };
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_wait_until","arguments":{"process":{"processId":99,"absent":true},"timeoutMs":300,"intervalMs":50}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains(
            "wait_timeout",
            response["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task process_launch的waitForWindow子字段类型错误被拒绝()
    {
        var bridge = new RecordingBridge();
        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_process_launch","arguments":{"target":"C:\\Windows\\System32\\notepad.exe","waitForWindow":{"processId":"42"}}}}
            """), CancellationToken.None);

        Assert.Equal(-32602, response!["error"]!["code"]!.GetValue<int>());
        Assert.DoesNotContain("desktop_window_list", bridge.Operations);
    }

    [Fact]
    public async Task process_launch稳定性未达到时返回window_not_stable()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_process_launch"] = JsonSerializer.SerializeToElement(new
        {
            processId = 123
        });
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 10,
                    processId = 123,
                    title = "Notepad",
                    className = "Notepad",
                    visible = true,
                    bounds = new { left = 0, top = 0, width = 400, height = 300 },
                    clientBounds = new { left = 0, top = 0, width = 400, height = 300 }
                }
            },
            count = 1
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_process_launch","arguments":{"target":"C:\\Windows\\System32\\notepad.exe","waitForWindow":{"className":"Notepad"},"stabilityMs":5000,"waitTimeoutMs":600}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        var structured = response["result"]!["structuredContent"]!;
        Assert.Equal("window_not_stable", structured["waitErrorCode"]!.GetValue<string>());
        Assert.False(structured["windowStable"]!.GetValue<bool>());
    }

    [Fact]
    public async Task wait支持等待进程退出()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_process_list"] = JsonSerializer.SerializeToElement(new
        {
            processes = Array.Empty<object>(),
            count = 0
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_wait_until","arguments":{"process":{"processId":99,"absent":true},"timeoutMs":1000}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = GetToolPayloadFromResponse(response!);
        Assert.True(payload["processAbsent"]!.GetValue<bool>());
        Assert.Equal(99, payload["processId"]!.GetValue<int>());
    }

    [Fact]
    public async Task mouse_button转发按下与释放()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_mouse_button"] = JsonSerializer.SerializeToElement(new
        {
            button = "left",
            action = "down"
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_mouse_button","arguments":{"button":"left","action":"down"}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_mouse_button"];
        Assert.Equal("left", arguments.GetProperty("button").GetString());
        Assert.Equal("down", arguments.GetProperty("action").GetString());
    }

    [Fact]
    public async Task act的mouse_button步骤使用actionName()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_mouse_button"] = JsonSerializer.SerializeToElement(new
        {
            button = "right",
            action = "down"
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"steps":[{"action":"mouse_button","actionName":"down","button":"right"}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_mouse_button"];
        Assert.Equal("right", arguments.GetProperty("button").GetString());
        Assert.Equal("down", arguments.GetProperty("action").GetString());
    }

    [Fact]
    public async Task act后台点击转发delivery且不读取焦点()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_uia_invoke"] = JsonSerializer.SerializeToElement(new
        {
            elementId = 5,
            action = "click",
            delivery = "background",
            ok = true
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"delivery":"background","steps":[{"action":"click","elementId":5}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_uia_invoke"];
        Assert.Equal("background", arguments.GetProperty("delivery").GetString());
        var payload = GetToolPayloadFromResponse(response!);
        Assert.Equal("background", payload["steps"]![0]!["delivery"]!.GetValue<string>());
        Assert.Equal("unverifiable", payload["steps"]![0]!["effect"]!.GetValue<string>());
        Assert.DoesNotContain("desktop_get_focus_state", bridge.Operations);
        Assert.DoesNotContain("desktop_window_focus", bridge.Operations);
    }

    [Fact]
    public async Task process_launch多窗口都不属于启动进程时返回歧义()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_process_launch"] = JsonSerializer.SerializeToElement(new
        {
            processId = 555
        });
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 1,
                    processId = 123,
                    title = "Notepad",
                    className = "Notepad",
                    visible = true,
                    bounds = new { left = 0, top = 0, width = 400, height = 300 }
                },
                new
                {
                    windowId = 2,
                    processId = 999,
                    title = "Notepad",
                    className = "Notepad",
                    visible = true,
                    bounds = new { left = 0, top = 0, width = 400, height = 300 }
                }
            },
            count = 2
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_process_launch","arguments":{"target":"C:\\Windows\\System32\\notepad.exe","waitForWindow":{"className":"Notepad"},"waitTimeoutMs":600}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            "ambiguous_window_target",
            response["result"]!["structuredContent"]!["waitErrorCode"]!.GetValue<string>());
    }

    [Fact]
    public async Task process_launch不接受不属于启动进程的唯一同名窗口()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_process_launch"] = JsonSerializer.SerializeToElement(new
        {
            processId = 555
        });
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 77,
                    processId = 999,
                    title = "Notepad",
                    className = "Notepad",
                    visible = true,
                    bounds = new { left = 0, top = 0, width = 400, height = 300 }
                }
            },
            count = 1
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_process_launch","arguments":{"target":"C:\\Windows\\System32\\notepad.exe","waitForWindow":{"className":"Notepad"},"waitTimeoutMs":100}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = response["result"]!["structuredContent"]!;
        Assert.Equal(555, payload["processId"]!.GetValue<int>());
        Assert.Equal("window_not_found", payload["waitErrorCode"]!.GetValue<string>());
        Assert.True(payload["waitTimedOut"]!.GetValue<bool>());
        Assert.Null(payload["window"]);
    }

    [Fact]
    public async Task process_launch未返回PID时不接受已有同名窗口()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_process_launch"] = JsonSerializer.SerializeToElement(new
        {
            started = true
        });
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 77,
                    processId = 999,
                    title = "Notepad",
                    className = "Notepad",
                    visible = true,
                    bounds = new { left = 0, top = 0, width = 400, height = 300 }
                }
            },
            count = 1
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_process_launch","arguments":{"target":"C:\\Windows\\System32\\notepad.exe","waitForWindow":{"className":"Notepad"},"waitTimeoutMs":100}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = response["result"]!["structuredContent"]!;
        Assert.True(payload["started"]!.GetValue<bool>());
        Assert.Equal("window_target_unverified", payload["waitErrorCode"]!.GetValue<string>());
        Assert.Null(payload["window"]);
        Assert.DoesNotContain("desktop_window_list", bridge.Operations);
    }

    [Fact]
    public async Task observe返回目标窗口的弹窗()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 10,
                    processId = 123,
                    title = "Notepad",
                    className = "Notepad",
                    visible = true,
                    ownerWindowId = 0,
                    bounds = new { left = 0, top = 0, width = 400, height = 300 }
                },
                new
                {
                    windowId = 11,
                    processId = 123,
                    title = "另存为",
                    className = "#32770",
                    visible = true,
                    ownerWindowId = 10,
                    bounds = new { left = 50, top = 50, width = 300, height = 200 }
                }
            },
            count = 2
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_observe","arguments":{"windowId":10,"includeScreenshot":false,"includeUia":false,"includeFocus":false}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = GetToolPayloadFromResponse(response!);
        Assert.Single(payload["popups"]!.AsArray());
        Assert.Equal(
            11,
            payload["popups"]![0]!["windowId"]!.GetValue<long>());
    }

    [Fact]
    public async Task act后台动作遇到模态对话框时拒绝()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 11,
                    processId = 123,
                    title = "另存为",
                    className = "#32770",
                    visible = true,
                    ownerWindowId = 10,
                    bounds = new { left = 50, top = 50, width = 300, height = 200 }
                }
            },
            count = 1
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"windowId":10,"delivery":"background","steps":[{"action":"type","elementId":5,"text":"x"}]}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            "blocked_by_modal_dialog",
            response["result"]!["structuredContent"]!["code"]!.GetValue<string>());
        Assert.DoesNotContain("desktop_keyboard_type", bridge.Operations);
    }

    [Fact]
    public async Task act后台输入需要elementId()
    {
        var handler = new McpProtocolHandler(new RecordingBridge(), () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"delivery":"background","steps":[{"action":"type","text":"x"}]}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("elementId", response["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task act后台输入元素时转发delivery并验证文本()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_keyboard_type"] = JsonSerializer.SerializeToElement(new
        {
            length = 2,
            delivery = "background",
            method = "postMessage",
            ok = true
        });
        bridge.Results["desktop_uia_get_text"] = JsonSerializer.SerializeToElement(new
        {
            text = "ok",
            source = "textPattern"
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"delivery":"background","steps":[{"action":"type","elementId":5,"text":"ok"}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_keyboard_type"];
        Assert.Equal("background", arguments.GetProperty("delivery").GetString());
        var payload = GetToolPayloadFromResponse(response!);
        Assert.Equal("confirmed", payload["steps"]![0]!["effect"]!.GetValue<string>());
    }

    [Fact]
    public async Task mouse_click后台点击转发delivery与windowId()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_mouse_click"] = JsonSerializer.SerializeToElement(new
        {
            x = 10,
            y = 20,
            button = "left",
            clicks = 1,
            windowId = 5,
            delivery = "background"
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_mouse_click","arguments":{"windowId":5,"x":10,"y":20,"delivery":"background"}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_mouse_click"];
        Assert.Equal("background", arguments.GetProperty("delivery").GetString());
        Assert.Equal(5, arguments.GetProperty("windowId").GetInt32());
    }

    [Fact]
    public void procedure_store保存列出读取删除()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-proc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new McpProcedureStore(directory);
            var procedure = new McpProcedure
            {
                Name = "demo",
                Steps =
                {
                    new McpProcedureStep
                    {
                        Type = "wait",
                        Arguments = new JsonObject { ["timeoutMs"] = 100 }
                    }
                }
            };

            store.Save(procedure);
            var list = store.List();
            Assert.Single(list);
            Assert.Equal("demo", list[0].Name);
            Assert.Equal(1, list[0].StepCount);
            Assert.Single(store.LoadOrThrow("demo").Steps);
            Assert.True(store.Delete("demo"));
            Assert.False(store.Exists("demo"));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public void procedure_store未授权覆盖时保留旧文件()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-proc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new McpProcedureStore(directory);
            store.Save(new McpProcedure
            {
                Name = "demo",
                Description = "旧流程",
                Steps =
                {
                    new McpProcedureStep
                    {
                        Type = "wait",
                        Arguments = new JsonObject { ["timeoutMs"] = 100 }
                    }
                }
            });

            var conflict = Assert.Throws<McpProcedureException>(() => store.Save(new McpProcedure
            {
                Name = "demo",
                Description = "新流程",
                Steps =
                {
                    new McpProcedureStep
                    {
                        Type = "wait",
                        Arguments = new JsonObject { ["timeoutMs"] = 200 }
                    }
                }
            }, overwrite: false));

            Assert.Equal("procedure_exists", conflict.Code);
            var loaded = store.LoadOrThrow("demo");
            Assert.Equal("旧流程", loaded.Description);
            Assert.Equal(100, loaded.Steps[0].Arguments["timeoutMs"]!.GetValue<int>());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public async Task procedure未授权覆盖录制在保存时报告冲突()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-rec-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new McpProcedureStore(directory);
            var handler = new McpProtocolHandler(
                new RecordingBridge(),
                () => "DesktopTwin.AgentControl.test",
                procedureStore: store);

            var start = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_procedure_record_start","arguments":{"name":"demo","overwrite":false}}}
                """), CancellationToken.None);
            Assert.False(start!["result"]!["isError"]!.GetValue<bool>());

            var recordedAct = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desktop_act","arguments":{"steps":[{"action":"wait","milliseconds":1}]}}}
                """), CancellationToken.None);
            Assert.False(recordedAct!["result"]!["isError"]!.GetValue<bool>());

            store.Save(new McpProcedure
            {
                Name = "demo",
                Description = "并发写入的流程",
                Steps =
                {
                    new McpProcedureStep
                    {
                        Type = "wait",
                        Arguments = new JsonObject { ["timeoutMs"] = 1 }
                    }
                }
            });

            var stop = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"desktop_procedure_record_stop","arguments":{}}}
                """), CancellationToken.None);
            Assert.True(stop!["result"]!["isError"]!.GetValue<bool>());
            Assert.Equal(
                "procedure_exists",
                stop["result"]!["structuredContent"]!["code"]!.GetValue<string>());
            Assert.True(stop["result"]!["structuredContent"]!["canDiscard"]!.GetValue<bool>());
            Assert.Equal("并发写入的流程", store.LoadOrThrow("demo").Description);

            var discard = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"desktop_procedure_record_stop","arguments":{"discard":true}}}
                """), CancellationToken.None);
            Assert.False(discard!["result"]!["isError"]!.GetValue<bool>());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public async Task procedure录制act并保存()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-proc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bridge = new RecordingBridge();
            ConfigureFocus(bridge, 10);
            bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
            {
                windows = new[]
                {
                    new
                    {
                        windowId = 10,
                        processId = 42,
                        title = "Untitled - Notepad",
                        className = "Notepad",
                        visible = true,
                        bounds = new { left = 0, top = 0, width = 500, height = 400 }
                    }
                },
                count = 1
            });

            var store = new McpProcedureStore(directory);
            var handler = new McpProtocolHandler(
                bridge,
                () => "DesktopTwin.AgentControl.test",
                procedureStore: store);

            var start = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_procedure_record_start","arguments":{"name":"demo"}}}
                """), CancellationToken.None);
            Assert.False(start!["result"]!["isError"]!.GetValue<bool>());

            var act = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desktop_act","arguments":{"windowId":10,"steps":[{"action":"type","text":"hello"},{"action":"move","x":120,"y":240,"durationMs":100}]}}}
                """), CancellationToken.None);
            Assert.False(act!["result"]!["isError"]!.GetValue<bool>());

            var stop = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"desktop_procedure_record_stop","arguments":{}}}
                """), CancellationToken.None);
            Assert.False(stop!["result"]!["isError"]!.GetValue<bool>());

            var procedure = store.LoadOrThrow("demo");
            Assert.Equal(2, procedure.Steps.Count);
            var step = procedure.Steps[0];
            Assert.Equal("act", step.Type);
            Assert.Equal("type", step.Arguments["action"]!.GetValue<string>());
            Assert.Equal("hello", step.Arguments["text"]!.GetValue<string>());
            Assert.Equal("Notepad", step.Window!.ClassName);
            var moveStep = procedure.Steps[1];
            Assert.Equal("move", moveStep.Arguments["action"]!.GetValue<string>());
            Assert.Equal(120, moveStep.Arguments["x"]!.GetValue<int>());
            Assert.Equal(240, moveStep.Arguments["y"]!.GetValue<int>());
            Assert.Equal(100, moveStep.Arguments["durationMs"]!.GetValue<int>());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public async Task procedure数组参数占位符可回放()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-proc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bridge = new RecordingBridge();
            bridge.Results["desktop_keyboard_hotkey"] =
                JsonSerializer.SerializeToElement(new { ok = true });
            var store = new McpProcedureStore(directory);
            store.Save(new McpProcedure
            {
                Name = "array-param",
                Steps =
                {
                    new McpProcedureStep
                    {
                        Type = "act",
                        Arguments = JsonNode.Parse("""
                            {"action":"hotkey","keys":["{{modifier}}","{{key}}"],"holdMs":10,"delivery":"foreground"}
                            """)!.AsObject()
                    }
                }
            });
            var handler = new McpProtocolHandler(
                bridge,
                () => "DesktopTwin.AgentControl.test",
                procedureStore: store);

            var response = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_procedure_run","arguments":{"name":"array-param","parameters":{"modifier":"ctrl","key":"a"},"stopOnUnverified":false}}}
                """), CancellationToken.None);

            Assert.False(response!["result"]!["isError"]!.GetValue<bool>(), response.ToJsonString());
            var keys = bridge.ArgumentsByOperation["desktop_keyboard_hotkey"].GetProperty("keys");
            Assert.Equal(2, keys.GetArrayLength());
            Assert.Equal("ctrl", keys[0].GetString());
            Assert.Equal("a", keys[1].GetString());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public async Task procedure录制内联定位动作并保存锚点()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-proc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bridge = new RecordingBridge();
            bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
            {
                windows = new[]
                {
                    new
                    {
                        windowId = 10,
                        processId = 42,
                        title = "Untitled - Notepad",
                        className = "Notepad",
                        visible = true,
                        bounds = new { left = 0, top = 0, width = 500, height = 400 }
                    }
                },
                count = 1
            });
            bridge.ResultQueues["desktop_uia_find"] = new Queue<JsonElement>(new[]
            {
                JsonSerializer.SerializeToElement(new
                {
                    elements = new[]
                    {
                        new
                        {
                            elementId = 7,
                            name = "Save",
                            automationId = "save",
                            className = "Button",
                            controlType = "Button",
                            isPassword = false,
                            bounds = new { left = 0, top = 0, width = 10, height = 10 }
                        }
                    },
                    count = 1,
                    truncated = false
                }),
                JsonSerializer.SerializeToElement(new
                {
                    elements = new[]
                    {
                        new
                        {
                            elementId = 8,
                            name = "Password",
                            automationId = "password",
                            className = "Edit",
                            controlType = "Edit",
                            isPassword = true,
                            bounds = new { left = 0, top = 20, width = 100, height = 20 }
                        }
                    },
                    count = 1,
                    truncated = false
                })
            });
            bridge.Results["desktop_uia_invoke"] = JsonSerializer.SerializeToElement(new
            {
                elementId = 7,
                action = "click",
                ok = true
            });
            bridge.Results["desktop_keyboard_type"] = JsonSerializer.SerializeToElement(new
            {
                length = 6,
                mode = "uia"
            });

            var store = new McpProcedureStore(directory);
            var handler = new McpProtocolHandler(
                bridge,
                () => "DesktopTwin.AgentControl.test",
                procedureStore: store);

            var start = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_procedure_record_start","arguments":{"name":"inline","overwrite":true,"redactPasswords":true}}}
                """), CancellationToken.None);
            Assert.False(start!["result"]!["isError"]!.GetValue<bool>());

            var act = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desktop_act","arguments":{"windowId":10,"evidence":"none","verify":"none","steps":[{"action":"click","automationId":"save"},{"action":"type","automationId":"password","text":"secret"}]}}}
                """), CancellationToken.None);
            Assert.False(act!["result"]!["isError"]!.GetValue<bool>(), act.ToJsonString());

            var stop = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"desktop_procedure_record_stop","arguments":{}}}
                """), CancellationToken.None);
            Assert.False(stop!["result"]!["isError"]!.GetValue<bool>(), stop.ToJsonString());

            var procedure = store.LoadOrThrow("inline");
            Assert.Equal(2, procedure.Steps.Count);

            var clickStep = procedure.Steps[0];
            Assert.NotNull(clickStep.Element);
            Assert.Equal("save", clickStep.Element!.AutomationId);
            Assert.Equal("Save", clickStep.Element.Name);
            Assert.Equal("Button", clickStep.Element.ControlType);
            Assert.Null(clickStep.Arguments["elementId"]);
            Assert.Null(clickStep.Arguments["x"]);
            Assert.Null(clickStep.Arguments["y"]);
            Assert.Equal("foreground", clickStep.Arguments["delivery"]!.GetValue<string>());

            var typeStep = procedure.Steps[1];
            Assert.NotNull(typeStep.Element);
            Assert.Equal("password", typeStep.Element!.AutomationId);
            Assert.Equal("Edit", typeStep.Element.ControlType);
            Assert.True(typeStep.Element.IsPassword);
            Assert.Equal("{{password}}", typeStep.Arguments["text"]!.GetValue<string>());
            Assert.Null(typeStep.Arguments["elementId"]);

            bridge.Results["desktop_uia_find"] = JsonSerializer.SerializeToElement(new
            {
                elements = new[]
                {
                    new
                    {
                        elementId = 9,
                        name = "Save",
                        automationId = "save",
                        className = "Button",
                        controlType = "Button",
                        isPassword = false,
                        bounds = new { left = 0, top = 0, width = 10, height = 10 }
                    }
                },
                count = 1,
                truncated = false
            });
            var dryRun = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"desktop_procedure_run","arguments":{"name":"inline","dryRun":true,"parameters":{"password":"secret"}}}}
                """), CancellationToken.None);
            Assert.False(dryRun!["result"]!["isError"]!.GetValue<bool>(), dryRun.ToJsonString());
            var payload = GetToolPayloadFromResponse(dryRun);
            Assert.True(payload["steps"]![0]!["ok"]!.GetValue<bool>());
            Assert.True(payload["steps"]![1]!["ok"]!.GetValue<bool>());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public async Task procedure_dryRun解析窗口和元素()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-proc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new McpProcedureStore(directory);
            store.Save(new McpProcedure
            {
                Name = "dry",
                Steps =
                {
                    new McpProcedureStep
                    {
                        Type = "act",
                        Window = new McpWindowAnchor
                        {
                            ClassName = "Notepad",
                            Title = "Untitled - Notepad"
                        },
                        Element = new McpElementAnchor
                        {
                            ControlType = "Document",
                            Name = "Edit"
                        },
                        Arguments = new JsonObject { ["action"] = "click" }
                    }
                }
            });

            var bridge = new RecordingBridge();
            bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
            {
                windows = new[]
                {
                    new
                    {
                        windowId = 10,
                        processId = 42,
                        title = "Untitled - Notepad",
                        className = "Notepad",
                        visible = true,
                        bounds = new { left = 0, top = 0, width = 500, height = 400 }
                    }
                },
                count = 1
            });
            bridge.Results["desktop_uia_find"] = JsonSerializer.SerializeToElement(new
            {
                elements = new[] { new { elementId = 7, name = "Edit", controlType = "Document" } },
                count = 1,
                truncated = false
            });

            var handler = new McpProtocolHandler(
                bridge,
                () => "DesktopTwin.AgentControl.test",
                procedureStore: store);
            var response = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_procedure_run","arguments":{"name":"dry","dryRun":true}}}
                """), CancellationToken.None);

            Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
            var payload = GetToolPayloadFromResponse(response!);
            Assert.True(payload["steps"]![0]!["ok"]!.GetValue<bool>());
            Assert.Contains("elementId=7", payload["steps"]![0]!["resolved"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public async Task procedure标题未命中时不回退唯一同类窗口()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-proc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new McpProcedureStore(directory);
            store.Save(new McpProcedure
            {
                Name = "title-miss",
                Steps =
                {
                    new McpProcedureStep
                    {
                        Type = "act",
                        Window = new McpWindowAnchor
                        {
                            ClassName = "Notepad",
                            Title = "文档 A - 记事本"
                        },
                        Arguments = new JsonObject { ["action"] = "click" }
                    }
                }
            });

            var bridge = new RecordingBridge();
            bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
            {
                windows = new[]
                {
                    new
                    {
                        windowId = 20,
                        processId = 43,
                        title = "文档 B - 记事本",
                        className = "Notepad",
                        visible = true,
                        bounds = new { left = 0, top = 0, width = 500, height = 400 }
                    }
                },
                count = 1
            });

            var handler = new McpProtocolHandler(
                bridge,
                () => "DesktopTwin.AgentControl.test",
                procedureStore: store);
            var response = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_procedure_run","arguments":{"name":"title-miss"}}}
                """), CancellationToken.None);

            Assert.True(response!["result"]!["isError"]!.GetValue<bool>(), response.ToJsonString());
            var payload = response["result"]!["structuredContent"]!;
            Assert.False(payload["ok"]!.GetValue<bool>());
            Assert.Equal("procedure_resolve_failed", payload["errorCode"]!.GetValue<string>());
            Assert.Contains("标题未匹配", payload["steps"]![0]!["error"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public async Task procedure缺少参数时返回工具错误()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-proc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new McpProcedureStore(directory);
            store.Save(new McpProcedure
            {
                Name = "params",
                Steps =
                {
                    new McpProcedureStep
                    {
                        Type = "act",
                        Arguments = new JsonObject
                        {
                            ["action"] = "type",
                            ["text"] = "{{who}}"
                        }
                    }
                }
            });

            var handler = new McpProtocolHandler(
                new RecordingBridge(),
                () => "DesktopTwin.AgentControl.test",
                procedureStore: store);
            var response = await handler.HandleAsync(JsonNode.Parse("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_procedure_run","arguments":{"name":"params"}}}
                """), CancellationToken.None);

            Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
            Assert.Equal(
                "procedure_parameter_missing",
                response["result"]!["structuredContent"]!["code"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public async Task procedure默认不判断密码且开启后才转参数()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-proc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bridge = new RecordingBridge();
            ConfigureFocus(bridge, 10);
            bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
            {
                windows = new[]
                {
                    new
                    {
                        windowId = 10,
                        processId = 42,
                        title = "Login",
                        className = "LoginWindow",
                        visible = true,
                        bounds = new { left = 0, top = 0, width = 500, height = 400 }
                    }
                },
                count = 1
            });
            bridge.Results["desktop_uia_get"] = JsonSerializer.SerializeToElement(new
            {
                elementId = 5,
                automationId = "PasswordBox",
                name = "Password",
                className = "Edit",
                controlType = "Edit",
                isPassword = true
            });

            var store = new McpProcedureStore(directory);
            var handler = new McpProtocolHandler(
                bridge,
                () => "DesktopTwin.AgentControl.test",
                procedureStore: store);

            async Task RecordAsync(string name, bool redactPasswords)
            {
                var start = await handler.HandleAsync(JsonNode.Parse(
                    "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"desktop_procedure_record_start\",\"arguments\":{\"name\":\""
                    + name + "\",\"redactPasswords\":" + (redactPasswords ? "true" : "false") + "}}}"),
                    CancellationToken.None);
                Assert.False(start!["result"]!["isError"]!.GetValue<bool>());
                var act = await handler.HandleAsync(JsonNode.Parse("""
                    {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desktop_act","arguments":{"windowId":10,"steps":[{"action":"type","elementId":5,"text":"secret"}]}}}
                    """), CancellationToken.None);
                Assert.False(act!["result"]!["isError"]!.GetValue<bool>());
                var stop = await handler.HandleAsync(JsonNode.Parse("""
                    {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"desktop_procedure_record_stop","arguments":{}}}
                    """), CancellationToken.None);
                Assert.False(stop!["result"]!["isError"]!.GetValue<bool>());
            }

            await RecordAsync("plain", redactPasswords: false);
            var plain = store.LoadOrThrow("plain");
            Assert.Equal("secret", plain.Steps[0].Arguments["text"]!.GetValue<string>());
            Assert.False(plain.Steps[0].Element!.IsPassword);

            await RecordAsync("redacted", redactPasswords: true);
            var redacted = store.LoadOrThrow("redacted");
            Assert.Equal("{{password}}", redacted.Steps[0].Arguments["text"]!.GetValue<string>());
            Assert.True(redacted.Steps[0].Element!.IsPassword);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public async Task terminal_async可查询并停止()
    {
        var host = new RecordingHostController
        {
            Executor = async (_, _, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return McpHostResult.Success(new JsonObject());
            }
        };
        var handler = new McpProtocolHandler(new RecordingBridge(), () => null, host);
        var start = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_terminal_exec","arguments":{"command":"ping -n 60 127.0.0.1","async":true}}}
            """), CancellationToken.None);
        var startPayload = GetToolPayloadFromResponse(start!);
        var operationId = startPayload["operationId"]!.GetValue<string>();
        Assert.Equal("running", startPayload["state"]!.GetValue<string>());

        var status = await handler.HandleAsync(JsonNode.Parse(
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"desktop_status\",\"arguments\":{\"operationId\":\""
            + operationId + "\"}}}"), CancellationToken.None);
        Assert.Equal("running", GetToolPayloadFromResponse(status!)["state"]!.GetValue<string>());

        var stop = await handler.HandleAsync(JsonNode.Parse(
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"desktop_terminal_stop\",\"arguments\":{\"operationId\":\""
            + operationId + "\",\"waitMs\":1000}}}"), CancellationToken.None);
        Assert.False(stop!["result"]!["isError"]!.GetValue<bool>());
        var stopPayload = GetToolPayloadFromResponse(stop!);
        Assert.True(stopPayload["stopped"]!.GetValue<bool>());
        Assert.Equal("cancelled", stopPayload["state"]!.GetValue<string>());

        var after = await handler.HandleAsync(JsonNode.Parse(
            "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"desktop_status\",\"arguments\":{\"operationId\":\""
            + operationId + "\"}}}"), CancellationToken.None);
        Assert.Equal("cancelled", GetToolPayloadFromResponse(after!)["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task terminal_async并发上限为10()
    {
        var host = new RecordingHostController
        {
            Executor = async (_, _, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return McpHostResult.Success(new JsonObject());
            }
        };
        var handler = new McpProtocolHandler(new RecordingBridge(), () => null, host);
        var operationIds = new List<string>();
        for (var index = 0; index < 10; index++)
        {
            var response = await handler.HandleAsync(JsonNode.Parse(
                "{\"jsonrpc\":\"2.0\",\"id\":" + (index + 1)
                + ",\"method\":\"tools/call\",\"params\":{\"name\":\"desktop_terminal_exec\",\"arguments\":{\"command\":\"ping\",\"async\":true}}}"),
                CancellationToken.None);
            Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
            operationIds.Add(GetToolPayloadFromResponse(response)["operationId"]!.GetValue<string>());
        }

        var rejected = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":20,"method":"tools/call","params":{"name":"desktop_terminal_exec","arguments":{"command":"ping","async":true}}}
            """), CancellationToken.None);
        Assert.True(rejected!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            "operation_limit_reached",
            rejected["result"]!["structuredContent"]!["code"]!.GetValue<string>());

        foreach (var operationId in operationIds)
        {
            await handler.HandleAsync(JsonNode.Parse(
                "{\"jsonrpc\":\"2.0\",\"id\":30,\"method\":\"tools/call\",\"params\":{\"name\":\"desktop_terminal_stop\",\"arguments\":{\"operationId\":\""
                + operationId + "\",\"waitMs\":0}}}"), CancellationToken.None);
        }
    }

    [Fact]
    public void browser参数默认显示窗口且headless可切换()
    {
        var visible = McpProtocolHandler.BuildBrowserArguments(
            0,
            @"C:\profile path",
            headless: false,
            "1280,720",
            new[] { "https://example.com/a b" },
            new[] { "--lang=zh-CN" });
        Assert.Contains("--remote-debugging-port=0", visible);
        Assert.Contains(@"--user-data-dir=""C:\profile path""", visible);
        Assert.DoesNotContain("--headless=new", visible);
        Assert.Contains("--window-size=1280,720", visible);
        Assert.Contains(@"""https://example.com/a b""", visible);
        Assert.Contains("--lang=zh-CN", visible);

        var headless = McpProtocolHandler.BuildBrowserArguments(
            9222,
            @"C:\profile",
            headless: true,
            null,
            new[] { "about:blank" },
            Array.Empty<string>());
        Assert.Contains("--remote-debugging-port=9222", headless);
        Assert.Contains("--headless=new", headless);
    }

    [Fact]
    public void 浏览器端口文件解析有效端口并忽略损坏内容()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-browser-port-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Assert.Null(McpProtocolHandler.TryReadDevToolsPort(directory));

            File.WriteAllText(
                Path.Combine(directory, "DevToolsActivePort"),
                "57030\n/devtools/browser/e9cba438\n");
            Assert.Equal(57030, McpProtocolHandler.TryReadDevToolsPort(directory));

            File.WriteAllText(
                Path.Combine(directory, "DevToolsActivePort"),
                "not-a-port\n");
            Assert.Null(McpProtocolHandler.TryReadDevToolsPort(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void ConfigureFocus(RecordingBridge bridge, long foregroundWindowId)
    {
        bridge.Results["desktop_get_focus_state"] = JsonSerializer.SerializeToElement(new
        {
            info = new
            {
                foregroundWindowId,
                virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
            },
            focus = new { found = false }
        });
    }

    private static JsonNode GetToolPayloadFromResponse(JsonNode response)
    {
        var content = response["result"]!["content"]!.AsArray();
        foreach (var item in content)
        {
            if (item!["type"]!.GetValue<string>() == "text")
            {
                return JsonNode.Parse(item["text"]!.GetValue<string>())!;
            }
        }

        throw new InvalidOperationException("response has no text content");
    }

    private static McpProtocolHandler CreateHandler()
    {
        return new McpProtocolHandler(new RecordingBridge(), () => null);
    }

    [Fact]
    public async Task observe的query只返回匹配分支和祖先()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            sessionId = 3,
            foregroundWindowId = 10,
            virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
        });
        bridge.Results["desktop_uia_tree"] = JsonSerializer.SerializeToElement(new
        {
            nodes = new[]
            {
                new { elementId = 1, depth = 0, name = "窗口", controlType = "Window" },
                new { elementId = 2, depth = 1, name = "确定", controlType = "Button" },
                new { elementId = 3, depth = 2, name = "无关", controlType = "Text" },
                new { elementId = 4, depth = 1, name = "取消", controlType = "Button" }
            },
            count = 4,
            truncated = false
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_observe","arguments":{"includeScreenshot":false,"includeWindows":false,"includeFocus":false,"query":"确定"}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = GetToolPayloadFromResponse(response);
        Assert.Equal(2, payload["uia"]!["count"]!.GetValue<int>());
        Assert.Equal(1, payload["uia"]!["matched"]!.GetValue<int>());
        Assert.Equal(
            new[] { "窗口", "确定" },
            payload["uia"]!["nodes"]!.AsArray()
                .Select(node => node!["name"]!.GetValue<string>())
                .ToArray());
    }

    [Fact]
    public async Task observe的collapse折叠同角色兄弟()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            sessionId = 3,
            foregroundWindowId = 10,
            virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
        });
        bridge.Results["desktop_uia_tree"] = JsonSerializer.SerializeToElement(new
        {
            nodes = new object[]
            {
                new { elementId = 1, depth = 0, name = "列表", controlType = "List" }
            }.Concat(Enumerable.Range(0, 15).Select(i => (object)new
            {
                elementId = 10 + i,
                depth = 1,
                name = "项" + i,
                controlType = "ListItem"
            })).ToArray(),
            count = 16,
            truncated = false
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_observe","arguments":{"includeScreenshot":false,"includeWindows":false,"includeFocus":false}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = GetToolPayloadFromResponse(response);
        Assert.Equal(13, payload["uia"]!["count"]!.GetValue<int>());
        Assert.Equal(16, payload["uia"]!["totalCount"]!.GetValue<int>());
        Assert.Equal(3, payload["uia"]!["collapsedSiblings"]!.GetValue<int>());
        Assert.Equal(
            15,
            payload["uia"]!["nodes"]![0]!["collapsed"]![0]!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task act支持按名称和index选择同名控件()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_uia_find"] = JsonSerializer.SerializeToElement(new
        {
            elements = new[]
            {
                new
                {
                    elementId = 5,
                    name = "确定",
                    controlType = "Button",
                    bounds = new { left = 0, top = 0, width = 40, height = 20 }
                },
                new
                {
                    elementId = 9,
                    name = "确定",
                    controlType = "Button",
                    bounds = new { left = 0, top = 30, width = 40, height = 20 }
                }
            },
            count = 2,
            truncated = false
        });
        bridge.Results["desktop_uia_invoke"] = JsonSerializer.SerializeToElement(new
        {
            elementId = 9,
            action = "click",
            ok = true
        });
        bridge.Results["desktop_get_focus_state"] = JsonSerializer.SerializeToElement(new
        {
            info = new
            {
                foregroundWindowId = 10,
                virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
            },
            focus = new { found = false }
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"windowId":10,"steps":[{"action":"click","name":"确定","index":1}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var invokeArguments = bridge.ArgumentsByOperation["desktop_uia_invoke"];
        Assert.Equal(9, invokeArguments.GetProperty("elementId").GetInt32());
        var payload = GetToolPayloadFromResponse(response);
        Assert.Equal(9, payload["steps"]![0]!["resolvedElement"]!["elementId"]!.GetValue<int>());
    }

    [Fact]
    public async Task act同名控件index越界返回候选()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_uia_find"] = JsonSerializer.SerializeToElement(new
        {
            elements = new[]
            {
                new { elementId = 5, name = "确定", controlType = "Button" },
                new { elementId = 9, name = "确定", controlType = "Button" }
            },
            count = 2,
            truncated = false
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"windowId":10,"steps":[{"action":"click","name":"确定","index":3}]}}}
            """), CancellationToken.None);

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            "element_index_out_of_range",
            response["result"]!["structuredContent"]!["errorCode"]!.GetValue<string>());
        Assert.Equal(
            2,
            response["result"]!["structuredContent"]!["candidates"]!.AsArray().Count);
    }

    [Fact]
    public async Task 截图返回frameId且act拒绝陈旧帧()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
        });
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 10,
                    title = "测试",
                    bounds = new { left = 0, top = 0, width = 500, height = 400 },
                    clientBounds = new { left = 5, top = 30, width = 480, height = 350 }
                }
            },
            count = 1
        });
        bridge.Results["desktop_screenshot"] = JsonSerializer.SerializeToElement(new
        {
            width = 480,
            height = 350,
            left = 5,
            top = 30,
            mimeType = "image/png",
            data = Convert.ToBase64String(new byte[] { 1, 2, 3 })
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var shot = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{"windowId":10}}}
            """), CancellationToken.None);
        Assert.False(shot!["result"]!["isError"]!.GetValue<bool>());
        var frameId = shot["result"]!["structuredContent"]!["frameId"]!.GetValue<string>();
        Assert.StartsWith("fr-", frameId);

        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 10,
                    title = "测试",
                    bounds = new { left = 20, top = 50, width = 500, height = 400 },
                    clientBounds = new { left = 25, top = 80, width = 480, height = 350 }
                }
            },
            count = 1
        });

        var act = await handler.HandleAsync(JsonNode.Parse(
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"desktop_act\",\"arguments\":{\"frameId\":\""
            + frameId
            + "\",\"steps\":[{\"action\":\"wait\",\"milliseconds\":1}]}}}"), CancellationToken.None);

        Assert.True(act!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            "frame_stale",
            act["result"]!["structuredContent"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task act把帧窗口几何随坐标动作发给代理()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
        });
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 10,
                    title = "测试",
                    bounds = new { left = 0, top = 0, width = 500, height = 400 },
                    clientBounds = new { left = 5, top = 30, width = 480, height = 350 }
                }
            },
            count = 1
        });
        bridge.Results["desktop_screenshot"] = JsonSerializer.SerializeToElement(new
        {
            width = 480,
            height = 350,
            left = 5,
            top = 30,
            mimeType = "image/png",
            data = Convert.ToBase64String(new byte[] { 1, 2, 3 })
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var shot = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{"windowId":10}}}
            """), CancellationToken.None);
        var frameId = shot!["result"]!["structuredContent"]!["frameId"]!.GetValue<string>();

        var act = await handler.HandleAsync(JsonNode.Parse(
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"desktop_act\",\"arguments\":{\"frameId\":\""
            + frameId
            + "\",\"steps\":[{\"action\":\"click\",\"x\":100,\"y\":100}]}}}"), CancellationToken.None);

        Assert.False(act!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_mouse_click"];
        Assert.Equal(10, arguments.GetProperty("expectedWindowId").GetInt64());
        Assert.Equal(5, arguments.GetProperty("expectedWindowLeft").GetInt32());
        Assert.Equal(30, arguments.GetProperty("expectedWindowTop").GetInt32());
        Assert.Equal(480, arguments.GetProperty("expectedWindowWidth").GetInt32());
        Assert.Equal(350, arguments.GetProperty("expectedWindowHeight").GetInt32());
    }

    [Fact]
    public async Task textOnly截图返回文本说明且不调用代理()
    {
        var bridge = new RecordingBridge();
        var handler = new McpProtocolHandler(
            bridge,
            () => "DesktopTwin.AgentControl.test",
            textOnly: true);

        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = GetToolPayloadFromResponse(response);
        Assert.True(payload["textOnly"]!.GetValue<bool>());
        Assert.DoesNotContain(
            response["result"]!["content"]!.AsArray(),
            node => node!["type"]!.GetValue<string>() == "image");
        Assert.DoesNotContain("desktop_screenshot", bridge.Operations);
    }

    [Fact]
    public async Task textOnly观察不请求截图并在状态中标记()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 },
            sessionId = 3
        });
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = Array.Empty<object>(),
            count = 0
        });
        bridge.Results["desktop_uia_tree"] = JsonSerializer.SerializeToElement(new
        {
            nodes = Array.Empty<object>(),
            count = 0
        });

        var handler = new McpProtocolHandler(
            bridge,
            () => "DesktopTwin.AgentControl.test",
            textOnly: true);

        var observe = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_observe","arguments":{"includeImage":"always","includeFocus":false,"includeUia":false,"includeWindows":false}}}
            """), CancellationToken.None);

        Assert.False(observe!["result"]!["isError"]!.GetValue<bool>());
        Assert.DoesNotContain("desktop_screenshot", bridge.Operations);
        var payload = GetToolPayloadFromResponse(observe);
        Assert.Null(payload["screenshot"]);

        var status = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desktop_status","arguments":{}}}
            """), CancellationToken.None);
        Assert.True(GetToolPayloadFromResponse(status!)["textOnly"]!.GetValue<bool>());
    }

    [Fact]
    public async Task 区域截图帧拒绝帧外坐标()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_screenshot"] = JsonSerializer.SerializeToElement(new
        {
            width = 100,
            height = 100,
            left = 0,
            top = 0,
            mimeType = "image/png",
            data = Convert.ToBase64String(new byte[] { 1, 2, 3 })
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var shot = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{"left":0,"top":0,"width":100,"height":100}}}
            """), CancellationToken.None);
        var frameId = shot!["result"]!["structuredContent"]!["frameId"]!.GetValue<string>();
        Assert.False(
            shot["result"]!["structuredContent"]!["clickable"]!.GetValue<bool>());

        var act = await handler.HandleAsync(JsonNode.Parse(
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"desktop_act\",\"arguments\":{\"frameId\":\""
            + frameId
            + "\",\"steps\":[{\"action\":\"click\",\"x\":500,\"y\":500}]}}}"), CancellationToken.None);

        Assert.True(act!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            "coordinate_outside_frame",
            act["result"]!["structuredContent"]!["errorCode"]!.GetValue<string>());
    }

    [Fact]
    public async Task act证据读回控件状态变化()
    {
        var bridge = new RecordingBridge();
        bridge.ResultQueues["desktop_uia_state"] = new Queue<JsonElement>(new[]
        {
            JsonSerializer.SerializeToElement(new
            {
                elementId = 5,
                name = "开关",
                controlType = "Button",
                hasComparableState = true,
                toggleState = "Off",
                isEnabled = true,
                bounds = new { left = 10, top = 10, width = 40, height = 20 }
            }),
            JsonSerializer.SerializeToElement(new
            {
                elementId = 5,
                name = "开关",
                controlType = "Button",
                hasComparableState = true,
                toggleState = "On",
                isEnabled = true,
                bounds = new { left = 10, top = 10, width = 40, height = 20 }
            })
        });
        bridge.Results["desktop_uia_invoke"] = JsonSerializer.SerializeToElement(new
        {
            elementId = 5,
            action = "click",
            ok = true
        });
        bridge.Results["desktop_get_focus_state"] = JsonSerializer.SerializeToElement(new
        {
            info = new
            {
                foregroundWindowId = 10,
                virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
            },
            focus = new { found = false }
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"steps":[{"action":"click","elementId":5}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = GetToolPayloadFromResponse(response);
        var step = payload["steps"]![0]!;
        Assert.Equal("confirmed", step["effect"]!.GetValue<string>());
        Assert.Equal(
            new[] { "toggleState" },
            step["evidence"]!["element"]!["changed"]!.AsArray()
                .Select(node => node!.GetValue<string>())
                .ToArray());
        Assert.Equal(
            2,
            bridge.Operations.Count(operation => operation == "desktop_uia_state"));
    }

    [Fact]
    public async Task act点击后返回同进程新窗口候选()
    {
        var bridge = new RecordingBridge();
        bridge.ResultQueues["desktop_window_list"] = new Queue<JsonElement>(new[]
        {
            JsonSerializer.SerializeToElement(new
            {
                windows = new[]
                {
                    new
                    {
                        windowId = 10,
                        processId = 42,
                        title = "主窗口",
                        className = "Main",
                        visible = true,
                        bounds = new { left = 0, top = 0, width = 400, height = 300 }
                    }
                },
                count = 1
            }),
            JsonSerializer.SerializeToElement(new
            {
                windows = new object[]
                {
                    new
                    {
                        windowId = 10,
                        processId = 42,
                        title = "主窗口",
                        className = "Main",
                        visible = true,
                        bounds = new { left = 0, top = 0, width = 400, height = 300 }
                    },
                    new
                    {
                        windowId = 11,
                        processId = 42,
                        ownerWindowId = 10,
                        title = "弹窗",
                        className = "Popup",
                        visible = true,
                        bounds = new { left = 50, top = 50, width = 200, height = 100 }
                    }
                },
                count = 2
            })
        });
        bridge.Results["desktop_uia_invoke"] = JsonSerializer.SerializeToElement(new
        {
            elementId = 5,
            action = "click",
            ok = true
        });
        bridge.Results["desktop_get_focus_state"] = JsonSerializer.SerializeToElement(new
        {
            info = new
            {
                foregroundWindowId = 10,
                virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
            },
            focus = new { found = false }
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"windowId":10,"steps":[{"action":"click","elementId":5}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = GetToolPayloadFromResponse(response);
        var candidates = payload["steps"]![0]!["newWindowCandidates"]!.AsArray();
        Assert.Single(candidates);
        Assert.Equal(11, candidates[0]!["windowId"]!.GetValue<int>());
        Assert.Equal(10, candidates[0]!["ownerWindowId"]!.GetValue<int>());
    }

    [Fact]
    public async Task doctor输出工具调用画像()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            sessionId = 3,
            foregroundWindowId = 10,
            virtualScreen = new { left = 0, top = 0, width = 1280, height = 720 }
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_status","arguments":{}}}
            """), CancellationToken.None);
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desktop_doctor","arguments":{}}}
            """), CancellationToken.None);

        var payload = GetToolPayloadFromResponse(response!);
        Assert.True(payload["metrics"]!["totals"]!["count"]!.GetValue<long>() >= 1);
        var tools = payload["metrics"]!["tools"]!.AsArray();
        Assert.Contains(tools, node =>
            node!["tool"]!.GetValue<string>() == "desktop_status");
    }

    [Fact]
    public async Task act转发后台最小化警告()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_uia_invoke"] = JsonSerializer.SerializeToElement(new
        {
            elementId = 5,
            action = "click",
            delivery = "background",
            ok = true,
            warning = "目标窗口已最小化，后台点击/输入可能不生效。"
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"windowId":10,"delivery":"background","steps":[{"action":"click","elementId":5}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = GetToolPayloadFromResponse(response);
        Assert.Contains(
            "最小化",
            payload["steps"]![0]!["warning"]!.GetValue<string>());
    }

    [Fact]
    public async Task 截图放大返回映射和网格元数据()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_screenshot"] = JsonSerializer.SerializeToElement(new
        {
            width = 400,
            height = 240,
            left = 10,
            top = 20,
            scaleX = 0.25,
            scaleY = 0.25,
            screenWidth = 100,
            screenHeight = 60,
            zoom = 4,
            grid = true,
            gridStep = 40,
            gridStepScreen = 10,
            mimeType = "image/png",
            data = Convert.ToBase64String(new byte[] { 1, 2, 3 })
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_screenshot","arguments":{"left":10,"top":20,"width":100,"height":60,"zoom":4,"grid":true}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var payload = response["result"]!["structuredContent"]!;
        Assert.Equal(4, payload["zoom"]!.GetValue<int>());
        Assert.True(payload["grid"]!.GetValue<bool>());
        Assert.Equal(40, payload["gridStep"]!.GetValue<int>());
        Assert.Equal(0.25, payload["coordinateSpace"]!["imageToScreenX"]!.GetValue<double>());
        Assert.Equal(400, payload["coordinateSpace"]!["image"]!["width"]!.GetValue<int>());
    }

    [Fact]
    public async Task act的move步骤转发坐标和时长()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_mouse_move"] = JsonSerializer.SerializeToElement(new
        {
            x = 120,
            y = 240,
            durationMs = 200,
            steps = 14,
            elapsedMs = 205
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_act","arguments":{"steps":[{"action":"move","x":120,"y":240,"durationMs":200}]}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_mouse_move"];
        Assert.Equal(120, arguments.GetProperty("x").GetInt32());
        Assert.Equal(240, arguments.GetProperty("y").GetInt32());
        Assert.Equal(200, arguments.GetProperty("durationMs").GetInt32());
    }

    [Fact]
    public async Task uia_get可按需读取文本()
    {
        var bridge = new RecordingBridge();
        bridge.Results["desktop_uia_get"] = JsonSerializer.SerializeToElement(new
        {
            elementId = 5,
            name = "编辑框",
            text = "hello",
            textSource = "valuePattern"
        });

        var handler = new McpProtocolHandler(bridge, () => "DesktopTwin.AgentControl.test");
        var response = await handler.HandleAsync(JsonNode.Parse("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_uia_get","arguments":{"elementId":5,"includeText":true,"maxLength":100}}}
            """), CancellationToken.None);

        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        var arguments = bridge.ArgumentsByOperation["desktop_uia_get"];
        Assert.True(arguments.GetProperty("includeText").GetBoolean());
        Assert.Equal(100, arguments.GetProperty("maxLength").GetInt32());
        var payload = GetToolPayloadFromResponse(response);
        Assert.Equal("hello", payload["text"]!.GetValue<string>());
    }

    private sealed class RecordingHostController : IMcpHostController
    {
        public string? LastToolName { get; private set; }

        public JsonObject LastArguments { get; private set; } = new();

        public McpHostResult Result { get; set; } = McpHostResult.Success(new JsonObject
        {
            ["connected"] = true,
            ["sessionId"] = 3
        });

        public Func<string, JsonObject, CancellationToken, Task<McpHostResult>>? Executor { get; set; }

        public bool Handles(string toolName) =>
            toolName.StartsWith("desktop_session_", StringComparison.Ordinal)
            || McpHostController.ScreenshotTools.Contains(toolName)
            || McpHostController.ElevatableTools.Contains(toolName);

        public Task<McpHostResult> ExecuteAsync(
            string toolName,
            JsonObject arguments,
            CancellationToken cancellationToken)
        {
            LastToolName = toolName;
            LastArguments = (JsonObject)arguments.DeepClone();
            if (Executor is not null)
            {
                return Executor(toolName, (JsonObject)arguments.DeepClone(), cancellationToken);
            }

            return Task.FromResult(Result);
        }
    }

    private sealed class RecordingBridge : IMcpAgentBridge
    {
        public string? LastPipeName { get; private set; }

        public string? LastOperation { get; private set; }

        public JsonElement LastArguments { get; private set; }

        public List<string> Operations { get; } = new();

        public Dictionary<string, JsonElement> Results { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, Queue<JsonElement>> ResultQueues { get; } =
            new(StringComparer.Ordinal);

        public Dictionary<string, JsonElement> ArgumentsByOperation { get; } = new(StringComparer.Ordinal);

        public string? FailureCode { get; set; }

        public JsonElement? ResultOverride { get; set; }

        public Task<McpAgentResult> ExecuteAsync(
            string pipeName,
            string operation,
            JsonElement arguments,
            CancellationToken cancellationToken)
        {
            LastPipeName = pipeName;
            LastOperation = operation;
            LastArguments = arguments.Clone();
            Operations.Add(operation);
            ArgumentsByOperation[operation] = arguments.Clone();
            if (ResultQueues.TryGetValue(operation, out var queue) && queue.Count > 0)
            {
                return Task.FromResult(McpAgentResult.Success(queue.Dequeue()));
            }

            if (Results.TryGetValue(operation, out var configured))
            {
                return Task.FromResult(McpAgentResult.Success(configured));
            }

            if (ResultOverride is { } result)
            {
                return Task.FromResult(McpAgentResult.Success(result));
            }

            return Task.FromResult(FailureCode is { } code
                ? McpAgentResult.Failure(code, "代理路径失败。")
                : McpAgentResult.Success(JsonSerializer.SerializeToElement(new { ok = true })));
        }
    }
}

public sealed class RdpKeyDataTests
{
    [Fact]
    public void RDP按键数据按WM键消息布局()
    {
        Assert.Equal(
            0x001E0001,
            RdpActiveXHost.CreateRdpKeyData(0x1E, extended: false, isKeyUp: false));
        Assert.Equal(
            unchecked((int)0xC01E0001),
            RdpActiveXHost.CreateRdpKeyData(0x1E, extended: false, isKeyUp: true));
        Assert.Equal(
            0x014B0001,
            RdpActiveXHost.CreateRdpKeyData(0x4B, extended: true, isKeyUp: false));
    }
}

public sealed class McpTokenStoreTests
{
    [Fact]
    public void 旧设置中的令牌可被读取用于迁移()
    {
        var token = McpSecretStore.CreateBase64Url(32);
        var path = Path.Combine(Path.GetTempPath(), "desktop-twin-settings-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(
            path,
            "{\"Mcp\":{\"Enabled\":true,\"AccessToken\":\"" + token + "\"}}");
        try
        {
            Assert.Equal(token, McpTokenStore.TryReadLegacyToken(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void 旧设置Mcp为null时不视为存在令牌()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "desktop-twin-settings-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, "{\"Mcp\":null}");
        try
        {
            Assert.Null(McpTokenStore.TryReadLegacyToken(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void 旧设置JSON损坏时抛出让迁移保护保持开启()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "desktop-twin-settings-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, "{");
        try
        {
            // 读取失败不能伪装成「没有旧令牌」，否则下一次写设置会丢掉
            // 用户现有的 MCP 凭据。
            Assert.ThrowsAny<JsonException>(
                () => McpTokenStore.TryReadLegacyToken(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void 设置序列化不再包含访问令牌()
    {
        var settings = new AppSettings();
        settings.Mcp.AccessToken = McpSecretStore.CreateBase64Url(32);
        var json = JsonSerializer.Serialize(settings);
        Assert.DoesNotContain("AccessToken", json);
    }
}

public sealed class McpSecretStoreTests
{
    [Fact]
    public void 以短横线开头的管道名会被拒绝()
    {
        Assert.False(McpSecretStore.IsSafePipeName("--abcdefghijklmn"));
        Assert.True(McpSecretStore.IsSafePipeName("DesktopTwin.AgentControl.0123456789abcdef"));
    }

    [Fact]
    public void 首次启用会生成随机且安全的令牌和管道名()
    {
        var settings = new McpSettings();

        Assert.True(McpSecretStore.Ensure(settings));
        Assert.True(McpSecretStore.IsSafeToken(settings.AccessToken));
        Assert.True(McpSecretStore.IsSafePipeName(settings.PipeName));
        Assert.StartsWith("DesktopTwin.AgentControl.", settings.PipeName);
        Assert.Equal(McpSettings.DefaultPort, settings.Port);
    }

    [Fact]
    public void 已有安全值时不会重复生成()
    {
        var settings = new McpSettings
        {
            AccessToken = McpSecretStore.CreateBase64Url(32),
            PipeName = "DesktopTwin.AgentControl." + McpSecretStore.CreateHex(16)
        };
        var token = settings.AccessToken;
        var pipe = settings.PipeName;

        Assert.False(McpSecretStore.Ensure(settings));
        Assert.Equal(token, settings.AccessToken);
        Assert.Equal(pipe, settings.PipeName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("has spaces and must not fit in a URL path at all")]
    [InlineData("invalid+base64/token-with-illegal-characters")]
    public void 不安全令牌会被拒绝(string token)
    {
        Assert.False(McpSecretStore.IsSafeToken(token));
    }

    [Fact]
    public void 每次生成的秘密都不同()
    {
        Assert.NotEqual(McpSecretStore.CreateBase64Url(32), McpSecretStore.CreateBase64Url(32));
        Assert.NotEqual(McpSecretStore.CreateHex(16), McpSecretStore.CreateHex(16));
    }

    [Fact]
    public void 分身端参数支持只开控制通道()
    {
        var arguments = SessionAgentService.BuildAgentArguments(
            null,
            "DesktopTwin.AgentControl.0123456789abcdef0123456789abcdef",
            1);

        Assert.Equal(
            "--no-hotkey --control-pipe \"DesktopTwin.AgentControl.0123456789abcdef0123456789abcdef\" --host-session 1",
            arguments);
    }

    [Fact]
    public void 显式拉起的代理参数携带会话登录身份()
    {
        var logonTime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var arguments = SessionAgentService.BuildAgentArguments(
            null,
            "DesktopTwin.AgentControl.0123456789abcdef0123456789abcdef",
            1,
            expectedSessionId: 2,
            expectedLogonTimeUtc: logonTime);

        Assert.Equal(
            @"--no-hotkey --control-pipe ""DesktopTwin.AgentControl.0123456789abcdef0123456789abcdef"""
            + " --host-session 1 --expected-session 2 --expected-logon-time "
            + logonTime.ToFileTimeUtc().ToString(System.Globalization.CultureInfo.InvariantCulture),
            arguments);
    }

    [Fact]
    public void 会话登录身份参数必须成对提供()
    {
        Assert.Throws<ArgumentException>(() =>
            SessionAgentService.BuildAgentArguments(
                null,
                "pipe",
                1,
                expectedSessionId: 2));
        Assert.Throws<ArgumentException>(() =>
            SessionAgentService.BuildAgentArguments(
                null,
                "pipe",
                1,
                expectedLogonTimeUtc: DateTime.UtcNow));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void 控制通道必须携带正整数宿主会话身份(int hostSessionId)
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            SessionAgentService.BuildAgentArguments(
                null,
                "DesktopTwin.AgentControl.0123456789abcdef0123456789abcdef",
                hostSessionId));

        Assert.Equal("hostSessionId", exception.ParamName);
    }

    [Fact]
    public void 没有控制通道时允许省略宿主会话身份()
    {
        Assert.Equal("--no-hotkey", SessionAgentService.BuildAgentArguments(null, null));
        Assert.Equal(
            "--hotkey \"Ctrl+Alt+Q\"",
            SessionAgentService.BuildAgentArguments("Ctrl+Alt+Q", null));
    }
}

public sealed class McpLoopbackServerTests
{
    [Fact]
    public async Task 不支持的协议版本头返回400()
    {
        using var server = CreateServer();
        server.Start();
        var path = new Uri(server.Endpoint).PathAndQuery;
        var json = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";
        var request =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            "MCP-Protocol-Version: 1900-01-01\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n" +
            "Connection: close\r\n\r\n" +
            json;

        var statusLine = await ReadStatusLineAsync(server, request);

        Assert.StartsWith("HTTP/1.1 400", statusLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 分行的Accept头会被合并处理()
    {
        using var server = CreateServer();
        server.Start();
        var path = new Uri(server.Endpoint).PathAndQuery;
        var json = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";
        var request =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            "Accept: application/json\r\n" +
            "Accept: text/event-stream\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n" +
            "Connection: close\r\n\r\n" +
            json;

        var statusLine = await ReadStatusLineAsync(server, request);

        Assert.StartsWith("HTTP/1.1 200", statusLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 带路径令牌的请求可完成初始化()
    {
        using var server = CreateServer();
        server.Start();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        var response = await client.PostAsync(
            server.Endpoint,
            JsonContent("""
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}
                """));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("DesktopTwin", body!["result"]!["serverInfo"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task HttpFullFlowListsToolsAndCallsSessionStatus()
    {
        var host = new LoopbackRecordingHost();
        using var server = new McpLoopbackServer(
            McpSecretStore.CreateBase64Url(32),
            0,
            () => "DesktopTwin.AgentControl.test",
            new StubBridge(),
            hostController: host);
        server.Start();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        var initialize = await PostJsonAsync(client, server,
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
        Assert.Equal("DesktopTwin",
            initialize["result"]!["serverInfo"]!["name"]!.GetValue<string>());

        var list = await PostJsonAsync(client, server,
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        Assert.Contains(list["result"]!["tools"]!.AsArray(),
            node => node!["name"]!.GetValue<string>() == "desktop_status");

        var call = await PostJsonAsync(client, server,
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"desktop_status","arguments":{}}}""");
        Assert.Equal("desktop_session_status", host.LastToolName);
        Assert.False(call["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("connected",
            call["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("application/json", HttpStatusCode.OK)]
    [InlineData("application/json; charset=utf-8", HttpStatusCode.OK)]
    [InlineData("Application/JSON ; charset=utf-8", HttpStatusCode.OK)]
    [InlineData("application/jsonfoo", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("application/json-patch+json", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("text/application/json", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("", HttpStatusCode.UnsupportedMediaType)]
    public async Task ContentType必须是完整的JSON媒体类型(string contentType, HttpStatusCode expectedStatus)
    {
        using var server = CreateServer();
        server.Start();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(
            """{"jsonrpc":"2.0","id":1,"method":"ping"}"""));
        if (contentType.Length > 0)
        {
            Assert.True(content.Headers.TryAddWithoutValidation("Content-Type", contentType));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, server.Endpoint)
        {
            Content = content
        };

        var response = await client.SendAsync(request);

        Assert.Equal(expectedStatus, response.StatusCode);
    }

    [Fact]
    public async Task 错误的认证头会被拒绝()
    {
        using var server = CreateServer();
        server.Start();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using var request = new HttpRequestMessage(HttpMethod.Post, server.Endpoint)
        {
            Content = JsonContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""")
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer wrong");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task 非本机主机名和外部来源会被拒绝()
    {
        using var server = CreateServer();
        server.Start();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using var hostRequest = new HttpRequestMessage(HttpMethod.Post, server.Endpoint)
        {
            Content = JsonContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""")
        };
        hostRequest.Headers.Host = "evil.example";

        var hostResponse = await client.SendAsync(hostRequest);

        using var originRequest = new HttpRequestMessage(HttpMethod.Post, server.Endpoint)
        {
            Content = JsonContent("""{"jsonrpc":"2.0","id":2,"method":"ping"}""")
        };
        originRequest.Headers.TryAddWithoutValidation("Origin", "https://evil.example");

        var originResponse = await client.SendAsync(originRequest);

        Assert.Equal(HttpStatusCode.Forbidden, hostResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, originResponse.StatusCode);
    }

    [Fact]
    public async Task 错误路径返回未找到()
    {
        using var server = CreateServer();
        server.Start();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        var response = await client.PostAsync(
            $"http://127.0.0.1:{server.Port}/mcp/wrong-token",
            JsonContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}"""));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("Content-Length: 8388609\r\n")]
    [InlineData("Transfer-Encoding: chunked\r\n")]
    public async Task 超限请求体返回413(string framingHeader)
    {
        using var server = CreateServer();
        server.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = client.GetStream();
        var path = new Uri(server.Endpoint).PathAndQuery;
        var chunk = framingHeader.StartsWith("Transfer-Encoding", StringComparison.Ordinal)
            ? "800001\r\n"
            : string.Empty;
        var request = $"POST {path} HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\nContent-Type: application/json\r\n{framingHeader}Connection: close\r\n\r\n{chunk}";
        var bytes = Encoding.ASCII.GetBytes(request);
        await stream.WriteAsync(bytes);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var response = await reader.ReadToEndAsync(timeout.Token);

        Assert.StartsWith("HTTP/1.1 413", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 超限请求体持续上传时错误响应不会被连接重置覆盖()
    {
        using var server = CreateServer();
        server.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = client.GetStream();
        var path = new Uri(server.Endpoint).PathAndQuery;
        const int contentLength = (8 * 1024 * 1024) + 1;
        var header =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            $"Content-Length: {contentLength}\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header));

        var upload = Task.Run(async () =>
        {
            var chunk = new byte[64 * 1024];
            var remaining = contentLength;
            while (remaining > 0)
            {
                var count = Math.Min(chunk.Length, remaining);
                await stream.WriteAsync(chunk.AsMemory(0, count));
                remaining -= count;
                // 让请求体传输持续到旧实现的 500ms drain 上限之后，
                // 模拟真实 HTTP 客户端在等待响应时仍受背压继续上传。
                await Task.Delay(TimeSpan.FromMilliseconds(5));
            }

            await stream.FlushAsync();
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var response = await reader.ReadToEndAsync(timeout.Token);
        try
        {
            await upload.WaitAsync(timeout.Token);
        }
        catch (IOException)
        {
            // 服务端可以先完成 413 并停止接收后续实体；这里只要求响应本身
            // 未被 Windows 的 RST 覆盖，不要求客户端一定写完全部已声明实体。
        }

        Assert.StartsWith("HTTP/1.1 413", response, StringComparison.Ordinal);
        Assert.Contains("Request body too large.", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 错误响应读空声明的请求体后释放连接槽位()
    {
        using var server = CreateServer();
        server.Start();
        var path = new Uri(server.Endpoint).PathAndQuery;
        var host = $"Host: 127.0.0.1:{server.Port}\r\n";
        var clients = new List<TcpClient>();
        try
        {
            for (var index = 0; index < 16; index++)
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, server.Port);
                clients.Add(client);
                var stream = client.GetStream();
                var request =
                    $"POST /not-the-mcp-path HTTP/1.1\r\n" +
                    host +
                    "Content-Type: application/json\r\n" +
                    "Content-Length: 1024\r\n" +
                    "Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
                await stream.WriteAsync(new byte[1024]);

                using var responseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var status = await reader.ReadLineAsync(responseTimeout.Token);
                Assert.StartsWith("HTTP/1.1 404", status, StringComparison.Ordinal);
            }

            using var probe = new TcpClient();
            await probe.ConnectAsync(IPAddress.Loopback, server.Port);
            var probeStream = probe.GetStream();
            var probeRequest =
                $"POST {path} HTTP/1.1\r\n" +
                host +
                "Content-Type: application/json\r\n" +
                "Content-Length: 0\r\n" +
                "Connection: close\r\n\r\n";
            await probeStream.WriteAsync(Encoding.ASCII.GetBytes(probeRequest));

            using var probeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var probeReader = new StreamReader(probeStream, Encoding.ASCII, leaveOpen: true);
            var probeStatus = await probeReader.ReadLineAsync(probeTimeout.Token);
            Assert.StartsWith("HTTP/1.1 ", probeStatus, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var client in clients)
            {
                client.Dispose();
            }
        }
    }

    [Fact]
    public async Task 超大分块长度不会整数溢出并返回413()
    {
        using var server = CreateServer();
        server.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = client.GetStream();
        var path = new Uri(server.Endpoint).PathAndQuery;
        var request =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            "Transfer-Encoding: chunked\r\n" +
            "Connection: close\r\n\r\n" +
            "7fffffff\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var response = await reader.ReadToEndAsync(timeout.Token);

        Assert.StartsWith("HTTP/1.1 413", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 未认证请求不读取请求体()
    {
        using var server = CreateServer();
        server.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = client.GetStream();
        var path = new Uri(server.Endpoint).PathAndQuery;
        var request = $"POST {path} HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\nContent-Type: application/json\r\nAuthorization: Bearer wrong\r\nContent-Length: {8 * 1024 * 1024}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var response = await reader.ReadToEndAsync(timeout.Token);

        Assert.StartsWith("HTTP/1.1 401", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 认证前超大ContentLength在读取请求体前返回413()
    {
        using var server = CreateServer();
        server.Start();
        var path = new Uri(server.Endpoint).PathAndQuery;
        var request =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            "Authorization: Bearer wrong\r\n" +
            $"Content-Length: {(8 * 1024 * 1024) + 1}\r\n" +
            "Connection: close\r\n\r\n";

        var statusLine = await ReadStatusLineAsync(server, request);

        Assert.StartsWith("HTTP/1.1 413", statusLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 请求头刚好达到32KiB时仍可处理()
    {
        using var server = CreateServer();
        server.Start();
        var json = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";
        var request = BuildRequestWithHeaderSize(server, 32 * 1024, json);

        var statusLine = await ReadStatusLineAsync(server, request);

        Assert.StartsWith("HTTP/1.1 200", statusLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 请求头超过32KiB时不会因预读越过边界而接受()
    {
        using var server = CreateServer();
        server.Start();
        var json = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";
        var request = BuildRequestWithHeaderSize(server, (32 * 1024) + 512, json);

        // 先写入一段不足 4096 字节的数据，让旧实现的后续缓冲越过 32 KiB 边界。
        var statusLine = await ReadStatusLineAsync(server, request, firstWriteBytes: 1000, delayAfterFirstWrite: true);

        Assert.StartsWith("HTTP/1.1 431", statusLine, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("POST {path} HTTP/1.1 extra")]
    [InlineData("POST  {path} HTTP/1.1")]
    [InlineData("POST {path}  HTTP/1.1")]
    [InlineData("POST\t{path}\tHTTP/1.1")]
    [InlineData("POST {path} HTTP/1.0")]
    public async Task 请求行必须严格为三字段且只支持HTTP11(string requestLineTemplate)
    {
        using var server = CreateServer();
        server.Start();
        var path = new Uri(server.Endpoint).PathAndQuery;
        var request =
            $"{requestLineTemplate.Replace("{path}", path, StringComparison.Ordinal)}\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            "Content-Length: 0\r\n" +
            "Connection: close\r\n\r\n";

        var statusLine = await ReadStatusLineAsync(server, request);

        Assert.StartsWith("HTTP/1.1 400", statusLine, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("X-Bad")]
    [InlineData("Host : 127.0.0.1")]
    [InlineData(" Host: 127.0.0.1")]
    [InlineData("X Bad: value")]
    [InlineData("Content-Length: +0")]
    [InlineData("Content-Length: -1")]
    [InlineData("Content-Length: 0\r\nContent-Length: 0")]
    [InlineData("Transfer-Encoding: xchunked")]
    [InlineData("Transfer-Encoding: gzip, chunked")]
    [InlineData("Content-Length: 0\r\nTransfer-Encoding: chunked")]
    [InlineData("Authorization: Bearer a\r\nAuthorization: Bearer b")]
    [InlineData("Expect: 100-continue-extra")]
    public async Task 不合规请求头或重复头返回400(string extraHeaders)
    {
        using var server = CreateServer();
        server.Start();
        var path = new Uri(server.Endpoint).PathAndQuery;
        var hasFramingHeader =
            extraHeaders.Contains("Content-Length", StringComparison.OrdinalIgnoreCase)
            || extraHeaders.Contains("Transfer-Encoding", StringComparison.OrdinalIgnoreCase);
        var request =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            (hasFramingHeader ? string.Empty : "Content-Length: 0\r\n") +
            extraHeaders +
            "\r\nConnection: close\r\n\r\n";

        var statusLine = await ReadStatusLineAsync(server, request);

        Assert.StartsWith("HTTP/1.1 400", statusLine, StringComparison.Ordinal);
    }


    [Fact]
    public async Task Expect100Continue先返回临时响应再读取请求体()
    {
        using var server = CreateServer();
        server.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = client.GetStream();
        var path = new Uri(server.Endpoint).PathAndQuery;
        var json = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";
        var body = Encoding.UTF8.GetBytes(json);
        var requestHead =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Expect: 100-continue\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(requestHead));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var continueStatus = await reader.ReadLineAsync(timeout.Token);
        var continueEnd = await reader.ReadLineAsync(timeout.Token);
        await stream.WriteAsync(body);
        var finalStatus = await reader.ReadLineAsync(timeout.Token);

        Assert.Equal("HTTP/1.1 100 Continue", continueStatus);
        Assert.Equal(string.Empty, continueEnd);
        Assert.StartsWith("HTTP/1.1 200", finalStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dispose会限时等待阻塞中的活跃请求()
    {
        var bridge = new BlockingBridge();
        using var server = CreateServer(bridge);
        server.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = client.GetStream();
        var path = new Uri(server.Endpoint).PathAndQuery;
        var json = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"desktop_mouse_move","arguments":{"x":1,"y":1}}}""";
        var request =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n" +
            "Connection: close\r\n\r\n" +
            json;
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        await bridge.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopwatch = Stopwatch.StartNew();
        try
        {
            server.Dispose();
            stopwatch.Stop();

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"Dispose 耗时 {stopwatch.Elapsed}。");
            Assert.False(server.IsListening);
        }
        finally
        {
            // 断言失败也必须解除阻塞，否则后台请求会一直挂着。
            bridge.Release.TrySetResult(McpAgentResult.Success(
                JsonSerializer.SerializeToElement(new { ok = true })));
        }

        await bridge.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("X-Trailer: value")]
    [InlineData("X-Trailer: value\r\n")]
    [InlineData("X-Trailer: value\n")]
    public async Task 未完整结束的分块trailer返回400(string trailer)
    {
        using var server = CreateServer();
        server.Start();
        var path = new Uri(server.Endpoint).PathAndQuery;
        var json = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";
        var request =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            "Transfer-Encoding: chunked\r\n" +
            "Connection: close\r\n\r\n" +
            $"{Encoding.UTF8.GetByteCount(json):x}\r\n{json}\r\n0\r\n{trailer}";

        var statusLine = await ReadStatusLineAsync(server, request, halfCloseSend: true);

        Assert.StartsWith("HTTP/1.1 400", statusLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 分块trailer总量超过32KiB返回400()
    {
        using var server = CreateServer();
        server.Start();
        var path = new Uri(server.Endpoint).PathAndQuery;
        var json = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";
        var trailers = new StringBuilder();
        while (Encoding.ASCII.GetByteCount(trailers.ToString()) <= 32 * 1024)
        {
            trailers.Append("X-Fill: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\r\n");
        }

        var request =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            "Transfer-Encoding: chunked\r\n" +
            "Connection: close\r\n\r\n" +
            $"{Encoding.UTF8.GetByteCount(json):x}\r\n{json}\r\n0\r\n" +
            trailers +
            "\r\n";

        var statusLine = await ReadStatusLineAsync(server, request);

        Assert.StartsWith("HTTP/1.1 400", statusLine, StringComparison.Ordinal);
    }

    private static string BuildRequestWithHeaderSize(
        McpLoopbackServer server,
        int headerBytes,
        string json)
    {
        var path = new Uri(server.Endpoint).PathAndQuery;
        var bodyBytes = Encoding.UTF8.GetByteCount(json);
        var beforePadding =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            $"Content-Length: {bodyBytes}\r\n" +
            "Connection: close\r\n" +
            "X-Fill: ";
        const string afterPadding = "\r\n\r\n";
        var paddingBytes = headerBytes
            - Encoding.ASCII.GetByteCount(beforePadding)
            - Encoding.ASCII.GetByteCount(afterPadding);
        Assert.True(paddingBytes >= 0);

        return beforePadding + new string('a', paddingBytes) + afterPadding + json;
    }

    private static async Task<string> ReadStatusLineAsync(
        McpLoopbackServer server,
        string request,
        int firstWriteBytes = 0,
        bool delayAfterFirstWrite = false,
        bool halfCloseSend = false)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = client.GetStream();
        var bytes = Encoding.ASCII.GetBytes(request);
        if (firstWriteBytes > 0 && firstWriteBytes < bytes.Length)
        {
            await stream.WriteAsync(bytes.AsMemory(0, firstWriteBytes));
            if (delayAfterFirstWrite)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250));
            }

            await stream.WriteAsync(bytes.AsMemory(firstWriteBytes));
        }
        else
        {
            await stream.WriteAsync(bytes);
        }

        if (halfCloseSend)
        {
            client.Client.Shutdown(SocketShutdown.Send);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        return await reader.ReadLineAsync(timeout.Token) ?? string.Empty;
    }

    private static async Task<JsonNode> PostJsonAsync(
        HttpClient client,
        McpLoopbackServer server,
        string json)
    {
        using var response = await client.PostAsync(server.Endpoint, JsonContent(json));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    private sealed class LoopbackRecordingHost : IMcpHostController
    {
        internal string? LastToolName { get; private set; }

        public bool Handles(string toolName) =>
            toolName == "desktop_session_status";

        public Task<McpHostResult> ExecuteAsync(
            string toolName,
            JsonObject arguments,
            CancellationToken cancellationToken)
        {
            LastToolName = toolName;
            return Task.FromResult(McpHostResult.Success(new JsonObject
            {
                ["connected"] = false
            }));
        }
    }

    private static McpLoopbackServer CreateServer(IMcpAgentBridge? bridge = null)
    {
        return new McpLoopbackServer(
            McpSecretStore.CreateBase64Url(32),
            0,
            () => "DesktopTwin.AgentControl.test",
            bridge ?? new StubBridge());
    }

    private static StringContent JsonContent(string json)
    {
        return new StringContent(json, Encoding.UTF8, "application/json");
    }

    private sealed class StubBridge : IMcpAgentBridge
    {
        public Task<McpAgentResult> ExecuteAsync(
            string pipeName,
            string operation,
            JsonElement arguments,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(McpAgentResult.Success(
                JsonSerializer.SerializeToElement(new { ok = true })));
        }
    }

    private sealed class BlockingBridge : IMcpAgentBridge
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Completed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<McpAgentResult> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<McpAgentResult> ExecuteAsync(
            string pipeName,
            string operation,
            JsonElement arguments,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            return AwaitReleaseAsync();
        }

        private async Task<McpAgentResult> AwaitReleaseAsync()
        {
            try
            {
                return await Release.Task.ConfigureAwait(false);
            }
            finally
            {
                Completed.TrySetResult();
            }
        }
    }
}
