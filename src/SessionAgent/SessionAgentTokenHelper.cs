using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace DesktopTwinSessionAgent
{
    /// <summary>
    /// 分身端在管理员权限下启动普通权限进程、结束进程以及校验管道客户端
    /// 完整性级别所需的 Win32 封装。
    /// </summary>
    internal enum SessionAgentElevationState
    {
        Limited,
        Elevated,
        Unknown
    }

    internal enum LinkedTokenLookupResult
    {
        Found,
        Absent,
        Error
    }

    internal static class SessionAgentTokenHelper
    {
        private const int TokenQuery = 0x0008;
        private const int TokenDuplicate = 0x0002;
        private const int TokenAdjustPrivileges = 0x0020;
        private const int PrivilegeEnabled = 0x00000002;
        private const int MaximumAllowed = 0x02000000;
        private const int TokenLinkedToken = 19;
        private const int TokenIntegrityLevel = 25;
        private const int SecurityImpersonation = 2;
        private const int TokenPrimary = 1;
        private const int SecurityMandatoryHighRid = 0x3000;
        private const int LogonWithProfile = 0x00000001;
        private const uint CreateUnicodeEnvironment = 0x00000400;
        private const uint ProcessTerminate = 0x0001;
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const uint Synchronize = 0x00100000;
        private const int ErrorInsufficientBuffer = 122;
        private const int ErrorBadLength = 24;
        private const int ErrorNoSuchLogonSession = 1312;
        private const int ErrorBadImpersonationLevel = 1346;
        private const int ErrorNotFound = 1168;

        /// <summary>
        /// RevertToSelf 失败后为 true；控制管道必须停止执行后续操作。
        /// </summary>
        public static bool IdentityCompromised { get; private set; }

        // CreateProcessWithTokenW 是 W 版本，STARTUPINFO 的字符串字段必须是
        // UTF-16；StructLayout 默认按 ANSI 封送，会让 lpDesktop 变成乱码。
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpReserved;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpDesktop;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SidAndAttributes
        {
            public IntPtr Sid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenMandatoryLabel
        {
            public SidAndAttributes Label;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenLinkedTokenInfo
        {
            public IntPtr LinkedToken;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(
            IntPtr process,
            int desiredAccess,
            out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(
            IntPtr token,
            int informationClass,
            IntPtr information,
            int informationLength,
            out int returnLength);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DuplicateTokenEx(
            IntPtr existingToken,
            int desiredAccess,
            IntPtr tokenAttributes,
            int impersonationLevel,
            int tokenType,
            out IntPtr newToken);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ImpersonateLoggedOnUser(IntPtr token);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetNamedPipeClientProcessId(
            IntPtr pipe,
            out uint clientProcessId);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RevertToSelf();

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct TokenPrivileges
        {
            public int PrivilegeCount;
            public long Luid;
            public int Attributes;
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessAsUserW(
            IntPtr token,
            string applicationName,
            StringBuilder commandLine,
            IntPtr processAttributes,
            IntPtr threadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
            uint creationFlags,
            IntPtr environment,
            string currentDirectory,
            ref StartupInfo startupInfo,
            out ProcessInformation processInformation);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupPrivilegeValue(
            string systemName,
            string name,
            out long luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustTokenPrivileges(
            IntPtr token,
            [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
            ref TokenPrivileges newState,
            int bufferLength,
            IntPtr previousState,
            IntPtr returnLength);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessWithTokenW(
            IntPtr token,
            int logonFlags,
            string applicationName,
            StringBuilder commandLine,
            uint creationFlags,
            IntPtr environment,
            string currentDirectory,
            ref StartupInfo startupInfo,
            out ProcessInformation processInformation);

        [DllImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateEnvironmentBlock(
            out IntPtr environment,
            IntPtr token,
            [MarshalAs(UnmanagedType.Bool)] bool inherit);

        [DllImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyEnvironmentBlock(IntPtr environment);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(
            uint desiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
            int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessTimes(
            IntPtr process,
            out long creationTime,
            out long exitTime,
            out long kernelTime,
            out long userTime);

        public static SessionAgentElevationState GetElevationState()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    bool high;
                    if (identity == null
                        || !TryIsTokenHighIntegrity(identity.Token, out high))
                    {
                        return SessionAgentElevationState.Unknown;
                    }

                    return high
                        ? SessionAgentElevationState.Elevated
                        : SessionAgentElevationState.Limited;
                }
            }
            catch (Exception)
            {
                return SessionAgentElevationState.Unknown;
            }
        }

        public static bool IsCurrentProcessElevated()
        {
            return GetElevationState() == SessionAgentElevationState.Elevated;
        }

        public static LinkedTokenLookupResult TryGetLinkedLimitedToken(
            out IntPtr linkedToken)
        {
            linkedToken = IntPtr.Zero;
            IntPtr currentToken;
            if (!OpenProcessToken(
                    GetCurrentProcess(),
                    TokenQuery | TokenDuplicate,
                    out currentToken))
            {
                return LinkedTokenLookupResult.Error;
            }

            try
            {
                int length;
                if (!GetTokenInformation(
                        currentToken,
                        TokenLinkedToken,
                        IntPtr.Zero,
                        0,
                        out length))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == ErrorNoSuchLogonSession || error == ErrorNotFound)
                    {
                        return LinkedTokenLookupResult.Absent;
                    }

                    if (error != ErrorInsufficientBuffer && error != ErrorBadLength)
                    {
                        return LinkedTokenLookupResult.Error;
                    }
                }

                if (length <= 0)
                {
                    return LinkedTokenLookupResult.Absent;
                }

                var buffer = Marshal.AllocHGlobal(length);
                try
                {
                    if (!GetTokenInformation(
                            currentToken,
                            TokenLinkedToken,
                            buffer,
                            length,
                            out length))
                    {
                        var error = Marshal.GetLastWin32Error();
                        return error == ErrorNoSuchLogonSession || error == ErrorNotFound
                            ? LinkedTokenLookupResult.Absent
                            : LinkedTokenLookupResult.Error;
                    }

                    var info = (TokenLinkedTokenInfo)Marshal.PtrToStructure(
                        buffer,
                        typeof(TokenLinkedTokenInfo));
                    if (info.LinkedToken == IntPtr.Zero)
                    {
                        return LinkedTokenLookupResult.Absent;
                    }

                    bool high;
                    if (!TryIsTokenHighIntegrity(info.LinkedToken, out high))
                    {
                        CloseHandle(info.LinkedToken);
                        return LinkedTokenLookupResult.Error;
                    }

                    // 普通权限进程的 linked token 是提升后的管理员令牌；
                    // 那不是「受限令牌」，绝不能拿它冒充普通权限。
                    if (high)
                    {
                        CloseHandle(info.LinkedToken);
                        return LinkedTokenLookupResult.Absent;
                    }

                    // TokenLinkedToken 返回的句柄权限集合由系统决定；复制成主令牌
                    // 并请求 MAXIMUM_ALLOWED，确保 CreateProcessWithTokenW 和
                    // ImpersonateLoggedOnUser 需要的权限都可用。
                    IntPtr primaryToken;
                    if (!DuplicateTokenEx(
                            info.LinkedToken,
                            MaximumAllowed,
                            IntPtr.Zero,
                            SecurityImpersonation,
                            TokenPrimary,
                            out primaryToken))
                    {
                        var duplicateError = Marshal.GetLastWin32Error();
                        CloseHandle(info.LinkedToken);
                        // 无 SeTcbPrivilege 时 linked token 只有 Identification
                        // 级别，无法复制为主令牌；按“没有可用受限令牌”回退。
                        return duplicateError == ErrorBadImpersonationLevel
                            ? LinkedTokenLookupResult.Absent
                            : LinkedTokenLookupResult.Error;
                    }

                    CloseHandle(info.LinkedToken);
                    linkedToken = primaryToken;
                    return LinkedTokenLookupResult.Found;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseHandle(currentToken);
            }
        }

        public static void CloseToken(IntPtr token)
        {
            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }
        }

        private static void TryEnablePrivilege(string name)
        {
            IntPtr token;
            if (!OpenProcessToken(
                    GetCurrentProcess(),
                    TokenAdjustPrivileges | TokenQuery,
                    out token))
            {
                return;
            }

            try
            {
                long luid;
                if (!LookupPrivilegeValue(null, name, out luid))
                {
                    return;
                }

                var privileges = new TokenPrivileges
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = PrivilegeEnabled
                };
                if (!AdjustTokenPrivileges(
                        token,
                        false,
                        ref privileges,
                        Marshal.SizeOf(typeof(TokenPrivileges)),
                        IntPtr.Zero,
                        IntPtr.Zero))
                {
                    // 特权未分配时保持原状，由 CreateProcessAsUser 返回具体错误。
                    Marshal.GetLastWin32Error();
                }
            }
            finally
            {
                CloseHandle(token);
            }
        }

        public static bool TryLaunchWithToken(
            string target,
            string arguments,
            string workingDirectory,
            IntPtr token,
            out int processId,
            out string error)
        {
            processId = 0;
            error = null;
            IntPtr environment = IntPtr.Zero;
            var environmentCreated = CreateEnvironmentBlock(out environment, token, false);

            var commandLine = new StringBuilder();
            commandLine.Append('"');
            commandLine.Append(target);
            commandLine.Append('"');
            if (!String.IsNullOrEmpty(arguments))
            {
                commandLine.Append(' ');
                commandLine.Append(arguments);
            }

            var startup = new StartupInfo
            {
                cb = Marshal.SizeOf(typeof(StartupInfo)),
                lpDesktop = "winsta0\\default"
            };
            ProcessInformation process;
            bool ok;
            if (commandLine.Length > 1024)
            {
                // CreateProcessWithTokenW 的文档上限是 1024 字符；
                // 长命令行改用 CreateProcessAsUserW，保留普通权限令牌边界。
                TryEnablePrivilege("SeAssignPrimaryTokenPrivilege");
                TryEnablePrivilege("SeIncreaseQuotaPrivilege");
                ok = CreateProcessAsUserW(
                    token,
                    null,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    CreateUnicodeEnvironment,
                    environmentCreated ? environment : IntPtr.Zero,
                    String.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
                    ref startup,
                    out process);
            }
            else
            {
                ok = CreateProcessWithTokenW(
                    token,
                    LogonWithProfile,
                    null,
                    commandLine,
                    CreateUnicodeEnvironment,
                    environmentCreated ? environment : IntPtr.Zero,
                    String.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
                    ref startup,
                    out process);
            }
            if (!ok)
            {
                var code = Marshal.GetLastWin32Error();
                error = "CreateProcessWithTokenW 失败（Win32 " + code + "）："
                        + new Win32Exception(code).Message;
                if (environmentCreated)
                {
                    DestroyEnvironmentBlock(environment);
                }

                return false;
            }

            processId = process.dwProcessId;
            if (process.hThread != IntPtr.Zero)
            {
                CloseHandle(process.hThread);
            }

            if (process.hProcess != IntPtr.Zero)
            {
                CloseHandle(process.hProcess);
            }

            if (environmentCreated)
            {
                DestroyEnvironmentBlock(environment);
            }

            return true;
        }

        public static bool TryKillWithToken(
            int processId,
            DateTime expectedCreationTimeUtc,
            IntPtr token,
            out bool terminated,
            out string error)
        {
            terminated = false;
            error = null;
            if (!ImpersonateLoggedOnUser(token))
            {
                error = "无法以普通用户令牌模拟：" + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            var success = false;
            IntPtr process = IntPtr.Zero;
            try
            {
                process = OpenProcess(
                    ProcessTerminate | ProcessQueryLimitedInformation | Synchronize,
                    false,
                    processId);
                if (process == IntPtr.Zero)
                {
                    var code = Marshal.GetLastWin32Error();
                    error = "无法以普通用户权限打开进程（Win32 " + code + "）："
                            + new Win32Exception(code).Message;
                }
                else if (!MatchesCreationTime(process, expectedCreationTimeUtc))
                {
                    error = "进程在打开句柄前已经退出并被复用，拒绝终止。";
                }
                else if (!TerminateProcess(process, 1))
                {
                    var code = Marshal.GetLastWin32Error();
                    error = "结束进程失败（Win32 " + code + "）："
                            + new Win32Exception(code).Message;
                }
                else
                {
                    terminated = WaitForSingleObject(process, 3000) == 0;
                    success = true;
                }
            }
            finally
            {
                if (process != IntPtr.Zero)
                {
                    CloseHandle(process);
                }

                if (!RevertToSelf())
                {
                    // 终止请求已经发出，但代理无法恢复自身身份；继续处理
                    // 后续请求会让它们以受限令牌身份执行。标记为不可用，
                    // 由控制管道拒绝后续操作。
                    IdentityCompromised = true;
                    success = false;
                    error = "结束进程后无法恢复代理身份：" +
                            new Win32Exception(Marshal.GetLastWin32Error()).Message;

                    // 代理已无法恢复自身身份，继续存活只会让宿主误判在线。
                    // 立即退出，由宿主重新拉起一个干净实例。
                    Environment.Exit(1);
                }
            }

            return success;
        }

        private static bool MatchesCreationTime(IntPtr process, DateTime expectedUtc)
        {
            long creationTime;
            long exitTime;
            long kernelTime;
            long userTime;
            if (!GetProcessTimes(
                    process,
                    out creationTime,
                    out exitTime,
                    out kernelTime,
                    out userTime))
            {
                return false;
            }

            try
            {
                var actual = DateTime.FromFileTimeUtc(creationTime);
                return Math.Abs((actual - expectedUtc).TotalSeconds) < 2;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }

        public static bool IsClientElevatedAndSameUser(
            IntPtr pipeHandle,
            SecurityIdentifier expectedUser,
            out string reason)
        {
            reason = null;
            if (pipeHandle == IntPtr.Zero || expectedUser == null)
            {
                reason = "管道句柄或期望用户 SID 为空。";
                return false;
            }

            uint clientProcessId;
            if (!GetNamedPipeClientProcessId(pipeHandle, out clientProcessId)
                || clientProcessId == 0)
            {
                reason = "无法读取管道客户端进程 ID：Win32 "
                         + Marshal.GetLastWin32Error();
                return false;
            }

            const uint processQueryLimitedInformation = 0x1000;
            var process = OpenProcess(
                processQueryLimitedInformation,
                false,
                (int)clientProcessId);
            if (process == IntPtr.Zero)
            {
                reason = "无法打开管道客户端进程：Win32 "
                         + Marshal.GetLastWin32Error();
                return false;
            }

            IntPtr token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(process, TokenQuery, out token))
                {
                    reason = "无法打开管道客户端进程令牌：Win32 "
                             + Marshal.GetLastWin32Error();
                    return false;
                }

                using (var identity = new WindowsIdentity(token))
                {
                    if (identity.User == null)
                    {
                        reason = "无法读取客户端用户身份。";
                        return false;
                    }

                    if (!identity.User.Equals(expectedUser))
                    {
                        reason = "客户端用户 SID=" + identity.User.Value
                                 + "，期望 " + expectedUser.Value + "。";
                        return false;
                    }

                    if (!IsTokenHighIntegrity(token))
                    {
                        reason = "客户端令牌不是高完整性。";
                        return false;
                    }

                    return true;
                }
            }
            finally
            {
                if (token != IntPtr.Zero)
                {
                    CloseHandle(token);
                }

                CloseHandle(process);
            }
        }

        private static bool IsTokenHighIntegrity(IntPtr token)
        {
            bool high;
            return TryIsTokenHighIntegrity(token, out high) && high;
        }

        private static bool TryIsTokenHighIntegrity(IntPtr token, out bool high)
        {
            high = false;
            int rid;
            if (!TryGetTokenIntegrityRid(token, out rid))
            {
                return false;
            }

            high = rid >= SecurityMandatoryHighRid;
            return true;
        }

        private static bool TryGetTokenIntegrityRid(IntPtr token, out int rid)
        {
            rid = 0;
            int length;
            GetTokenInformation(
                token,
                TokenIntegrityLevel,
                IntPtr.Zero,
                0,
                out length);
            if (length <= 0)
            {
                return false;
            }

            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!GetTokenInformation(
                        token,
                        TokenIntegrityLevel,
                        buffer,
                        length,
                        out length))
                {
                    return false;
                }

                var label = (TokenMandatoryLabel)Marshal.PtrToStructure(
                    buffer,
                    typeof(TokenMandatoryLabel));
                if (label.Label.Sid == IntPtr.Zero)
                {
                    return false;
                }

                var countPointer = GetSidSubAuthorityCount(label.Label.Sid);
                if (countPointer == IntPtr.Zero)
                {
                    return false;
                }

                var count = Marshal.ReadByte(countPointer);
                if (count == 0)
                {
                    return false;
                }

                var ridPointer = GetSidSubAuthority(
                    label.Label.Sid,
                    (uint)(count - 1));
                if (ridPointer == IntPtr.Zero)
                {
                    return false;
                }

                rid = Marshal.ReadInt32(ridPointer);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>
        /// 读取当前代理进程的完整性级别 RID，用于判断能否向目标窗口投递输入。
        /// </summary>
        public static bool TryGetCurrentIntegrityRid(out int rid)
        {
            rid = 0;
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token))
            {
                return false;
            }

            try
            {
                return TryGetTokenIntegrityRid(token, out rid);
            }
            finally
            {
                CloseHandle(token);
            }
        }

        /// <summary>
        /// 读取目标进程的完整性级别 RID。跨权限或受保护进程会返回 false。
        /// </summary>
        public static bool TryGetProcessIntegrityRid(int processId, out int rid)
        {
            rid = 0;
            var process = OpenProcess(
                ProcessQueryLimitedInformation,
                false,
                processId);
            if (process == IntPtr.Zero)
            {
                return false;
            }

            IntPtr token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(process, TokenQuery, out token))
                {
                    return false;
                }

                return TryGetTokenIntegrityRid(token, out rid);
            }
            finally
            {
                if (token != IntPtr.Zero)
                {
                    CloseHandle(token);
                }

                CloseHandle(process);
            }
        }
    }
}
