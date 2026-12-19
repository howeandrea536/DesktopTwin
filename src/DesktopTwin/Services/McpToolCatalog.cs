using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace DesktopTwin.Services;

/// <summary>
/// 暴露给 MCP 客户端的工具清单。
/// </summary>
internal static class McpToolCatalog
{
    private static readonly IReadOnlyList<McpToolDefinition> _tools = Build();

    public static IReadOnlyList<McpToolDefinition> Tools => _tools;

    public static bool Contains(string name) =>
        _tools.Any(tool => string.Equals(tool.Name, name, StringComparison.Ordinal));

    public static JsonArray ToJsonArray()
    {
        var array = new JsonArray();
        foreach (var tool in _tools)
        {
            array.Add(tool.ToJson());
        }

        return array;
    }

    private static IReadOnlyList<McpToolDefinition> Build()
    {
        return new List<McpToolDefinition>
        {
            Tool(
                "desktop_observe",
                "Capture one coherent snapshot of the child desktop: session geometry, foreground window, focused element, top-level windows, an optional UI Automation tree and an optional screenshot. Returns a snapshotId that identifies this observation. Use diffFromSnapshotId to fetch only added/changed/removed UIA elements. Use this before acting so coordinates, window ids and element ids come from the same observation. query/collapse trim the UIA tree; the returned frameId binds screenshot coordinates to the current window geometry.",
                """
                {"type":"object","properties":{"windowId":{"type":"integer","minimum":1},"includeScreenshot":{"type":"boolean","default":true},"includeUia":{"type":"boolean","default":true},"includeWindows":{"type":"boolean","default":true},"includeFocus":{"type":"boolean","default":true},"diffFromSnapshotId":{"type":"string","minLength":1},"diffOnly":{"type":"boolean","default":true},"query":{"type":"string","minLength":1,"maxLength":200},"collapse":{"type":"boolean","default":true},"collapseThreshold":{"type":"integer","minimum":2,"maximum":50,"default":12},"includeImage":{"type":"string","enum":["auto","always","never"]},"maxDepth":{"type":"integer","minimum":1,"maximum":12,"default":6},"maxNodes":{"type":"integer","minimum":1,"maximum":2000,"default":300},"format":{"type":"string","enum":["png","jpeg"],"default":"png"},"quality":{"type":"integer","minimum":1,"maximum":100,"default":80},"maxWidth":{"type":"integer","minimum":1,"maximum":16384},"maxHeight":{"type":"integer","minimum":1,"maximum":16384},"maxBytes":{"type":"integer","minimum":1024,"maximum":20971520},"includeCursor":{"type":"boolean","default":false},"zoom":{"type":"integer","minimum":1,"maximum":8,"default":1},"grid":{"type":"boolean","default":false},"left":{"type":"integer"},"top":{"type":"integer"},"width":{"type":"integer","minimum":1},"height":{"type":"integer","minimum":1}},"additionalProperties":false}
                """),
            Tool(
                "desktop_act",
                "Execute one or more actions against the child desktop in order. Actions may use coordinates or UI Automation element ids from the latest desktop_observe snapshot. click accepts x/y or elementId; type accepts text plus optional mode/elementId; invoke and set_value use elementId. verify checks the result and returns effect=confirmed|partial|unverifiable|suspected_noop|refused plus verification; evidence collects element state and local visual changes; strict stops on unverifiable/suspected_noop. Steps may pass name/automationId/className/controlType plus index instead of elementId; frameId binds coordinates to a screenshot frame; detectWindows (default true) reports new same-process/owner windows after click/invoke. Optionally returns a screenshot after the sequence. This high-level tool reduces round trips; use the lower-level desktop_mouse_*, desktop_keyboard_* and desktop_uia_* tools when a single explicit action is needed.",
                """
                {"type":"object","properties":{"windowId":{"type":"integer","minimum":1},"snapshotId":{"type":"string","minLength":1},"frameId":{"type":"string","minLength":1},"focusFirst":{"type":"boolean","default":true},"ensureForeground":{"type":"boolean","default":true},"ensureVisible":{"type":"boolean","default":false},"delivery":{"type":"string","enum":["background","foreground"],"default":"foreground"},"verify":{"type":"string","enum":["none","auto","strict"],"default":"auto"},"evidence":{"type":"string","enum":["none","auto","full"],"default":"auto"},"detectWindows":{"type":"boolean","default":true},"settleMs":{"type":"integer","minimum":0,"maximum":5000,"default":0},"screenshotAfter":{"type":"boolean","default":false},"format":{"type":"string","enum":["png","jpeg"],"default":"png"},"quality":{"type":"integer","minimum":1,"maximum":100,"default":80},"maxWidth":{"type":"integer","minimum":1,"maximum":16384},"maxHeight":{"type":"integer","minimum":1,"maximum":16384},"maxBytes":{"type":"integer","minimum":1024,"maximum":20971520},"includeCursor":{"type":"boolean","default":false},"zoom":{"type":"integer","minimum":1,"maximum":8,"default":1},"grid":{"type":"boolean","default":false},"steps":{"type":"array","minItems":1,"maxItems":20,"items":{"type":"object","properties":{"action":{"type":"string","enum":["click","move","type","key","hotkey","scroll","drag","mouse_button","invoke","set_value","focus","wait"]}},"required":["action"],"additionalProperties":true}}},"required":["steps"],"additionalProperties":false}
                """),
            Tool(
                "desktop_wait_until",
                "Wait until a window, UI Automation element and/or process appears or disappears, or fail after the timeout. window matches titleContains/className/processId; element matches windowId/name/automationId/className/controlType and can additionally require valueContains/valueEquals; process.processId with absent=true waits until the process exits. When several conditions are given, all must match in the same poll. Returns the matched objects and elapsed time.",
                """
                {"type":"object","properties":{"window":{"type":"object","properties":{"titleContains":{"type":"string","minLength":1},"className":{"type":"string","minLength":1},"processId":{"type":"integer","minimum":1}},"additionalProperties":false},"element":{"type":"object","properties":{"windowId":{"type":"integer","minimum":1},"name":{"type":"string","minLength":1},"automationId":{"type":"string","minLength":1},"className":{"type":"string","minLength":1},"controlType":{"type":"string","minLength":1},"valueContains":{"type":"string","minLength":1},"valueEquals":{"type":"string"}},"additionalProperties":false},"process":{"type":"object","properties":{"processId":{"type":"integer","minimum":1},"absent":{"type":"boolean","default":false}},"required":["processId"],"additionalProperties":false},"processId":{"type":"integer","minimum":1},"timeoutMs":{"type":"integer","minimum":100,"maximum":120000,"default":10000},"intervalMs":{"type":"integer","minimum":50,"maximum":5000,"default":250}},"additionalProperties":false}
                """),
            Tool(
                "desktop_status",
                "Return one consolidated status object: child-session state, whether the in-session agent is reachable, desktop geometry/cursor/DPI from the agent, plus warnings. With operationId, return that background operation instead. Use this when a call fails and you need to decide whether to start, reconnect or retry.",
                """
                {"type":"object","properties":{"operationId":{"type":"string","minLength":1}},"additionalProperties":false}
                """),
            Tool(
                "desktop_doctor",
                "Collect diagnostics in one call: app version, session state, agent availability and desktop info, log directory, and warnings. Use it when tools fail or return empty screenshots.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_procedure_record_start",
                "Start recording successful desktop actions into a reusable procedure. Records launch, wait, focus and act steps with window/element anchors. captureText=full keeps text; redact replaces it with {{text}}. redactPasswords only when enabled replaces text typed into UIA password elements with {{password}}.",
                """
                {"type":"object","properties":{"name":{"type":"string","minLength":1,"maxLength":64},"description":{"type":"string","maxLength":500},"overwrite":{"type":"boolean","default":false},"captureText":{"type":"string","enum":["full","redact"],"default":"full"},"redactPasswords":{"type":"boolean","default":false}},"required":["name"],"additionalProperties":false}
                """),
            Tool(
                "desktop_procedure_record_stop",
                "Stop the active procedure recording and save it. Returns the procedure name, step count and any warnings about steps that could not be anchored. Set discard=true to drop the recording without saving when it cannot be saved.",
                """
                {"type":"object","properties":{"discard":{"type":"boolean","default":false}},"additionalProperties":false}
                """),
            Tool(
                "desktop_procedure_list",
                "List saved procedures with name, description, step count and timestamps.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_procedure_get",
                "Return the full JSON of a saved procedure.",
                """
                {"type":"object","properties":{"name":{"type":"string","minLength":1,"maxLength":64}},"required":["name"],"additionalProperties":false}
                """),
            Tool(
                "desktop_procedure_delete",
                "Delete a saved procedure file. Normal deletion validates the file like load does; set force=true to remove damaged or mismatched files by name.",
                """
                {"type":"object","properties":{"name":{"type":"string","minLength":1,"maxLength":64},"force":{"type":"boolean","default":false}},"required":["name"],"additionalProperties":false}
                """),
            Tool(
                "desktop_procedure_run",
                "Run a saved procedure. Re-resolves recorded windows and UIA elements, substitutes {{parameter}} placeholders from parameters, and stops on the first failed or unverifiable/suspected_noop step by default. dryRun only resolves anchors without executing.",
                """
                {"type":"object","properties":{"name":{"type":"string","minLength":1,"maxLength":64},"parameters":{"type":"object","additionalProperties":{"type":"string"}},"dryRun":{"type":"boolean","default":false},"speed":{"type":"number","minimum":0.5,"maximum":2,"default":1},"stopOnUnverified":{"type":"boolean","default":true},"ensureVisible":{"type":"boolean","default":false}},"required":["name"],"additionalProperties":false}
                """),
            Tool(
                "desktop_session_start",
                "Start and connect the child desktop, reusing the same flow as the Start button (startup-item recovery, agent sync, first-run notice). Returns the resulting session status.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_session_logoff",
                "Disconnect RDP and log off the child Windows session. Programs running in the child session are terminated. Returns the resulting session status.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_session_disconnect",
                "Disconnect the RDP view but keep the child Windows session alive so its programs keep running. Use desktop_session_reconnect to attach again.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_session_reconnect",
                "Reconnect RDP to an existing child Windows session without creating a new one. Fails when the session no longer exists; use desktop_session_start in that case.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_session_set_muted",
                "Mute or unmute audio of the child desktop. When the current connection has audio redirection enabled, it tries WASAPI on the app's own audio session first and applies immediately; if that is not possible it reconnects RDP. Restoring audio on a connection that was started muted reconnects directly. The applying flag tells whether a reconnect was started, and applied tells whether the change took effect immediately; applied=true can also mean the connection was already silent.",
                """
                {"type":"object","properties":{"muted":{"type":"boolean"}},"required":["muted"],"additionalProperties":false}
                """),
            Tool(
                "desktop_session_set_resolution",
                "Change the child desktop resolution. When connected, it first applies the new size directly; if that does not take effect it retries once and then reconnects RDP. The applying flag is true while the change is being applied, and reconnecting tells whether a reconnect was started.",
                """
                {"type":"object","properties":{"width":{"type":"integer","minimum":200,"maximum":8192},"height":{"type":"integer","minimum":200,"maximum":8192}},"required":["width","height"],"additionalProperties":false}
                """),
            Tool(
                "desktop_session_set_input_mode",
                "Switch the child desktop between watch mode (host mouse and keyboard do not enter the child session) and control mode.",
                """
                {"type":"object","properties":{"mode":{"type":"string","enum":["watch","control"]}},"required":["mode"],"additionalProperties":false}
                """),
            Tool(
                "desktop_terminal_exec",
                "Run a command in the child Windows session and return its combined output and exit code. elevated=true runs it with the highest available token through a temporary scheduled task, so it works even when the child session agent is not elevated; explicit consent is skipped only when automatic MCP elevation is enabled or there is no limited token boundary.",
                """
                {"type":"object","properties":{"command":{"type":"string","minLength":1,"maxLength":100000},"workingDirectory":{"type":"string"},"timeoutMs":{"type":"integer","minimum":100,"maximum":120000,"default":30000},"elevated":{"type":"boolean","default":false},"async":{"type":"boolean","default":false}},"required":["command"],"additionalProperties":false}
                """),
            Tool(
                "desktop_terminal_stop",
                "Cancel a running desktop background operation. Currently only desktop_terminal_exec with async=true is supported. Returns the operation state; process-tree cleanup is requested and may complete asynchronously.",
                """
                {"type":"object","properties":{"operationId":{"type":"string","minLength":1},"waitMs":{"type":"integer","minimum":0,"maximum":10000,"default":2000}},"required":["operationId"],"additionalProperties":false}
                """),
            Tool(
                "desktop_browser_launch",
                "Launch Edge or Chrome inside the child session with remote debugging enabled and return the CDP HTTP/WebSocket address. The client implements CDP itself. headless defaults to false so the browser window is visible. restart=true with browserId closes and relaunches that instance.",
                """
                {"type":"object","properties":{"browser":{"type":"string","enum":["auto","edge","chrome"],"default":"auto"},"executablePath":{"type":"string"},"headless":{"type":"boolean","default":false},"url":{"type":"string"},"urls":{"type":"array","items":{"type":"string"}},"windowSize":{"type":"string"},"profileDir":{"type":"string"},"port":{"type":"integer","minimum":0,"maximum":65535,"default":0},"extraArguments":{"type":"array","items":{"type":"string"}},"browserId":{"type":"string"},"restart":{"type":"boolean","default":false}},"additionalProperties":false}
                """),
            Tool(
                "desktop_browser_list",
                "List browsers launched by DesktopTwin with state, PID, port, profile directory and CDP endpoints.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_browser_close",
                "Close a browser launched by DesktopTwin, optionally delete its profile directory. force=false first tries a normal window close, then falls back to ending the process tree.",
                """
                {"type":"object","properties":{"browserId":{"type":"string","minLength":1},"force":{"type":"boolean","default":false},"deleteProfile":{"type":"boolean","default":false}},"required":["browserId"],"additionalProperties":false}
                """),
            Tool(
                "desktop_screenshot",
                "Capture the child desktop as PNG or JPEG. Optional coordinates capture a region; windowId captures the window client area when no region is given. Coordinates are child-desktop screen coordinates. transport=rdp captures the RDP client window through Windows.Graphics.Capture when RDP screenshots are allowed in the DesktopTwin MCP menu; that path can bypass in-session screen-capture blocking. Disabling RDP screenshots rejects transport=rdp with rdp_screenshot_disabled and prevents auto fallback to RDP. scale=native temporarily resizes the window to the child resolution for a 1:1 image.",
                """
                {"type":"object","properties":{"windowId":{"type":"integer","minimum":1},"left":{"type":"integer"},"top":{"type":"integer"},"width":{"type":"integer","minimum":1},"height":{"type":"integer","minimum":1},"format":{"type":"string","enum":["png","jpeg"],"default":"png"},"quality":{"type":"integer","minimum":1,"maximum":100,"default":80},"maxWidth":{"type":"integer","minimum":1,"maximum":16384},"maxHeight":{"type":"integer","minimum":1,"maximum":16384},"maxBytes":{"type":"integer","minimum":1024,"maximum":20971520},"includeCursor":{"type":"boolean","default":false},"zoom":{"type":"integer","minimum":1,"maximum":8,"default":1},"grid":{"type":"boolean","default":false},"transport":{"type":"string","enum":["agent","rdp","auto"],"default":"agent"},"scale":{"type":"string","enum":["viewport","native"],"default":"viewport"}},"additionalProperties":false}
                """),
            Tool(
                "desktop_mouse_move",
                "Move the mouse pointer on the child desktop. Without windowId, x and y are absolute child-desktop screen coordinates. With windowId, x and y are client-area coordinates of that window; the window is restored and optionally activated first.",
                """
                {"type":"object","properties":{"x":{"type":"integer"},"y":{"type":"integer"},"windowId":{"type":"integer","minimum":1},"activate":{"type":"boolean","default":true},"durationMs":{"type":"integer","minimum":0,"maximum":2000,"default":0}},"required":["x","y"],"additionalProperties":false}
                """),
            Tool(
                "desktop_mouse_click",
                "Move to x,y and click a mouse button on the child desktop. clicks may be 1-3. With windowId, x and y are client-area coordinates and the window is activated first. delivery=background posts mouse messages to windowId without activating it.",
                """
                {"type":"object","properties":{"x":{"type":"integer"},"y":{"type":"integer"},"button":{"type":"string","enum":["left","right","middle"],"default":"left"},"clicks":{"type":"integer","minimum":1,"maximum":3,"default":1},"holdMs":{"type":"integer","minimum":0,"maximum":5000,"default":20},"delivery":{"type":"string","enum":["background","foreground"],"default":"foreground"},"windowId":{"type":"integer","minimum":1},"activate":{"type":"boolean","default":true}},"required":["x","y"],"additionalProperties":false}
                """),
            Tool(
                "desktop_mouse_drag",
                "Drag from one coordinate to another with a mouse button held down. With windowId, all four coordinates are client-area coordinates of that window.",
                """
                {"type":"object","properties":{"fromX":{"type":"integer"},"fromY":{"type":"integer"},"toX":{"type":"integer"},"toY":{"type":"integer"},"button":{"type":"string","enum":["left","right","middle"],"default":"left"},"durationMs":{"type":"integer","minimum":0,"maximum":10000,"default":400},"steps":{"type":"integer","minimum":1,"maximum":100},"holdMs":{"type":"integer","minimum":0,"maximum":5000,"default":0},"windowId":{"type":"integer","minimum":1},"activate":{"type":"boolean","default":true}},"required":["fromX","fromY","toX","toY"],"additionalProperties":false}
                """),
            Tool(
                "desktop_mouse_scroll",
                "Scroll at x,y on the child desktop. Positive delta scrolls up; horizontal scrolling uses the horizontal flag. With windowId, x and y are client-area coordinates and the window is activated first.",
                """
                {"type":"object","properties":{"x":{"type":"integer"},"y":{"type":"integer"},"delta":{"type":"integer"},"horizontal":{"type":"boolean","default":false},"windowId":{"type":"integer","minimum":1},"activate":{"type":"boolean","default":true}},"required":["x","y","delta"],"additionalProperties":false}
                """),
            Tool(
                "desktop_mouse_button",
                "Press or release a mouse button without moving the pointer. Use action=down, then move/other calls, then action=up for drags that span multiple tool calls.",
                """
                {"type":"object","properties":{"button":{"type":"string","enum":["left","right","middle"],"default":"left"},"action":{"type":"string","enum":["down","up"]}},"required":["action"],"additionalProperties":false}
                """),
            Tool(
                "desktop_keyboard_type",
                "Type text into the focused child-desktop window or a UI Automation element. mode=auto uses UI Automation when elementId is given, otherwise Unicode SendInput. mode=clipboard uses the child-session clipboard and Ctrl+V, which is more reliable for Chinese/IME and some Electron or browser inputs; the previous clipboard text is restored when possible. delivery=background requires elementId and writes through UIA or PostMessage without changing focus. With windowId, that window is restored and activated before foreground keyboard input.",
                """
                {"type":"object","properties":{"text":{"type":"string","maxLength":100000},"mode":{"type":"string","enum":["auto","uia","clipboard","unicode"],"default":"auto"},"elementId":{"type":"integer","minimum":1},"delivery":{"type":"string","enum":["background","foreground"],"default":"foreground"},"windowId":{"type":"integer","minimum":1},"activate":{"type":"boolean","default":true}},"required":["text"],"additionalProperties":false}
                """),
            Tool(
                "desktop_keyboard_key",
                "Press, release or hold a keyboard key in the child desktop. Common key names such as Enter, Tab, Escape, F5, Left and letters are accepted. With windowId, that window is restored and activated first.",
                """
                {"type":"object","properties":{"key":{"type":"string"},"action":{"type":"string","enum":["press","down","up"],"default":"press"},"repeat":{"type":"integer","minimum":1,"maximum":100,"default":1},"holdMs":{"type":"integer","minimum":0,"maximum":5000,"default":0},"windowId":{"type":"integer","minimum":1},"activate":{"type":"boolean","default":true}},"required":["key"],"additionalProperties":false}
                """),
            Tool(
                "desktop_keyboard_hotkey",
                "Press a key combination in the child desktop, for example [\"ctrl\",\"shift\",\"esc\"] or [\"alt\",\"f4\"]. The last key is the primary key. With windowId, that window is restored and activated first.",
                """
                {"type":"object","properties":{"keys":{"type":"array","minItems":1,"maxItems":8,"items":{"type":"string"}},"holdMs":{"type":"integer","minimum":0,"maximum":5000,"default":30},"windowId":{"type":"integer","minimum":1},"activate":{"type":"boolean","default":true}},"required":["keys"],"additionalProperties":false}
                """),
            Tool(
                "desktop_window_list",
                "List top-level windows on the child desktop with windowId, process id, title, class name, bounds, appKind, controllable (yes/no/unknown) and backgroundDelivery support for click and text.",
                """
                {"type":"object","properties":{"includeHidden":{"type":"boolean","default":false},"includeUntitled":{"type":"boolean","default":false}},"additionalProperties":false}
                """),
            Tool(
                "desktop_window_focus",
                "Restore and focus a child-desktop window returned by desktop_window_list. ensureVisible moves an off-screen window back into the virtual screen (maximizing it if it is larger than the screen).",
                """
                {"type":"object","properties":{"windowId":{"type":"integer"},"ensureVisible":{"type":"boolean","default":false}},"required":["windowId"],"additionalProperties":false}
                """),
            Tool(
                "desktop_window_close",
                "Ask a child-desktop window to close by posting WM_CLOSE. The application may prompt to save data.",
                """
                {"type":"object","properties":{"windowId":{"type":"integer"}},"required":["windowId"],"additionalProperties":false}
                """),
            Tool(
                "desktop_process_list",
                "List processes running in the child Windows session. Set includePath to include executable paths when accessible.",
                """
                {"type":"object","properties":{"includePath":{"type":"boolean","default":false}},"additionalProperties":false}
                """),
            Tool(
                "desktop_process_launch",
                "Launch an executable inside the child session. target must be an absolute executable path; documents and shell URIs are not opened. elevated=true launches it with the highest available token through a temporary scheduled task; explicit consent is skipped only when automatic MCP elevation is enabled or there is no limited token boundary. waitForWindow optionally waits for a matching window and adds window/windowStable to the result; stabilityMs (default 0) requires the same window geometry to persist before returning.",
                """
                {"type":"object","properties":{"target":{"type":"string","minLength":1},"arguments":{"type":"string"},"workingDirectory":{"type":"string"},"elevated":{"type":"boolean","default":false},"waitForWindow":{"type":"object","properties":{"titleContains":{"type":"string","minLength":1},"className":{"type":"string","minLength":1},"processId":{"type":"integer","minimum":1}},"additionalProperties":false},"stabilityMs":{"type":"integer","minimum":0,"maximum":5000,"default":0},"waitTimeoutMs":{"type":"integer","minimum":100,"maximum":120000,"default":10000}},"required":["target"],"additionalProperties":false}
                """),
            Tool(
                "desktop_process_kill",
                "Terminate a process by process id. Only processes in the child session may be terminated. elevated=false runs in the child session agent with a limited token when available, may use the agent's own token when no limited token exists, and does not retry through the host if termination fails; elevated=true uses the host administrator token after explicit authorization, which is skipped only when automatic MCP elevation is enabled or there is no limited token boundary.",
                """
                {"type":"object","properties":{"processId":{"type":"integer","minimum":1},"elevated":{"type":"boolean","default":false}},"required":["processId"],"additionalProperties":false}
                """),
            Tool(
                "desktop_uia_find",
                "Find UI Automation elements in a child-desktop window by name, automationId, className and/or controlType. Returns elementId values usable by the other desktop_uia_* tools. Pass index (0-based) to select one of several same-name matches; the result then includes selected and candidateCount.",
                """
                {"type":"object","properties":{"windowId":{"type":"integer","minimum":1},"name":{"type":"string"},"automationId":{"type":"string"},"className":{"type":"string"},"controlType":{"type":"string"},"index":{"type":"integer","minimum":0,"maximum":99},"maxResults":{"type":"integer","minimum":1,"maximum":100,"default":20}},"additionalProperties":false}
                """),
            Tool(
                "desktop_uia_get",
                "Read properties, bounds, supported UI Automation patterns and optionally text of a cached element.",
                """
                {"type":"object","properties":{"elementId":{"type":"integer","minimum":1},"includeText":{"type":"boolean","default":false},"maxLength":{"type":"integer","minimum":1,"maximum":1000000,"default":10000}},"required":["elementId"],"additionalProperties":false}
                """),
            Tool(
                "desktop_uia_invoke",
                "Invoke, select, toggle, expand, collapse or focus a cached UI Automation element. action=click tries semantic patterns first and falls back to a mouse click at the element center; delivery=background posts the click to the element window without activating it.",
                """
                {"type":"object","properties":{"elementId":{"type":"integer","minimum":1},"action":{"type":"string","enum":["invoke","select","toggle","expand","collapse","focus","click"],"default":"invoke"},"delivery":{"type":"string","enum":["background","foreground"],"default":"foreground"}},"required":["elementId"],"additionalProperties":false}
                """),
            Tool(
                "desktop_uia_set_value",
                "Write text into a cached element that supports UI Automation ValuePattern.",
                """
                {"type":"object","properties":{"elementId":{"type":"integer","minimum":1},"text":{"type":"string","maxLength":100000}},"required":["elementId","text"],"additionalProperties":false}
                """),
            Tool(
                "desktop_clipboard_read",
                "Read Unicode text from the child session clipboard.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_clipboard_write",
                "Replace the child session clipboard with Unicode text.",
                """
                {"type":"object","properties":{"text":{"type":"string","maxLength":1000000}},"required":["text"],"additionalProperties":false}
                """)
        };
    }

    private static McpToolDefinition Tool(string name, string description, string schema)
    {
        var node = JsonNode.Parse(schema) as JsonObject
            ?? throw new InvalidOperationException($"Invalid MCP tool schema: {name}");
        return new McpToolDefinition(name, description, node);
    }
}

internal sealed class McpToolDefinition
{
    private static readonly HashSet<string> ReadOnlyTools = new(StringComparer.Ordinal)
    {
        "desktop_observe",
        "desktop_window_list",
        "desktop_process_list",
        "desktop_uia_find",
        "desktop_uia_get",
        "desktop_clipboard_read",
        "desktop_status",
        "desktop_doctor",
        "desktop_wait_until",
        "desktop_procedure_list",
        "desktop_procedure_get"
    };

    private static readonly HashSet<string> DestructiveTools = new(StringComparer.Ordinal)
    {
        "desktop_window_close",
        "desktop_process_kill",
        "desktop_session_logoff",
        "desktop_terminal_exec",
        "desktop_procedure_delete",
        "desktop_procedure_run",
        "desktop_terminal_stop",
        "desktop_browser_close",
        "desktop_browser_launch",
        "desktop_clipboard_write"
    };

    private static readonly HashSet<string> OpenWorldTools = new(StringComparer.Ordinal)
    {
        "desktop_terminal_exec",
        "desktop_process_launch",
        "desktop_browser_launch"
    };

    public McpToolDefinition(string name, string description, JsonObject inputSchema)
    {
        Name = name;
        Description = description;
        InputSchema = inputSchema;
    }

    public string Name { get; }

    public string Description { get; }

    public JsonObject InputSchema { get; }

    public JsonObject ToJson() => new()
    {
        ["name"] = Name,
        ["description"] = Description,
        ["inputSchema"] = InputSchema.DeepClone(),
        ["annotations"] = BuildAnnotations()
    };

    private JsonObject BuildAnnotations()
    {
        var readOnly = ReadOnlyTools.Contains(Name);
        return new JsonObject
        {
            ["readOnlyHint"] = readOnly,
            ["destructiveHint"] = DestructiveTools.Contains(Name),
            ["idempotentHint"] = readOnly,
            ["openWorldHint"] = OpenWorldTools.Contains(Name)
        };
    }
}
