using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using DesktopTwin.Interop;
using Xunit.Abstractions;

namespace DesktopTwin.Tests;

/// <summary>
/// 旧分身端替换必须在同一个进程句柄上复核创建时间、镜像路径和会话号。
/// 三个不一致分支必须在终止前失败关闭；另一个用例只终止本测试显式拉起的
/// 短生命周期进程，验证句柄、FILETIME 和镜像路径完全一致时确实能完成替换。
/// </summary>
public sealed class ProcessNativeMethodsTests
{
    private const int ErrorInvalidData = 13;

    private readonly ITestOutputHelper _output;

    public ProcessNativeMethodsTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void 身份完全一致时终止并等待该进程()
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "PING.EXE"),
            Arguments = "-n 30 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        Assert.NotNull(process);
        var identity = CaptureProcess(process!);
        _output.WriteLine(
            $"PID={identity.ProcessId} session={identity.SessionId} "
            + $"creation={identity.CreationTimeUtc} path={identity.ImagePath}");

        if (identity.SessionId == 0)
        {
            // GitHub 托管的 Windows 运行器偶尔以服务会话（session 0）运行，
            // 此时没有可验证的“同子会话”前提；生产只对子会话里的代理调用，
            // 永远不会传 0。这里退化为验证 0 会被拒绝，避免把运行器环境
            // 差异当成产品回归，也不放宽其他用例的身份校验。
            var rejected = ProcessNativeMethods.TryTerminateProcessExact(
                identity.ProcessId,
                0,
                identity.CreationTimeUtc,
                identity.ImagePath,
                timeoutMilliseconds: 5000,
                out var terminatedOnSessionZero,
                out var sessionZeroError);

            Assert.False(rejected);
            Assert.False(terminatedOnSessionZero);
            Assert.Equal(ErrorInvalidData, sessionZeroError);
            KillQuietly(process!);
            return;
        }

        var succeeded = ProcessNativeMethods.TryTerminateProcessExact(
            identity.ProcessId,
            identity.SessionId,
            identity.CreationTimeUtc,
            identity.ImagePath,
            timeoutMilliseconds: 5000,
            out var terminated,
            out var errorCode);

        Assert.True(
            succeeded,
            $"精确身份终止失败，Win32 错误码：{errorCode}；PID={identity.ProcessId} "
            + $"session={identity.SessionId} creation={identity.CreationTimeUtc} "
            + $"path={identity.ImagePath}");
        Assert.True(terminated);
        Assert.True(process!.WaitForExit(5000));
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    [Fact]
    public void 创建时间不一致时拒绝终止进程()
    {
        var identity = CaptureCurrentProcess();

        var succeeded = ProcessNativeMethods.TryTerminateProcessExact(
            identity.ProcessId,
            identity.SessionId,
            identity.CreationTimeUtc + 1,
            identity.ImagePath,
            timeoutMilliseconds: 100,
            out var terminated,
            out var errorCode);

        Assert.False(succeeded);
        Assert.False(terminated);
        Assert.Equal(ErrorInvalidData, errorCode);
    }

    [Fact]
    public void 镜像路径不一致时拒绝终止进程()
    {
        var identity = CaptureCurrentProcess();

        var succeeded = ProcessNativeMethods.TryTerminateProcessExact(
            identity.ProcessId,
            identity.SessionId,
            identity.CreationTimeUtc,
            identity.ImagePath + ".not-the-agent",
            timeoutMilliseconds: 100,
            out var terminated,
            out var errorCode);

        Assert.False(succeeded);
        Assert.False(terminated);
        Assert.Equal(ErrorInvalidData, errorCode);
    }

    [Fact]
    public void 卷GUID别名归一为同一最终镜像路径()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "DesktopTwin-path-" + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllBytes(path, new byte[] { 0x4D, 0x5A });
        try
        {
            var mountBuffer = new StringBuilder(1024);
            Assert.True(GetVolumePathName(path, mountBuffer, (uint)mountBuffer.Capacity));
            var volumeBuffer = new StringBuilder(1024);
            Assert.True(GetVolumeNameForVolumeMountPoint(
                mountBuffer.ToString(),
                volumeBuffer,
                (uint)volumeBuffer.Capacity));

            var root = Path.GetPathRoot(path);
            Assert.False(string.IsNullOrEmpty(root));
            var alias = Path.Combine(volumeBuffer.ToString(), path.Substring(root!.Length));

            Assert.True(ProcessNativeMethods.TryNormalizeImagePath(path, out var direct));
            Assert.True(ProcessNativeMethods.TryNormalizeImagePath(alias, out var canonicalAlias));
            Assert.Equal(direct, canonicalAlias, ignoreCase: true);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void 不存在的完整路径退回词法归一()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "DesktopTwin-missing-" + Guid.NewGuid().ToString("N") + ".exe");

        Assert.True(ProcessNativeMethods.TryNormalizeImagePath(path, out var normalized));
        Assert.Equal(Path.GetFullPath(path), normalized, ignoreCase: true);
    }

    [Fact]
    public void 会话号不一致时拒绝终止进程()
    {
        var identity = CaptureCurrentProcess();
        var otherSessionId = identity.SessionId == uint.MaxValue
            ? identity.SessionId - 1
            : identity.SessionId + 1;

        var succeeded = ProcessNativeMethods.TryTerminateProcessExact(
            identity.ProcessId,
            otherSessionId,
            identity.CreationTimeUtc,
            identity.ImagePath,
            timeoutMilliseconds: 100,
            out var terminated,
            out var errorCode);

        Assert.False(succeeded);
        Assert.False(terminated);
        Assert.Equal(ErrorInvalidData, errorCode);
    }

    private static ProcessIdentity CaptureCurrentProcess()
    {
        using var process = Process.GetCurrentProcess();
        return CaptureProcess(process);
    }

    private static ProcessIdentity CaptureProcess(Process process)
    {
        string? imagePath = null;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            imagePath = process.MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(imagePath) || process.HasExited)
            {
                break;
            }

            Thread.Sleep(25);
        }

        Assert.False(
            string.IsNullOrWhiteSpace(imagePath),
            $"无法读取测试进程的 MainModule；已退出={process.HasExited}，PID={process.Id}。");

        try
        {
            return new ProcessIdentity(
                process.Id,
                checked((uint)process.SessionId),
                process.StartTime.ToUniversalTime().ToFileTimeUtc(),
                imagePath!);
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or System.ComponentModel.Win32Exception
                                              or NotSupportedException
                                              or SecurityException)
        {
            throw new InvalidOperationException("测试进程身份不可读取，无法验证安全拒绝路径。", exception);
        }
    }

    private sealed record ProcessIdentity(
        int ProcessId,
        uint SessionId,
        long CreationTimeUtc,
        string ImagePath);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(
        string fileName,
        StringBuilder volumePathName,
        uint bufferLength);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(
        string volumeMountPoint,
        StringBuilder volumeName,
        uint bufferLength);
}
