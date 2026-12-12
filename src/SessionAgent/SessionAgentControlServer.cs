using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Web.Script.Serialization;

namespace DesktopTwinSessionAgent
{
    /// <summary>
    /// 主进程 -> 分身代理由长度前缀 JSON 帧组成的命名管道服务。
    ///
    /// 每个请求都在同一条 STA 线程上串行执行，因此剪贴板、SendInput 和窗口操作
    /// 不需要互相争抢输入状态。该管道使用 CurrentUserOnly ACL，只允许当前用户连接。
    /// </summary>
    internal sealed class SessionAgentControlServer
    {
        private const int MaxRequestBytes = 8 * 1024 * 1024;
        private const int MaxResponseBytes = 64 * 1024 * 1024;
        private const int ChallengeBytes = 32;
        private const int HandshakeTimeoutMilliseconds = 15000;
        private const int FrameTimeoutMilliseconds = 15000;
        private const int MaxPendingUiaTasks = 2;
        private static int _pendingUiaTasks;
        private readonly string _pipeName;
        private readonly int _hostSessionId;
        private readonly Action<string> _log;
        private readonly bool _requireElevatedClient;
        private readonly SecurityIdentifier _expectedUserSid;
        private Thread _thread;

        public SessionAgentControlServer(
            string pipeName,
            int hostSessionId,
            Action<string> log)
        {
            if (String.IsNullOrWhiteSpace(pipeName) || pipeName.Length > 200)
            {
                throw new ArgumentException("控制管道名称无效。", "pipeName");
            }

            if (hostSessionId <= 0)
            {
                throw new ArgumentException("控制通道宿主会话必须是正整数。", "hostSessionId");
            }

            _pipeName = pipeName;
            _hostSessionId = hostSessionId;
            _log = log;
            _expectedUserSid = WindowsIdentity.GetCurrent().User;
            var elevationState = SessionAgentTokenHelper.GetElevationState();
            if (elevationState == SessionAgentElevationState.Unknown)
            {
                throw new InvalidOperationException(
                    "无法确认分身端的完整性级别，拒绝启动控制管道。");
            }

            _requireElevatedClient =
                elevationState == SessionAgentElevationState.Elevated;
            if (_requireElevatedClient && _expectedUserSid == null)
            {
                throw new InvalidOperationException("无法确定管理员代理的当前用户 SID。");
            }
        }

        public void Start()
        {
            if (_thread != null)
            {
                return;
            }

            _thread = new Thread(Run);
            _thread.IsBackground = true;
            _thread.Name = "DesktopTwin MCP control";
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        private void Run()
        {
            while (true)
            {
                try
                {
                    using (var pipe = CreatePipe())
                    {
                        pipe.WaitForConnection();
                        HandleConnection(pipe);
                    }
                }
                catch (Exception exception)
                {
                    Log("控制管道连接失败: " + exception.Message);
                    Thread.Sleep(500);
                }
            }
        }

        private NamedPipeServerStream CreatePipe()
        {
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            if (_requireElevatedClient)
            {
                var administrators = new SecurityIdentifier(
                    WellKnownSidType.BuiltinAdministratorsSid,
                    null);
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                security.SetOwner(administrators);
                security.AddAccessRule(new PipeAccessRule(
                    administrators,
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
                security.AddAccessRule(new PipeAccessRule(
                    system,
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
            }
            else
            {
                var user = WindowsIdentity.GetCurrent().User;
                if (user == null)
                {
                    throw new InvalidOperationException("无法确定当前用户 SID。");
                }

                security.AddAccessRule(new PipeAccessRule(
                    user,
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
            }

            return new NamedPipeServerStream(
                _pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                0,
                0,
                security);
        }

        private void HandleConnection(NamedPipeServerStream pipe)
        {
            if (SessionAgentTokenHelper.IdentityCompromised)
            {
                Log("代理身份已不可信，拒绝后续控制请求。");
                return;
            }

            if (!IsAuthorizedClient(pipe))
            {
                return;
            }

            var requestBytes = ReadFrame(pipe, MaxRequestBytes);
            if (requestBytes == null || requestBytes.Length == 0)
            {
                return;
            }

            var serializer = CreateSerializer();
            Dictionary<string, object> request;
            try
            {
                request = serializer.DeserializeObject(Encoding.UTF8.GetString(requestBytes))
                    as Dictionary<string, object>;
            }
            catch (Exception exception)
            {
                WriteError(pipe, serializer, null, "invalid_request", "请求 JSON 无效: " + exception.Message);
                return;
            }

            if (request == null)
            {
                WriteError(pipe, serializer, null, "invalid_request", "请求必须是 JSON 对象。");
                return;
            }

            object idObject;
            request.TryGetValue("id", out idObject);
            var id = idObject == null ? null : Convert.ToString(idObject, CultureInfo.InvariantCulture);
            object result;
            try
            {
                var operation = GetString(request, "op", true);
                var arguments = GetDictionary(request, "args", false);
                result = Execute(operation, arguments ?? new Dictionary<string, object>());
            }
            catch (AgentOperationException exception)
            {
                WriteError(pipe, serializer, id, exception.Code, exception.Message);
                return;
            }
            catch (Exception exception)
            {
                Log("控制操作失败: " + exception);
                WriteError(pipe, serializer, id, "internal_error", "分身代理执行操作时发生内部错误。");
                return;
            }

            byte[] payload;
            try
            {
                var response = new Dictionary<string, object>
                {
                    { "ok", true },
                    { "id", id },
                    { "result", result }
                };
                payload = Encoding.UTF8.GetBytes(serializer.Serialize(response));
            }
            catch (Exception exception)
            {
                // 序列化仍在写帧之前，错误帧不会破坏已有帧边界。
                Log("控制响应序列化失败: " + exception);
                WriteError(pipe, serializer, id, "internal_error", "分身代理无法序列化操作结果。");
                return;
            }

            try
            {
                WriteFrame(pipe, payload);
            }
            catch (Exception exception)
            {
                // 长度前缀可能已经写出：不能再追加错误帧，让 Run 关闭这条管道。
                Log("控制响应发送失败，关闭连接: " + exception.Message);
            }
        }

        private static JavaScriptSerializer CreateSerializer()
        {
            return new JavaScriptSerializer
            {
                MaxJsonLength = MaxResponseBytes,
                RecursionLimit = 64
            };
        }

        private bool IsAuthorizedClient(NamedPipeServerStream pipe)
        {
            uint clientSessionId;
            if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out clientSessionId))
            {
                Log("拒绝控制管道连接：无法读取客户端会话身份。");
                return false;
            }

            if (clientSessionId != (uint)_hostSessionId)
            {
                Log("拒绝控制管道连接：客户端 Session=" + clientSessionId
                    + "，期望 " + _hostSessionId + "。");
                return false;
            }

            if (_requireElevatedClient)
            {
                string clientCheckError;
                if (!SessionAgentTokenHelper.IsClientElevatedAndSameUser(
                        pipe.SafePipeHandle.DangerousGetHandle(),
                        _expectedUserSid,
                        out clientCheckError))
                {
                    Log("拒绝控制管道连接：" + (clientCheckError ?? "客户端不是同一用户的管理员令牌。"));
                    return false;
                }
            }

            var challenge = new byte[ChallengeBytes];
            using (var random = RandomNumberGenerator.Create())
            {
                random.GetBytes(challenge);
            }

            var deadline = GetDeadline(HandshakeTimeoutMilliseconds);
            WriteFrame(pipe, challenge, deadline);
            var response = ReadFrame(pipe, ChallengeBytes, deadline);
            if (response == null || response.Length != ChallengeBytes)
            {
                Log("拒绝控制管道连接：挑战响应缺失或长度无效。");
                return false;
            }

            byte[] expected;
            using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_pipeName)))
            {
                expected = hmac.ComputeHash(challenge);
            }

            if (!FixedTimeEquals(response, expected))
            {
                Log("拒绝控制管道连接：挑战响应不匹配。");
                return false;
            }

            return true;
        }

        private static bool FixedTimeEquals(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
            {
                return false;
            }

            var difference = 0;
            for (var i = 0; i < left.Length; i++)
            {
                difference |= left[i] ^ right[i];
            }

            return difference == 0;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeClientSessionId(
            Microsoft.Win32.SafeHandles.SafePipeHandle pipe,
            out uint clientSessionId);

        private static byte[] ReadFrame(Stream pipe, int maxBytes)
        {
            return ReadFrame(pipe, maxBytes, GetDeadline(FrameTimeoutMilliseconds));
        }

        private static byte[] ReadFrame(Stream pipe, int maxBytes, long deadline)
        {
            var lengthBytes = ReadExact(pipe, 4, deadline);
            if (lengthBytes == null)
            {
                return null;
            }

            var length = BitConverter.ToInt32(lengthBytes, 0);
            if (length <= 0 || length > maxBytes)
            {
                throw new IOException("控制请求长度无效。");
            }

            return ReadExact(pipe, length, deadline);
        }

        private static byte[] ReadExact(Stream stream, int count, long deadline)
        {
            var buffer = new byte[count];
            var offset = 0;
            while (offset < count)
            {
                var readTask = stream.ReadAsync(buffer, offset, count - offset);
                WaitForIo(readTask, deadline, "控制管道读取");
                var read = readTask.Result;
                if (read == 0)
                {
                    return null;
                }

                offset += read;
            }

            return buffer;
        }

        private static long GetDeadline(int timeoutMilliseconds)
        {
            return Stopwatch.GetTimestamp()
                + (long)(timeoutMilliseconds * (double)Stopwatch.Frequency / 1000.0);
        }

        private static void WaitForIo(Task task, long deadline, string action)
        {
            var remainingTicks = deadline - Stopwatch.GetTimestamp();
            var remainingMilliseconds = remainingTicks <= 0
                ? 0
                : (int)Math.Min(
                    Int32.MaxValue,
                    Math.Ceiling(remainingTicks * 1000.0 / Stopwatch.Frequency));
            try
            {
                if (!task.Wait(remainingMilliseconds))
                {
                    task.ContinueWith(
                        completed => { var ignored = completed.Exception; },
                        TaskContinuationOptions.OnlyOnFaulted);
                    throw new IOException(action + "超时。");
                }
            }
            catch (AggregateException exception)
            {
                throw new IOException(
                    action + "失败: " + exception.GetBaseException().Message,
                    exception.GetBaseException());
            }
        }

        private static void WriteError(
            Stream pipe,
            JavaScriptSerializer serializer,
            string id,
            string code,
            string message)
        {
            var response = new Dictionary<string, object>
            {
                { "ok", false },
                { "id", id },
                {
                    "error",
                    new Dictionary<string, object>
                    {
                        { "code", code },
                        { "message", message }
                    }
                }
            };
            WriteFrame(pipe, serializer.Serialize(response));
        }

        private static void WriteFrame(Stream pipe, string json)
        {
            WriteFrame(pipe, Encoding.UTF8.GetBytes(json));
        }

        private static void WriteFrame(Stream pipe, byte[] payload)
        {
            WriteFrame(pipe, payload, GetDeadline(FrameTimeoutMilliseconds));
        }

        private static void WriteFrame(Stream pipe, byte[] payload, long deadline)
        {
            if (payload.Length > MaxResponseBytes)
            {
                throw new IOException("控制响应超过 64 MiB 上限。");
            }

            WriteExact(pipe, BitConverter.GetBytes(payload.Length), deadline);
            WriteExact(pipe, payload, deadline);
            var flushTask = pipe.FlushAsync();
            WaitForIo(flushTask, deadline, "控制管道刷新");
        }

        private static void WriteExact(Stream stream, byte[] payload, long deadline)
        {
            var offset = 0;
            while (offset < payload.Length)
            {
                var count = payload.Length - offset;
                var writeTask = stream.WriteAsync(payload, offset, count);
                WaitForIo(writeTask, deadline, "控制管道写入");
                offset += count;
            }
        }

        private object Execute(string operation, Dictionary<string, object> args)
        {
            switch (operation)
            {
                case "desktop_get_info":
                    return DesktopOperations.GetInfo();
                case "desktop_screenshot":
                    return DesktopOperations.Screenshot(args);
                case "desktop_mouse_move":
                    return DesktopOperations.MouseMove(args);
                case "desktop_mouse_click":
                    return DesktopOperations.MouseClick(args);
                case "desktop_mouse_drag":
                    return DesktopOperations.MouseDrag(args);
                case "desktop_mouse_scroll":
                    return DesktopOperations.MouseScroll(args);
                case "desktop_mouse_button":
                    return DesktopOperations.MouseButton(args);
                case "desktop_keyboard_type":
                    return DesktopOperations.KeyboardText(args);
                case "desktop_keyboard_key":
                    return DesktopOperations.KeyboardKey(args);
                case "desktop_keyboard_hotkey":
                    return DesktopOperations.KeyboardHotkey(args);
                case "desktop_window_list":
                    return DesktopOperations.ListWindows(args);
                case "desktop_window_focus":
                    return DesktopOperations.FocusWindow(args);
                case "desktop_window_close":
                    return DesktopOperations.CloseWindow(args);
                case "desktop_process_list":
                    return DesktopOperations.ListProcesses(args);
                case "desktop_process_launch":
                    return DesktopOperations.LaunchProcess(args);
                case "desktop_process_kill":
                    return DesktopOperations.KillProcess(args);
                case "desktop_process_kill_tree":
                    return DesktopOperations.KillProcessTree(args);
                case "desktop_clipboard_read":
                    return DesktopOperations.ClipboardRead();
                case "desktop_clipboard_write":
                    return DesktopOperations.ClipboardWrite(args);
                case "desktop_uia_tree":
                    return RunUiaWithTimeout(() => UiaOperations.Tree(args));
                case "desktop_uia_focused":
                    return RunUiaWithTimeout(() => UiaOperations.Focused(args));
                case "desktop_uia_find":
                    return RunUiaWithTimeout(() => UiaOperations.Find(args));
                case "desktop_uia_get":
                    return RunUiaWithTimeout(() => UiaOperations.Get(args));
                case "desktop_uia_invoke":
                    return RunUiaWithTimeout(() => UiaOperations.Invoke(args));
                case "desktop_uia_set_value":
                    return RunUiaWithTimeout(() => UiaOperations.SetValue(args));
                case "desktop_uia_get_text":
                    return RunUiaWithTimeout(() => UiaOperations.GetText(args));
                case "desktop_uia_state":
                    return RunUiaWithTimeout(() => UiaOperations.State(args));
                case "desktop_get_focus_state":
                {
                    var info = DesktopOperations.GetInfo();
                    var focus = RunUiaWithTimeout(() => UiaOperations.Focused(args));
                    return new Dictionary<string, object>
                    {
                        { "info", info },
                        { "focus", focus }
                    };
                }
                default:
                    throw new AgentOperationException("unknown_operation", "未知控制操作: " + operation);
            }
        }

        internal static object RunUiaWithTimeout(Func<object> action)
        {
            // UIA 提供程序可能在 Invoke() 里打开模态窗口并无限等待。
            // 把调用隔离到独立线程，管道线程只做有界等待，超时后仍能
            // 处理后续键鼠请求。超时的操作不自动重试。
            if (Interlocked.Increment(ref _pendingUiaTasks) > MaxPendingUiaTasks)
            {
                Interlocked.Decrement(ref _pendingUiaTasks);
                throw new AgentOperationException(
                    "uia_busy",
                    "UIA 工作已满，请等待之前的操作结束。");
            }

            Task<object> task;
            try
            {
                task = Task.Factory.StartNew(
                    action,
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }
            catch
            {
                Interlocked.Decrement(ref _pendingUiaTasks);
                throw;
            }

            task.ContinueWith(
                finished => Interlocked.Decrement(ref _pendingUiaTasks),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            bool completed;
            try
            {
                completed = task.Wait(TimeSpan.FromSeconds(10));
            }
            catch (AggregateException)
            {
                // 任务已结束但抛出了业务异常；交给下面解包。
                completed = true;
            }

            if (!completed)
            {
                throw new AgentOperationException(
                    "uia_timeout",
                    "UIA 操作在 10 秒内未返回；已停止等待，请勿自动重试可能已生效的操作。");
            }

            return task.GetAwaiter().GetResult();
        }

        private static string GetString(Dictionary<string, object> values, string name, bool required)
        {
            object value;
            if (!values.TryGetValue(name, out value) || value == null)
            {
                if (required)
                {
                    throw new AgentOperationException("invalid_arguments", "缺少参数: " + name);
                }

                return null;
            }

            var text = value as string;
            if (text == null)
            {
                throw new AgentOperationException("invalid_arguments", "参数 " + name + " 必须是字符串。");
            }

            return text;
        }

        private static Dictionary<string, object> GetDictionary(
            Dictionary<string, object> values,
            string name,
            bool required)
        {
            object value;
            if (!values.TryGetValue(name, out value) || value == null)
            {
                if (required)
                {
                    throw new AgentOperationException("invalid_arguments", "缺少参数: " + name);
                }

                return null;
            }

            var dictionary = value as Dictionary<string, object>;
            if (dictionary == null)
            {
                throw new AgentOperationException("invalid_arguments", "参数 " + name + " 必须是对象。");
            }

            return dictionary;
        }

        private void Log(string message)
        {
            if (_log != null)
            {
                _log(message);
            }
        }
    }

    internal sealed class AgentOperationException : Exception
    {
        public AgentOperationException(string code, string message)
            : base(message)
        {
            Code = code;
        }

        public string Code { get; private set; }
    }

    /// <summary>
    /// 所有真正触达 Windows 桌面/进程/剪贴板的操作。
    /// </summary>
    internal static class DesktopOperations
    {
        public const int ApiVersion = 5;
        private const int MaxClipboardTextCharacters = 1000000;
        private static readonly int InputSize = Marshal.SizeOf(typeof(DesktopNative.Input));
        private static readonly Dictionary<string, int> NamedKeys = BuildNamedKeys();
        private static readonly HashSet<int> ExtendedKeys = BuildExtendedKeys();

        public static object GetInfo()
        {
            var screen = GetVirtualScreen();
            DesktopNative.Point cursor;
            if (!DesktopNative.GetCursorPos(out cursor))
            {
                cursor = new DesktopNative.Point { X = 0, Y = 0 };
            }

            var process = Process.GetCurrentProcess();
            float dpi = 96f;
            try
            {
                using (var graphics = Graphics.FromHwnd(IntPtr.Zero))
                {
                    dpi = graphics.DpiX;
                }
            }
            catch
            {
                // 某些无桌面环境取不到 DPI，保留标准 96。
            }

            return new Dictionary<string, object>
            {
                { "apiVersion", ApiVersion },
                { "sessionId", process.SessionId },
                { "sessionName", Native.CurrentSessionName() },
                {
                    "virtualScreen",
                    new Dictionary<string, object>
                    {
                        { "left", screen.Left },
                        { "top", screen.Top },
                        { "width", screen.Width },
                        { "height", screen.Height }
                    }
                },
                {
                    "cursor",
                    new Dictionary<string, object>
                    {
                        { "x", cursor.X },
                        { "y", cursor.Y }
                    }
                },
                { "dpi", Math.Round(dpi, 1) },
                { "foregroundWindowId", DesktopNative.GetForegroundWindow().ToInt64() }
            };
        }

        public static object Screenshot(Dictionary<string, object> args)
        {
            var desktop = GetVirtualScreen();
            Rectangle region = desktop;
            if (args.ContainsKey("left") || args.ContainsKey("top")
                || args.ContainsKey("width") || args.ContainsKey("height"))
            {
                // 任一边界参数出现时启用区域模式；未给出的边沿用整个虚拟屏幕的对应值。
                var left = HasValue(args, "left") ? GetInt(args, "left", null, null) : desktop.Left;
                var top = HasValue(args, "top") ? GetInt(args, "top", null, null) : desktop.Top;
                var width = HasValue(args, "width") ? GetInt(args, "width", 1, 16384) : desktop.Width;
                var height = HasValue(args, "height") ? GetInt(args, "height", 1, 16384) : desktop.Height;
                region = new Rectangle(left, top, width, height);
                if ((long)left < desktop.Left
                    || (long)top < desktop.Top
                    || (long)left + width > desktop.Right
                    || (long)top + height > desktop.Bottom)
                {
                    throw new AgentOperationException(
                        "invalid_region",
                        "截图区域必须完全位于分身桌面虚拟屏幕内。");
                }
            }

            if (region.Width <= 0 || region.Height <= 0
                || (long)region.Width * region.Height > 40000000L)
            {
                throw new AgentOperationException("invalid_region", "截图区域过大。");
            }

            var format = NormalizeScreenshotFormat(GetString(args, "format", false));
            var quality = HasValue(args, "quality") ? GetInt(args, "quality", 1, 100) : 80;
            var maxWidth = HasValue(args, "maxWidth") ? GetInt(args, "maxWidth", 1, 16384) : 0;
            var maxHeight = HasValue(args, "maxHeight") ? GetInt(args, "maxHeight", 1, 16384) : 0;
            var maxBytes = HasValue(args, "maxBytes")
                ? GetInt(args, "maxBytes", 1024, 20 * 1024 * 1024)
                : 0;
            var includeCursor = GetBool(args, "includeCursor", false);
            var zoom = HasValue(args, "zoom") ? GetInt(args, "zoom", 1, 8) : 1;
            var grid = GetBool(args, "grid", false);

            try
            {
                using (var bitmap = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppArgb))
                {
                    using (var graphics = Graphics.FromImage(bitmap))
                    {
                        graphics.CopyFromScreen(
                            region.Location,
                            Point.Empty,
                            region.Size,
                            CopyPixelOperation.SourceCopy);
                    }

                    DesktopNative.Point cursor;
                    var hasCursor = DesktopNative.GetCursorPos(out cursor);
                    var cursorInRegion = hasCursor
                        && cursor.X >= region.Left && cursor.X < region.Right
                        && cursor.Y >= region.Top && cursor.Y < region.Bottom;

                    Bitmap scaled = null;
                    Bitmap zoomed = null;
                    try
                    {
                        scaled = ScaleForOutput(bitmap, maxWidth, maxHeight);
                        var output = scaled ?? bitmap;
                        if (zoom > 1)
                        {
                            // 只在真正放大前检查放大后的像素数；缩小后的图不应被
                            // 原始区域尺寸误判为超限。
                            if ((long)output.Width * zoom * output.Height * zoom > 16000000L)
                            {
                                throw new AgentOperationException(
                                    "invalid_region",
                                    "缩放后的截图过大，请缩小区域或降低 zoom。");
                            }

                            zoomed = ZoomForOutput(output, zoom);
                            output = zoomed;
                        }

                        var gridStep = 0;
                        if (grid)
                        {
                            var scaleX = (double)region.Width / output.Width;
                            gridStep = Math.Max(2, (int)Math.Round(10 / scaleX));
                            DrawGrid(output, gridStep);
                        }

                        if (includeCursor && cursorInRegion)
                        {
                            DrawCursorMarker(output, region, cursor);
                        }

                        var encoded = EncodeWithinBudget(
                            output,
                            format,
                            quality,
                            maxBytes);
                        var jpeg = string.Equals(encoded.Format, "jpeg", StringComparison.Ordinal);
                        var payload = new Dictionary<string, object>
                        {
                            { "width", encoded.Width },
                            { "height", encoded.Height },
                            { "left", region.Left },
                            { "top", region.Top },
                            { "format", encoded.Format },
                            { "mimeType", jpeg ? "image/jpeg" : "image/png" },
                            { "bytes", (long)encoded.Bytes.Length },
                            { "zoom", zoom },
                            { "grid", grid },
                            { "data", Convert.ToBase64String(encoded.Bytes) }
                        };
                        if (gridStep > 0)
                        {
                            payload["gridStep"] = gridStep;
                            payload["gridStepScreen"] = 10;
                        }
                        if (jpeg)
                        {
                            payload["quality"] = encoded.Quality;
                        }

                        if (maxBytes > 0)
                        {
                            payload["maxBytes"] = maxBytes;
                            payload["budgetMet"] = encoded.BudgetMet;
                        }

                        if (encoded.Width != output.Width || encoded.Height != output.Height)
                        {
                            payload["budgetScaled"] = true;
                        }

                        if (encoded.Width != region.Width || encoded.Height != region.Height)
                        {
                            // 图像被缩放时同时给出原始屏幕尺寸，调用方据此换算坐标。
                            payload["downscaled"] = true;
                            payload["screenWidth"] = region.Width;
                            payload["screenHeight"] = region.Height;
                            payload["scaleX"] = Math.Round(
                                (double)region.Width / encoded.Width,
                                4);
                            payload["scaleY"] = Math.Round(
                                (double)region.Height / encoded.Height,
                                4);
                            if (zoom > 1)
                            {
                                payload["zoomed"] = true;
                            }
                        }

                        if (hasCursor)
                        {
                            payload["cursor"] = new Dictionary<string, object>
                            {
                                { "x", cursor.X },
                                { "y", cursor.Y },
                                { "visible", cursorInRegion }
                            };
                        }

                        return payload;
                    }
                    finally
                    {
                        if (zoomed != null)
                        {
                            zoomed.Dispose();
                        }

                        if (scaled != null)
                        {
                            scaled.Dispose();
                        }
                    }
                }
            }
            catch (AgentOperationException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new AgentOperationException("screenshot_failed", "截取分身桌面失败: " + exception.Message);
            }
        }

        private static string NormalizeScreenshotFormat(string value)
        {
            if (String.IsNullOrWhiteSpace(value)
                || String.Equals(value, "png", StringComparison.OrdinalIgnoreCase))
            {
                return "png";
            }

            if (String.Equals(value, "jpeg", StringComparison.OrdinalIgnoreCase)
                || String.Equals(value, "jpg", StringComparison.OrdinalIgnoreCase))
            {
                return "jpeg";
            }

            throw new AgentOperationException("invalid_arguments", "参数 format 必须是 png 或 jpeg。");
        }

        private static Bitmap ScaleForOutput(Bitmap source, int maxWidth, int maxHeight)
        {
            if (maxWidth <= 0 && maxHeight <= 0)
            {
                return null;
            }

            var scale = 1.0;
            if (maxWidth > 0)
            {
                scale = Math.Min(scale, (double)maxWidth / source.Width);
            }

            if (maxHeight > 0)
            {
                scale = Math.Min(scale, (double)maxHeight / source.Height);
            }

            if (scale >= 1.0)
            {
                return null;
            }

            var width = Math.Max(1, (int)Math.Round(source.Width * scale));
            var height = Math.Max(1, (int)Math.Round(source.Height * scale));
            var target = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            try
            {
                using (var graphics = Graphics.FromImage(target))
                {
                    graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                    graphics.DrawImage(source, new Rectangle(0, 0, width, height));
                }

                return target;
            }
            catch
            {
                target.Dispose();
                throw;
            }
        }

        private static Bitmap ZoomForOutput(Bitmap source, int zoom)
        {
            var width = source.Width * zoom;
            var height = source.Height * zoom;
            var target = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            try
            {
                using (var graphics = Graphics.FromImage(target))
                {
                    // 最近邻放大，保留像素边界，便于数格子和定位小控件。
                    graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                    graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                    graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
                    graphics.DrawImage(source, new Rectangle(0, 0, width, height));
                }

                return target;
            }
            catch
            {
                target.Dispose();
                throw;
            }
        }

        private static void DrawGrid(Bitmap bitmap, int step)
        {
            if (step < 2)
            {
                return;
            }

            using (var graphics = Graphics.FromImage(bitmap))
            using (var pen = new Pen(Color.FromArgb(96, 255, 64, 64), 1))
            {
                for (var x = step; x < bitmap.Width; x += step)
                {
                    graphics.DrawLine(pen, x, 0, x, bitmap.Height - 1);
                }

                for (var y = step; y < bitmap.Height; y += step)
                {
                    graphics.DrawLine(pen, 0, y, bitmap.Width - 1, y);
                }
            }
        }

        private static void DrawCursorMarker(
            Bitmap bitmap,
            Rectangle region,
            DesktopNative.Point cursor)
        {
            var x = (float)(cursor.X - region.Left) * bitmap.Width / region.Width;
            var y = (float)(cursor.Y - region.Top) * bitmap.Height / region.Height;
            using (var graphics = Graphics.FromImage(bitmap))
            using (var halo = new Pen(Color.White, 4f))
            using (var marker = new Pen(Color.Red, 2f))
            {
                graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                graphics.DrawLine(halo, x - 10f, y, x + 10f, y);
                graphics.DrawLine(halo, x, y - 10f, x, y + 10f);
                graphics.DrawEllipse(halo, x - 6f, y - 6f, 12f, 12f);
                graphics.DrawLine(marker, x - 10f, y, x + 10f, y);
                graphics.DrawLine(marker, x, y - 10f, x, y + 10f);
                graphics.DrawEllipse(marker, x - 6f, y - 6f, 12f, 12f);
            }
        }

        private sealed class ScreenshotEncoding
        {
            public byte[] Bytes;
            public int Width;
            public int Height;
            public string Format;
            public int Quality;
            public bool BudgetMet;
        }

        private static ScreenshotEncoding EncodeWithinBudget(
            Bitmap source,
            string format,
            int quality,
            int maxBytes)
        {
            Bitmap scaled = null;
            try
            {
                var current = source;
                var appliedQuality = quality;
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    var bytes = EncodeScreenshot(current, format, appliedQuality);
                    if (maxBytes <= 0 || bytes.Length <= maxBytes)
                    {
                        return new ScreenshotEncoding
                        {
                            Bytes = bytes,
                            Width = current.Width,
                            Height = current.Height,
                            Format = format,
                            Quality = appliedQuality,
                            BudgetMet = true
                        };
                    }

                    if (string.Equals(format, "jpeg", StringComparison.Ordinal))
                    {
                        var candidates = new[]
                        {
                            Math.Min(appliedQuality, 75),
                            60,
                            45,
                            30
                        };
                        for (var i = 0; i < candidates.Length; i++)
                        {
                            if (candidates[i] >= appliedQuality)
                            {
                                continue;
                            }

                            var candidate = EncodeScreenshot(current, format, candidates[i]);
                            if (candidate.Length <= maxBytes)
                            {
                                return new ScreenshotEncoding
                                {
                                    Bytes = candidate,
                                    Width = current.Width,
                                    Height = current.Height,
                                    Format = format,
                                    Quality = candidates[i],
                                    BudgetMet = true
                                };
                            }

                            appliedQuality = candidates[i];
                        }
                    }

                    if (current.Width <= 200 || current.Height <= 150)
                    {
                        break;
                    }

                    var width = Math.Max(1, (int)(current.Width * 0.8));
                    var height = Math.Max(1, (int)(current.Height * 0.8));
                    var next = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                    try
                    {
                        using (var graphics = Graphics.FromImage(next))
                        {
                            graphics.InterpolationMode =
                                System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            graphics.PixelOffsetMode =
                                System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                            graphics.DrawImage(
                                current,
                                new Rectangle(0, 0, width, height));
                        }
                    }
                    catch
                    {
                        next.Dispose();
                        throw;
                    }

                    if (scaled != null)
                    {
                        scaled.Dispose();
                    }

                    scaled = next;
                    current = next;
                }

                var finalBytes = EncodeScreenshot(current, format, appliedQuality);
                return new ScreenshotEncoding
                {
                    Bytes = finalBytes,
                    Width = current.Width,
                    Height = current.Height,
                    Format = format,
                    Quality = appliedQuality,
                    BudgetMet = maxBytes <= 0 || finalBytes.Length <= maxBytes
                };
            }
            finally
            {
                if (scaled != null)
                {
                    scaled.Dispose();
                }
            }
        }

        private static byte[] EncodeScreenshot(
            Bitmap bitmap,
            string format,
            int quality)
        {
            using (var memory = new MemoryStream())
            {
                SaveScreenshot(bitmap, memory, format, quality);
                return memory.ToArray();
            }
        }

        private static void SaveScreenshot(Bitmap bitmap, Stream stream, string format, int quality)
        {
            if (!String.Equals(format, "jpeg", StringComparison.Ordinal))
            {
                bitmap.Save(stream, ImageFormat.Png);
                return;
            }

            ImageCodecInfo codec = null;
            var encoders = ImageCodecInfo.GetImageEncoders();
            for (var i = 0; i < encoders.Length; i++)
            {
                if (encoders[i].FormatID == ImageFormat.Jpeg.Guid)
                {
                    codec = encoders[i];
                    break;
                }
            }

            if (codec == null)
            {
                bitmap.Save(stream, ImageFormat.Jpeg);
                return;
            }

            using (var parameters = new EncoderParameters(1))
            {
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                bitmap.Save(stream, codec, parameters);
            }
        }

        public static object MouseMove(Dictionary<string, object> args)
        {
            var x = GetInt(args, "x", -100000, 100000);
            var y = GetInt(args, "y", -100000, 100000);
            var durationMs = HasValue(args, "durationMs")
                ? GetInt(args, "durationMs", 0, 2000)
                : 0;
            long windowId;
            var point = ResolveWindowPoint(args, x, y, out windowId);
            var desktop = GetVirtualScreen();
            if (!desktop.Contains(point.X, point.Y))
            {
                throw new AgentOperationException(
                    "invalid_coordinates",
                    "鼠标终点不在分身桌面虚拟屏幕范围内。");
            }

            var steps = 0;
            long elapsedMs = 0;
            if (durationMs > 0)
            {
                steps = MoveMouseSmooth(point.X, point.Y, durationMs, out elapsedMs);
            }
            else
            {
                MoveMouse(point.X, point.Y);
            }

            var result = new Dictionary<string, object> { { "x", x }, { "y", y } };
            if (durationMs > 0)
            {
                result["durationMs"] = durationMs;
                result["steps"] = steps;
                result["elapsedMs"] = elapsedMs;
            }

            AddPointDetails(result, windowId, point);
            return result;
        }

        private static int MoveMouseSmooth(
            int targetX,
            int targetY,
            int durationMs,
            out long elapsedMs)
        {
            DesktopNative.Point start;
            if (!DesktopNative.GetCursorPos(out start))
            {
                MoveMouse(targetX, targetY);
                elapsedMs = 0;
                return 1;
            }

            var steps = Math.Max(2, Math.Min(120, durationMs / 15));
            var stopwatch = Stopwatch.StartNew();
            for (var index = 1; index <= steps; index++)
            {
                var ratio = (double)index / steps;
                var x = (int)Math.Round(start.X + (targetX - start.X) * ratio);
                var y = (int)Math.Round(start.Y + (targetY - start.Y) * ratio);
                MoveMouse(x, y);
                var dueMs = (long)Math.Round((double)durationMs * index / steps);
                var remaining = dueMs - stopwatch.ElapsedMilliseconds;
                if (remaining > 0)
                {
                    Thread.Sleep((int)remaining);
                }
            }

            // 最后一步精确落在目标上，避免取整误差。
            MoveMouse(targetX, targetY);
            elapsedMs = stopwatch.ElapsedMilliseconds;
            return steps;
        }

        public static object MouseClick(
            Dictionary<string, object> args,
            Func<bool> validateBeforeMouseDown = null)
        {
            var x = GetInt(args, "x", null, null);
            var y = GetInt(args, "y", null, null);
            var button = GetString(args, "button", false) ?? "left";
            var clicks = HasValue(args, "clicks") ? GetInt(args, "clicks", 1, 3) : 1;
            var holdMs = HasValue(args, "holdMs") ? GetInt(args, "holdMs", 0, 5000) : 20;
            var flags = GetButtonFlags(button);
            var delivery = GetString(args, "delivery", false) ?? "auto";
            if (String.Equals(delivery, "background", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasValue(args, "windowId"))
                {
                    throw new AgentOperationException(
                        "invalid_arguments",
                        "delivery=background 的鼠标点击需要 windowId。");
                }

                var target = GetWindow(args);
                DesktopNative.Rect client;
                if (!DesktopNative.GetClientRect(target, out client))
                {
                    throw new AgentOperationException("invalid_window", "无法读取窗口客户区。");
                }

                var clientWidth = client.Right - client.Left;
                var clientHeight = client.Bottom - client.Top;
                if (x < 0 || y < 0 || x >= clientWidth || y >= clientHeight)
                {
                    throw new AgentOperationException(
                        "invalid_coordinates",
                        "窗口坐标超出客户区 (" + clientWidth + " x " + clientHeight + ")。");
                }

                PostBackgroundClick(target, x, y, button, clicks, holdMs);
                var origin = new DesktopNative.Point { X = 0, Y = 0 };
                DesktopNative.ClientToScreen(target, ref origin);
                var backgroundResult = new Dictionary<string, object>
                {
                    { "x", x },
                    { "y", y },
                    { "screenX", origin.X + x },
                    { "screenY", origin.Y + y },
                    { "button", button.ToLowerInvariant() },
                    { "clicks", clicks },
                    { "holdMs", holdMs },
                    { "windowId", target.ToInt64() },
                    { "delivery", "background" }
                };
                if (DesktopNative.IsIconic(target))
                {
                    backgroundResult["warning"] =
                        "目标窗口已最小化，后台点击/输入可能不生效；"
                        + "可先 desktop_window_focus 或改用 foreground。";
                }

                return backgroundResult;
            }
            long windowId;
            var point = ResolveWindowPoint(args, x, y, out windowId);
            MoveMouse(point.X, point.Y);
            Thread.Sleep(15);
            if (validateBeforeMouseDown != null)
            {
                if (!validateBeforeMouseDown())
                {
                    throw new AgentOperationException(
                        "element_not_clickable",
                        "指针移动后目标元素已被遮挡或失效。");
                }

                // 校验通过后把指针重新钉到同一坐标，再立即按下，避免校验
                // 与按下之间光标被移走。
                MoveMouse(point.X, point.Y);
            }

            for (var i = 0; i < clicks; i++)
            {
                SendMousePress(flags.Down, flags.Up, holdMs);
                if (i + 1 < clicks)
                {
                    Thread.Sleep(70);
                }
            }

            var result = new Dictionary<string, object>
            {
                { "x", x },
                { "y", y },
                { "button", button.ToLowerInvariant() },
                { "clicks", clicks },
                { "holdMs", holdMs }
            };
            AddPointDetails(result, windowId, point);
            return result;
        }

        public static object MouseDrag(Dictionary<string, object> args)
        {
            var fromX = GetInt(args, "fromX", null, null);
            var fromY = GetInt(args, "fromY", null, null);
            var toX = GetInt(args, "toX", null, null);
            var toY = GetInt(args, "toY", null, null);
            var button = GetString(args, "button", false) ?? "left";
            var duration = HasValue(args, "durationMs") ? GetInt(args, "durationMs", 0, 10000) : 400;
            var steps = HasValue(args, "steps")
                ? GetInt(args, "steps", 1, 100)
                : Math.Max(1, Math.Min(50, Math.Max(1, duration / 20)));
            var holdMs = HasValue(args, "holdMs") ? GetInt(args, "holdMs", 0, 5000) : 0;
            var flags = GetButtonFlags(button);
            long windowId;
            var fromPoint = ResolveWindowPoint(args, fromX, fromY, out windowId);
            var toPoint = ResolveWindowPoint(args, toX, toY, out windowId);

            // 先验证两个端点再按下鼠标：终点越界时不能留下已经发生的点击/拖动。
            // 逐步 MoveMouse 仍会再检查，以应对拖动期间虚拟屏幕变化。
            var desktop = GetVirtualScreen();
            EnsurePointInsideVirtualScreen(desktop, fromPoint.X, fromPoint.Y);
            EnsurePointInsideVirtualScreen(desktop, toPoint.X, toPoint.Y);

            MoveMouse(fromPoint.X, fromPoint.Y);
            Thread.Sleep(15);
            SendMouse(flags.Down);
            try
            {
                if (holdMs > 0)
                {
                    Thread.Sleep(holdMs);
                }

                var started = Stopwatch.StartNew();
                for (var i = 1; i <= steps; i++)
                {
                    var targetMilliseconds = (long)duration * i / steps;
                    var remaining = targetMilliseconds - started.ElapsedMilliseconds;
                    if (remaining > 0)
                    {
                        Thread.Sleep((int)remaining);
                    }

                    var x = fromPoint.X + ((toPoint.X - fromPoint.X) * i / steps);
                    var y = fromPoint.Y + ((toPoint.Y - fromPoint.Y) * i / steps);
                    MoveMouse(x, y);
                }
            }
            finally
            {
                SendMouse(flags.Up);
            }

            var result = new Dictionary<string, object>
            {
                { "fromX", fromX },
                { "fromY", fromY },
                { "toX", toX },
                { "toY", toY },
                { "button", button.ToLowerInvariant() },
                { "durationMs", duration },
                { "steps", steps },
                { "holdMs", holdMs },
                { "fromScreenX", fromPoint.X },
                { "fromScreenY", fromPoint.Y },
                { "toScreenX", toPoint.X },
                { "toScreenY", toPoint.Y }
            };
            if (windowId != 0)
            {
                result["windowId"] = windowId;
            }

            return result;
        }

        public static object MouseScroll(Dictionary<string, object> args)
        {
            var x = GetInt(args, "x", null, null);
            var y = GetInt(args, "y", null, null);
            var delta = GetInt(args, "delta", -10000, 10000);
            var horizontal = GetBool(args, "horizontal", false);
            long windowId;
            var point = ResolveWindowPoint(args, x, y, out windowId);
            MoveMouse(point.X, point.Y);
            Thread.Sleep(15);
            SendMouseInput(0, 0, delta, horizontal
                ? DesktopNative.MouseEventHWheel
                : DesktopNative.MouseEventWheel);
            var result = new Dictionary<string, object>
            {
                { "x", x },
                { "y", y },
                { "delta", delta },
                { "horizontal", horizontal }
            };
            AddPointDetails(result, windowId, point);
            return result;
        }

        public static object MouseButton(Dictionary<string, object> args)
        {
            var button = GetString(args, "button", false) ?? "left";
            var action = (GetString(args, "action", true) ?? string.Empty).ToLowerInvariant();
            var flags = GetButtonFlags(button);
            if (String.Equals(action, "down", StringComparison.Ordinal))
            {
                SendMouse(flags.Down);
            }
            else if (String.Equals(action, "up", StringComparison.Ordinal))
            {
                SendMouse(flags.Up);
            }
            else
            {
                throw new AgentOperationException(
                    "invalid_arguments",
                    "action 必须是 down 或 up。");
            }

            return new Dictionary<string, object>
            {
                { "button", button.ToLowerInvariant() },
                { "action", action }
            };
        }

        public static object KeyboardText(Dictionary<string, object> args)
        {
            var text = GetString(args, "text", true);
            var characterCount = CountUnicodeCharacters(text);
            if (characterCount > 100000)
            {
                throw new AgentOperationException("invalid_arguments", "文本超过 100000 字符上限。");
            }

            var mode = GetString(args, "mode", false) ?? "auto";
            var elementId = HasValue(args, "elementId")
                ? GetInt(args, "elementId", 1, Int32.MaxValue)
                : -1;
            var delivery = GetString(args, "delivery", false) ?? "auto";

            if (String.Equals(delivery, "background", StringComparison.OrdinalIgnoreCase))
            {
                if (elementId <= 0)
                {
                    throw new AgentOperationException(
                        "invalid_arguments",
                        "delivery=background 的文本输入需要 elementId。");
                }

                var backgroundArguments = new Dictionary<string, object>
                {
                    { "elementId", elementId },
                    { "text", text }
                };
                return SessionAgentControlServer.RunUiaWithTimeout(
                    delegate { return UiaOperations.WriteTextBackground(backgroundArguments); });
            }

            if (String.Equals(mode, "uia", StringComparison.OrdinalIgnoreCase))
            {
                if (elementId <= 0)
                {
                    throw new AgentOperationException("invalid_arguments", "mode=uia 需要 elementId。");
                }

                return WriteTextWithUia(elementId, text);
            }

            if (String.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase)
                && elementId > 0)
            {
                try
                {
                    return WriteTextWithUia(elementId, text);
                }
                catch (AgentOperationException exception)
                {
                    // 元素不支持 ValuePattern 时才回退到键盘；只读、失效等错误
                    // 必须原样返回，不能把文本敲到别处。
                    if (!String.Equals(exception.Code, "pattern_not_supported", StringComparison.Ordinal))
                    {
                        throw;
                    }
                }
            }

            if (!String.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase)
                && !String.Equals(mode, "unicode", StringComparison.OrdinalIgnoreCase)
                && !String.Equals(mode, "clipboard", StringComparison.OrdinalIgnoreCase))
            {
                throw new AgentOperationException(
                    "invalid_arguments",
                    "mode 必须是 auto、uia、clipboard 或 unicode。");
            }

            PrepareKeyboardTarget(args);

            if (String.Equals(mode, "clipboard", StringComparison.OrdinalIgnoreCase))
            {
                PasteTextViaClipboard(text);
                return new Dictionary<string, object>
                {
                    { "length", characterCount },
                    { "mode", "clipboard" }
                };
            }

            for (var i = 0; i < text.Length; i++)
            {
                var character = text[i];
                if (Char.IsHighSurrogate(character)
                    && i + 1 < text.Length
                    && Char.IsLowSurrogate(text[i + 1]))
                {
                    SendUnicodeCharacterPair(character, text[i + 1]);
                    i++;
                    continue;
                }

                if (character == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        continue;
                    }

                    SendVirtualKey(0x0D, false);
                    continue;
                }

                if (character == '\n')
                {
                    SendVirtualKey(0x0D, false);
                    continue;
                }

                if (character == '\t')
                {
                    SendVirtualKey(0x09, false);
                    continue;
                }

                SendUnicodeCharacter(character);
            }

            return new Dictionary<string, object>
            {
                { "length", characterCount },
                { "mode", "unicode" }
            };
        }

        private static object WriteTextWithUia(int elementId, string text)
        {
            var arguments = new Dictionary<string, object>
            {
                { "elementId", elementId },
                { "text", text }
            };
            return SessionAgentControlServer.RunUiaWithTimeout(
                delegate { return UiaOperations.SetValue(arguments); });
        }

        private static void PasteTextViaClipboard(string text)
        {
            string previous = null;
            var hadPrevious = false;
            try
            {
                RetryClipboard(delegate
                {
                    if (Clipboard.ContainsText())
                    {
                        previous = Clipboard.GetText();
                        hadPrevious = true;
                    }

                    return null;
                });
            }
            catch (AgentOperationException)
            {
                // 读不到原文本时仍然继续写入并粘贴。
            }

            RetryClipboard(delegate
            {
                Clipboard.SetText(text);
                return null;
            });

            Exception pasteError = null;
            Exception releaseError = null;
            var ctrlDown = false;
            try
            {
                SendVirtualKey(0x11, false, true);
                ctrlDown = true;
                Thread.Sleep(20);
                SendKeyPress(0x56, false);
            }
            catch (Exception exception)
            {
                pasteError = exception;
            }

            if (ctrlDown)
            {
                try
                {
                    SendVirtualKey(0x11, false, false);
                }
                catch (Exception exception)
                {
                    releaseError = exception;
                }
            }

            // 给目标程序读取剪贴板的时间；即使粘贴失败也尽量恢复原文本。
            Thread.Sleep(120);
            if (hadPrevious)
            {
                try
                {
                    RetryClipboard(delegate
                    {
                        Clipboard.SetText(previous);
                        return null;
                    });
                }
                catch (AgentOperationException)
                {
                    // 恢复失败不影响已经粘贴的文本。
                }
            }

            if (pasteError != null)
            {
                throw pasteError;
            }

            if (releaseError != null)
            {
                // 粘贴成功但 Ctrl 未能释放：必须把错误报给调用方。
                throw releaseError;
            }
        }

        public static object KeyboardKey(Dictionary<string, object> args)
        {
            var key = GetString(args, "key", true);
            var action = GetString(args, "action", false) ?? "press";
            var repeat = HasValue(args, "repeat") ? GetInt(args, "repeat", 1, 100) : 1;
            var holdMs = HasValue(args, "holdMs") ? GetInt(args, "holdMs", 0, 5000) : 0;
            var virtualKey = ResolveKey(key, true);
            var extended = ExtendedKeys.Contains(virtualKey);
            PrepareKeyboardTarget(args);

            if (String.Equals(action, "down", StringComparison.OrdinalIgnoreCase))
            {
                SendVirtualKey(virtualKey, extended, true);
            }
            else if (String.Equals(action, "up", StringComparison.OrdinalIgnoreCase))
            {
                SendVirtualKey(virtualKey, extended, false);
            }
            else if (String.Equals(action, "press", StringComparison.OrdinalIgnoreCase))
            {
                for (var i = 0; i < repeat; i++)
                {
                    SendKeyPress(virtualKey, extended, holdMs);
                    if (i + 1 < repeat)
                    {
                        Thread.Sleep(40);
                    }
                }
            }
            else
            {
                throw new AgentOperationException("invalid_arguments", "action 必须是 press、down 或 up。");
            }

            return new Dictionary<string, object>
            {
                { "key", key },
                { "action", action.ToLowerInvariant() },
                { "repeat", repeat },
                { "holdMs", holdMs }
            };
        }

        public static object KeyboardHotkey(Dictionary<string, object> args)
        {
            object rawKeys;
            var keysObject = args.TryGetValue("keys", out rawKeys) ? rawKeys as object[] : null;
            if (keysObject == null || keysObject.Length == 0 || keysObject.Length > 8)
            {
                throw new AgentOperationException("invalid_arguments", "keys 必须包含 1-8 个按键。");
            }

            var keys = new List<string>();
            for (var i = 0; i < keysObject.Length; i++)
            {
                var key = keysObject[i] as string;
                if (String.IsNullOrWhiteSpace(key))
                {
                    throw new AgentOperationException("invalid_arguments", "keys 中每一项都必须是字符串。");
                }

                keys.Add(key);
            }

            var modifiers = new List<int>();
            for (var i = 0; i < keys.Count - 1; i++)
            {
                var modifier = ResolveModifier(keys[i]);
                if (modifier == 0)
                {
                    throw new AgentOperationException(
                        "invalid_arguments",
                        "热键最后一项是主键，之前的项必须为 ctrl、alt、shift 或 win。");
                }

                modifiers.Add(modifier);
            }

            var primary = ResolveKey(keys[keys.Count - 1], false);
            if (ResolveModifier(keys[keys.Count - 1]) != 0)
            {
                throw new AgentOperationException("invalid_arguments", "热键最后一项不能是修饰键。");
            }

            PrepareKeyboardTarget(args);

            var holdMs = HasValue(args, "holdMs") ? GetInt(args, "holdMs", 0, 5000) : 30;
            var pressed = new List<int>();
            var primaryPressed = false;
            Exception operationException = null;
            try
            {
                for (var i = 0; i < modifiers.Count; i++)
                {
                    var vk = modifiers[i];
                    SendVirtualKey(vk, ExtendedKeys.Contains(vk), true);
                    pressed.Add(vk);
                }

                SendVirtualKey(primary, ExtendedKeys.Contains(primary), true);
                primaryPressed = true;
                if (holdMs > 0)
                {
                    Thread.Sleep(holdMs);
                }

                SendVirtualKey(primary, ExtendedKeys.Contains(primary), false);
                primaryPressed = false;
            }
            catch (Exception exception)
            {
                operationException = exception;
            }

            Exception cleanupException = null;
            if (primaryPressed)
            {
                try
                {
                    SendVirtualKey(primary, ExtendedKeys.Contains(primary), false);
                }
                catch (Exception exception)
                {
                    cleanupException = exception;
                }
            }

            for (var i = pressed.Count - 1; i >= 0; i--)
            {
                try
                {
                    SendVirtualKey(pressed[i], ExtendedKeys.Contains(pressed[i]), false);
                }
                catch (Exception exception)
                {
                    // 主键释放失败后仍要继续释放修饰键；保留第一个清理错误。
                    if (cleanupException == null)
                    {
                        cleanupException = exception;
                    }
                }
            }

            if (operationException != null)
            {
                ExceptionDispatchInfo.Capture(operationException).Throw();
            }

            if (cleanupException != null)
            {
                // 修饰键可能仍处于按下状态，不能把这次热键报告为成功。
                throw new AgentOperationException(
                    "keyboard_failed",
                    "热键已发送，但释放修饰键失败: " + cleanupException.Message);
            }

            return new Dictionary<string, object>
            {
                { "keys", keys },
                { "holdMs", holdMs }
            };
        }

        public static object ListWindows(Dictionary<string, object> args)
        {
            var includeHidden = GetBool(args, "includeHidden", false);
            var includeUntitled = GetBool(args, "includeUntitled", false);
            var windows = new List<object>();
            DesktopNative.EnumWindows(delegate(IntPtr window, IntPtr parameter)
            {
                if (!includeHidden && !DesktopNative.IsWindowVisible(window))
                {
                    return true;
                }

                var title = GetWindowTitle(window);
                if (!includeUntitled && String.IsNullOrWhiteSpace(title))
                {
                    return true;
                }

                int processId;
                DesktopNative.GetWindowThreadProcessId(window, out processId);
                var className = GetWindowClass(window);
                DesktopNative.Rect rect;
                var hasRect = DesktopNative.GetWindowRect(window, out rect);
                var item = new Dictionary<string, object>
                {
                    { "windowId", window.ToInt64() },
                    { "processId", processId },
                    { "title", title },
                    { "className", className },
                    { "visible", DesktopNative.IsWindowVisible(window) }
                };
                var owner = DesktopNative.GetWindow(window, 4);
                item["ownerWindowId"] = owner == IntPtr.Zero ? 0L : owner.ToInt64();

                if (hasRect)
                {
                    item["bounds"] = new Dictionary<string, object>
                    {
                        { "left", rect.Left },
                        { "top", rect.Top },
                        { "width", Math.Max(0, rect.Right - rect.Left) },
                        { "height", Math.Max(0, rect.Bottom - rect.Top) }
                    };
                }

                DesktopNative.Rect clientRect;
                if (DesktopNative.GetClientRect(window, out clientRect))
                {
                    var clientOrigin = new DesktopNative.Point { X = 0, Y = 0 };
                    if (DesktopNative.ClientToScreen(window, ref clientOrigin))
                    {
                        // 客户区坐标和输入工具的 windowId 坐标系一致；窗口边框、
                        // 标题栏和最大化时超出屏幕的边都不算。
                        item["clientBounds"] = new Dictionary<string, object>
                        {
                            { "left", clientOrigin.X },
                            { "top", clientOrigin.Y },
                            { "width", Math.Max(0, clientRect.Right - clientRect.Left) },
                            { "height", Math.Max(0, clientRect.Bottom - clientRect.Top) }
                        };
                    }
                }

                windows.Add(item);
                return true;
            }, IntPtr.Zero);

            return new Dictionary<string, object>
            {
                { "windows", windows },
                { "count", windows.Count }
            };
        }

        public static object FocusWindow(Dictionary<string, object> args)
        {
            var window = GetWindow(args);
            // 只有最小化才需要还原；SW_RESTORE 会把最大化窗口退回普通尺寸，
            // 甚至退回到之前的屏幕外位置。
            if (DesktopNative.IsIconic(window))
            {
                DesktopNative.ShowWindow(window, DesktopNative.SwRestore);
            }

            var visibility = GetBool(args, "ensureVisible", false)
                ? EnsureWindowVisible(window)
                : "unchanged";

            if (string.Equals(visibility, "failed", StringComparison.Ordinal))
            {
                throw new AgentOperationException(
                    "window_move_failed",
                    "无法将目标窗口移回可见区域。");
            }

            ActivateWindow(window);
            return new Dictionary<string, object>
            {
                { "windowId", window.ToInt64() },
                { "title", GetWindowTitle(window) },
                { "visibility", visibility }
            };
        }

        /// <summary>
        /// 把完全或部分在屏幕外的窗口移回可见区域。窗口比桌面还大时改为最大化。
        /// 只移动位置，不改变大小，也不激活窗口。
        /// </summary>
        private static string EnsureWindowVisible(IntPtr window)
        {
            var desktop = GetVirtualScreen();
            DesktopNative.Rect rect;
            if (!DesktopNative.GetWindowRect(window, out rect))
            {
                return "unknown";
            }

            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width <= 0 || height <= 0)
            {
                return "unknown";
            }

            var current = new Rectangle(rect.Left, rect.Top, width, height);
            var visible = Rectangle.Intersect(current, desktop);
            if (visible.Width >= width && visible.Height >= height)
            {
                return "visible";
            }

            if (width > desktop.Width || height > desktop.Height)
            {
                // 隐藏窗口的 ShowWindow 可能返回 false 但实际已最大化；只有仍处于
                // 最小化状态才算失败。
                if (!DesktopNative.ShowWindow(window, DesktopNative.SwMaximize)
                    && DesktopNative.IsIconic(window))
                {
                    return "failed";
                }

                return "maximized";
            }

            var left = Math.Min(
                Math.Max(rect.Left, desktop.Left),
                desktop.Right - width);
            var top = Math.Min(
                Math.Max(rect.Top, desktop.Top),
                desktop.Bottom - height);
            if (left == rect.Left && top == rect.Top)
            {
                return "visible";
            }

            if (!DesktopNative.SetWindowPos(
                    window,
                    IntPtr.Zero,
                    left,
                    top,
                    0,
                    0,
                    DesktopNative.SwpNoSize
                    | DesktopNative.SwpNoZOrder
                    | DesktopNative.SwpNoActivate))
            {
                return "failed";
            }

            // 只有确认窗口已经完整落在虚拟屏幕内才报告 moved。
            DesktopNative.Rect moved;
            if (!DesktopNative.GetWindowRect(window, out moved))
            {
                return "unknown";
            }

            var movedRect = new Rectangle(
                moved.Left,
                moved.Top,
                moved.Right - moved.Left,
                moved.Bottom - moved.Top);
            if (movedRect.Width <= 0 || movedRect.Height <= 0)
            {
                return "failed";
            }

            var movedVisible = Rectangle.Intersect(movedRect, desktop);
            return movedVisible.Width >= movedRect.Width
                   && movedVisible.Height >= movedRect.Height
                ? "moved"
                : "failed";
        }

        private static void ActivateWindow(IntPtr window)
        {
            var foreground = DesktopNative.GetForegroundWindow();
            int foregroundProcessId;
            var foregroundThread = foreground == IntPtr.Zero
                ? 0
                : DesktopNative.GetWindowThreadProcessId(foreground, out foregroundProcessId);
            var currentThread = DesktopNative.GetCurrentThreadId();
            var attached = false;
            if (foregroundThread != 0 && foregroundThread != currentThread)
            {
                attached = DesktopNative.AttachThreadInput(currentThread, foregroundThread, true);
            }

            try
            {
                DesktopNative.BringWindowToTop(window);
                DesktopNative.SetForegroundWindow(window);
                DesktopNative.SetFocus(window);
            }
            finally
            {
                if (attached)
                {
                    DesktopNative.AttachThreadInput(currentThread, foregroundThread, false);
                }
            }

            if (DesktopNative.GetForegroundWindow() != window)
            {
                throw new AgentOperationException("focus_failed", "Windows 拒绝切换前台窗口。");
            }
        }

        public static object CloseWindow(Dictionary<string, object> args)
        {
            var window = GetWindow(args);
            if (!DesktopNative.PostMessage(window, DesktopNative.WmClose, IntPtr.Zero, IntPtr.Zero))
            {
                throw new AgentOperationException("close_failed", "无法向窗口发送关闭请求。");
            }

            return new Dictionary<string, object>
            {
                { "windowId", window.ToInt64() },
                { "title", GetWindowTitle(window) }
            };
        }

        public static object ListProcesses(Dictionary<string, object> args)
        {
            var includePath = GetBool(args, "includePath", false);
            var currentSession = Process.GetCurrentProcess().SessionId;
            var items = new List<object>();
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        if (process.SessionId != currentSession)
                        {
                            continue;
                        }

                        var item = new Dictionary<string, object>
                        {
                            { "processId", process.Id },
                            { "name", process.ProcessName }
                        };
                        if (includePath)
                        {
                            try
                            {
                                item["path"] = process.MainModule.FileName;
                            }
                            catch
                            {
                                item["path"] = null;
                            }
                        }

                        items.Add(item);
                    }
                    catch
                    {
                        // 进程可能在枚举时退出，或不允许查询，跳过即可。
                    }
                }
            }

            return new Dictionary<string, object>
            {
                { "processes", items },
                { "count", items.Count }
            };
        }

        public static object LaunchProcess(Dictionary<string, object> args)
        {
            var target = GetString(args, "target", true);
            if (String.IsNullOrWhiteSpace(target))
            {
                throw new AgentOperationException("invalid_arguments", "target 不能为空。");
            }

            var arguments = GetString(args, "arguments", false) ?? String.Empty;
            var workingDirectory = GetString(args, "workingDirectory", false);
            if (String.IsNullOrWhiteSpace(workingDirectory) && Path.IsPathRooted(target))
            {
                workingDirectory = Path.GetDirectoryName(target);
            }

            var requestedElevated = GetBool(args, "elevated", false);
            var elevationState = SessionAgentTokenHelper.GetElevationState();
            if (elevationState == SessionAgentElevationState.Unknown)
            {
                throw new AgentOperationException(
                    "identity_unknown",
                    "无法确认分身端的完整性级别，拒绝启动程序。");
            }

            var actualElevated =
                elevationState == SessionAgentElevationState.Elevated;

            // 高权限 Agent 使用 linked limited token 启动普通进程；
            // 内置 Administrator 或关闭 UAC 时没有 linked token，只能使用当前
            // 高权限令牌，并在结果中明确告知。
            if (!requestedElevated)
            {
                IntPtr limitedToken;
                var lookup = SessionAgentTokenHelper.TryGetLinkedLimitedToken(
                    out limitedToken);
                if (lookup == LinkedTokenLookupResult.Error)
                {
                    throw new AgentOperationException(
                        "token_lookup_failed",
                        "无法查询普通权限令牌，拒绝以管理员权限代替启动。");
                }

                if (lookup == LinkedTokenLookupResult.Found)
                {
                    try
                    {
                        int processId;
                        string error;
                        if (!SessionAgentTokenHelper.TryLaunchWithToken(
                                target,
                                arguments,
                                workingDirectory,
                                limitedToken,
                                out processId,
                                out error))
                        {
                            throw new AgentOperationException("launch_failed", error);
                        }

                        var limitedResult = new Dictionary<string, object>
                        {
                            { "started", true },
                            { "processId", processId },
                            { "target", target },
                            { "elevated", false },
                            { "requestedElevated", false }
                        };
                        try
                        {
                            using (var launched = Process.GetProcessById(processId))
                            {
                                limitedResult["name"] = launched.ProcessName;
                            }
                        }
                        catch
                        {
                            // 名称只是附加信息。
                        }

                        return limitedResult;
                    }
                    finally
                    {
                        SessionAgentTokenHelper.CloseToken(limitedToken);
                    }
                }
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = target,
                Arguments = arguments,
                // 不经 Explorer/DDE，确保新进程直接创建在分身会话中。
                UseShellExecute = false
            };
            if (!String.IsNullOrWhiteSpace(workingDirectory))
            {
                startInfo.WorkingDirectory = workingDirectory;
            }

            try
            {
                var process = Process.Start(startInfo);
                if (process == null)
                {
                    return new Dictionary<string, object>
                    {
                        { "started", true },
                        { "processId", 0 },
                        { "target", target },
                        { "elevated", actualElevated },
                        { "requestedElevated", requestedElevated }
                    };
                }

                using (process)
                {
                    var result = new Dictionary<string, object>
                    {
                        { "started", true },
                        { "processId", process.Id },
                        { "target", target },
                        { "elevated", actualElevated },
                        { "requestedElevated", requestedElevated }
                    };

                    try
                    {
                        result["name"] = process.ProcessName;
                    }
                    catch
                    {
                    }

                    if (!requestedElevated && actualElevated)
                    {
                        result["warning"] =
                            "当前账户没有可用的普通权限令牌（内置管理员或 UAC 未启用），实际以管理员权限启动。";
                        Program.Log(
                            "普通权限启动回退：没有 linked limited token，实际以管理员权限启动 "
                            + target + "（pid=" + process.Id + "）。");
                    }

                    return result;
                }
            }
            catch (Exception exception)
            {
                throw new AgentOperationException("launch_failed", "启动程序失败: " + exception.Message);
            }
        }

        public static object KillProcess(Dictionary<string, object> args)
        {
            var processId = GetInt(args, "processId", 1, Int32.MaxValue);
            var requestedElevated = GetBool(args, "elevated", false);
            if (processId == Process.GetCurrentProcess().Id)
            {
                throw new AgentOperationException("invalid_process", "不能结束后台代理自身。");
            }

            try
            {
                using (var process = Process.GetProcessById(processId))
                {
                    if (process.SessionId != Process.GetCurrentProcess().SessionId)
                    {
                        throw new AgentOperationException("invalid_process", "只允许结束后台分身会话内的进程。");
                    }

                    var name = process.ProcessName;
                    DateTime creationTimeUtc;
                    try
                    {
                        creationTimeUtc = process.StartTime.ToUniversalTime();
                    }
                    catch (Exception)
                    {
                        throw new AgentOperationException(
                            "invalid_process",
                            "无法确认目标进程的创建时间，拒绝结束进程。");
                    }

                    if (!requestedElevated)
                    {
                        IntPtr limitedToken;
                        var lookup = SessionAgentTokenHelper.TryGetLinkedLimitedToken(
                            out limitedToken);
                        if (lookup == LinkedTokenLookupResult.Error)
                        {
                            throw new AgentOperationException(
                                "token_lookup_failed",
                                "无法查询普通权限令牌，拒绝以管理员权限代替结束进程。");
                        }

                        if (lookup == LinkedTokenLookupResult.Found)
                        {
                            try
                            {
                                bool terminated;
                                string error;
                                if (!SessionAgentTokenHelper.TryKillWithToken(
                                        processId,
                                        creationTimeUtc,
                                        limitedToken,
                                        out terminated,
                                        out error))
                                {
                                    throw new AgentOperationException("kill_failed", error);
                                }

                                var limitedResult = new Dictionary<string, object>
                                {
                                    { "processId", processId },
                                    { "name", name },
                                    { "terminated", terminated },
                                    { "elevated", false },
                                    { "requestedElevated", false }
                                };
                                if (!terminated)
                                {
                                    limitedResult["message"] = "终止已请求，但进程未在 3 秒内确认退出。";
                                }

                                return limitedResult;
                            }
                            finally
                            {
                                SessionAgentTokenHelper.CloseToken(limitedToken);
                            }
                        }
                    }

                    var state = SessionAgentTokenHelper.GetElevationState();
                    if (state == SessionAgentElevationState.Unknown)
                    {
                        throw new AgentOperationException(
                            "identity_unknown",
                            "无法确认分身端的完整性级别，拒绝结束进程。");
                    }

                    var actualElevated =
                        state == SessionAgentElevationState.Elevated;
                    process.Kill();
                    var exited = process.WaitForExit(3000);
                    var result = new Dictionary<string, object>
                    {
                        { "processId", processId },
                        { "name", name },
                        { "terminated", exited },
                        { "elevated", actualElevated },
                        { "requestedElevated", requestedElevated }
                    };
                    if (!exited)
                    {
                        result["message"] = "终止已请求，但进程未在 3 秒内确认退出。";
                    }

                    if (!requestedElevated && actualElevated)
                    {
                        result["warning"] =
                            "当前账户没有可用的普通权限令牌（内置管理员或 UAC 未启用），实际以管理员权限结束进程。";
                        Program.Log(
                            "普通权限结束回退：没有 linked limited token，实际以管理员权限结束 pid="
                            + processId + "。");
                    }

                    return result;
                }
            }
            catch (AgentOperationException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new AgentOperationException("kill_failed", "结束进程失败: " + exception.Message);
            }
        }

        public static object KillProcessTree(Dictionary<string, object> args)
        {
            var processId = GetInt(args, "processId", 1, Int32.MaxValue);
            if (processId == Process.GetCurrentProcess().Id)
            {
                throw new AgentOperationException("invalid_process", "不能结束后台代理自身。");
            }

            try
            {
                using (var process = Process.GetProcessById(processId))
                {
                    if (process.SessionId != Process.GetCurrentProcess().SessionId)
                    {
                        throw new AgentOperationException(
                            "invalid_process",
                            "只允许结束后台分身会话内的进程。");
                    }
                }
            }
            catch (AgentOperationException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new AgentOperationException(
                    "invalid_process",
                    "无法确认目标进程: " + exception.Message);
            }

            var output = String.Empty;
            var exitCode = -1;
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "taskkill.exe",
                    Arguments = "/PID " + processId + " /T /F",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var killer = Process.Start(startInfo))
                {
                    if (killer != null)
                    {
                        output = killer.StandardOutput.ReadToEnd()
                                 + killer.StandardError.ReadToEnd();
                        if (!killer.WaitForExit(8000))
                        {
                            try
                            {
                                killer.Kill();
                            }
                            catch (Exception)
                            {
                            }
                        }

                        exitCode = killer.ExitCode;
                    }
                }
            }
            catch (Exception exception)
            {
                output = exception.Message;
            }

            var alive = true;
            try
            {
                using (var process = Process.GetProcessById(processId))
                {
                    alive = !process.HasExited;
                    if (alive)
                    {
                        process.Kill();
                        alive = !process.WaitForExit(3000);
                    }
                }
            }
            catch (Exception)
            {
                alive = false;
            }

            return new Dictionary<string, object>
            {
                { "processId", processId },
                { "terminated", !alive },
                { "taskkillExitCode", exitCode },
                { "output", output }
            };
        }

        public static object ClipboardRead()
        {
            return RetryClipboard(delegate
            {
                var text = Clipboard.ContainsText() ? Clipboard.GetText() : String.Empty;
                if (CountUnicodeCharacters(text) > MaxClipboardTextCharacters)
                {
                    throw new AgentOperationException(
                        "clipboard_too_large",
                        "剪贴板文本超过 " + MaxClipboardTextCharacters + " 字符上限，拒绝读取。");
                }

                return new Dictionary<string, object> { { "text", text } };
            });
        }

        public static object ClipboardWrite(Dictionary<string, object> args)
        {
            var text = GetString(args, "text", true);
            var characterCount = CountUnicodeCharacters(text);
            if (characterCount > MaxClipboardTextCharacters)
            {
                throw new AgentOperationException(
                    "invalid_arguments",
                    "剪贴板文本超过 " + MaxClipboardTextCharacters + " 字符上限。");
            }

            return RetryClipboard(delegate
            {
                Clipboard.SetDataObject(text, true);
                return new Dictionary<string, object>
                {
                    { "written", true },
                    { "length", characterCount }
                };
            });
        }

        private static object RetryClipboard(Func<object> action)
        {
            Exception last = null;
            for (var attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    return action();
                }
                catch (ExternalException exception)
                {
                    last = exception;
                    Thread.Sleep(40);
                }
            }

            throw new AgentOperationException(
                "clipboard_failed",
                "分身剪贴板正被其他程序占用: " + (last == null ? "未知错误" : last.Message));
        }

        private static int CountUnicodeCharacters(string text)
        {
            var count = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (Char.IsHighSurrogate(text[i])
                    && i + 1 < text.Length
                    && Char.IsLowSurrogate(text[i + 1]))
                {
                    i++;
                }

                count++;
            }

            return count;
        }

        private static Rectangle GetVirtualScreen()
        {
            return new Rectangle(
                DesktopNative.GetSystemMetrics(DesktopNative.SmXVirtualScreen),
                DesktopNative.GetSystemMetrics(DesktopNative.SmYVirtualScreen),
                DesktopNative.GetSystemMetrics(DesktopNative.SmCxVirtualScreen),
                DesktopNative.GetSystemMetrics(DesktopNative.SmCyVirtualScreen));
        }

        private static void MoveMouse(int x, int y)
        {
            var desktop = GetVirtualScreen();
            EnsurePointInsideVirtualScreen(desktop, x, y);

            DesktopNative.SetCursorPos(x, y);
            var normalizedX = (int)Math.Round((x - desktop.Left) * 65535.0 / (desktop.Width - 1));
            var normalizedY = (int)Math.Round((y - desktop.Top) * 65535.0 / (desktop.Height - 1));
            SendMouseInput(
                normalizedX,
                normalizedY,
                0,
                DesktopNative.MouseEventMove
                    | DesktopNative.MouseEventAbsolute
                    | DesktopNative.MouseEventVirtualDesk);
        }

        private static void EnsurePointInsideVirtualScreen(Rectangle desktop, int x, int y)
        {
            if (desktop.Width <= 1 || desktop.Height <= 1
                || x < desktop.Left || x >= desktop.Right
                || y < desktop.Top || y >= desktop.Bottom)
            {
                throw new AgentOperationException("invalid_coordinates", "鼠标坐标位于分身桌面虚拟屏幕之外。");
            }
        }

        private static void SendMouse(uint flags)
        {
            SendMouseInput(0, 0, 0, flags);
        }

        private static void PostBackgroundClick(
            IntPtr window,
            int x,
            int y,
            string button,
            int clicks,
            int holdMs)
        {
            uint downMessage;
            uint upMessage;
            var keyState = 0;
            switch ((button ?? "left").ToLowerInvariant())
            {
                case "left":
                    downMessage = DesktopNative.WmLButtonDown;
                    upMessage = DesktopNative.WmLButtonUp;
                    keyState = 0x0001;
                    break;
                case "right":
                    downMessage = DesktopNative.WmRButtonDown;
                    upMessage = DesktopNative.WmRButtonUp;
                    keyState = 0x0002;
                    break;
                case "middle":
                    downMessage = DesktopNative.WmMButtonDown;
                    upMessage = DesktopNative.WmMButtonUp;
                    keyState = 0x0010;
                    break;
                default:
                    throw new AgentOperationException(
                        "invalid_arguments",
                        "button 必须是 left、right 或 middle。");
            }

            var lParam = (IntPtr)((y << 16) | (x & 0xFFFF));
            for (var i = 0; i < clicks; i++)
            {
                PostBackgroundMessage(window, DesktopNative.WmMouseMove, IntPtr.Zero, lParam);
                PostBackgroundMessage(window, downMessage, new IntPtr(keyState), lParam);
                if (holdMs > 0)
                {
                    Thread.Sleep(holdMs);
                }

                PostBackgroundMessage(window, upMessage, IntPtr.Zero, lParam);
                if (i + 1 < clicks)
                {
                    Thread.Sleep(70);
                }
            }
        }

        private static void PostBackgroundMessage(
            IntPtr window,
            uint message,
            IntPtr wParam,
            IntPtr lParam)
        {
            if (!DesktopNative.PostMessage(window, message, wParam, lParam))
            {
                throw new AgentOperationException(
                    "background_not_supported",
                    "目标窗口拒绝后台鼠标消息。");
            }
        }

        private static void SendMousePress(uint down, uint up, int holdMs = 20)
        {
            var downSent = false;
            try
            {
                SendMouse(down);
                downSent = true;
                if (holdMs > 0)
                {
                    Thread.Sleep(holdMs);
                }

                SendMouse(up);
                downSent = false;
            }
            finally
            {
                if (downSent)
                {
                    try
                    {
                        SendMouse(up);
                    }
                    catch
                    {
                        // 保留原始抬起失败；这里只做一次补偿。
                    }
                }
            }
        }

        private static void SendKeyPress(int virtualKey, bool extended, int holdMs = 0)
        {
            var downSent = false;
            try
            {
                SendVirtualKey(virtualKey, extended, true);
                downSent = true;
                if (holdMs > 0)
                {
                    Thread.Sleep(holdMs);
                }

                SendVirtualKey(virtualKey, extended, false);
                downSent = false;
            }
            finally
            {
                if (downSent)
                {
                    try
                    {
                        SendVirtualKey(virtualKey, extended, false);
                    }
                    catch
                    {
                        // 保留原始抬起失败；这里只做一次补偿。
                    }
                }
            }
        }

        private static void SendMouseInput(int dx, int dy, int data, uint flags)
        {
            var input = new DesktopNative.Input
            {
                Type = DesktopNative.InputMouse,
                Union = new DesktopNative.InputUnion
                {
                    Mouse = new DesktopNative.MouseInput
                    {
                        Dx = dx,
                        Dy = dy,
                        MouseData = data,
                        Flags = flags
                    }
                }
            };
            SendInputs(new[] { input });
        }

        private static void SendUnicodeCharacter(char character)
        {
            var down = CreateUnicodeInput(character, false);
            var up = CreateUnicodeInput(character, true);
            SendInputs(new[] { down, up });
        }

        private static void SendUnicodeCharacterPair(char highSurrogate, char lowSurrogate)
        {
            // A surrogate pair must be injected as one adjacent four-event sequence.
            // Splitting the two code units across SendInput calls makes RichEdit/Notepad
            // commit the high surrogate as U+FFFD before it can consume the low surrogate.
            var highDown = CreateUnicodeInput(highSurrogate, false);
            var lowDown = CreateUnicodeInput(lowSurrogate, false);
            var highUp = CreateUnicodeInput(highSurrogate, true);
            var lowUp = CreateUnicodeInput(lowSurrogate, true);
            SendInputs(new[] { highDown, lowDown, highUp, lowUp });
        }

        private static DesktopNative.Input CreateUnicodeInput(char character, bool keyUp)
        {
            return new DesktopNative.Input
            {
                Type = DesktopNative.InputKeyboard,
                Union = new DesktopNative.InputUnion
                {
                    Keyboard = new DesktopNative.KeyboardInput
                    {
                        VirtualKey = 0,
                        ScanCode = character,
                        Flags = DesktopNative.KeyEventUnicode
                            | (keyUp ? DesktopNative.KeyEventKeyUp : 0)
                    }
                }
            };
        }

        private static void SendVirtualKey(int virtualKey, bool extended)
        {
            SendVirtualKey(virtualKey, extended, true);
            SendVirtualKey(virtualKey, extended, false);
        }

        private static void SendVirtualKey(int virtualKey, bool extended, bool keyDown)
        {
            var flags = keyDown ? 0u : DesktopNative.KeyEventKeyUp;
            if (extended)
            {
                flags |= DesktopNative.KeyEventExtendedKey;
            }

            var input = new DesktopNative.Input
            {
                Type = DesktopNative.InputKeyboard,
                Union = new DesktopNative.InputUnion
                {
                    Keyboard = new DesktopNative.KeyboardInput
                    {
                        VirtualKey = (ushort)virtualKey,
                        ScanCode = 0,
                        Flags = flags
                    }
                }
            };
            SendInputs(new[] { input });
        }

        private static void SendInputs(DesktopNative.Input[] inputs)
        {
            var sent = DesktopNative.SendInput((uint)inputs.Length, inputs, InputSize);
            if (sent != inputs.Length)
            {
                throw new AgentOperationException(
                    "input_failed",
                    "分身桌面拒绝了输入注入。请确认分身会话已连接并且没有锁屏。");
            }
        }

        private static KeyButtonFlags GetButtonFlags(string button)
        {
            if (String.Equals(button, "left", StringComparison.OrdinalIgnoreCase))
            {
                return new KeyButtonFlags(DesktopNative.MouseEventLeftDown, DesktopNative.MouseEventLeftUp);
            }

            if (String.Equals(button, "right", StringComparison.OrdinalIgnoreCase))
            {
                return new KeyButtonFlags(DesktopNative.MouseEventRightDown, DesktopNative.MouseEventRightUp);
            }

            if (String.Equals(button, "middle", StringComparison.OrdinalIgnoreCase))
            {
                return new KeyButtonFlags(DesktopNative.MouseEventMiddleDown, DesktopNative.MouseEventMiddleUp);
            }

            throw new AgentOperationException("invalid_arguments", "button 必须是 left、right 或 middle。");
        }

        /// <summary>
        /// 工具带 windowId 时，x/y 按窗口客户区坐标解释，并换算成分身桌面屏幕坐标。
        /// 需要时先恢复最小化窗口并按 activate 拉前台，避免把输入送到错误的窗口。
        /// </summary>
        private static Point ResolveWindowPoint(
            Dictionary<string, object> args,
            int x,
            int y,
            out long windowId)
        {
            windowId = 0;
            if (!HasValue(args, "windowId"))
            {
                return new Point(x, y);
            }

            var window = GetWindow(args);
            windowId = window.ToInt64();
            EnsureTargetWindowReady(args, window);

            DesktopNative.Rect client;
            if (!DesktopNative.GetClientRect(window, out client))
            {
                throw new AgentOperationException("invalid_window", "无法读取窗口客户区。");
            }

            var clientWidth = client.Right - client.Left;
            var clientHeight = client.Bottom - client.Top;
            if (x < 0 || y < 0 || x >= clientWidth || y >= clientHeight)
            {
                throw new AgentOperationException(
                    "invalid_coordinates",
                    "窗口坐标超出客户区 (" + clientWidth + " x " + clientHeight + ")。");
            }

            var origin = new DesktopNative.Point { X = 0, Y = 0 };
            if (!DesktopNative.ClientToScreen(window, ref origin))
            {
                throw new AgentOperationException("invalid_window", "无法换算窗口客户区坐标。");
            }

            return new Point(origin.X + x, origin.Y + y);
        }

        private static void AddPointDetails(
            Dictionary<string, object> result,
            long windowId,
            Point screenPoint)
        {
            result["screenX"] = screenPoint.X;
            result["screenY"] = screenPoint.Y;
            if (windowId != 0)
            {
                result["windowId"] = windowId;
            }
        }

        private static void EnsureTargetWindowReady(
            Dictionary<string, object> args,
            IntPtr window)
        {
            if (DesktopNative.IsIconic(window))
            {
                DesktopNative.ShowWindow(window, DesktopNative.SwRestore);
                Thread.Sleep(80);
            }

            if (GetBool(args, "activate", true))
            {
                ActivateWindow(window);
            }
        }

        private static void PrepareKeyboardTarget(Dictionary<string, object> args)
        {
            if (!HasValue(args, "windowId"))
            {
                return;
            }

            var window = GetWindow(args);
            EnsureTargetWindowReady(args, window);
        }

        private static IntPtr GetWindow(Dictionary<string, object> args)
        {
            var value = GetLong(args, "windowId", 1, Int64.MaxValue);
            var window = new IntPtr(value);
            if (!DesktopNative.IsWindow(window))
            {
                throw new AgentOperationException("invalid_window", "窗口不存在或已经关闭。");
            }

            int processId;
            if (DesktopNative.GetWindowThreadProcessId(window, out processId) == 0 || processId <= 0)
            {
                throw new AgentOperationException("invalid_window", "窗口不属于可控制的桌面进程。");
            }

            try
            {
                using (var process = Process.GetProcessById(processId))
                {
                    if (process.SessionId != Process.GetCurrentProcess().SessionId)
                    {
                        throw new AgentOperationException("invalid_window", "窗口不属于当前分身会话。");
                    }
                }
            }
            catch (ArgumentException)
            {
                throw new AgentOperationException("invalid_window", "窗口所属进程已经退出。");
            }
            catch (InvalidOperationException)
            {
                throw new AgentOperationException("invalid_window", "无法确认窗口所属进程。");
            }

            if (DesktopNative.GetAncestor(window, 2) != window)
            {
                throw new AgentOperationException("invalid_window", "只能操作顶层窗口。");
            }

            return window;
        }

        private static string GetWindowTitle(IntPtr window)
        {
            var length = DesktopNative.GetWindowTextLength(window);
            if (length <= 0)
            {
                return String.Empty;
            }

            var builder = new StringBuilder(length + 1);
            DesktopNative.GetWindowText(window, builder, builder.Capacity);
            return builder.ToString();
        }

        private static string GetWindowClass(IntPtr window)
        {
            var builder = new StringBuilder(256);
            DesktopNative.GetClassName(window, builder, builder.Capacity);
            return builder.ToString();
        }

        private static int ResolveKey(string name, bool allowModifiers)
        {
            if (String.IsNullOrWhiteSpace(name))
            {
                throw new AgentOperationException("invalid_arguments", "按键名称不能为空。");
            }

            var key = name.Trim().ToLowerInvariant();
            int virtualKey;
            if (NamedKeys.TryGetValue(key, out virtualKey))
            {
                if (!allowModifiers && IsModifierVirtualKey(virtualKey))
                {
                    throw new AgentOperationException("invalid_arguments", "此处不能使用修饰键: " + name);
                }

                return virtualKey;
            }

            if (key.Length == 1 && key[0] >= 'a' && key[0] <= 'z')
            {
                return Char.ToUpperInvariant(key[0]);
            }

            if (key.Length == 1 && key[0] >= '0' && key[0] <= '9')
            {
                return key[0];
            }

            throw new AgentOperationException("invalid_arguments", "不支持的按键名称: " + name);
        }

        private static int ResolveModifier(string name)
        {
            int virtualKey;
            if (!NamedKeys.TryGetValue(name.Trim().ToLowerInvariant(), out virtualKey))
            {
                return 0;
            }

            return IsModifierVirtualKey(virtualKey) ? virtualKey : 0;
        }

        private static bool IsModifierVirtualKey(int virtualKey)
        {
            return virtualKey == 0x10 || virtualKey == 0x11 || virtualKey == 0x12
                || virtualKey == 0x5B || virtualKey == 0x5C;
        }

        private static Dictionary<string, int> BuildNamedKeys()
        {
            var keys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                { "backspace", 0x08 },
                { "tab", 0x09 },
                { "enter", 0x0D },
                { "return", 0x0D },
                { "shift", 0x10 },
                { "ctrl", 0x11 },
                { "control", 0x11 },
                { "alt", 0x12 },
                { "menu", 0x12 },
                { "pause", 0x13 },
                { "capslock", 0x14 },
                { "escape", 0x1B },
                { "esc", 0x1B },
                { "space", 0x20 },
                { "pageup", 0x21 },
                { "pagedown", 0x22 },
                { "end", 0x23 },
                { "home", 0x24 },
                { "left", 0x25 },
                { "up", 0x26 },
                { "right", 0x27 },
                { "down", 0x28 },
                { "printscreen", 0x2C },
                { "insert", 0x2D },
                { "delete", 0x2E },
                { "del", 0x2E },
                { "win", 0x5B },
                { "lwin", 0x5B },
                { "rwin", 0x5C },
                { "apps", 0x5D },
                { "numlock", 0x90 },
                { "scrolllock", 0x91 },
                { "semicolon", 0xBA },
                { "equal", 0xBB },
                { "comma", 0xBC },
                { "minus", 0xBD },
                { "period", 0xBE },
                { "slash", 0xBF },
                { "backtick", 0xC0 },
                { "leftbracket", 0xDB },
                { "backslash", 0xDC },
                { "rightbracket", 0xDD },
                { "quote", 0xDE }
            };

            for (var i = 1; i <= 24; i++)
            {
                keys.Add("f" + i.ToString(CultureInfo.InvariantCulture), 0x6F + i);
            }

            for (var i = 0; i <= 9; i++)
            {
                keys.Add("numpad" + i.ToString(CultureInfo.InvariantCulture), 0x60 + i);
            }

            keys.Add("multiply", 0x6A);
            keys.Add("add", 0x6B);
            keys.Add("subtract", 0x6D);
            keys.Add("decimal", 0x6E);
            keys.Add("divide", 0x6F);
            return keys;
        }

        private static HashSet<int> BuildExtendedKeys()
        {
            return new HashSet<int>
            {
                0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28,
                0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0x6F, 0x90
            };
        }

        private static bool HasValue(Dictionary<string, object> args, string name)
        {
            object raw;
            return args.TryGetValue(name, out raw) && raw != null;
        }

        private static string GetString(Dictionary<string, object> args, string name, bool required)
        {
            object raw;
            if (!args.TryGetValue(name, out raw) || raw == null)
            {
                if (required)
                {
                    throw new AgentOperationException("invalid_arguments", "缺少参数: " + name);
                }

                return null;
            }

            var value = raw as string;
            if (value == null)
            {
                throw new AgentOperationException("invalid_arguments", "参数 " + name + " 必须是字符串。");
            }

            return value;
        }

        private static bool GetBool(Dictionary<string, object> args, string name, bool defaultValue)
        {
            object raw;
            if (!args.TryGetValue(name, out raw) || raw == null)
            {
                return defaultValue;
            }

            if (raw is bool)
            {
                return (bool)raw;
            }

            throw new AgentOperationException("invalid_arguments", "参数 " + name + " 必须是布尔值。");
        }

        private static int GetInt(
            Dictionary<string, object> args,
            string name,
            int? minimum,
            int? maximum)
        {
            var value = GetLong(args, name, minimum, maximum);
            if (value < Int32.MinValue || value > Int32.MaxValue)
            {
                throw new AgentOperationException("invalid_arguments", "参数 " + name + " 超出整数范围。");
            }

            return (int)value;
        }

        private static long GetLong(
            Dictionary<string, object> args,
            string name,
            long? minimum,
            long? maximum)
        {
            object raw;
            if (!args.TryGetValue(name, out raw) || raw == null)
            {
                throw new AgentOperationException("invalid_arguments", "缺少参数: " + name);
            }

            long value;
            try
            {
                value = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
            }
            catch
            {
                throw new AgentOperationException("invalid_arguments", "参数 " + name + " 必须是整数。");
            }

            if (minimum.HasValue && value < minimum.Value)
            {
                throw new AgentOperationException(
                    "invalid_arguments",
                    "参数 " + name + " 不能小于 " + minimum.Value.ToString(CultureInfo.InvariantCulture) + "。");
            }

            if (maximum.HasValue && value > maximum.Value)
            {
                throw new AgentOperationException(
                    "invalid_arguments",
                    "参数 " + name + " 不能大于 " + maximum.Value.ToString(CultureInfo.InvariantCulture) + "。");
            }

            return value;
        }

        private struct KeyButtonFlags
        {
            public KeyButtonFlags(uint down, uint up)
            {
                Down = down;
                Up = up;
            }

            public uint Down;
            public uint Up;
        }
    }
}
