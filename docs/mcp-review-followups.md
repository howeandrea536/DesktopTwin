# MCP 复核延后项

本文件记录 CodeRabbit 本地复核中**判定延后**的问题，避免遗忘。已修复项不在这里；判定不成立的提问也不会记录。

## 判定规则

- **安全类**：涉及输入目标、提权、隔离边界的问题，即使难触发也延后，单独列出。
- **难触发且后果小**：需要并发/竞态、损坏文件或旧版本代理才会出现，且失败后可以自愈或只影响提示信息。
- 复核范围：`github/main...HEAD`（PR #22）。

## 安全类

### 1. act 的焦点 TOCTOU

- 位置：`src/DesktopTwin/Services/McpProtocolHandler.Act.cs`（`focusFirst` 之后、`type` 步骤下发之前）
- 问题：聚焦校验和文本下发之间没有原子性。若这期间前台窗口被切到 B，`type` 又没有绑定 `windowId`，文本可能进入 B。
- 触发条件：另一个程序或用户在毫秒级窗口内抢走焦点。
- 影响：文本进入非目标窗口，可能触发误操作。
- 建议：`type` 前重新校验前台窗口并拒绝，或让 agent 侧按 `windowId` 定向输入；至少在 `effect` 中标为 `unverified`。
- 状态：延后（安全类）。

### 2. 后台文本回退到顶层窗口

- 位置：`src/SessionAgent/SessionAgentUia.cs`（`WriteTextBackground` 的 `GetElementHandle` 回退）
- 问题：元素既没有 `ValuePattern`、也没有自己的 HWND 时，代码把 `WM_CHAR` 投递到顶层窗口，可能写入当前焦点控件或完全没有效果，但仍返回 `ok=true`。
- 触发条件：无 HWND 的无窗口控件（部分 WPF/Electron/自绘控件）使用 `delivery=background`。
- 影响：文本写错控件或丢失，且调用方以为成功。
- 建议：无 ValuePattern 且元素没有自身 HWND 时返回 `background_not_supported`；或先确认焦点元素就是目标元素，再投递。
- 状态：延后（安全类）。

## 难触发且后果小

### 3. browser_list 回写竞态

- 位置：`src/DesktopTwin/Services/McpProtocolHandler.Browser.cs`（`BrowserListAsync` 的 `changed` 回写）
- 问题：list 先取快照、逐个探测端口，最后按 `browserId` 无条件写回。若探测期间同一 `browserId` 被 `restart`，旧快照会覆盖新实例的端口/调试地址。
- 影响：`desktop_browser_list` 和 `browsers.json` 短暂显示旧地址，下次 list 会自愈。
- 建议：写回时校验实例代次（`startedAt`/`pid`），不一致就跳过。
- 状态：延后（难触发、可自愈）。

### 4. `_replaying` 是单实例标志

- 位置：`src/DesktopTwin/Services/McpProtocolHandler.Procedure.cs`
- 问题：回放用 `bool _replaying` 标记，整个过程期间抑制录制。若两个请求并发（一个回放、一个普通工具调用），普通调用不会被录制；两个回放重叠时，先结束的会提前清除标志。
- 影响：录制丢失步骤或回放标记错乱；MCP 客户端通常串行调用，概率低。
- 建议：改成计数器，或用 `SemaphoreSlim` 串行化回放。
- 状态：延后（难触发、后果小）。

### 5. `clientBounds` 回退到外框

- 位置：`src/DesktopTwin/Services/McpProtocolHandler.cs`（`TryGetWindowClientBounds` 的 `clientBounds ?? bounds`）
- 问题：旧代理不返回 `clientBounds` 时会退回窗口外框，按客户区裁剪的截图会把标题栏和边框算进去。
- 影响：只影响未升级的旧代理；当前要求 `ApiVersion >= 5`。
- 建议：把 `clientBounds` 作为必需字段，或按代理版本拒绝。
- 状态：延后（旧版本场景）。

### 6. 旧代理返回 `unknown_operation`

- 位置：`src/DesktopTwin/Services/McpProtocolHandler.Dispatch.cs`（代理调用入口）
- 问题：旧代理没有 `apiVersion` 时不认新工具名，直接返回 `unknown_operation`，而不是 `agent_version_mismatch`。
- 影响：错误码不够明确；重连后代理会被替换，自动恢复。
- 建议：调用前检查 `agentCompatible`，不兼容时直接返回 `agent_version_mismatch`。
- 状态：延后（错误码体验）。

### 7. 测试缺口：帧几何在窗口移动后的失效

- 位置：`tests/DesktopTwin.Tests/McpTests.cs`（`desktop_observe` 帧测试）
- 问题：现有测试在截图之后才改变窗口几何，没有覆盖“`window_list` 与 `screenshot` 之间窗口已经移动”的情况。
- 影响：仅测试覆盖不足，产品逻辑已有帧校验。
- 建议：补充一个在两次调用之间修改几何的测试。
- 状态：延后（测试缺口）。

### 8. 测试缺口：`process_launch` 相对路径

- 位置：`tests/DesktopTwin.Tests/McpTests.cs`（wait 相关测试）
- 问题：测试用 `notepad.exe` 相对名，mock 直接成功，没有验证真实路径校验。
- 影响：仅测试覆盖不足。
- 建议：改用绝对路径，或补一个相对路径被拒绝的用例。
- 状态：延后（测试缺口）。

## 复查方式

```powershell
coderabbit review --committed --base github/main --fresh --agent
```

## PR 评论区复核（CodeRabbit 云端，2026-12-10）

云端复核针对 `5966beb`，共 33 条 Major、3 条 Minor。以下为其中仍未处理、判定延后的项；`uia_tree` 深度、wait 多候选、act 中途错误等已在 `4ad4f5d` 修复，不再重复。

### 安全 / 隐私

- **#16 密码输入未脱敏**（`McpProtocolHandler.Procedure.cs:1071`）：`redactPasswords=true` 时，`type` 不传 `elementId`、直接向已聚焦密码框输入，录制仍保存明文。需要按输入前的实际焦点元素判断 `isPassword`；无法判断时应提示并跳过或保守替换。

### 较大改动（暂缓）

- **#1 快照投影不一致**（`Observe.cs:496`）：`RememberSnapshot` 保存未折叠树，客户端收到的是折叠/查询后的树；`diffOnly` 可能出现空差异但计数不同。
- **#2 RDP 视口缩放未计入坐标映射**（`McpHostController.cs:428`）：智能缩放时图像按视口尺寸生成，未指定 `maxWidth/maxHeight` 时帧假定 `imageToScreen=1`，点击会偏移。
- **#4 录制归属在动作完成后才读取**（`Dispatch.cs:24`）：录制 A 时并发停止并启动 B，动作会记到 B。
- **#6 RDP 窗口截图缺少裁剪原点/窗口几何**（`McpProtocolHandler.cs:546`）：显式窗口+区域的 RDP 路径没有把 `windowSpace` 传给帧；部分场景已被 `4ad4f5d` 的 `left/top` 修复，裁剪或缩放时仍需补几何。
- **#9/#30 坐标点击缺少输入前几何复核**（`Frame.cs:474`、`Act.cs:502`）：帧只在批量开始时校验，`wait` 或录制步骤期间窗口移动后，点击仍发到旧坐标。
- **#10 按键累计时长无上限**（`SessionAgentControlServer.cs:1731`）：`repeat=100` + `holdMs=5000` 可占住控制线程约 504 秒。
- **#12 8 秒期限未覆盖进程输出读取**（`SessionAgentControlServer.cs:2452`）：先读 stdout/stderr 再计时，输出流不关闭会一直等待。
- **#18 录制内联定位的元素**（`Procedure.cs:1033`）：`invoke` 只传选择器时，执行时解析出的元素没有写入录制，回放缺少 `elementId`。
- **#20 回放抑制使用全局标志**（`Procedure.cs:57`）：并发请求会互相抑制录制（与“难触发”第 4 项同一问题）。
- **#26 键盘步骤分类未考虑 `mode`**（`Act.cs:366`）：`type` + `mode=unicode` 走 SendInput，但不按键盘步骤做目标窗口保护。
- **#33 浏览器启动超时未确认进程清理**（`Browser.cs:338`）：只返回端口错误，不保留 PID，客户端无法区分“已退出”和“可能仍在运行”。

### 难触发且后果小

- **#4 录制归属竞态**、**#5 实时管道值覆盖安装参数**（`SessionAgentService.cs:2076`）、**#35 测试只断言存在不断言顺序**（`McpTests.cs:824`）。
- 本地第二轮新增：**RuntimeId 读取可能长时间持有 UIA 锁**（`SessionAgentUia.cs:1435`）、**session 0 下精确终止测试退化为只验证拒绝**（`ProcessNativeMethodsTests.cs:45`）。

### 已在第三轮修复

以下小修复已实施：`ensureVisible` 校验 `SetWindowPos`、`zoom` 只在放大前检查像素上限、`wait` 的 `process_list` 失败不再当成进程已退出、证据比较不再把“读取失败”当成变化、前台 `type` 验证要求观察到变化、`act` 的 `keyAction` 映射为代理 `action`、录制保留 `keyAction`、录制实际生效的 `delivery`、`background` 坐标点击转发 `windowId`、`desktop_session_status` 改为 `desktop_status`、等待/启动窗口的截止时间覆盖代理调用、帧校验无法读取窗口几何时返回可重试错误、快照保存实际观察的窗口、保存流程失败时保留录制、回放识别 JSON-RPC 错误、焦点未知时遵守 `ensureForeground`。

仍未修复：`#7` 直接截图帧缺少屏幕几何（需要额外的屏幕信息调用）、`#16` 密码脱敏、`#26` 键盘分类，以及上面“较大改动”全部项。

## 第三轮复核（2026-12-11，commit a2d0dc4）

云端复核由外部评论 `@coderabbitai full review` 触发。共 91 条：安全/隐私 11、值得修（快速）49、较大改动 9、难触发且后果小 18、已修复/不成立 4。

### 安全 / 隐私（延后）

- #6 [Major] 终止前复核同一个进程实例。
- #8 [Major] 未激活指定窗口时，先确认它已经在前台。
- #16 [Major] 不要把顶层窗口的消息入队报告为目标元素写入成功。
- #18 [Major] 用客户区坐标校验带帧的后台点击。
- #19 [Major] 在派发坐标动作前重新校验帧几何。
- #20 [Major] 校验后台步骤实际使用的窗口是否与帧匹配。
- #28 [Major] 禁止旧实例删除已分配给新实例的 profile。
- #38 [Major] 关闭或重启前验证进程身份，不能只比对 PID。
- #40 [Major] 说明密码脱敏不覆盖未指定元素的输入。
- #71 [Minor] 未完成窗口裁剪时，不要返回可点击的窗口帧。
- #79 [Minor] 禁止 CDP 探测跟随重定向。

### 值得修（快速项，建议下一批）

- #2 [Major] 把 JSON-RPC 错误视为失败，禁止继续等待和录制。
- #3 [Major] 在启动前校验 `waitForWindow` 的子字段。
- #4 [Major] 未达到稳定时长的窗口不能使等待成功。
- #10 [Major] 屏幕几何读取失败时，不要放行已记录屏幕几何的帧。
- #12 [Major] 不要把焦点元素读取失败当成点击已验证。
- #13 [Major] 前台输入缺少基线时，不能确认文本已变化。
- #22 [Major] 替换数组占位符时不要枚举正在修改的数组。
- #26 [Major] 在创建录制前无条件校验名称。
- #29 [Major] 将有效的 WebSocket 地址作为 CDP 就绪条件。
- #31 [Major] 不要用普通成功响应掩盖浏览器状态保存失败。
- #33 [Major] 先校验替代配置，再关闭现有浏览器。
- #36 [Major] 为浏览器启动失败后的清理设置独立期限。
- #39 [Major] 停止 MCP 服务时，向后台终端操作发出取消请求。
- #41 [Major] 将测试窗口绑定到本次启动的进程。
- #42 [Minor] 让组合错误保留统一的结构化错误字段。
- #43 [Minor] 对自动回退应用相同的 RDP 能力检查。
- #44 [Minor] 将完整窗口坐标空间传给直接 RDP 截图响应。
- #46 [Minor] 在结构化结果中返回启动后等待失败的错误码。
- #47 [Minor] 按最终启动结果记录调用指标。
- #48 [Minor] 按最终图像报告网格间距。
- #49 [Minor] 粘贴注入失败后也尝试恢复原剪贴板。
- #50 [Minor] 平滑移动前先校验终点。
- #51 [Minor] 仅在确认退出后返回 `terminated=true`。
- #52 [Minor] 隐藏的超大窗口最大化成功后仍返回 `failed`。
- #53 [Minor] 不要将会写回状态的 `desktop_browser_list` 标为只读。
- #55 [Minor] 将支持重启现有实例的 `desktop_browser_launch` 标为可能具有破坏性。
- #56 [Minor] 处理启动补同步返回 `false` 的情况。
- #58 [Minor] 验证图像数据后再登记帧。
- #59 [Minor] 在屏幕变化错误中返回旧屏幕矩形。
- #60 [Minor] 不要把连续两次读取失败算作稳定。
- #61 [Minor] 用 `settleMs` 限制等待中的代理读取。
- #62 [Minor] 不要将 `SetFocus` 报告为后台投递。
- #63 [Minor] 将 CRLF 投递为一个换行。
- #64 [Minor] 不要把截断文本用于 `valueEquals` 的精确比较。
- #66 [Minor] 让视觉证据的 `rect` 描述实际采样区域。
- #68 [Minor] 在动作失败响应中保留标准错误字段。
- #69 [Minor] 检查步骤整数范围后再转换为 `int`。
- #70 [Minor] 按 Unicode 码点检查 `query` 长度。
- #72 [Minor] 独立窗口截图必须能查到无标题窗口。
- #73 [Minor] 不要用不可比较的元素状态提升动作结果。
- #75 [Minor] 只列出能按名称读取的流程。
- #76 [Minor] 保留独立 focus 步骤录制的 ensureVisible。
- #77 [Minor] 不要把所有解析错误都报告为可延后。
- #78 [Minor] 不要将 PID 已退出当作端口已释放。
- #80 [Minor] 先处理已退出的实例，再要求代理连接。
- #81 [Minor] 在启动浏览器前将 profile 路径转换为绝对路径。
- #83 [Minor] 显式切换浏览器时，不要沿用旧浏览器的可执行文件。
- #84 [Minor] 正确转义带尾部反斜杠的 Windows 参数。
- #87 [Minor] 检查 JSON-RPC 顶层 `error`，不要静默返回成功。

### 较大改动（延后）

- #5 [Major] 让结束进程树的期限覆盖输出读取。
- #7 [Major] 限制整次按键操作的时长，而不是只限制单次按住。
- #9 [Major] 用实际捕获的远端区域计算 RDP 帧比例。
- #11 [Major] 独立截图也需要记录捕获时的屏幕几何。
- #21 [Major] 观察范围不同时返回完整 UIA 树，不要报告删除。
- #23 [Major] 为等待步骤保存并重新解析窗口绑定。
- #25 [Major] 录制实际解析出的目标窗口，而不是回退到前台窗口。
- #32 [Major] 在取消端口发现时清理已经启动的浏览器。
- #67 [Minor] 让追加截图走支持所选参数的截图路径。

### 难触发且后果小（延后）

- #1 [Major] 在转发修改过语义的操作前检查代理 API 版本。
- #24 [Major] 保存期间必须阻止录制对象继续变化。
- #27 [Major] 对所有新增运行实例统一预留名额。
- #30 [Major] 在操作 profile 文件前预留 profile。
- #34 [Trivial] 断言点击发生在输入之前。
- #35 [Trivial] 分别报告成功终止测试和 session 0 拒绝测试。
- #37 [Major] 在丢弃启动状态前确认进程已退出。
- #45 [Minor] 不要将未知工具名保留为独立统计项。
- #54 [Minor] 不要将顺序采集的结果描述为一致快照。
- #57 [Minor] 控制管道变化时，旧代理仍会使用已关闭的管道。
- #74 [Minor] 从同一统计快照生成最近调用和累计数据。
- #82 [Minor] 只向被探测的同一代实例写回列表结果。
- #85 [Minor] 清理已完成记录时不要被运行中的队首阻挡。
- #86 [Minor] `desktop_terminal_stop` 的响应可能混合不同时刻的状态。
- #88 [Minor] 不要将 ASCII 冒烟检查描述为中文验证。
- #89 [Minor] 最后一次检查必须确认代理可用。
- #90 [Minor] 检查清理工具返回的错误。
- #91 [Minor] 在抛出窗口等待错误前保存清理 PID。

### 已修复 / 不成立

- #14 [Major] 不要把进程列表中的缺项当成退出确认。
- #15 [Major] 默认折叠必须处理代理树中的深度跳级。
- #17 [Major] 在后续步骤参数无效时保留已执行步骤。
- #65 [Minor] 不要在检查文本条件前丢弃后续候选。
### 第四轮已修复

#2 #3 #4 #10 #13 #20 #26 #29 #36 #42 #44 #46 #49 #50 #52 #53 #55 #56 #58 #68 #72 #75 #81 #87

#76 已在现有实现中满足（RecordFocusAsync 会保存 ensureVisible）。
