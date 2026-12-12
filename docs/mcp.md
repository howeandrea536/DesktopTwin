# MCP 桌面控制

DesktopTwin 把「分身桌面」包装成本机 MCP 服务：支持 Streamable HTTP 的客户端可以截图并操作 RDP 子会话。键鼠、文本、UIA、剪贴板和普通权限进程操作全部由子会话里的 `SessionAgent` 执行，**不向主桌面发送输入**；MCP 启动时会尝试进入观看模式，避免 RDP 控件把远程指针联动回主会话。

> 「分身桌面」是 `WTSEnableChildSessions` 创建的 Windows 子会话，不是同一登录会话里的普通虚拟桌面。

## 启用

1. 启动 DesktopTwin，先让分身会话连接成功。
2. 打开 **设置 → MCP 桌面控制**，勾选 **启用 MCP 桌面控制**。
3. 状态显示「MCP 已就绪」后，点击 **复制 MCP 客户端配置**，粘贴到受信任的 MCP 客户端并重启/刷新。

MCP 默认关闭。端口默认 `39721`，被占用时自动改用系统分配端口；复制出的配置始终是实际地址，下次启动优先复用已保存端口。只开 MCP、不开「UU 视角切换」也会自动安装并启动 `SessionAgent`；分身未连接或代理未就绪时，工具返回 `agent_unavailable`。

## 客户端配置

```json
{
  "mcpServers": {
    "desktop-twin": {
      "type": "http",
      "url": "http://127.0.0.1:39721/mcp/<随机令牌>",
      "headers": {
        "Authorization": "Bearer <随机令牌>"
      }
    }
  }
}
```

令牌等同于分身桌面的控制权限，不要写入公开仓库、截图或聊天记录。

服务只接受 `127.0.0.1` 的 IPv4 环回请求，接收 JSON-RPC 2.0 `POST`，支持 `initialize`、`notifications/initialized`、`ping`、`tools/list`、`tools/call`，以及返回空列表的 `resources/list`、`prompts/list`。不提供 SSE 推送。若本机代理拦截环回请求，请把 `127.0.0.1` 加入 `NO_PROXY`。

手动检查（占位符替换为配置中的值）：

```bat
curl.exe -s http://127.0.0.1:39721/mcp/<随机令牌> ^
  -H "Content-Type: application/json" ^
  -H "Authorization: Bearer <随机令牌>" ^
  -d "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}"
```

## 工具

共 44 个工具。截图区域、鼠标坐标和窗口坐标都属于分身桌面坐标系。

### 高层闭环

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_observe` | 一次返回会话、前台窗口、焦点元素、窗口列表、UIA 树和截图，返回 `snapshotId`、`frameId`（截图时）和坐标映射 | 可选 `windowId`、`includeScreenshot`、`includeImage`、`includeUia`、`includeWindows`、`includeFocus`、`diffFromSnapshotId`、`diffOnly`、`query`、`collapse`、`collapseThreshold`、`maxDepth`、`maxNodes`，以及截图参数 |
| `desktop_act` | 按顺序执行多个动作并验证是否生效 | `steps`；可选 `windowId`、`snapshotId`、`frameId`、`focusFirst`、`ensureForeground`、`ensureVisible`、`delivery`、`verify`、`evidence`、`detectWindows`、`settleMs`、`screenshotAfter` 和截图参数 |
| `desktop_wait_until` | 等待窗口、UIA 元素或进程条件 | `window`（`titleContains`/`className`/`processId`）、`element`（`name`/`automationId`/`className`/`controlType`，可用 `windowId`）、顶层 `processId` 至少一个；可选 `timeoutMs`、`intervalMs` |
| `desktop_status` | 汇总会话、代理可用性、桌面几何、后台操作和警告 | 可选 `operationId` |
| `desktop_doctor` | 诊断版本、会话、代理、日志目录、截图/UIA 耗时和调用画像 | 无 |

`desktop_observe` 是推荐入口：一次拿到会话尺寸、焦点、窗口、UIA 和截图。指定 `windowId` 且不给区域时，截图裁剪到窗口客户区，`coordinateSpace.window` 给出客户区、实际截图区域、`client=true` 和 `clipped`；用 `coordinateSpace.imageToScreenX/Y` 把图像坐标换算回屏幕坐标。

`snapshotId` 缓存 5 分钟。`diffFromSnapshotId` 只返回新增/变化/删除的 UIA 元素（`uia.diff=true`，`uia.nodes` 省略）；基础快照过期时返回完整树并附 `warnings`，`diffOnly=false` 可同时返回完整树和增量。`query` 只保留名称、AutomationId、类名或控件类型包含该子串的元素及祖先，不能与 `diffFromSnapshotId` 同用；`collapse` 默认 `true`，同层同控件类型超过 `collapseThreshold`（默认 12）时折叠并在父节点写 `collapsed`；`includeImage=auto` 只在没有 `query`/`diff` 时附带截图。

截图成功后返回 `frameId` 和 `frameTtlMs`（5 分钟）。把 `frameId` 传给 `desktop_act` 时，窗口移动/缩放、分辨率变化或帧过期会返回 `frame_stale`/`frame_expired`；`clickable=false` 表示显式区域截图，或窗口完全在屏幕外时未裁剪（图像是整张桌面）。

`desktop_act` 的 `steps` 动作（最多 20 步）：

| 动作 | 参数 |
| --- | --- |
| `move` | `x`、`y`；可选 `durationMs`（0–2000，默认 0 瞬移） |
| `click` | `x`、`y`，或 `elementId`；可选 `button`、`clicks`、`holdMs` |
| `type` | `text`；可选 `mode`、`elementId` |
| `key` | `key`；可选 `keyAction`（press/down/up）、`repeat`、`holdMs` |
| `hotkey` | `keys`；可选 `holdMs` |
| `scroll` | `x`、`y`、`delta`；可选 `horizontal` |
| `drag` | `fromX`、`fromY`、`toX`、`toY`；可选 `button`、`durationMs`、`steps`、`holdMs` |
| `mouse_button` | `actionName`：`down`/`up`；可选 `button` |
| `invoke` | `elementId`；可选 `action` |
| `set_value` | `elementId`、`text` |
| `focus` | `windowId`，或使用顶层 `windowId` |
| `wait` | `milliseconds`（0–10000） |


`delivery=background` 的坐标 `click` 会自动把步骤或顶层的 `windowId` 转发给代理，此时 `x`/`y` 按该窗口的客户区坐标解释；带 `elementId` 的后台点击不受影响。

失败时返回已完成步骤和 `failedStep`。每个成功步骤带 `effect`：

| effect | 含义 |
| --- | --- |
| `verified` | 读回值、焦点或前台窗口确实变化 |
| `unverified` | 动作已发送，但没有观察到预期变化，或读不到验证状态 |
| `dispatched` | 已发送且无法通用验证；不要当成已确认生效 |
| `unknown` | 目标状态和局部画面都没有变化，结果可能发生在采样范围之外 |
| `failed` | 代理明确报错 |

`verify=auto` 时，`set_value` 和带 `elementId` 的 `type` 读回文本；带 `windowId` 的 `type` 比较焦点元素文本；`click` 比较前台窗口和焦点；`key`/`hotkey` 通常只能返回 `dispatched`。`strict` 会把 `unverified`/`unknown` 当失败并停止；`none` 关闭额外读取。

`focusFirst=true`（默认）先激活窗口；键盘步骤前确认目标窗口仍是前台。`ensureForeground=false` 且目标不是前台时返回 `focus_lost`。`settleMs` 轮询到连续两次采样一致。`ensureVisible=true` 会把屏幕外窗口移回可见区域。`snapshotId` 过期会报错，未给 `windowId` 时复用快照窗口。`screenshotAfter=true` 在序列结束后附带截图，支持 `format/quality/maxWidth/maxHeight/maxBytes/includeCursor/zoom/grid/transport/scale`。

`evidence=auto` 对 `click`/`invoke` 读回控件状态，必要时截局部图对比；`full` 对带元素或坐标的 `click`/`invoke`/`scroll` 等收集证据；`none` 关闭。返回 `evidence.element`（前后状态、`changed`、`verified`）和 `evidence.visual`（区域、前后哈希、`changed`、`changedRatio`）。变化时把 `dispatched`/`unverified` 提升为 `verified`；都不变时返回 `unknown` 和 `unknownReason`。`delivery=background` 或 `verify=none` 时默认不收集。

`click`/`invoke`/`set_value`/`type` 可以不传 `elementId`，改用 `name`、`automationId`、`className`、`controlType` 加可选 `index`（0 起）现场查找；命中多个时返回 `resolvedElement`，越界返回 `element_index_out_of_range` 和 `candidates`。

`detectWindows` 默认 `true`（仅当 `evidence` 不是 `none`、有 `windowId` 且存在 click/invoke）：act 前记录窗口基线，动作成功后把同进程或 owner 指向目标的新窗口写入 `newWindowCandidates`。不需要时设 `false`。

目标窗口最小化且 `delivery=background` 时，click/type 仍会尝试，但结果带 `warning`；需要可靠结果时先 `desktop_window_focus` 或改用 `foreground`。

`desktop_wait_until` 每 `intervalMs` 轮询：`window` 查顶层窗口，`element` 用 UIA 并可用 `valueContains`/`valueEquals` 校验文本，`process` 用 `{ processId, absent }` 等进程出现/退出；多个条件必须同一次全部满足。命中返回 `matched` 和对应对象；超时返回 `wait_timeout`。

`desktop_status` 合并会话和代理信息，返回 `session`、`agentAvailable`、`agent`、`agentCompatible`、`requiredAgentApiVersion` 和后台操作摘要。`desktop_doctor` 额外返回 `version`、`agentApiVersion`、`logDirectory`、`metrics`（最近截图/UIA、最近 20 次调用、按工具的 `tools`/`totals` 统计），不修改状态。

工具结果同时写入 `content[type=text]` 和 `structuredContent`；错误结果至少包含 `code`、`message`、`retryable`。

### 操作录制与回放

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_procedure_record_start` | 开始录制 | `name`；可选 `description`、`overwrite`、`captureText`、`redactPasswords` |
| `desktop_procedure_record_stop` | 停止并保存 | 无 |
| `desktop_procedure_list` | 列出流程 | 无 |
| `desktop_procedure_get` | 读取流程 JSON | `name` |
| `desktop_procedure_delete` | 删除流程 | `name` |
| `desktop_procedure_run` | 执行流程 | `name`；可选 `parameters`、`dryRun`、`speed`、`stopOnUnverified`、`ensureVisible` |

录制范围：`desktop_process_launch`、`desktop_wait_until`、`desktop_window_focus`，以及 `desktop_act` 的 move/click/type/key/hotkey/scroll/drag/mouse_button/invoke/set_value/focus。低层鼠标/键盘、终端、会话、观察/截图不录制。

每个 act 步骤保存窗口锚点（标题/类名）和 UIA 元素锚点（automationId/name/className/controlType）；回放重新解析，找不到或不唯一时以 `procedure_resolve_failed` 停止。

```text
desktop_procedure_record_start {"name":"notepad-smoke","overwrite":true}
desktop_process_launch {"target":"notepad.exe","waitForWindow":{"className":"Notepad"}}
desktop_act {"windowId":...,"steps":[
  {"action":"click","elementId":...},
  {"action":"type","elementId":...,"text":"hello {{name}}"}
]}
desktop_procedure_record_stop {}
desktop_procedure_run {"name":"notepad-smoke","parameters":{"name":"world"}}
```

- `captureText=full`（默认）明文记录文本，支持 `{{参数}}`；`redact` 记录为 `{{text}}`；
- 默认不判断密码；`redactPasswords=true` 时才读取 UIA `isPassword` 并记录 `{{password}}`；
- `dryRun=true` 只解析锚点，launch 之后才存在的窗口返回 `deferred=true`；
- `stopOnUnverified=true`（默认）遇到 `unverified`/`unknown` 停止；
- 回放保留步骤的 `delivery`，后台操作仍不抢焦点；
- 保存到 `%AppData%\DesktopTwin\procedures\<name>.json`；名称限字母、数字、`_`、`-`，最多 64 字符；单文件 1 MiB、最多 200 步；`speed` 范围 0.5–2.0。

### 会话管理

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_session_start` | 按「启动并连接」流程启动分身 | 无 |
| `desktop_session_logoff` | 断开 RDP 并注销分身会话 | 无 |
| `desktop_session_disconnect` | 只断开 RDP，保留会话和程序 | 无 |
| `desktop_session_reconnect` | 重连已有分身会话 | 无 |
| `desktop_session_set_muted` | 静音/恢复分身声音（重连生效） | `muted` |
| `desktop_session_set_resolution` | 修改分身分辨率（重连生效） | `width`、`height` |
| `desktop_session_set_input_mode` | 切换观看/控制模式 | `mode`：`watch`/`control` |

`desktop_session_start` 与界面按钮共用启动项恢复、代理同步和首次告知；`reconnect` 不新建会话。修改静音或分辨率会触发 RDP 重连，`applying=true` 表示重连已开始，用 `desktop_status` 确认。

### 桌面与截图

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_screenshot` | 截整个桌面、指定区域或窗口客户区，支持放大和网格 | `windowId` 或 `left`/`top`/`width`/`height`；可选 `format`、`quality`、`maxWidth`、`maxHeight`、`maxBytes`、`includeCursor`、`zoom`、`grid`、`transport`、`scale` |

结果是 `image` 内容加文字元数据；区域必须完整落在虚拟屏幕内。`structuredContent` 包含 `frameId`、`frameTtlMs`、`clickable`、`coordinateSpace`（图像矩形、换算比例、捕获区域；窗口截图带客户区）。`clickable=false` 表示显式区域截图。

- `format`：`png`（默认）或 `jpeg`；`quality` 1–100，默认 80；
- `maxWidth`/`maxHeight`：只缩小不放大；缩小后返回 `screenWidth/Height`、`scaleX/Y`、`downscaled=true`；
- `maxBytes`：1 KiB–20 MiB；代理会先降 JPEG 质量再缩小尺寸，返回 `bytes`、`budgetMet`、`budgetScaled`；`rdp` 只能 `budgetMet=false` 并警告；
- `includeCursor`：叠加光标十字并返回 `cursor`；`rdp` 无法读取子会话光标；
- `zoom`：1–8 倍最近邻放大，返回 `zoom` 和 `scaleX/Y`（`scaleX=1/zoom`）；建议配合显式区域，缩放后总像素不超过 1600 万；`rdp` 不支持 `zoom/grid`；
- `grid`：每 10 个屏幕像素画红线，返回 `gridStep`、`gridStepScreen=10`；不要和 `maxWidth/maxHeight` 同用，否则会先缩小再放大。

`windowId` 且无区域时裁剪客户区；窗口部分在屏幕外只截可见部分，完全在屏幕外返回 `window_offscreen`，可先 `desktop_window_focus(ensureVisible=true)`。

`transport`：

| 值 | 行为 |
| --- | --- |
| `agent`（默认） | 子会话 GDI 截图，最快 |
| `rdp` | Windows.Graphics.Capture 捕获 RDP 控件窗口并裁剪 |
| `auto` | 先代理；仅 `scale=native` 时失败或纯黑才回退 RDP |

`scale`（仅 `rdp`）：`viewport`（默认）截当前可见画面，不改变窗口；`native` 临时调整控件到分身分辨率，返回 1:1 画面，成功后不主动回滚尺寸。

`rdp` 只截控件区域，不含宿主桌面其他窗口；遮挡/最小化/隐藏时 `viewport` 复用常驻 WGC 会话，不改变窗口状态；`native` 可能临时无激活显示并恢复可见性。受 `WDA_EXCLUDEFROMCAPTURE`/DRM 保护的表面仍可能黑屏。Windows Server 2016 请用 `agent`。

### 鼠标

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_mouse_move` | 移动指针 | `x`、`y`；可选 `windowId`、`activate`、`durationMs`（0–2000，默认 0 瞬移） |
| `desktop_mouse_click` | 移动并点击 | `x`、`y`；可选 `button`、`clicks`、`holdMs`、`delivery`、`windowId`、`activate` |
| `desktop_mouse_drag` | 按住拖拽 | `fromX`、`fromY`、`toX`、`toY`；可选 `button`、`durationMs`、`steps`、`holdMs`、`windowId`、`activate` |
| `desktop_mouse_scroll` | 在指定位置滚动 | `x`、`y`、`delta`；可选 `horizontal`、`windowId`、`activate` |
| `desktop_mouse_button` | 只按下/释放按钮 | `action`：`down`/`up`；可选 `button` |

按钮为 `left`/`right`/`middle`；点击 1–3 次，拖拽时长 0–10000ms。`durationMs>0` 的 move 按约 15ms 插值，会阻塞代理并触发路径 hover；默认 0 瞬移。跨调用拖拽用 `mouse_button` 先 down、再 move、最后 up。

带 `windowId` 时 `x/y` 按客户区坐标解释且必须落在客户区内；最小化会先恢复，`activate=true`（默认）先切前台；返回换算后的 `screenX/Y` 和 `windowId`。不带 `windowId` 时是绝对屏幕坐标。

### 键盘

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_keyboard_type` | 向焦点窗口或 UIA 元素输入文本 | `text`；可选 `mode`、`elementId`、`delivery`、`windowId`、`activate` |
| `desktop_keyboard_key` | 按下、松开或按住一个键 | `key`；可选 `action`、`repeat`、`holdMs`、`windowId`、`activate` |
| `desktop_keyboard_hotkey` | 发送组合键 | `keys`；可选 `holdMs`、`windowId`、`activate` |

`keyboard_key` 的 `action` 为 `press`（默认）/`down`/`up`，`repeat` 1–100。热键最后一项是主键，不能是修饰键，例如 `["ctrl","shift","esc"]`、`["alt","f4"]`。`keyboard_type` 单次最多 100,000 字符。

`keyboard_type` 的 `mode`：

| 值 | 行为 |
| --- | --- |
| `auto`（默认） | 有 `elementId` 时先试 UIA `ValuePattern`，不支持再回退 Unicode SendInput；只读/失效错误不回退 |
| `uia` | 必须给 `elementId`，用 `ValuePattern` |
| `clipboard` | 写子会话剪贴板后 Ctrl+V，适合中文/IME/Electron；尽量恢复原文本 |
| `unicode` | 逐字符 Unicode SendInput |

带 `windowId` 时先恢复并默认激活窗口；`mode=uia` 直接写元素，不需要前台焦点。act 的 `type` 可直接给 `elementId`；顶层 `windowId` + `focusFirst=true` 只激活窗口，不会把最大化窗口退回普通尺寸。

### 后台输入

`delivery=background` 不抢焦点：

- 点击：`desktop_uia_invoke(action=click)` 或 `desktop_mouse_click(windowId,...)`；
- 文本：`desktop_keyboard_type(elementId,...)` 或 `desktop_act type elementId`；
- 优先 UIA `ValuePattern`；没有时回退 `PostMessage`，只可靠支持 ASCII；
- 非 ASCII 且无 ValuePattern 返回 `background_not_supported`；
- 键/热键不支持后台；
- 后台点击通常只能 `dispatched`，后台文本可回读为 `verified`/`unverified`；
- 最小化窗口仍会尝试，结果带 `warning`；文本通常可写入，点击可能无效；
- act 使用 `delivery=background` 时 `focusFirst` 默认关闭。

| 场景 | 后台 click | 后台 type | 建议 |
| --- | --- | --- | --- |
| Win32 标准控件（记事本等） | 可用 | 可用（含最小化） | 优先 UIA |
| Chromium/Electron 页面 | 不可靠 | PostMessage 通常无效 | `foreground` 或 CDP |
| 最小化窗口 | 可能无效，带 `warning` | 通常可写入，带 `warning` | 先 `desktop_window_focus` |
| 中文/Unicode 且无 ValuePattern | — | `background_not_supported` | 前台或 UIA |
| 管理员窗口 | UIPI 可能拒绝 | 同左 | `elevated=true` 或前台 |

鼠标/键盘只走子会话 `SessionAgent`，不支持 RDP 传输；`SessionAgent` 默认管理员权限，可操作同用户管理员窗口；代理降级为普通权限后，管理员窗口会被 UIPI 拦截。

### UI Automation

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_uia_find` | 按名称、AutomationId、类名或控件类型查找；`index` 选同名项 | 至少一个条件；可选 `windowId`、`index`、`maxResults` |
| `desktop_uia_get` | 读取属性、边界、支持的模式；可同时读文本 | `elementId`；可选 `includeText`、`maxLength` |
| `desktop_uia_invoke` | 执行 Invoke/Select/Toggle/Expand/Collapse/Focus/Click | `elementId`；可选 `action`、`delivery` |
| `desktop_uia_set_value` | 通过 ValuePattern 写入文本 | `elementId`、`text` |

`windowId` 省略时用前台窗口。`uia_find` 和 `observe` 返回的 `elementId` 缓存 5 分钟；代理重启或窗口关闭后需重新读取。管理员代理可操作同用户管理员窗口；降级代理会被 UIPI 拦截并返回 `access_denied`。

### 终端

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_terminal_exec` | 在分身会话执行命令，返回合并输出和退出码；`async=true` 后台执行 | `command`；可选 `workingDirectory`、`timeoutMs`、`elevated`、`async` |
| `desktop_terminal_stop` | 取消后台终端操作 | `operationId`；可选 `waitMs`（默认 2000） |

命令通过临时计划任务在目标会话启动；`elevated=true` 使用最高可用令牌，默认需要授权窗口确认（除非开启「自动允许MCP提权」）。输出按 OEM 代码页解码，单次最多 200,000 字符；超时结束整棵进程树。`timedOut=true` 表示超时，`exitCode=-1` 表示没有有效退出码。

```text
desktop_terminal_exec {"command":"ping -n 60 127.0.0.1","async":true}
→ {"operationId":"op-...","state":"running"}
desktop_status {"operationId":"op-..."} → running/completed/failed/cancelled + output
desktop_terminal_stop {"operationId":"op-...","waitMs":2000}
```

- 同时最多 10 个后台终端操作；
- 完成后保留 10 分钟，最多 32 个；
- `terminal_stop` 只取消 `async=true` 的操作，并请求结束进程树；返回 `cleanup=requested`/`pending`；
- 同步 `terminal_exec` 没有 operationId，不能从另一个请求停止；
- 应用退出时无法保证子会话命令已清理，重要任务请用较短 `timeoutMs` 并主动 `terminal_stop`。

### 浏览器调试

DesktopTwin 只启动、列出和关闭浏览器，不中转 CDP；客户端拿调试地址自行连接。

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_browser_launch` | 在分身会话启动 Edge/Chrome，等待调试端口并返回地址；`restart=true` 按 `browserId` 重启 | 可选 `browser`（`auto`/`edge`/`chrome`）、`executablePath`、`headless`（默认 `false`）、`url`、`urls`、`windowSize`、`profileDir`、`port`（默认 `0`）、`extraArguments`、`browserId`、`restart` |
| `desktop_browser_list` | 列出实例、状态、PID、端口、profile 和调试地址 | 无 |
| `desktop_browser_close` | 关闭浏览器；`force=false` 先正常关窗再结束进程树 | `browserId`；可选 `force`、`deleteProfile` |

返回示例：

```json
{
  "browserId": "br-99d5d996c504",
  "state": "running",
  "pid": 9740,
  "port": 58367,
  "httpBase": "http://127.0.0.1:58367",
  "versionUrl": "http://127.0.0.1:58367/json/version",
  "listUrl": "http://127.0.0.1:58367/json/list",
  "webSocketDebuggerUrl": "ws://127.0.0.1:58367/devtools/browser/...",
  "profileDir": "C:\\Users\\<用户>\\AppData\\Local\\DesktopTwin\\browser-profiles\\default-edge"
}
```

```text
desktop_browser_launch {"browser":"edge","url":"https://example.com"}
desktop_browser_list {}
desktop_browser_close {"browserId":"br-99d5d996c504","force":true}
```

- 启动参数：`--remote-debugging-port=0 --user-data-dir=<profile> --remote-allow-origins=* --no-first-run --no-default-browser-check`；`headless=false` 显示窗口；
- 等待 `DevToolsActivePort` 并校验 `/json/version`，最多 120 秒；超时返回 `browser_start_failed` 并结束进程树；
- `port=0` 自动分配；固定端口被占用返回 `browser_port_in_use`；
- 默认 profile 为 `browser-profiles\default-<browser>`，可保留登录态；被运行中实例占用时回退到 `browser-profiles\<browserId>`；显式 `profileDir` 冲突返回 `browser_profile_in_use`；
- 最多 8 个运行实例，记录存 `%AppData%\DesktopTwin\browsers.json`；退出进程标记 `exited`；
- `close` 在 `force=false` 时先关主窗口，3 秒后结束进程树；`deleteProfile=true` 在退出后删除目录；返回 `portReleased`、`profileDeleted`；
- `extraArguments` 不做白名单，与直接执行 `msedge.exe` 等价；`--user-data-dir`/`--remote-debugging-port` 建议只通过 `profileDir`/`port` 设置；
- **调试端口无认证**：本机任何进程都能控制该浏览器；用完及时 `desktop_browser_close`，不要转发到局域网；
- 返回的 `127.0.0.1` 要求客户端同机且能访问环回；网关转发的 MCP 客户端无法直接连接，需自行转发。HTTP 客户端应绕过系统代理。

### 窗口与进程

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_window_list` | 列出顶层窗口，返回 `bounds`、`clientBounds`、`ownerWindowId` | 可选 `includeHidden`、`includeUntitled` |
| `desktop_window_focus` | 聚焦窗口；最小化时还原，不把最大化窗口退回普通尺寸；`ensureVisible` 移回屏幕外窗口 | `windowId`；可选 `ensureVisible` |
| `desktop_window_close` | 发送 `WM_CLOSE` | `windowId` |
| `desktop_process_list` | 列出分身会话进程 | 可选 `includePath` |
| `desktop_process_launch` | 启动可执行程序，可等待窗口 | `target`；可选 `arguments`、`workingDirectory`、`elevated`、`waitForWindow`、`stabilityMs`、`waitTimeoutMs` |
| `desktop_process_kill` | 结束分身会话进程 | `processId`；可选 `elevated` |

`desktop_window_close` 不会强制结束保存确认。`process_launch` 的 `waitForWindow` 支持 `titleContains`/`className`/`processId`；`stabilityMs>0` 时要求同一窗口几何持续该毫秒数，默认 0 匹配即返回。结果带 `window`、`waitElapsedMs`、`windowStable`；超时 `window_not_found` 但保留启动结果。窗口/进程操作都校验当前子会话，拒绝跨会话目标和后台代理自身。

`elevated=false`（默认）走 `SessionAgent`，代理管理员时使用 linked limited token 结束普通进程，没有则用代理令牌；失败不回退主进程。`elevated=true` 由主进程执行：启动用临时计划任务以最高令牌运行，结束用主进程管理员令牌，默认需要授权。提权启动 10 秒内无法确认 PID 时返回 `processId=null` 和 `warning`，可用 `desktop_process_list` 查找。没有普通权限令牌时 `elevated=false` 实际仍以管理员执行，返回 `elevated=true` 和 `warning`。

### 剪贴板

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_clipboard_read` | 读取子会话 Unicode 文本 | 无 |
| `desktop_clipboard_write` | 替换子会话 Unicode 文本 | `text` |

只支持文本，不支持图片、文件列表等格式；写入最多 1,000,000 字符；读写固定在 STA 控制线程按顺序执行。

## 工作方式

```text
MCP 客户端
  │ POST http://127.0.0.1:<端口>/mcp/<随机令牌>
  ▼
DesktopTwin 主进程（环回、Host/Origin、路径令牌、可选 Bearer）
  ├─ 会话工具 / RDP 截图 / 管理员终端：主进程直接执行
  ▼
当前用户管理员专属命名管道（长度前缀 + JSON）
  ▼
RDP 子会话中的 SessionAgent（默认管理员）
  │ SendInput / UIA / Clipboard / Process API
  ▼
分身桌面
```

`SessionAgent` 只在子会话格式的会话中启动，在普通主会话会自行退出。管理员代理启动失败时改用普通权限并托盘通知；管理员管道只允许同用户高完整性客户端，降级代理保留当前用户 ACL。会话工具、`transport=rdp` 截图、`terminal_exec` 和 `elevated=true` 进程操作由主进程直接执行，因此代理未就绪时也能管理会话或执行终端。

## 安全模型

- **默认关闭**，必须由用户在 DesktopTwin 菜单显式启用。
- **仅 IPv4 环回**：监听 `127.0.0.1`，不监听 `0.0.0.0`、IPv6 或局域网。
- **随机路径令牌**：256 位随机令牌；不知道 URL 不能进入处理流程。
- **令牌独立存储**：`%LocalAppData%\DesktopTwin\Secrets\mcp-token.json`；目录/文件 ACL 为 `Administrators`/`SYSTEM` 完全控制、当前用户只读，不继承父目录权限；普通客户端可读令牌但不能改令牌或提权开关。
- **提权授权**：`terminal_exec`/`process_launch` 的 `elevated=true` 和 `process_kill` 的主进程管理员路径默认弹授权；可勾选“不再询问”或开启「自动允许MCP提权」。内置 Administrator 或关闭 UAC 时跳过授权并记录日志。
- **工具注解**：`tools/list` 返回 `readOnlyHint`、`destructiveHint`、`idempotentHint`、`openWorldHint`；客户端可据此确认。
- **精确 Bearer 校验**：带错认证头会被拒绝；不带认证头时仍依赖随机 URL 路径，便于只配 URL 的客户端。
- **Host / Origin 校验**：拒绝非环回主机名和外部网页来源，降低 DNS rebinding/跨站调用。
- **命名管道认证**：管理员代理管道 ACL 只给 `Administrators`/`SYSTEM`，要求同用户高完整性；每次连接还校验同会话，并用 32 字节随机挑战做 HMAC-SHA256；管道名含随机部分。
- **资源限制**：HTTP 请求体和主进程到分身的控制请求各最多 8 MiB，管道响应 64 MiB；HTTP 请求头 32 KiB；请求执行、认证前并发和管道读取有独立上限。
- **不暴露令牌**：状态栏只显示地址和端口，复制配置才写剪贴板。
- **浏览器调试端口无认证**：本机任何进程可控制；这些工具不限制参数，因为分身内本就能直接启动 `msedge.exe`。用完关闭浏览器。

这些措施保护 MCP 端点，但**不是安全沙盒**：MCP 和分身仍使用同一 Windows 账户、配置文件和文件权限；拿到令牌的受信客户端本来就能在分身里启动程序并访问同一用户文件。只把令牌交给可信客户端。

## 隔离边界

- **键鼠隔离**：注入只发生在子会话 `SessionAgent`，不调用主会话输入 API；MCP 启动时尝试进入观看模式。控制模式下 RDP ActiveX 可能把远程指针联动到本机光标，需要完全隔离时保持观看模式。
- **窗口/进程隔离**：列表、启动、聚焦、关闭和结束以子会话为上下文；进程额外按 `SessionId` 校验。
- **RDP 画面**：`agent` 在子会话截图；`rdp` 捕获 RDP 控件窗口并裁剪，不含宿主桌面其他窗口；`viewport` 不改变窗口状态，`native` 可能临时调整尺寸并恢复可见性。
- **剪贴板**：目标为子会话剪贴板。启用 MCP 时尽力关闭 RDP 剪贴板重定向并回读确认；失败只记日志，主/子剪贴板同步可能保留。需要严格隔离时，启用 MCP 后重新连接一次。
- **可操作范围**：锁屏、安全桌面、UAC 安全提示和受保护窗口可能拒绝输入或截图，这是 Windows 机制。

## 排查

| 现象 | 处理 |
| --- | --- |
| 「MCP 控制未启用」 | 勾选 **启用 MCP 桌面控制** |
| 「MCP 服务未运行」 | 查看日志和端口冲突；重新勾选以重新监听 |
| 「等待分身桌面连接」 | 先连接分身；子会话必须存在且已登录 |
| 「正在启动分身代理」 | 等待几秒；仍不消失时重连分身或查看代理安装日志 |
| `agent_unavailable` | 子会话或控制管道未就绪；确认状态为「MCP 已就绪」 |
| `agent_version_mismatch` | 代理旧版本；重连会话或部署代理，确保 `agentApiVersion` ≥ `requiredAgentApiVersion` |
| `window_offscreen` | 先 `desktop_window_focus(ensureVisible=true)` |
| `invalid_coordinates` | 坐标超出虚拟屏幕；用 `desktop_status`/`observe` 获取边界 |
| 截图或输入失败 | 确认未锁屏、不是 UAC 安全桌面，目标未被更高完整性阻止 |
| 代理截图黑屏/空白 | 用 `transport:"rdp"`；需要原始像素加 `scale:"native"` |
| `nativeApplied=false` | 窗口无法调整到分身分辨率；结果仍是当前视口 |
| 遮挡/最小化时不想窗口到前台 | 用 `transport:"rdp", scale:"viewport"` |
| 结束管理员进程 `access_denied` | `elevated=false` 只走代理；改用 `elevated=true` |
| UIA/键鼠 `access_denied` | 目标完整性高于代理；查看托盘是否降级，必要时以管理员启动代理 |
| 提权启动 `processId=null` | 10 秒内未确认 PID；用 `desktop_process_list` 查找 |
| `elevated=false` 返回 `elevated=true` | 没有 linked limited token；结果 `warning` 会说明 |
| 无法读取 `mcp-token.json` | 确认当前用户有读取权限且 ACL 未被改写 |
| 提权一直弹窗 | 开启「自动允许MCP提权」或勾选“不再询问” |
| 终端 `timedOut=true` | 超过 `timeoutMs`，进程树已结束；提高超时或缩短命令 |
| 浏览器 `browser_not_found` | 用 `executablePath` 指定 Edge/Chrome |
| 浏览器 `browser_start_failed` | 120 秒内未等到端口；查看 `profileDir`，首次启动可能较慢 |
| 客户端连不上调试地址 | 必须同机、能访问环回并绕过系统代理；网关转发的客户端不能直连 |
| 客户端连不上 MCP | 确认支持 `type:"http"`、代理未拦截 `127.0.0.1`、令牌未截断 |
| 修改启用状态后工具失效 | 等待代理重启并恢复「MCP 已就绪」 |
| 控制模式下主桌面指针被联动 | RDP 控件行为；需要隔离时保持观看模式 |

## 开发测试

改动 `SessionAgent` 后，运行中的分身仍使用 `C:\ProgramData\DesktopTwin\Agent\DesktopTwin.Agent.exe` 的旧副本：

```powershell
# 以管理员身份运行；停止代理并覆盖 ProgramData 副本
.\scripts\deploy-agent.ps1 -StopApp -StartApp
```

然后 `desktop_session_logoff` → `desktop_session_start`，让新代理带控制管道启动。

真机冒烟（需要 DesktopTwin 运行且 MCP 已启用）：

```powershell
.\scripts\mcp-smoke.ps1
```

脚本检查工具体系、启动记事本、调用 `observe`/`act`、验证中文输入和截图；默认注销本次会话，`-KeepSession` 保留，`-SkipUiFlow` 跳过 UI。

CLI 调试：

```powershell
.\scripts\desktopctl.ps1 -List
.\scripts\desktopctl.ps1 -Tool desktop_observe -Arguments '{"format":"jpeg","maxWidth":1024}'
.\scripts\desktopctl.ps1 -Tool desktop_screenshot -Arguments '{"windowId":123,"format":"jpeg"}' -SaveImages C:\temp\shots
```

相关实现：`McpLoopbackServer.cs`、`McpProtocolHandler*.cs`、`McpToolCatalog.cs`、`McpHostController.cs`、`McpTokenStore.cs`、`ChildSessionTerminalRunner.cs`、`RdpWgcCapture.cs`、`SessionAgent*.cs`。
