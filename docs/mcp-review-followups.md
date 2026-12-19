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
- 建议：`type` 前重新校验前台窗口并拒绝，或让 agent 侧按 `windowId` 定向输入；至少在 `effect` 中标为 `unverifiable`。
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
- 影响：只影响未升级的旧代理；当前要求 `ApiVersion >= 2`。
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
- **#18 录制内联定位的元素**（`Procedure.cs:1033`）：`invoke` 只传选择器时，执行时解析出的元素没有写入录制，回放缺少 `elementId`。（2026-12-18 已修复：录制完成时复用执行阶段解析出的真实元素锚点，不再持久化临时 `elementId`，覆盖 click/type/invoke/set_value。）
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
## 第五轮复核（2026-12-14，commit 5e671a7）

云端 `@coderabbitai full review` 共 36 Major、40 Minor、1 Nitpick。本轮修复与 effect/delivery 直接相关的快速项，其余按既有延后项处理。

### 已修复

- act 中途 delivery/evidence 无效时保留已完成步骤（`ActValidationFailure`）。
- 按步骤实际目标（frameId/step windowId）逐步骤检查模态对话框。
- 后台元素点击复用窗口类拒绝矩阵，返回 `background_unavailable`。
- UIA 缓存命中 RuntimeId 时刷新包装对象，避免返回已销毁控件。
- 回放优先读取 `structuredContent`，结构化错误保留 `code: message`。
- 未知工具统计归入固定 `invalid_tool` 项。

### 延后

- `type` + `mode=auto/clipboard` 的键盘回退焦点检查（#26，需要代理回报实际路径）。
- 键盘重复总时长与取消（#10/#7）。
- 进程树清理输出读取期限（#12/#5）。
- 浏览器 PID 身份校验、profile 预留/所有权、列表写回代次、端点身份、启动清理（安全类/较大改动）。
- RDP 视口缩放比例（#2）。
- 启动时管道参数覆盖安装记录（#5）。
- 停止 MCP 时取消后台终端操作（#39）。
- smoke 脚本会话归属（#41）。
- 测试顺序断言（Nitpick）。
## 第六轮收尾（2026-12-15）

### 已修复

- 按键验证只在同一窗口同一元素上比较文本值；焦点切换返回 `unverifiable`。
- `desktop_procedure_delete` 默认按加载规则校验文件内容，损坏/改名文件需 `force=true`。
- 浏览器状态读取失败不再标记已加载，保存改写 `browsers.json.recovery`，不覆盖原文件。
- `desktop_procedure_record_stop` 支持 `discard=true`；保存失败返回 `procedure_save_failed` 和 `canDiscard=true`。
- 浏览器状态保存/读取失败通过 `statePersisted` 和 `warnings` 告知调用方。
- 浏览器 `restart=true` 先校验 `browser`/`executablePath`/profile/端口，再关闭旧实例；显式切换浏览器不复用旧可执行文件。
- 工具调用指标在最终响应生成后记录，启动等待失败计入失败/超时。
- `observe` 的 `query` 长度按 Unicode 码点计算。
- 坐标步骤前检查帧 TTL，帧带虚拟屏幕几何时由代理一并复核；后台帧点击先换算为客户区坐标。

### 延后

- 安全类：浏览器默认 `--remote-allow-origins=*`，对所有 Web 来源开放 CDP。
- `CancelAllTerminalOperations` 无调用点，已删除；停止 MCP 时取消后台终端操作（#39）已在第七轮重新接入修复。
## 第七轮稳定性收尾（2026-12-16）

### 已修复

- `KillProcessTree` 的 `taskkill` 输出改为异步并发读取 + 有界等待，超时不再永久阻塞代理控制线程。
- `keyboard_key` 的 `press` 组合总时长限制为 20 秒，避免长时间占住控制线程。
- UIA `GetRuntimeId` 移出全局缓存锁；UIA 超时后进入 15 秒熔断，挂起任务结束后自动恢复。
- MCP 服务停止时取消运行中的异步终端操作（#39）。
- 终端完成记录清理不再被运行中的队首阻挡（#85）。
- 浏览器启动取消/超时统一清理进程，返回 `pid`/`cleanupSucceeded`；清理失败时保留 `starting` 记录供 `browser_close` 回收。
- `SessionAgentService` 区分已安装参数与启动前读取；安装失败回滚后看门狗不再用未落地管道覆盖安装记录。

### 仍延后（已在第八轮完成）

- 代理控制通道改为并发连接 + 独立 STA InputWorker + 请求级 deadline/cancel（见第八轮）。
- 控制线程独立心跳与宿主自动重启代理（见第八轮）。
- 安全类延后项保持不变。

## 第八轮结构性稳定性改造（2026-12-16）

### 已落地

- 代理控制管道支持最多 16 个并发连接，每个连接独立鉴权/读帧/处理；只读查询不再被输入请求阻塞。
- 新增 STA InputWorker（容量 16 的有界队列）：键鼠、键盘、剪贴板、窗口聚焦/关闭串行执行；队列满返回 `input_busy`。
- 请求协议增加 `deadlineMs`；输入/进程/UIA 操作有截止时间；宿主取消时 best-effort 发送 `desktop_cancel_request`，代理通过 active request 表取消对应操作。
- 输入循环检查取消/截止时间，取消时停止后续按键并在 `finally` 释放按键/鼠标按钮。
- 代理每 2 秒写 `session-agent-control-heartbeat.txt`；请求或输入任务持续超过 45 秒时停止刷新。
- 宿主 `SessionAgentService` 同时检查进程心跳与控制心跳（60 秒窗口）；进程心跳正常但控制心跳过期时标记重启，`EnsureSessionAgentRunning` 重启代理。
- 浏览器恢复文件固定为 `browsers.json.recovery`，加载成功后清理旧 recovery 文件，避免长期累计。

### 仍延后

- 安全类延后项（密码脱敏、CDP origins、浏览器 PID/profile 所有权、焦点 TOCTOU 等）保持不变。

## 第九轮复核（2026-12-16，PR #22 commit cf9e7c4）

云端 `@coderabbitai full review` 新增 20 条内联评论（19 Major、1 Minor）。合并前修复 7 条，其余 13 条按既有规则延后。

### 已修复

- 控制心跳只在监听管道成功创建后刷新；`CreatePipe` 持续失败时不发布心跳（控制管道 `IsControlHealthy` 同时检查监听状态）。
- 启动代理只解析一次控制管道，普通权限回退与启动后握手复用同一个值；握手成功后记为当前运行实例管道，不覆盖已安装配置，在线检查优先读取该运行实例管道。
- 输入队列等待者按请求 deadline/取消返回；排队项复制取消令牌和截止时间，等待者离开后标记放弃，由 STA 输入线程跳过，避免访问已释放的请求上下文。
- 控制客户端为写请求和读响应设置与 `deadlineMs` 一致的请求期限，超时后尽力发送 `desktop_cancel_request`。
- 键鼠按住、拖动、热键和后台多击共用可取消等待；取消时释放已按下的键/按钮，不再投递后续输入。
- `desktop_procedure_record_stop` 将录制开始时的 `overwrite` 传到存储层；不允许覆盖时以不覆盖方式提交，冲突返回 `procedure_exists` 并保留旧文件。
- 流程回放窗口锚点记录了标题但没有标题命中时直接返回 `procedure_resolve_failed`，不再回退到唯一的同类窗口。
- `observe` 在基准或当前结果投影时返回当前显示树、不生成 diff 覆盖查询结果（当前实现已禁止 `query` 与 `diffFromSnapshotId` 同用，此项同时作为防线）。

### 延后（安全 / 较大改造 / 低频）

- 安全类：
  - 无 `elementId` 的前台 `type` 在 `redactPasswords=true` 时仍可能明文保存（与既有密码脱敏延后项合并）。
  - 控制心跳临时文件未复用普通心跳的防重解析点写入路径。
  - `ensureForeground=false` 的键盘投递前未在代理侧复核目标窗口（焦点 TOCTOU，安全类延后）。
  - 截图帧记录的是截图前查询到的客户区，窗口在采样期间移动并复位时帧像素与几何可能错配。
  - 鼠标按下前仅检查命中窗口，未再次比较动作携带的帧几何（输入前几何复核延后项）。
- 较大改造 / 低频竞态：
  - 看门狗可能用旧代理的探测结果给已替换的健康代理设置重启标记；需把恢复请求绑定到被探测实例。
  - 等待步骤回放复用录制时的 HWND/PID，`absent=true` 可能对旧 PID 立即通过；与既有“等待步骤重新绑定”延后项合并。
  - UIA 回退物理点击绕过 STA 输入队列，并发按住修饰键时可能以错误修饰键点击。
  - 浏览器启动已创建进程但 PID 响应丢失时可能遗留无法回收的进程。
  - 关闭 MCP 服务与后台终端任务登记存在竞态，迟到任务可能不在取消快照内。
  - 浏览器 `.recovery` 记录尚未合并进主文件即被删除，服务重启后可能丢失仍运行实例。
  - 浏览器历史裁剪超过 32 条时可能删掉尚未确认退出的 `starting` 记录。
  - 进程树终止在 `taskkill` 失败或查询异常时仍可能报告 `terminated=true`，未确认整棵树退出。

## 第十轮复核（2026-12-18，PR #22 commit 60970e2）

CodeRabbit 增量复核（review `6410125674`）新增 10 条内联评论（3 Major、7 Minor）。合并前修复 3 条 Major，其余 7 条 Minor 延后。

### 已修复

- 参数替换遍历数组快照（`ToList()`），避免替换 `JsonArray` 元素时使枚举器失效；补充数组占位符回放测试。
- `desktop_act` 录制会把单次调用中内联定位实际解析出的元素信息传给 `RecordActAsync`，由 `BuildElementAnchorFromInfo` 生成持久元素锚点；覆盖 click/type/invoke/set_value，不保存临时 `elementId`，并继续遵守 `redactPasswords`；补充内联 click+type（含密码脱敏）录制与 dry-run 测试。
- 控制代理连接容量拆分为普通请求名额与取消预留名额；普通请求仍最多 16 个，满载时超出部分返回 `input_busy`，`desktop_cancel_request` 可在预留连接中完成认证并登记取消。

### 延后（Minor）

- `Act.cs`：仅单侧元素状态可用（`available=true`、`comparable=false`）时，`unverifiable` 会被提升为 `suspected_noop`；影响效果诊断文案，合并后修。
- `SessionAgentControlClient.cs`：超时提示写为“已请求取消”，未区分取消帧是否实际送达；合并后改文案/返回值。
- `McpProtocolHandler.Procedure.cs` 文档：`procedure_exists` 的说明暗示可在停止时改名称/覆盖选项，与实际参数不符；合并后修文档。
- `docs/mcp.md`：纯文本/RDP 截图开关的手动改配置与菜单热切换生效方式未区分；合并后修文档。
- `McpToolCatalog.cs`：等待工具说明未区分只有进程条件支持 `absent=true`；合并后修工具描述。
- `McpProtocolHandler.Dispatch.cs`：`waitTimedOut=true` 在首次查询歧义/查询失败时也会置位；影响诊断字段，合并后改为显式结束原因。
- `McpProtocolHandler.Dispatch.cs`：`desktop_process_launch` 等待窗口超时的指标只计入 failure，未计入 timeout；仅影响诊断统计，合并后修。

## 第十一轮复核（2026-12-19，fork PR #1 commit af60e11）

`howeandrea536/DesktopTwin#1` 由 howeandrea536 评论触发 full review，CodeRabbit 完成于 2026-12-19 02:10 UTC，共新增 52 条内联评论（20 Major、32 Minor）。本轮修复 5 条新增/回归问题，其余 47 条按既有规则延后或属于安全类。

### 已修复

- 启动后的窗口等待只接受本次启动 PID 的窗口；唯一同名但不属于启动进程的旧窗口不再被当作启动结果，继续等待并最终返回 `window_not_found`；补充回归测试。
- `desktop_browser_launch(restart=true)` 在关闭旧实例前验证 `profileDir` 目标及父路径不是已有文件，避免关闭旧浏览器后才因 `Directory.CreateDirectory` 失败；补充回归测试。
- 取消请求改走独立监听的 `<pipe>.cancel` 管道，沿用原会话/权限校验与 HMAC 握手；普通控制管道仍限制 16 个并发普通请求，慢认证/请求帧不再占住取消容量。
- 取消客户端仅在请求开始写入后才发送取消通知；请求尚未发送时不再额外等待无意义的取消连接。
- 取消通知返回是否已发送，超时错误文案区分“已发送取消通知”和“未能发送取消通知”，不再把发送当代理已停止或未发送却宣称已请求取消。

### 延后（旧已知项 / 安全类 / 较大改造）

- 安全类：焦点与键盘目标投递竞态、UIA RuntimeId 复用到新控件、后台文本取消未贯穿 UIA 任务、浏览器 PID 身份校验、profile 所有权与删除授权、CDP 发现重定向/端点归属、流程密码脱敏等继续按安全类延后。
- 既有较大改造：RDP 视口缩放与帧屏幕几何、UIA 投影父节点结构、`_replaying` 单实例标志、终端操作关闭准入竞态、浏览器恢复文件合并/裁剪/列表回写、流程保存冻结与背景点击录制目标等保持延后。
- 新增 Minor：大小写别名覆盖流程、空 UIA 树 query 元数据、`mouse_button` 录制 `actionName`、空白 `operationId`、嵌套整数范围校验、点击后焦点元素无法描述时的证据确认、菜单与手动配置生效方式文档等，记录为合并后处理。

## 第十二轮复核（2026-12-19，fork PR #1 commit 104c0bd）

第二轮 full review（review `6421227551` / `6421234828`）完成于 2026-12-19 03:18 UTC，新增 46 条评论（Major 与 Minor 混合，覆盖此前延后项及上一轮修改的边界）。本轮修复 3 条与最近修改直接相关的回归/正确性问题，其余继续按既有规则延后。

### 已修复

- 控制心跳不再因为普通连接池暂时满载而在循环顶部清除 `_listenerReady`；只有监听管道创建/等待失败才停止心跳，处理器满载但请求仍完成时保持在线。
- 取消管道先于原请求登记到达时，代理记录有界（64 条）、30 秒过期的早期取消标记；原请求登记时在同一 `_requestLock` 内原子消费并立即取消，避免取消被丢弃后继续执行。
- 启动结果未返回 PID 且 `waitForWindow` 未显式提供 `processId` 时，不再接受已有同名窗口；立即返回 `window_target_unverified` 并保留启动详情，补充回归测试。

### 继续延后

- 其余 43 条包括：浏览器身份/代次/profile 所有权/恢复与删除安全类，键盘目标与 UIA 身份安全类，RDP 视口缩放/帧几何，`desktop_act` 录制目标与冻结竞态，UIA 投影父结构，以及文档和诊断类 Minor；均已由既有延后清单或本轮记录覆盖，不在合并前扩展修复。
