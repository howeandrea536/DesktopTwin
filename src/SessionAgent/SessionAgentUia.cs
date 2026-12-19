using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

namespace DesktopTwinSessionAgent
{
    /// <summary>
    /// 分身会话内的 UI Automation 操作。
    ///
    /// 这里只运行在分身端的控制线程上，元素全部来自分身桌面；主进程不会直接
    /// 持有跨会话的 UIA 元素。代理以管理员权限运行时可以操作同一用户的管理员
    /// 窗口；代理降级为普通权限后，高完整性窗口的 UIA 会被 UIPI 拦截并返回
    /// access_denied。
    /// </summary>
    internal static class UiaOperations
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<int, CacheEntry> ElementCache =
            new Dictionary<int, CacheEntry>();
        private static readonly Dictionary<string, int> RuntimeIndex =
            new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan CacheCleanupInterval = TimeSpan.FromSeconds(30);
        private static int _nextElementId = 1;
        private static DateTime _lastCacheCleanupUtc = DateTime.MinValue;

        // 元素 ID 必须带本次代理实例的代次，否则代理重启后 ID 1 可能被
        // 新实例分配给另一个元素，旧请求会写错目标。
        private static int _instanceTag = NewInstanceTag();

        private const int ElementTagMask = 0x7FF00000;
        private const int ElementSequenceMask = 0x000FFFFF;

        private const int MaxCacheEntries = 5000;

        private const int DefaultMaxDepth = 6;
        private const int DefaultMaxNodes = 300;
        private const int DefaultMaxResults = 20;
        private const int MaxFindVisits = 20000;
        private const int MaxFindDepth = 128;
        private const int DefaultTextLimit = 10000;

        private static int NewInstanceTag()
        {
            return (new Random(Guid.NewGuid().GetHashCode()).Next(1, 0x7FF)) << 20;
        }

        private sealed class CacheEntry
        {
            public AutomationElement Element;
            public DateTime ExpiresUtc;
            public string RuntimeKey;
        }

        public static object Tree(Dictionary<string, object> args)
        {
            var root = ResolveWindow(args);
            var maxDepth = GetInt(args, "maxDepth", 1, 12, DefaultMaxDepth);
            var maxNodes = GetInt(args, "maxNodes", 1, 2000, DefaultMaxNodes);

            var nodes = new List<object>();
            var truncated = false;
            var visits = 0;
            VisitTree(root, 0, maxDepth, maxNodes, nodes, ref visits, ref truncated);

            return new Dictionary<string, object>
            {
                { "nodes", nodes },
                { "count", nodes.Count },
                { "truncated", truncated }
            };
        }

        private static void VisitTree(
            AutomationElement element,
            int depth,
            int maxDepth,
            int maxNodes,
            List<object> nodes,
            ref int visits,
            ref bool truncated)
        {
            // 访问预算必须独立于结果数量：Describe 失败的节点不会增加
            // nodes.Count，不能因此扫描整棵宽树。
            if (visits >= maxNodes)
            {
                truncated = true;
                return;
            }

            visits++;

            var described = Describe(element, depth, includePatterns: false);
            if (described != null)
            {
                nodes.Add(described);
            }

            if (depth >= maxDepth || nodes.Count >= maxNodes)
            {
                if (nodes.Count >= maxNodes)
                {
                    truncated = true;
                }

                return;
            }

            AutomationElement child;
            try
            {
                child = TreeWalker.RawViewWalker.GetFirstChild(element);
            }
            catch (Exception)
            {
                return;
            }

            while (child != null)
            {
                if (nodes.Count >= maxNodes || visits >= maxNodes)
                {
                    truncated = true;
                    return;
                }

                VisitTree(
                    child,
                    depth + 1,
                    maxDepth,
                    maxNodes,
                    nodes,
                    ref visits,
                    ref truncated);
                try
                {
                    child = TreeWalker.RawViewWalker.GetNextSibling(child);
                }
                catch (Exception)
                {
                    return;
                }
            }
        }

        public static object Focused(Dictionary<string, object> args)
        {
            AutomationElement focused;
            try
            {
                focused = AutomationElement.FocusedElement;
            }
            catch (Exception exception)
            {
                throw MapException(exception, "读取焦点元素失败。");
            }

            if (focused == null)
            {
                return new Dictionary<string, object> { { "found", false } };
            }

            var described = Describe(focused, 0, includePatterns: true);
            if (described == null)
            {
                return new Dictionary<string, object> { { "found", false } };
            }

            described["windowId"] = GetTopLevelWindowHandle(focused);
            try
            {
                ValuePattern valuePattern;
                if (TryGetPattern(focused, ValuePattern.Pattern, out valuePattern))
                {
                    described["value"] = valuePattern.Current.Value;
                }
            }
            catch (Exception)
            {
                // 部分提供程序声明了 ValuePattern 但读取值会抛异常。
            }

            return new Dictionary<string, object>
            {
                { "found", true },
                { "element", described }
            };
        }

        private static bool BackgroundTextWouldBeDropped(IntPtr hwnd)
        {
            var builder = new System.Text.StringBuilder(256);
            DesktopNative.GetClassName(hwnd, builder, builder.Capacity);
            return SessionAgentWindowTraits.IsBackgroundTextUnsupported(builder.ToString());
        }

        private static bool BackgroundClickWouldBeDropped(IntPtr hwnd)
        {
            var builder = new System.Text.StringBuilder(256);
            DesktopNative.GetClassName(hwnd, builder, builder.Capacity);
            return SessionAgentWindowTraits.IsBackgroundClickUnsupported(builder.ToString());
        }

        private static int GetTopLevelWindowHandle(AutomationElement element)
        {
            var current = element;
            var windowId = 0;
            for (var depth = 0; depth < 64; depth++)
            {
                try
                {
                    var handle = current.Current.NativeWindowHandle;
                    if (handle != 0)
                    {
                        windowId = handle;
                    }

                    var parent = TreeWalker.RawViewWalker.GetParent(current);
                    if (parent == null
                        || Automation.Compare(parent, AutomationElement.RootElement))
                    {
                        break;
                    }

                    current = parent;
                }
                catch (Exception)
                {
                    break;
                }
            }

            return windowId;
        }

        private static string GetMinimizedWarning(IntPtr window)
        {
            try
            {
                if (window != IntPtr.Zero && DesktopNative.IsIconic(window))
                {
                    return "目标窗口已最小化，后台点击/输入可能不生效；"
                           + "可先 desktop_window_focus 或改用 foreground。";
                }
            }
            catch (Exception)
            {
            }

            return null;
        }

        public static object Find(Dictionary<string, object> args)
        {
            var window = ResolveWindow(args);
            var name = GetString(args, "name", false);
            var automationId = GetString(args, "automationId", false);
            var className = GetString(args, "className", false);

            ControlType controlType = null;
            var controlTypeName = GetString(args, "controlType", false);
            if (controlTypeName != null)
            {
                controlType = ResolveControlType(controlTypeName);
                if (controlType == null)
                {
                    throw new AgentOperationException(
                        "invalid_arguments",
                        "未知的 controlType：" + controlTypeName);
                }
            }

            if (name == null
                && automationId == null
                && className == null
                && controlType == null)
            {
                throw new AgentOperationException(
                    "invalid_arguments",
                    "至少需要一个查找条件：name、automationId、className 或 controlType。");
            }

            var maxResults = GetInt(args, "maxResults", 1, 100, DefaultMaxResults);
            var hasIndex = HasValue(args, "index");
            var index = hasIndex ? GetInt(args, "index", 0, 99, 0) : 0;
            if (hasIndex && maxResults < index + 1)
            {
                maxResults = Math.Min(100, index + 1);
            }

            // 不用 FindAll：它会先物化全部后代再按 maxResults 截断，
            // 大文档上会长时间占住唯一的控制线程。这里做有界深度优先遍历，
            // 兄弟节点按需逐个读取，找到足够结果就停止。
            var results = new List<object>();
            var truncated = false;
            var visits = 0;
            AutomationElement child;
            try
            {
                child = TreeWalker.RawViewWalker.GetFirstChild(window);
            }
            catch (Exception)
            {
                child = null;
            }

            while (child != null && results.Count < maxResults)
            {
                FindMatches(
                    child,
                    name,
                    automationId,
                    className,
                    controlType,
                    maxResults,
                    results,
                    0,
                    ref visits,
                    ref truncated);
                if (results.Count >= maxResults)
                {
                    truncated = true;
                    break;
                }

                if (visits >= MaxFindVisits)
                {
                    truncated = true;
                    break;
                }

                try
                {
                    child = TreeWalker.RawViewWalker.GetNextSibling(child);
                }
                catch (Exception)
                {
                    break;
                }
            }

            if (hasIndex)
            {
                if (results.Count == 0)
                {
                    throw new AgentOperationException(
                        "element_not_found",
                        "没有匹配的元素；请放宽名称或控件类型。");
                }

                if (index >= results.Count)
                {
                    throw new AgentOperationException(
                        "element_index_out_of_range",
                        "index=" + index + " 超出匹配数量 " + results.Count
                        + "。候选：" + DescribeCandidates(results, 5));
                }
            }

            var payload = new Dictionary<string, object>
            {
                { "elements", results },
                { "count", results.Count },
                { "truncated", truncated }
            };
            if (hasIndex)
            {
                payload["selectedIndex"] = index;
                payload["selected"] = results[index];
                payload["candidateCount"] = results.Count;
            }

            return payload;
        }

        private static string DescribeCandidates(List<object> results, int limit)
        {
            var parts = new List<string>();
            var count = Math.Min(limit, results.Count);
            for (var i = 0; i < count; i++)
            {
                var item = results[i] as Dictionary<string, object>;
                if (item == null)
                {
                    continue;
                }

                string name = item.ContainsKey("name")
                    ? Convert.ToString(item["name"])
                    : String.Empty;
                string controlType = item.ContainsKey("controlType")
                    ? Convert.ToString(item["controlType"])
                    : String.Empty;
                var bounds = item.ContainsKey("bounds")
                    ? item["bounds"] as Dictionary<string, object>
                    : null;
                var rect = String.Empty;
                if (bounds != null)
                {
                    rect = " (" + bounds["left"] + "," + bounds["top"]
                           + "," + bounds["width"] + "x" + bounds["height"] + ")";
                }

                parts.Add("#" + i + " " + controlType + " \"" + Truncate(name, 40) + "\"" + rect);
            }

            if (results.Count > limit)
            {
                parts.Add("... 共 " + results.Count + " 个");
            }

            return String.Join("; ", parts.ToArray());
        }

        private static void FindMatches(
            AutomationElement element,
            string name,
            string automationId,
            string className,
            ControlType controlType,
            int maxResults,
            List<object> results,
            int depth,
            ref int visits,
            ref bool truncated)
        {
            if (visits >= MaxFindVisits || depth > MaxFindDepth)
            {
                truncated = true;
                return;
            }

            visits++;
            if (Matches(element, name, automationId, className, controlType))
            {
                var described = Describe(element, 0, includePatterns: false);
                if (described != null)
                {
                    results.Add(described);
                }
            }

            if (results.Count >= maxResults)
            {
                truncated = true;
                return;
            }

            if (depth == MaxFindDepth)
            {
                // 当前层节点仍参与匹配，但不再枚举它的子节点；否则大量
                // 兄弟会绕过 visits 预算。
                try
                {
                    if (TreeWalker.RawViewWalker.GetFirstChild(element) != null)
                    {
                        truncated = true;
                    }
                }
                catch (Exception)
                {
                }

                return;
            }

            AutomationElement child;
            try
            {
                child = TreeWalker.RawViewWalker.GetFirstChild(element);
            }
            catch (Exception)
            {
                return;
            }

            while (child != null)
            {
                if (visits >= MaxFindVisits || results.Count >= maxResults)
                {
                    truncated = true;
                    return;
                }

                FindMatches(
                    child,
                    name,
                    automationId,
                    className,
                    controlType,
                    maxResults,
                    results,
                    depth + 1,
                    ref visits,
                    ref truncated);
                if (results.Count >= maxResults)
                {
                    truncated = true;
                    return;
                }

                try
                {
                    child = TreeWalker.RawViewWalker.GetNextSibling(child);
                }
                catch (Exception)
                {
                    return;
                }
            }
        }

        private static bool Matches(
            AutomationElement element,
            string name,
            string automationId,
            string className,
            ControlType controlType)
        {
            try
            {
                var information = element.Current;
                if (name != null
                    && !string.Equals(information.Name, name, StringComparison.Ordinal))
                {
                    return false;
                }

                if (automationId != null
                    && !string.Equals(
                        information.AutomationId,
                        automationId,
                        StringComparison.Ordinal))
                {
                    return false;
                }

                if (className != null
                    && !string.Equals(
                        information.ClassName,
                        className,
                        StringComparison.Ordinal))
                {
                    return false;
                }

                if (controlType != null
                    && (information.ControlType == null
                        || information.ControlType.ProgrammaticName
                        != controlType.ProgrammaticName))
                {
                    return false;
                }

                return true;
            }
            catch (Exception)
            {
                // 单个元素在遍历过程中失效时跳过，不影响其他结果。
                return false;
            }
        }



        public static object Get(Dictionary<string, object> args)
        {
            var element = ResolveElement(args);
            var described = Describe(element, 0, includePatterns: true);
            if (described == null)
            {
                throw new AgentOperationException("element_stale", "元素已经失效。");
            }

            if (GetBool(args, "includeText", false))
            {
                var maxLength = GetInt(args, "maxLength", 1, 1000000, DefaultTextLimit);
                try
                {
                    TextPattern textPattern;
                    if (TryGetPattern(element, TextPattern.Pattern, out textPattern))
                    {
                        described["text"] = textPattern.DocumentRange.GetText(maxLength);
                        described["textSource"] = "textPattern";
                    }
                    else
                    {
                        ValuePattern valuePattern;
                        if (TryGetPattern(element, ValuePattern.Pattern, out valuePattern))
                        {
                            described["text"] = Truncate(valuePattern.Current.Value, maxLength);
                            described["textSource"] = "valuePattern";
                        }
                        else
                        {
                            described["text"] = Truncate(
                                element.Current.Name ?? String.Empty,
                                maxLength);
                            described["textSource"] = "name";
                        }
                    }
                }
                catch (Exception exception)
                {
                    described["textError"] = exception.Message;
                }
            }

            return described;
        }

        public static object Invoke(Dictionary<string, object> args)
        {
            var element = ResolveElement(args);
            var action = GetString(args, "action", false);
            if (action == null)
            {
                action = "invoke";
            }

            var delivery = GetString(args, "delivery", false) ?? "foreground";
            var background = String.Equals(delivery, "background", StringComparison.OrdinalIgnoreCase);

            try
            {
                var normalizedAction = action.ToLowerInvariant();
                switch (normalizedAction)
                {
                    case "invoke":
                        InvokePattern invoke;
                        if (TryGetPattern(element, InvokePattern.Pattern, out invoke))
                        {
                            invoke.Invoke();
                            break;
                        }

                        throw PatternNotSupported("InvokePattern");
                    case "select":
                        SelectionItemPattern select;
                        if (TryGetPattern(element, SelectionItemPattern.Pattern, out select))
                        {
                            select.Select();
                            break;
                        }

                        throw PatternNotSupported("SelectionItemPattern");
                    case "toggle":
                        TogglePattern toggle;
                        if (TryGetPattern(element, TogglePattern.Pattern, out toggle))
                        {
                            toggle.Toggle();
                            break;
                        }

                        throw PatternNotSupported("TogglePattern");
                    case "expand":
                    case "collapse":
                        ExpandCollapsePattern expand;
                        if (TryGetPattern(element, ExpandCollapsePattern.Pattern, out expand))
                        {
                            if (normalizedAction == "expand")
                            {
                                expand.Expand();
                            }
                            else
                            {
                                expand.Collapse();
                            }

                            break;
                        }

                        throw PatternNotSupported("ExpandCollapsePattern");
                    case "focus":
                        if (background)
                        {
                            throw new AgentOperationException(
                                "background_not_supported",
                                "focus 需要前台激活，不支持 background。");
                        }

                        element.SetFocus();
                        break;
                    case "click":
                        ClickElement(element, background);
                        break;
                    default:
                        throw new AgentOperationException(
                            "invalid_arguments",
                            "action 必须是 invoke、select、toggle、expand、collapse、focus 或 click。");
                }
            }
            catch (AgentOperationException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw MapException(exception, "UIA 操作失败。");
            }

            var result = new Dictionary<string, object>
            {
                { "elementId", GetCachedId(element) },
                { "action", action },
                { "delivery", background ? "background" : "foreground" },
                { "ok", true }
            };
            if (background)
            {
                var warning = GetMinimizedWarning(
                    new IntPtr(GetTopLevelWindowHandle(element)));
                if (warning != null)
                {
                    result["warning"] = warning;
                }
            }

            return result;
        }

        public static object SetValue(Dictionary<string, object> args)
        {
            var element = ResolveElement(args);
            var text = GetString(args, "text", true);
            try
            {
                ValuePattern value;
                if (!TryGetPattern(element, ValuePattern.Pattern, out value))
                {
                    throw PatternNotSupported("ValuePattern");
                }

                if (value.Current.IsReadOnly)
                {
                    throw new AgentOperationException("read_only", "元素的值是只读的。");
                }

                value.SetValue(text);
            }
            catch (AgentOperationException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw MapException(exception, "写入元素值失败。");
            }

            return new Dictionary<string, object>
            {
                { "elementId", GetCachedId(element) },
                { "ok", true },
                { "mode", "uia" }
            };
        }

        public static object GetText(Dictionary<string, object> args)
        {
            var element = ResolveElement(args);
            var maxLength = GetInt(args, "maxLength", 1, 1000000, DefaultTextLimit);
            try
            {
                TextPattern textPattern;
                if (TryGetPattern(element, TextPattern.Pattern, out textPattern))
                {
                    return new Dictionary<string, object>
                    {
                        { "text", textPattern.DocumentRange.GetText(maxLength) },
                        { "source", "textPattern" }
                    };
                }

                ValuePattern valuePattern;
                if (TryGetPattern(element, ValuePattern.Pattern, out valuePattern))
                {
                    var value = valuePattern.Current.Value;
                    return new Dictionary<string, object>
                    {
                        { "text", Truncate(value, maxLength) },
                        { "source", "valuePattern" }
                    };
                }

                var name = element.Current.Name;
                return new Dictionary<string, object>
                {
                    { "text", Truncate(name, maxLength) },
                    { "source", "name" }
                };
            }
            catch (AgentOperationException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw MapException(exception, "读取元素文本失败。");
            }
        }

        public static object State(Dictionary<string, object> args)
        {
            var element = ResolveElement(args);
            try
            {
                var information = element.Current;
                var bounds = information.BoundingRectangle;
                var state = new Dictionary<string, object>
                {
                    { "elementId", GetCachedId(element) },
                    { "name", information.Name ?? String.Empty },
                    { "automationId", information.AutomationId ?? String.Empty },
                    { "className", information.ClassName ?? String.Empty },
                    { "controlType", StripControlTypePrefix(
                        information.ControlType == null
                            ? String.Empty
                            : information.ControlType.ProgrammaticName) },
                    { "isEnabled", information.IsEnabled },
                    { "isOffscreen", information.IsOffscreen },
                    { "hasKeyboardFocus", information.HasKeyboardFocus },
                    {
                        "bounds",
                        new Dictionary<string, object>
                        {
                            { "left", bounds.IsEmpty ? 0 : (int)bounds.Left },
                            { "top", bounds.IsEmpty ? 0 : (int)bounds.Top },
                            { "width", bounds.IsEmpty ? 0 : (int)bounds.Width },
                            { "height", bounds.IsEmpty ? 0 : (int)bounds.Height }
                        }
                    }
                };

                var patterns = new List<string>();
                try
                {
                    foreach (var pattern in element.GetSupportedPatterns())
                    {
                        patterns.Add(StripPatternPrefix(pattern.ProgrammaticName));
                    }
                }
                catch (Exception)
                {
                }

                state["patterns"] = patterns;
                var comparable = false;

                try
                {
                    ValuePattern valuePattern;
                    if (TryGetPattern(element, ValuePattern.Pattern, out valuePattern))
                    {
                        state["value"] = valuePattern.Current.Value ?? String.Empty;
                        comparable = true;
                    }
                }
                catch (Exception)
                {
                }

                try
                {
                    TogglePattern togglePattern;
                    if (TryGetPattern(element, TogglePattern.Pattern, out togglePattern))
                    {
                        state["toggleState"] = togglePattern.Current.ToggleState.ToString();
                        comparable = true;
                    }
                }
                catch (Exception)
                {
                }

                try
                {
                    SelectionItemPattern selectionItem;
                    if (TryGetPattern(element, SelectionItemPattern.Pattern, out selectionItem))
                    {
                        state["selected"] = selectionItem.Current.IsSelected;
                        comparable = true;
                    }
                }
                catch (Exception)
                {
                }

                try
                {
                    ExpandCollapsePattern expandCollapse;
                    if (TryGetPattern(element, ExpandCollapsePattern.Pattern, out expandCollapse))
                    {
                        state["expandState"] = expandCollapse.Current.ExpandCollapseState.ToString();
                        comparable = true;
                    }
                }
                catch (Exception)
                {
                }

                try
                {
                    RangeValuePattern rangeValue;
                    if (TryGetPattern(element, RangeValuePattern.Pattern, out rangeValue))
                    {
                        state["rangeValue"] = rangeValue.Current.Value;
                        comparable = true;
                    }
                }
                catch (Exception)
                {
                }

                state["hasComparableState"] = comparable;
                return state;
            }
            catch (AgentOperationException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw MapException(exception, "读取元素状态失败。");
            }
        }

        private static AutomationElement ResolveWindow(Dictionary<string, object> args)
        {
            IntPtr window;
            if (HasValue(args, "windowId"))
            {
                var value = GetLong(args, "windowId", 1, Int64.MaxValue);
                window = new IntPtr(value);
            }
            else
            {
                window = DesktopNative.GetForegroundWindow();
            }

            if (window == IntPtr.Zero || !DesktopNative.IsWindow(window))
            {
                throw new AgentOperationException(
                    "invalid_window",
                    "窗口不存在或已经关闭。");
            }

            try
            {
                return AutomationElement.FromHandle(window);
            }
            catch (Exception exception)
            {
                throw MapException(exception, "无法从窗口句柄创建 UIA 元素。");
            }
        }

        private static AutomationElement ResolveElement(Dictionary<string, object> args)
        {
            var elementId = GetInt(args, "elementId", 1, Int32.MaxValue, -1);
            if (elementId < 0)
            {
                throw new AgentOperationException("invalid_arguments", "缺少参数: elementId");
            }

            // 旧代理实例的 ID 即使数值相同也不能解析到本实例的新元素。
            if ((elementId & ElementTagMask) != _instanceTag)
            {
                throw new AgentOperationException(
                    "element_not_found",
                    "元素标识来自旧的代理实例，请重新读取 UIA 树。");
            }

            lock (Sync)
            {
                CleanupExpired(DateTime.UtcNow, evictForCapacity: false);
                CacheEntry entry;
                if (ElementCache.TryGetValue(elementId, out entry))
                {
                    if (entry.ExpiresUtc > DateTime.UtcNow)
                    {
                        entry.ExpiresUtc = DateTime.UtcNow + CacheLifetime;
                        return entry.Element;
                    }

                    RemoveCachedEntry(elementId);
                }
            }

            throw new AgentOperationException(
                "element_not_found",
                "元素标识不存在或已经过期。请重新读取 UIA 树或查找元素。");
        }

        private static Dictionary<string, object> Describe(
            AutomationElement element,
            int depth,
            bool includePatterns)
        {
            try
            {
                // element.Current 返回的是访问器，后续每个属性读取都可能因元素
                // 失效而抛异常；必须把实际读取也纳入同一个保护范围。
                var information = element.Current;
                var bounds = information.BoundingRectangle;
                var description = new Dictionary<string, object>
                {
                    { "elementId", AddToCache(element) },
                    { "depth", depth },
                    { "name", information.Name ?? string.Empty },
                    { "automationId", information.AutomationId ?? string.Empty },
                    { "className", information.ClassName ?? string.Empty },
                    { "controlType", StripControlTypePrefix(
                        information.ControlType == null
                            ? string.Empty
                            : information.ControlType.ProgrammaticName) },
                    { "localizedControlType", information.LocalizedControlType ?? string.Empty },
                    { "isEnabled", information.IsEnabled },
                    { "isOffscreen", information.IsOffscreen },
                    { "isKeyboardFocusable", information.IsKeyboardFocusable },
                    { "hasKeyboardFocus", information.HasKeyboardFocus },
                    { "isPassword", information.IsPassword },
                    { "processId", information.ProcessId },
                    {
                        "bounds",
                        new Dictionary<string, object>
                        {
                            { "left", bounds.IsEmpty ? 0 : (int)bounds.Left },
                            { "top", bounds.IsEmpty ? 0 : (int)bounds.Top },
                            { "width", bounds.IsEmpty ? 0 : (int)bounds.Width },
                            { "height", bounds.IsEmpty ? 0 : (int)bounds.Height }
                        }
                    }
                };

                try
                {
                    description["runtimeId"] = element.GetRuntimeId();
                }
                catch (Exception)
                {
                    description["runtimeId"] = new int[0];
                }

                if (includePatterns)
                {
                    var patterns = new List<string>();
                    try
                    {
                        foreach (var pattern in element.GetSupportedPatterns())
                        {
                            patterns.Add(StripPatternPrefix(pattern.ProgrammaticName));
                        }
                    }
                    catch (Exception)
                    {
                        // 读取模式失败不影响属性返回。
                    }

                    description["patterns"] = patterns;
                    description["helpText"] = information.HelpText ?? string.Empty;
                    description["acceleratorKey"] = information.AcceleratorKey ?? string.Empty;
                    description["accessKey"] = information.AccessKey ?? string.Empty;
                    description["frameworkId"] = information.FrameworkId ?? string.Empty;
                }

                return description;
            }
            catch (ElementNotAvailableException)
            {
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void ClickElement(AutomationElement element, bool background)
        {
            // 先尝试语义调用；没有 InvokePattern 的控件再退回鼠标坐标点击。
            InvokePattern invoke;
            if (TryGetPattern(element, InvokePattern.Pattern, out invoke))
            {
                invoke.Invoke();
                return;
            }

            TogglePattern toggle;
            if (TryGetPattern(element, TogglePattern.Pattern, out toggle))
            {
                toggle.Toggle();
                return;
            }

            SelectionItemPattern select;
            if (TryGetPattern(element, SelectionItemPattern.Pattern, out select))
            {
                select.Select();
                return;
            }

            if (background)
            {
                PostElementClick(element);
                return;
            }

            System.Windows.Point point;
            try
            {
                point = element.GetClickablePoint();
            }
            catch (Exception)
            {
                // 文档/编辑类控件（例如记事本正文）经常不实现
                // GetClickablePoint，但边界矩形是有效的，退回边界中心。
                System.Windows.Rect bounds;
                try
                {
                    bounds = element.Current.BoundingRectangle;
                }
                catch (Exception)
                {
                    throw new AgentOperationException(
                        "element_not_clickable",
                        "元素没有可点击的屏幕区域。");
                }

                if (bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1)
                {
                    throw new AgentOperationException(
                        "element_not_clickable",
                        "元素没有可点击的屏幕区域。");
                }

                point = new System.Windows.Point(
                    bounds.Left + bounds.Width / 2,
                    bounds.Top + bounds.Height / 2);
            }

            // GetClickablePoint 可能只是边界中心；若该点被其他窗口覆盖，
            // 直接点击会点到覆盖窗口却报告原元素成功。命中测试后再点。
            // 命中测试和最终点击必须使用同一个取整后的像素坐标。
            var pixel = new System.Windows.Point((int)point.X, (int)point.Y);
            AutomationElement hit;
            try
            {
                hit = AutomationElement.FromPoint(pixel);
            }
            catch (Exception)
            {
                throw new AgentOperationException(
                    "element_not_clickable",
                    "无法确认可点击位置对应的元素。");
            }

            if (!IsSameOrDescendant(hit, element))
            {
                throw new AgentOperationException(
                    "element_not_clickable",
                    "元素被其他窗口遮挡，无法安全点击。");
            }

            DesktopOperations.MouseClick(
                new Dictionary<string, object>
                {
                    { "x", (int)pixel.X },
                    { "y", (int)pixel.Y },
                    { "button", "left" },
                    { "clicks", 1 }
                },
                () =>
                {
                    // 指针移动和鼠标按下之间有 15ms 间隔，期间可能被其他窗口
                    // 覆盖；按下前再确认一次命中目标。
                    try
                    {
                        return IsSameOrDescendant(
                            AutomationElement.FromPoint(pixel),
                            element);
                    }
                    catch (Exception)
                    {
                        return false;
                    }
                });
        }

        private static void PostElementClick(AutomationElement element)
        {
            var hwnd = GetElementHandle(element);
            if (hwnd == IntPtr.Zero)
            {
                throw new AgentOperationException(
                    "background_not_supported",
                    "元素没有可用于后台点击的窗口句柄。");
            }

            if (BackgroundClickWouldBeDropped(hwnd))
            {
                throw new AgentOperationException(
                    "background_unavailable",
                    "目标窗口类不支持可靠的后台点击投递；请改用 foreground 或 UIA 语义点击。");
            }

            System.Windows.Rect bounds;
            try
            {
                bounds = element.Current.BoundingRectangle;
            }
            catch (Exception exception)
            {
                throw MapException(exception, "无法读取元素位置。");
            }

            if (bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1)
            {
                throw new AgentOperationException(
                    "element_not_clickable",
                    "元素没有可点击的屏幕区域。");
            }

            var clientPoint = new DesktopNative.Point
            {
                X = (int)(bounds.Left + bounds.Width / 2),
                Y = (int)(bounds.Top + bounds.Height / 2)
            };
            if (!DesktopNative.ScreenToClient(hwnd, ref clientPoint))
            {
                throw new AgentOperationException(
                    "background_not_supported",
                    "无法把元素位置换算到目标窗口客户区。");
            }

            var lParam = (IntPtr)((clientPoint.Y << 16) | (clientPoint.X & 0xFFFF));
            PostMouseMessage(hwnd, DesktopNative.WmMouseMove, IntPtr.Zero, lParam);
            PostMouseMessage(hwnd, DesktopNative.WmLButtonDown, new IntPtr(1), lParam);
            Thread.Sleep(20);
            PostMouseMessage(hwnd, DesktopNative.WmLButtonUp, IntPtr.Zero, lParam);
        }

        private static void PostMouseMessage(
            IntPtr hwnd,
            uint message,
            IntPtr wParam,
            IntPtr lParam)
        {
            if (!DesktopNative.PostMessage(hwnd, message, wParam, lParam))
            {
                throw new AgentOperationException(
                    "background_not_supported",
                    "目标窗口拒绝后台鼠标消息。");
            }
        }

        private static IntPtr GetElementHandle(AutomationElement element)
        {
            try
            {
                var handle = element.Current.NativeWindowHandle;
                if (handle != 0)
                {
                    return new IntPtr(handle);
                }
            }
            catch (Exception)
            {
                // 部分元素读取 NativeWindowHandle 会失败，继续退回顶层窗口。
            }

            var topLevel = GetTopLevelWindowHandle(element);
            return topLevel == 0 ? IntPtr.Zero : new IntPtr(topLevel);
        }

        public static object WriteTextBackground(Dictionary<string, object> args)
        {
            var element = ResolveElement(args);
            var text = GetString(args, "text", true);
            var warning = GetMinimizedWarning(
                new IntPtr(GetTopLevelWindowHandle(element)));
            try
            {
                ValuePattern value;
                if (TryGetPattern(element, ValuePattern.Pattern, out value))
                {
                    if (value.Current.IsReadOnly)
                    {
                        throw new AgentOperationException("read_only", "元素的值是只读的。");
                    }

                    value.SetValue(text);
                    var valueResult = new Dictionary<string, object>
                    {
                        { "elementId", GetCachedId(element) },
                        { "delivery", "background" },
                        { "method", "valuePattern" },
                        { "ok", true }
                    };
                    if (warning != null)
                    {
                        valueResult["warning"] = warning;
                    }

                    return valueResult;
                }
            }
            catch (AgentOperationException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw MapException(exception, "后台写入元素值失败。");
            }

            var hwnd = GetElementHandle(element);
            if (hwnd == IntPtr.Zero)
            {
                throw new AgentOperationException(
                    "background_not_supported",
                    "元素没有可用于后台输入的窗口句柄。");
            }

            if (BackgroundTextWouldBeDropped(
                    new IntPtr(GetTopLevelWindowHandle(element))))
            {
                throw new AgentOperationException(
                    "background_unavailable",
                    "目标窗口类不支持可靠的后台文本投递；请改用 foreground 或 UIA ValuePattern。");
            }

            for (var i = 0; i < text.Length; i++)
            {
                var character = text[i];
                if (character == '\r' || character == '\n' || character == '\t')
                {
                    continue;
                }

                if (character < 0x20 || character > 0x7E)
                {
                    throw new AgentOperationException(
                        "background_not_supported",
                        "该元素不支持 UIA ValuePattern，后台 PostMessage 只能可靠输入 ASCII；"
                        + "中文/Unicode 请改用前台输入或支持 ValuePattern 的元素。");
                }
            }

            for (var i = 0; i < text.Length; i++)
            {
                var source = text[i];
                // CRLF 只投递一次换行。
                if (source == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                var character = source == '\n' ? '\r' : source;
                if (!DesktopNative.PostMessage(
                        hwnd,
                        DesktopNative.WmChar,
                        new IntPtr(character),
                        IntPtr.Zero))
                {
                    throw new AgentOperationException(
                        "background_not_supported",
                        "目标窗口拒绝后台文本消息。");
                }
            }

            var result = new Dictionary<string, object>
            {
                { "elementId", GetCachedId(element) },
                { "delivery", "background" },
                { "method", "postMessage" },
                { "length", text.Length },
                { "ok", true }
            };
            if (warning != null)
            {
                result["warning"] = warning;
            }

            return result;
        }

        private static bool IsSameOrDescendant(
            AutomationElement candidate,
            AutomationElement ancestor)
        {
            var current = candidate;
            var guard = 0;
            while (current != null && guard < 100)
            {
                try
                {
                    if (current.Equals(ancestor))
                    {
                        return true;
                    }

                    current = TreeWalker.RawViewWalker.GetParent(current);
                }
                catch (Exception)
                {
                    return false;
                }

                guard++;
            }

            return false;
        }

        private static bool TryGetPattern<T>(AutomationElement element, AutomationPattern pattern, out T typed)
            where T : class
        {
            object instance;
            if (element.TryGetCurrentPattern(pattern, out instance))
            {
                typed = instance as T;
                return typed != null;
            }

            typed = null;
            return false;
        }

        private static AgentOperationException PatternNotSupported(string name)
        {
            return new AgentOperationException(
                "pattern_not_supported",
                "元素不支持 " + name + "。");
        }

        private static AgentOperationException MapException(Exception exception, string fallback)
        {
            if (exception is ElementNotAvailableException)
            {
                return new AgentOperationException("element_stale", "元素已经失效。");
            }

            if (exception is UnauthorizedAccessException)
            {
                return new AgentOperationException("access_denied", fallback);
            }

            var comException = exception as COMException;
            if (comException != null && comException.ErrorCode == unchecked((int)0x80070005))
            {
                return new AgentOperationException("access_denied", fallback);
            }

            return new AgentOperationException(
                "uia_failed",
                fallback + " " + exception.Message);
        }

        private static int AddToCache(AutomationElement element)
        {
            // RuntimeId 是 COM 调用，提供程序异常时可能长时间不返回；
            // 必须在全局缓存锁之外读取，避免一个坏控件锁死所有 UIA 调用。
            var runtimeKey = GetRuntimeKey(element);
            lock (Sync)
            {
                var now = DateTime.UtcNow;
                // 每次插入都全量扫描会让一次树读取退化成 O(n²)；
                // 改为按时间节流，并在达到上限时批量淘汰最旧条目。
                if (now - _lastCacheCleanupUtc >= CacheCleanupInterval
                    || ElementCache.Count >= MaxCacheEntries)
                {
                    CleanupExpired(now, evictForCapacity: true);
                    _lastCacheCleanupUtc = now;
                }

                // UIA 每次遍历可能返回不同的 AutomationElement 包装对象，
                // 但 RuntimeId 对同一 UI 元素稳定。优先按 RuntimeId 复用 ID，
                // 让 observe 返回的 ref 在多次读取之间保持稳定。
                int existingId;
                CacheEntry existing;
                if (runtimeKey != null
                    && RuntimeIndex.TryGetValue(runtimeKey, out existingId)
                    && ElementCache.TryGetValue(existingId, out existing)
                    && existing.ExpiresUtc > now)
                {
                    // RuntimeId 可能被重建后的控件复用；续期时换成本次枚举到的
                    // 包装对象，避免继续返回已销毁控件的旧引用。
                    existing.Element = element;
                    existing.ExpiresUtc = now + CacheLifetime;
                    return existingId;
                }

                _nextElementId++;
                if (_nextElementId > ElementSequenceMask)
                {
                    // 序号耗尽后不能复用同一标签下的旧 ID；换一个实例标签
                    // 并清空缓存，让所有旧 ID 都解析失败。
                    var previousTag = _instanceTag;
                    do
                    {
                        _instanceTag = NewInstanceTag();
                    }
                    while (_instanceTag == previousTag);

                    ElementCache.Clear();
                    RuntimeIndex.Clear();
                    _nextElementId = 1;
                }

                var elementId = _instanceTag | _nextElementId;
                ElementCache[elementId] = new CacheEntry
                {
                    Element = element,
                    ExpiresUtc = DateTime.UtcNow + CacheLifetime,
                    RuntimeKey = runtimeKey
                };
                if (runtimeKey != null)
                {
                    RuntimeIndex[runtimeKey] = elementId;
                }

                return elementId;
            }
        }

        private static string GetRuntimeKey(AutomationElement element)
        {
            try
            {
                var runtimeId = element.GetRuntimeId();
                if (runtimeId == null || runtimeId.Length == 0)
                {
                    return null;
                }

                return string.Join(
                    ".",
                    Array.ConvertAll(
                        runtimeId,
                        value => value.ToString(CultureInfo.InvariantCulture)));
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void RemoveCachedEntry(int elementId)
        {
            CacheEntry entry;
            if (!ElementCache.TryGetValue(elementId, out entry))
            {
                return;
            }

            ElementCache.Remove(elementId);
            if (entry.RuntimeKey == null)
            {
                return;
            }

            int indexedId;
            if (RuntimeIndex.TryGetValue(entry.RuntimeKey, out indexedId)
                && indexedId == elementId)
            {
                RuntimeIndex.Remove(entry.RuntimeKey);
            }
        }

        private static int GetCachedId(AutomationElement element)
        {
            var runtimeKey = GetRuntimeKey(element);
            lock (Sync)
            {
                int existingId;
                if (runtimeKey != null
                    && RuntimeIndex.TryGetValue(runtimeKey, out existingId))
                {
                    return existingId;
                }

                foreach (var pair in ElementCache)
                {
                    if (ReferenceEquals(pair.Value.Element, element))
                    {
                        return pair.Key;
                    }
                }
            }

            return AddToCache(element);
        }

        private static void CleanupExpired(DateTime now, bool evictForCapacity)
        {
            var expired = new List<int>();
            foreach (var pair in ElementCache)
            {
                if (pair.Value.ExpiresUtc <= now)
                {
                    expired.Add(pair.Key);
                }
            }

            foreach (var key in expired)
            {
                RemoveCachedEntry(key);
            }

            // 只有插入需要腾空间时才淘汰未过期条目；查询已有 ID 不能把活条目删掉。
            if (evictForCapacity && ElementCache.Count >= MaxCacheEntries)
            {
                var removeCount = Math.Max(1, ElementCache.Count / 4);
                while (removeCount-- > 0 && ElementCache.Count > 0)
                {
                    var oldestKey = -1;
                    var oldestExpiry = DateTime.MaxValue;
                    foreach (var pair in ElementCache)
                    {
                        if (pair.Value.ExpiresUtc < oldestExpiry)
                        {
                            oldestExpiry = pair.Value.ExpiresUtc;
                            oldestKey = pair.Key;
                        }
                    }

                    if (oldestKey < 0)
                    {
                        break;
                    }

                    RemoveCachedEntry(oldestKey);
                }
            }
        }

        private static string Truncate(string value, int maxLength)
        {
            if (value == null)
            {
                return string.Empty;
            }

            return value.Length <= maxLength ? value : value.Substring(0, maxLength);
        }

        private static string StripControlTypePrefix(string value)
        {
            const string prefix = "ControlType.";
            return value != null && value.StartsWith(prefix, StringComparison.Ordinal)
                ? value.Substring(prefix.Length)
                : value;
        }

        private static string StripPatternPrefix(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return value;
            }

            var identifiersIndex = value.IndexOf(
                "PatternIdentifiers",
                StringComparison.Ordinal);
            if (identifiersIndex > 0)
            {
                return value.Substring(0, identifiersIndex);
            }

            const string suffix = ".Pattern";
            return value.EndsWith(suffix, StringComparison.Ordinal)
                ? value.Substring(0, value.Length - suffix.Length)
                : value;
        }

        private static ControlType ResolveControlType(string value)
        {
            if (value == null)
            {
                return null;
            }

            var name = value.Trim();
            const string prefix = "ControlType.";
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                name = name.Substring(prefix.Length);
            }

            switch (name.ToLowerInvariant())
            {
                case "button": return ControlType.Button;
                case "calendar": return ControlType.Calendar;
                case "checkbox": return ControlType.CheckBox;
                case "combobox": return ControlType.ComboBox;
                case "edit": return ControlType.Edit;
                case "hyperlink": return ControlType.Hyperlink;
                case "image": return ControlType.Image;
                case "list": return ControlType.List;
                case "listitem": return ControlType.ListItem;
                case "menu": return ControlType.Menu;
                case "menubar": return ControlType.MenuBar;
                case "menuitem": return ControlType.MenuItem;
                case "pane": return ControlType.Pane;
                case "progressbar": return ControlType.ProgressBar;
                case "radiobutton": return ControlType.RadioButton;
                case "scrollbar": return ControlType.ScrollBar;
                case "slider": return ControlType.Slider;
                case "spinner": return ControlType.Spinner;
                case "splitbutton": return ControlType.SplitButton;
                case "statusbar": return ControlType.StatusBar;
                case "tab": return ControlType.Tab;
                case "tabitem": return ControlType.TabItem;
                case "table": return ControlType.Table;
                case "text": return ControlType.Text;
                case "thumb": return ControlType.Thumb;
                case "titlebar": return ControlType.TitleBar;
                case "toolbar": return ControlType.ToolBar;
                case "tooltip": return ControlType.ToolTip;
                case "tree": return ControlType.Tree;
                case "treeitem": return ControlType.TreeItem;
                case "window": return ControlType.Window;
                case "document": return ControlType.Document;
                case "custom": return ControlType.Custom;
                case "group": return ControlType.Group;
                case "header": return ControlType.Header;
                case "headeritem": return ControlType.HeaderItem;
                case "datagrid": return ControlType.DataGrid;
                case "dataitem": return ControlType.DataItem;
                case "separator": return ControlType.Separator;
                default: return null;
            }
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
                throw new AgentOperationException(
                    "invalid_arguments",
                    "参数 " + name + " 必须是字符串。");
            }

            return value;
        }

        private static bool GetBool(
            Dictionary<string, object> args,
            string name,
            bool defaultValue)
        {
            if (!args.ContainsKey(name) || args[name] == null)
            {
                return defaultValue;
            }

            var value = args[name];
            if (value is bool)
            {
                return (bool)value;
            }

            bool parsed;
            return bool.TryParse(Convert.ToString(value), out parsed)
                ? parsed
                : defaultValue;
        }

        private static int GetInt(
            Dictionary<string, object> args,
            string name,
            int minimum,
            int maximum,
            int defaultValue)
        {
            object raw;
            if (!args.TryGetValue(name, out raw) || raw == null)
            {
                return defaultValue;
            }

            long value;
            try
            {
                value = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
            }
            catch
            {
                throw new AgentOperationException(
                    "invalid_arguments",
                    "参数 " + name + " 必须是整数。");
            }

            if (value < minimum || value > maximum)
            {
                throw new AgentOperationException(
                    "invalid_arguments",
                    "参数 " + name + " 超出允许范围。");
            }

            return (int)value;
        }

        private static long GetLong(
            Dictionary<string, object> args,
            string name,
            long minimum,
            long maximum)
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
                throw new AgentOperationException(
                    "invalid_arguments",
                    "参数 " + name + " 必须是整数。");
            }

            if (value < minimum || value > maximum)
            {
                throw new AgentOperationException(
                    "invalid_arguments",
                    "参数 " + name + " 超出允许范围。");
            }

            return value;
        }

    }
}
