using System;
using System.IO;
using DesktopTwin.Models;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

/// <summary>
/// 设置的持久化测试。覆盖「改完能读回来」与「文件损坏时不让程序起不来」两条主路径。
/// </summary>
public sealed class SettingsServiceTests : IDisposable
{
    private readonly string _directory;

    public SettingsServiceTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "desktop-twin-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public void 默认值符合预期()
    {
        using var service = new SettingsService(_directory);
        var settings = service.Current;

        Assert.Equal(1920, settings.Session.DesktopWidth);
        Assert.Equal(1080, settings.Session.DesktopHeight);

        // 显示比例默认 1:1（文字最清晰的一档）；自适应缩放需要用户主动选
        Assert.False(settings.Session.SmartSizing);
        Assert.False(settings.Session.LocalGraphicsAcceleration);
        Assert.Empty(settings.Launch.Targets);

        // 首次运行提示默认未确认
        Assert.False(settings.ChildSessionNoticeAccepted);

        // UU 视角切换默认关（会结束别的进程），自动登录默认开（没存密码时只尝试
        // RDP 记住的上一次凭据、失败退回手动输入，本身不保存密码，无需用户先做选择）
        Assert.False(settings.Automation.UuViewSwitchEnabled);
        Assert.True(settings.Automation.AutoLoginEnabled);
        // 自动填系统凭据框是兜底能力，默认关闭，避免未明确要求时操作系统弹窗
        Assert.False(settings.Automation.AutoFillCredentialDialogEnabled);
        Assert.Equal("Ctrl+Alt+U", settings.Automation.UuViewSwitchHotkey);

        // MCP 默认关闭；令牌由首次启用时生成，不在默认设置里写死。
        Assert.False(settings.Mcp.Enabled);
        Assert.True(settings.Mcp.AllowRdpScreenshot);
        Assert.False(settings.Mcp.TextOnly);
        Assert.Equal(McpSettings.DefaultPort, settings.Mcp.Port);
        Assert.Empty(settings.Mcp.AccessToken);
        Assert.Empty(settings.Mcp.PipeName);

        // 全屏顶栏默认不固定：只在鼠标到顶端时出现
        Assert.False(settings.Window.FullscreenBarPinned);

        // 开机自启动项隔离默认不启用：允许启动项照常在分身里运行，避免升级后行为悄然变化
        Assert.True(settings.Session.StartupAppsEnabled);
        Assert.False(settings.Session.Topmost);
    }

    [Fact]
    public void 旧设置自动分辨率默认跟随窗口()
    {
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            "{\"SettingsVersion\":" + AppSettings.CurrentVersion
            + ",\"Session\":{\"AutomaticDesktopSize\":true}}");

        using var service = new SettingsService(_directory);

        Assert.True(service.Current.Session.AutomaticDesktopSize);
        Assert.Equal(
            AutomaticDesktopSizeTarget.Window,
            service.Current.Session.AutomaticDesktopTarget);
    }

    [Fact]
    public void 旧设置缺少硬件加速字段时默认关闭()
    {
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            "{\"SettingsVersion\":" + AppSettings.CurrentVersion + ",\"Session\":{\"DesktopWidth\":1920}}");

        using var service = new SettingsService(_directory);

        Assert.False(service.Current.Session.LocalGraphicsAcceleration);
    }

    [Fact]
    public void 旧设置缺少MCP截图开关时默认允许RDP截图()
    {
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            "{\"SettingsVersion\":" + AppSettings.CurrentVersion + ",\"Mcp\":{\"Enabled\":false,\"Port\":39721}}");

        using var service = new SettingsService(_directory);

        Assert.True(service.Current.Mcp.AllowRdpScreenshot);
        Assert.False(service.Current.Mcp.TextOnly);
    }

    [Fact]
    public void 损坏的设置文件会备份并允许保存默认设置()
    {
        var path = Path.Combine(_directory, "settings.json");
        File.WriteAllText(path, "{");

        using var service = new SettingsService(_directory);
        service.Current.Session.DesktopWidth = 1280;

        Assert.True(service.Flush());
        Assert.True(File.Exists(path));
        Assert.NotEmpty(Directory.GetFiles(_directory, "settings.json.corrupt-*"));
    }

    [Fact]
    public void 退出恢复文件会覆盖上次未保存的设置编辑()
    {
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            "{\"SettingsVersion\":" + AppSettings.CurrentVersion + ",\"Session\":{\"DesktopWidth\":1920}}");
        File.WriteAllText(
            Path.Combine(_directory, "settings.json.recovery"),
            "{\"SettingsVersion\":" + AppSettings.CurrentVersion + ",\"Session\":{\"DesktopWidth\":1280}}");

        using var service = new SettingsService(_directory);

        Assert.Equal(1280, service.Current.Session.DesktopWidth);
    }

    [Fact]
    public void 旧单目标设置迁移为启动列表()
    {
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            """
            {
              "SettingsVersion": 2,
              "Launch": {
                "TargetPath": "C:\\Games\\game.exe",
                "TargetArguments": "--windowed",
                "RunAsAdministrator": true,
                "AutoLaunchOnConnect": true,
                "ElevatedAutoLaunchConsent": "consent"
              }
            }
            """);

        using var service = new SettingsService(_directory);

        var target = Assert.Single(service.Current.Launch.Targets);
        Assert.Equal(@"C:\Games\game.exe", target.Path);
        Assert.Equal("--windowed", target.Arguments);
        Assert.True(target.RunAsAdministrator);
        Assert.True(target.LaunchOnConnect);
        Assert.Equal("consent", target.ElevatedLaunchConsent);
        Assert.Null(service.Current.Launch.TargetPath);
    }

    [Fact]
    public void 旧单目标缺少自动启动字段时按旧默认开启()
    {
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            """
            {
              "SettingsVersion": 2,
              "Launch": {
                "TargetPath": "C:\\Games\\game.exe"
              }
            }
            """);

        using var service = new SettingsService(_directory);

        var target = Assert.Single(service.Current.Launch.Targets);
        Assert.True(target.LaunchOnConnect);
    }

    [Fact]
    public void 启动列表中的空元素在加载时被丢弃()
    {
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            """
            {
              "SettingsVersion": 3,
              "Launch": {
                "Targets": [ null ]
              }
            }
            """);

        using var service = new SettingsService(_directory);

        Assert.Empty(service.Current.Launch.Targets);
    }

    [Fact]
    public void 写入后能被新实例读回()
    {
        using (var writer = new SettingsService(_directory))
        {
            writer.Current.Session.DesktopWidth = 2560;
            writer.Current.Session.DesktopHeight = 1440;
            writer.Current.Session.AudioMuted = true;
            writer.Current.Launch.Targets.Add(new LaunchTarget
            {
                Path = @"C:\Games\game.exe",
                Arguments = "--windowed",
                RunAsAdministrator = true,
                LaunchOnConnect = false
            });
            writer.Current.ChildSessionNoticeAccepted = true;
            writer.Current.Window.FullscreenBarPinned = true;
            writer.Current.Mcp.Enabled = true;
            writer.Current.Mcp.Port = 41000;
            writer.Current.Mcp.AccessToken = "mcp-token";
            writer.Current.Mcp.PipeName = "pipe-name";
            writer.Current.Session.StartupAppsEnabled = false;
            writer.Current.Session.Topmost = true;
            writer.Flush();
        }

        using var reader = new SettingsService(_directory);
        Assert.Equal(2560, reader.Current.Session.DesktopWidth);
        Assert.Equal(1440, reader.Current.Session.DesktopHeight);
        Assert.True(reader.Current.Session.AudioMuted);
        var target = Assert.Single(reader.Current.Launch.Targets);
        Assert.Equal(@"C:\Games\game.exe", target.Path);
        Assert.Equal("--windowed", target.Arguments);
        Assert.True(target.RunAsAdministrator);
        Assert.False(target.LaunchOnConnect);
        Assert.True(reader.Current.ChildSessionNoticeAccepted);
        Assert.True(reader.Current.Mcp.Enabled);
        Assert.Equal(41000, reader.Current.Mcp.Port);
        // 访问令牌不再写入 settings.json，而是存到管理员 ACL 保护的独立文件。
        Assert.Equal(string.Empty, reader.Current.Mcp.AccessToken);
        Assert.Equal("pipe-name", reader.Current.Mcp.PipeName);

        // 全屏顶栏的固定状态要能记住，否则每次进全屏都要重新点一次图钉。
        Assert.True(reader.Current.Window.FullscreenBarPinned);

        // 这两个开关必须能跨重启记住，否则用户关掉自启动、取消置顶，下次开又被打开。
        Assert.False(reader.Current.Session.StartupAppsEnabled);
        Assert.True(reader.Current.Session.Topmost);
    }

    [Fact]
    public void 显式为null的MCP设置会迁移为默认值()
    {
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            """
            {
              "SettingsVersion": 1,
              "Mcp": null
            }
            """);

        using var service = new SettingsService(_directory);

        Assert.NotNull(service.Current.Mcp);
        Assert.False(service.Current.Mcp.Enabled);
        Assert.Equal(McpSettings.DefaultPort, service.Current.Mcp.Port);
    }

    [Fact]
    public void 旧设置升级后启动项隔离默认不启用()
    {
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            """
            {
              "SettingsVersion": 1,
              "Session": { "StartupAppsEnabled": false }
            }
            """);

        using var service = new SettingsService(_directory);

        Assert.True(service.Current.Session.StartupAppsEnabled);
    }

    [Fact]
    public void 设置文件损坏时回退到默认值()
    {
        File.WriteAllText(Path.Combine(_directory, "settings.json"), "{ 这不是合法 JSON");

        using var service = new SettingsService(_directory);

        Assert.Equal(1920, service.Current.Session.DesktopWidth);
    }

    [Fact]
    public void 最近使用列表去重后置顶由界面负责_此处只验证可序列化()
    {
        using (var writer = new SettingsService(_directory))
        {
            writer.Current.Launch.RecentTargets.Clear();
            writer.Current.Launch.RecentTargets.Add(@"C:\a.exe");
            writer.Current.Launch.RecentTargets.Add(@"C:\b.exe");
            writer.Flush();
        }

        using var reader = new SettingsService(_directory);
        Assert.Equal(2, reader.Current.Launch.RecentTargets.Count);
        Assert.Equal(@"C:\a.exe", reader.Current.Launch.RecentTargets[0]);
    }

    [Fact]
    public void 提权自动启动的授权与目标程序绑定()
    {
        var path = @"C:\Games\game.exe";
        var consent = ElevatedLaunchConsent.Issue(path, "--windowed");

        Assert.NotNull(consent);
        Assert.True(ElevatedLaunchConsent.IsValid(consent, path, "--windowed"));

        // 路径大小写不影响判定
        Assert.True(ElevatedLaunchConsent.IsValid(consent, @"C:\games\GAME.EXE", "--windowed"));

        // 换程序或换参数，授权立即失效——不能靠改 settings.json 让别的程序被提权执行
        Assert.False(ElevatedLaunchConsent.IsValid(consent, @"C:\Games\other.exe", "--windowed"));
        Assert.False(ElevatedLaunchConsent.IsValid(consent, path, "--fullscreen"));
        Assert.False(ElevatedLaunchConsent.IsValid(null, path, "--windowed"));

        // 工作目录也参与绑定：换目录必须重新确认。
        Assert.False(ElevatedLaunchConsent.IsValid(consent, path, "--windowed", @"C:\GameWork"));
        var directoryConsent = ElevatedLaunchConsent.Issue(path, "--windowed", @"C:\GameWork");
        Assert.True(ElevatedLaunchConsent.IsValid(
            directoryConsent, path, "--windowed", @"C:\GameWork"));
        Assert.False(ElevatedLaunchConsent.IsValid(
            directoryConsent, path, "--windowed", @"C:\OtherWork"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // 测试清理失败不影响结论
        }
    }
}
