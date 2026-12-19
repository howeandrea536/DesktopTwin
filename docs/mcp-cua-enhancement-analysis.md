# DesktopTwin MCP 与外部 CUA 项目对比及演进分析

- 日期：2026-12-09
- 基线：DesktopTwin MCP **44 个工具**（`docs/mcp.md`）
- 合并：原 `mcp-redesign-checklist.md` 的设计原则、路线图与验收内容
- 范围：能力对比、可借鉴功能、外部项目 MCP 进展、后续优先级
- 说明：安全（只读、白名单、审计）按既定计划留到后续单独设计，本文只在“边界”一节说明现状，不展开方案

> 本文取代 2026-12-05 的 32 工具版本。旧版中“抢鼠标/抢焦点”的担忧已按 DesktopTwin 的实际架构修正，见第 5 章。

---

## 0. 结论

1. DesktopTwin 的定位是**隔离桌面 + 控制平面 + 轻量 fallback**，不是重写整个 CUA 生态。外部项目负责“怎么看得更清、点得更准”，DesktopTwin 负责“在子会话里跑、能看、能停、能恢复”。
2. 工具面已经从“单步工具堆叠”演进为 `observe → act → wait → status → stop` 闭环，并具备中文文本回退、后台输入、异步终端、操作录制、浏览器生命周期。
3. 外部项目真正领先、且值得借鉴的是：**动作证据与不确定语义、观察降噪、帧/快照版本绑定、窗口生命周期处理、procedure 版本化、诊断自愈**。
4. MCP 方面，真正活跃的是**官方 DSH 的 `cua-mcp`**（CUA as MCP server）；其余项目多数是 DSH 插件或直接走 CDP，没有 MCP 化。
5. DesktopTwin 默认自动进入观看模式，输入在子会话的 `SessionAgent` 内完成，**不会抢宿主鼠标/键盘**；“抢焦点”只对外部插件直接操作 RDP 控件窗口或手动切控制模式时才有意义。

---

## 1. 当前基线

### 1.1 工具面（44）

| 分组 | 数量 | 工具 |
| --- | --- | --- |
| 高层闭环 | 5 | `observe`、`act`、`wait_until`、`status`、`doctor` |
| 截图 | 1 | `screenshot` |
| 会话 | 7 | `session_start`、`session_disconnect`、`session_reconnect`、`session_logoff`、`session_set_muted`、`session_set_resolution`、`session_set_input_mode` |
| 窗口/进程 | 6 | `window_list`、`window_focus`、`window_close`、`process_list`、`process_launch`、`process_kill` |
| 鼠标 | 5 | `mouse_move`、`mouse_click`、`mouse_button`、`mouse_drag`、`mouse_scroll` |
| 键盘 | 3 | `keyboard_key`、`keyboard_hotkey`、`keyboard_type` |
| UIA | 4 | `uia_find`、`uia_get`（可含文本）、`uia_invoke`、`uia_set_value` |
| 剪贴板 | 2 | `clipboard_read`、`clipboard_write` |
| 终端 | 2 | `terminal_exec`（`async=true` 走后台操作）、`terminal_stop` |
| 操作录制 | 6 | `procedure_record_start`、`record_stop`、`list`、`get`、`delete`、`run` |
| 浏览器 | 3 | `browser_launch`、`browser_list`、`browser_close` |

### 1.2 已经具备的关键行为

- **观看模式**：MCP 启用后默认自动进入观看模式；键鼠和文本注入在子会话 `SessionAgent` 内执行，不要求 RDP 窗口在前台，也不向宿主桌面发送输入。
- **一次观察拿够上下文**：`desktop_observe` 同时返回会话、前台窗口、焦点元素、窗口列表、UIA 树、截图和坐标映射，返回 `snapshotId`；支持 `diffFromSnapshotId` 增量。
- **多步动作 + 读回**：`desktop_act` 支持 move/click/type/key/hotkey/scroll/drag/mouse_button/invoke/set_value/focus/wait，每步返回 `effect`：`confirmed`/`partial`/`unverifiable`/`suspected_noop`/`refused`，以及 `route`/`verification`；支持 `verify=auto|strict|none`、`settleMs`、`focusFirst`、`ensureForeground`、`screenshotAfter`。
- **动作证据**：`evidence=auto|full|none`；click/invoke 读回目标控件前后状态（value/toggle/selected/expand/range/enabled/focus），必要时截取局部区域比较哈希和像素变化；状态或画面变化时提升为 `confirmed`，都不变化时返回 `suspected_noop` 和原因。
- **同名控件选择**：`desktop_uia_find` 与 act 的 click/invoke/set_value/type 支持 `index`，命中多个时返回 `resolvedElement`/候选表，越界报 `element_index_out_of_range`。
- **观察投影**：`desktop_observe` 支持 `query` 只返回匹配分支和祖先、`collapse` 折叠同角色兄弟、`includeImage=auto` 控制截图。
- **帧绑定**：截图和 observe 返回 `frameId`；act 接受 `frameId`，窗口移动/缩放、分辨率变化或帧过期时返回 `frame_stale`/`frame_expired`，帧外坐标返回 `coordinate_outside_frame`。
- **窗口生命周期**：`process_launch` 可选 `stabilityMs`（默认 0，匹配即返回）；act 的 click/invoke 返回同进程/owner 链的 `newWindowCandidates`；`window_list` 带 `ownerWindowId`。
- **诊断画像**：doctor 输出 `metrics.tools`/`totals`（调用次数、失败、超时、平均/最慢耗时）。
- **缩放网格**：`desktop_screenshot`/`observe` 的 `zoom`（1–8 倍最近邻）和 `grid`（每 10 屏幕像素）返回坐标映射。
- **等待替代 sleep**：`desktop_wait_until` 可等窗口、UIA 元素（含 value 校验）、进程出现/退出，避免客户端自己轮询。
- **长操作可查可停**：终端 `async=true` 返回 `operationId`，`desktop_status` 查询、`desktop_terminal_stop` 取消，并发 10、完成保留 10 分钟。
- **操作录制/回放**：录制 launch/wait/focus/act 步骤，保存窗口锚点和 UIA 元素锚点，回放重新解析；支持参数、`dryRun`、`speed`、`stopOnUnverified`、文本脱敏选项。
- **后台输入**：`delivery=background` 优先 UIA/PostMessage，键和热键不支持后台；价值是减少对目标程序前台状态的打断，而不是“保护宿主”。
- **截图参数**：PNG/JPEG、quality、maxWidth/maxHeight、includeCursor、`transport`、`scale`；观察和 act 共用。
- **浏览器生命周期**：在子会话里启动 Edge/Chrome，独立 profile、`port=0`、返回 CDP 地址；`list`/`close` 管理实例，不做 CDP 中转。
- **诊断**：`desktop_doctor` 返回版本、代理、日志目录、最近截图/UIA 耗时和最近 20 次工具调用。

### 1.3 仍然偏弱的地方

- 动作证据只采样目标控件附近/局部区域，复杂动效或结果发生在远处时仍可能 `unknown`；没有整窗 diff。
- procedure 仍缺版本回退、`check/extract/allowEmpty/outward/onAlarm`。
- act/procedure 还没有长操作 `operationId`；诊断还缺熔断和截图清理。
- 没有录制/回看；缩放网格已作为截图参数完成。
- 浏览器只做生命周期；如果未来做 CDP，元素引用规范尚未定义。

---

## 2. 外部项目快照（2026-12-09）

| 项目 | 定位 | 工具面 | 最近更新 | 是否 MCP |
| --- | --- | --- | --- | --- |
| `deepseek-ai/deepseek-harness`（官方 DSH） | Agent 宿主 + 官方 CUA + MCP 子系统 | `cua-mcp` 三工具；`computer-use` 对象 API | 2026-12-05 `0.2.3-alpha.4`，持续提交 | **是**，`@deepseek-ai/dsh-cua-mcp` |
| `Mrkennyhungry/dsh-cua` | Windows CUA 插件（UIA/OCR/浏览器/视觉） | 6 个统一工具 `doraemon_*` | 2026-11-27 `0.5.16` | 否（DSH 插件） |
| `huanghuangdaquan-beep/dsh-computer-use-pro` | MiniMax `cua-driver` 的 DSH 封装 | 13 个 `cu_*` + 59 个原生工具 | 2026-11-09（单次提交） | **是**（MCP stdio 驱动） |
| `chenkezhen480/dsh-world` | 主动世界/陪伴 + 浏览器 + 桌面 | 固定一组 `page_*`、`procedure_*`、`desktop` | 2026-12-04 `0.8.8` | 否（CDP + PowerShell） |
| `asdsa121/dsh-cua` | 轻量 Win32 CUA 插件 | 11 个 `cua_*` | 2026-11-28 `0.1.9` | 否 |
| `fishcg/cua-computer-use` | 把 `cua-driver` MCP 桥进 DSH | 驱动原生工具 | 2026-10-16 | **是**（MCP 桥） |
| `anywhere-labs/dsh-desktop`、`dataelement/dsh-desktop` | DSH 桌面客户端 | 非 CUA | — | 否 |

### 2.1 官方 DSH

- `cua-mcp`（2026-11-09 引入）是独立 `cua-mcp` profile 的 MCP stdio server，只暴露 `cua_get_api_reference`、`cua_run_code`、`cua_reset`；一个连接一个 Agent，程序保留 app/window 对象，截图按程序观察到的版本返回。
- 近期 MCP 相关：11-30 修“reset 指令只放在工具结果里”；11-26 修 `cua-mcp` 测试不稳定；12-01 Windows x64 CUA helper 随 Desktop/npm 发布；12-05 发布 `0.2.3-alpha.4`。`computer-use-cua-driver-mcp` 另把 Cua Driver 自己的 MCP 工具接进 DSH，驱动安装和权限仍归 Cua Driver。
- 已知限制：elicitation 走 2025 MCP 请求模型，2026-07-28 revision 会报错；无人值守需要 `DSH_CUA_CONSENT=allow`；held input 需要显式清理；结果文本不设上限；Claude Code 会截断超长工具描述。

### 2.2 `Mrkennyhungry/dsh-cua`

- 6 个统一工具：`doraemon_open/observe/act/wait/status/stop`；DOM/UIA 优先、图片按需、OCR/YOLO 懒加载。
- 0.5.x 的重点不是“加工具”，而是**动作证据**：局部视觉变化、帧/观测 ID/SHA256、hover/scroll/drag/invoke 统一读回、未知归因；0.5.15 增加无标题窗口、`new_window_candidates`、替换窗口跟随；0.5.14 增加窗口激活/置顶/高亮、浏览器 CSS 查询、语义静默等待、点击前后裁剪。
- 0.4.18 已有 durable SQLite operation identity、write-ahead dispatch、`uncertain_step`、取消和状态跟随；0.4.16 已有窗口/标签/帧身份、HWND 复用检测、陈旧坐标拒绝。
- 没有 MCP 服务；它是 DSH 插件，包名 `dsh-doraemon`。

### 2.3 `dsh-computer-use-pro`

- 把 MiniMax `cua-driver` 的原生 MCP stdio server 接进 DSH：13 个 `cu_*` + 59 个原生工具；常驻驱动子进程、懒启动、空闲回收、超时杀进程重来。
- 工程化细节多：`observeProfile=fast/balanced/thorough` 的 settle 档位、`targetCacheMs`、截图生命周期、只读重试/动作不重试、连续 5 次失败熔断 30 秒、驱动版本回退、多实例 primary/standby、按键浮窗、`cu_doctor` 调用画像、配置归一化。
- 仓库自 2026-11-09 后未更新，但 README 记录到 0.3.6。

### 2.4 `dsh-world`

- 浏览器：独立 Edge profile、CDP、固定一组 `page_*` 原语（open/read/click/type/press/scroll/wait/shot/eval），元素编号同标签页唯一、元素消失后旧编号报错、点击被遮挡时拒绝、输入替换原内容。
- 桌面：窗口截图 + `PostMessage` 后台输入 + 托盘/开始菜单启动 + DPI 感知 + 点击红圈/拖拽路线/`swipe`/`hold`；支持 `desktop record` 按间隔截帧、`desktop review` 取 12 帧拼图、录完尽力自动暂停。
- 操作目录：按分类保存 `procedure`，步骤用锚点而非坐标，支持 `wait/check/extract/script`、`allowEmpty`、`outward`、版本回退（最近 2 版）、`onAlarm` 闹钟前预跑、`messages` 归档映射。
- 0.8.8：桌面工具只露出当前可用模式；急停同时停止操作/录像/待确认权限；浏览器调试重连；procedure 模式或参数变化不再盲回退旧版。

### 2.5 `asdsa121/dsh-cua`

- 11 个 `cua_*`，Win32 + `koffi` + `jpeg-js`；扫描码按键、`holdMs`、`steps` 拖拽、`cua_zoom` 2–8 倍网格、HUD。
- 0.1.8 修 125% DPI 坐标偏移；0.1.9 悬浮条默认开；README 明确“网页坐标点击不可靠，走 CDP”，并提到 Chrome 136+ 需要非默认 `user-data-dir`。

### 2.6 `fishcg/cua-computer-use`

- 把 `cua-driver` 的 MCP server 桥进 DSH：解析可执行文件、按需安装驱动、引导 macOS 权限、把绝对路径交给 `dsh-mcp-client`；自 10-16 未更新。

### 2.7 DSH Desktop 分支

- `anywhere-labs/dsh-desktop`、`dataelement/dsh-desktop` 是桌面客户端，不是 CUA 插件。它们适合“整个 DSH 跑在分身里”的场景，不直接提供桌面操作能力。

---

## 3. 能力矩阵

| 能力 | DesktopTwin 现状 | 外部最佳 | 差距判断 |
| --- | --- | --- | --- |
| 观察 | observe 一次给会话/窗口/UIA/截图/焦点，支持 diff/query/折叠/图片开关 | 官方 CUA 快照 + `showDiff` + 上限；`cu_state` 投影 | 缺稳定后自动降级图片的策略 |
| 动作 | act 多步 + effect + settle + 前台校验 + 证据 + 同名 index | 6 工具统一 act + 三级升级 + 复核 | 缺弹窗/新窗口候选、整窗 diff |
| 验证 | 文本/焦点/前台窗口 + 元素状态 + 局部像素 | 元素状态 + 整树指纹 + 局部像素 + 新窗口 | 缺整树指纹和新窗口候选 |
| 等待 | wait 窗口/元素/进程 | `wait_for_idle`、语义静默等待 | 缺“稳定/静默”条件 |
| 长操作 | 终端 async + operationId + stop | durable op + partial/uncertain + 状态跟随 | 缺 act/procedure 的长操作化 |
| 录制回放 | 锚点 + 参数 + dryRun + stopOnUnverified | 版本回退 + check/extract/allowEmpty/onAlarm | 缺版本化与数据提取 |
| 截图 | PNG/JPEG、quality、尺寸、光标、scale、frameId、zoom/grid | 录制/回看 | 缺动态画面 |
| 浏览器 | 只做 launch/list/close | 元素引用 + 陈旧引用报错 + 遮挡拒绝 | 取决于是否做 CDP |
| 诊断 | doctor 版本/耗时/最近 20 次调用 | 调用画像、熔断、版本回退、截图清理 | 缺聚合统计与自愈 |
| 提示/急停 | 状态栏、日志 | HUD、窗口柔光、双击 Esc 急停 | 缺“可见操作/随停” |
| 程序化执行 | act 多步 | `cua_run_code` / `procedure_run` | 视客户端能力决定 |

---

## 4. 值得借鉴的功能

### 4.1 动作证据与“不确定”语义（优先级最高）

- 来源：`Mrkennyhungry` 0.5.5–0.5.16、`dsh-computer-use-pro`、官方 CUA。
- 做法：动作前后裁剪控件附近/外围区域，记录帧 ID、观测 ID、哈希和采样范围；同时比元素数、整树指纹（role/label/value/selected）和目标控件自身；区分“控件变化”“外围变化”“整图动画”；点击后返回新窗口候选。
- 现状：2026-12-09 已实现 `evidence=auto/full/none`、元素状态前后对比、局部截图哈希/像素比例和 `unknown`；仍缺整窗 diff 和新窗口候选。
- 下一步：补充同进程新窗口候选和整窗 diff；批量动作遇到新窗口/对话框时中断并报告。

### 4.2 观察降噪与投影

- 来源：`dsh-computer-use-pro`（14.3KB → 4.9KB，query 后 1.6KB）、官方 CUA、`Mrkennyhungry`。
- 做法：默认只给“可点元素 + 输入框 + 祖先链”，同层同角色超阈值折叠；`query` 只返回匹配分支；稳定布局返回轻量观察，图片只在首次或需要时附带。
- 现状：2026-12-09 已实现 `query`、同角色折叠和 `includeImage=auto`；稳定布局的自动降级仍可继续优化。
- 下一步：按布局稳定性自动减少重复图片；把“稳定后只给文本”作为可配置策略。

### 4.3 帧/快照版本绑定与相对坐标

- 来源：官方 CUA（`capture_id`、frame、`relative` 千分比）、`Mrkennyhungry` 0.4.16/0.5.5（frame 元数据、`coordinate_origin`、`clickable:false`）、`dsh-world`（窗口截图像素）。
- 做法：截图带帧 ID，坐标绑定到某一帧；窗口移动、滚动、导航后旧坐标显式失效；返回坐标空间、原点、DPI、缩放；支持相对坐标。
- 现状：2026-12-09 已实现截图/observe 的 `frameId`、窗口几何校验、帧外坐标拒绝和 `clickable` 标记；相对坐标仍未做。
- 下一步：补充相对坐标（千分比）和滚动后的帧失效检测。

### 4.4 窗口生命周期与恢复

- 来源：`Mrkennyhungry` 0.5.15、`dsh-computer-use-pro`、`dsh-world`。
- 做法：启动后轮询 2 秒、连续两次有效才认窗口；最小化窗口先恢复，否则像素点击会落到占位符且静默无效；弹窗/菜单是独立窗口，复核要把新窗口算进来；无标题窗口默认可见；按 owner 链跟随替换窗口；UWP 按 AUMID 重拉；托盘/开始菜单启动。
- 现状：`process_launch` 有 `waitForWindow` 和 `stabilityMs`，`window_focus` 会在最小化时还原；弹窗候选、owner 链和 `newWindowCandidates` 已实现；UWP 按 AUMID 重拉未做。
- 建议：补 UWP 按 AUMID 重拉和托盘/开始菜单启动路径。

### 4.5 UIA 懒发布与 settle

- 来源：`dsh-computer-use-pro`（`observeProfile` 三档）、`Mrkennyhungry`（懒发布连续重读）。
- 做法：一次读取不能当结论，按 0/150/220/380/600ms 连续采样；快速档给简单界面，平衡/彻底档给复杂界面；文本输入类控件不做过度复核。
- 现状：act 有 `settleMs`，wait 可轮询；但没有档位和“输入类控件不做无意义复核”的规则。
- 建议：给 wait/act 增加 `profile` 或 `samples`，并把“无可比对状态”的控件标记为“已发送但不可判定”，而不是失败。

### 4.6 操作录制/回放增强

- 来源：`dsh-world`、`Mrkennyhungry` 0.4.18。
- 做法：锚点而非坐标；步骤支持 `open/click/type/press/wait/check/extract/script`；`check` 短超时、`wait` 长超时；`allowEmpty` 声明可空；`outward` 标记外发；版本回退最近 2 版；`onAlarm` 闹钟前预跑；`summary/messages` 模板。
- 现状：我们已有窗口/元素锚点、参数、dryRun、speed、stopOnUnverified，但只有 launch/wait/focus/act，缺少数据提取和版本化。
- 建议：先加 `check/extract/allowEmpty/outward` 和“失败回退上一版”；`onAlarm` 需要调度能力，放后面。

### 4.7 浏览器元素引用（如果做 CDP）

- 来源：`dsh-world` 的 `page_*`、`Mrkennyhungry` 的浏览器部分。
- 做法：元素编号同标签页唯一，元素消失后旧编号报错；点击被遮挡时拒绝；输入替换原内容；读页面分页；等待文字出现；eval 超时和截断；独立 profile。
- 现状：我们只做 launch/list/close，CDP 由客户端实现。
- 建议：即使不中转，也把“元素引用、陈旧引用、遮挡拒绝”写进文档，作为客户端实现 CDP 的推荐约定；未来若要加 CDP，按这套语义设计。

### 4.8 诊断、自愈与调用画像

- 来源：`dsh-computer-use-pro`、`Mrkennyhungry`、`dsh-world`。
- 做法：doctor 输出驱动路径/版本/握手/工具数/屏幕/窗口数；累计调用次数、失败、超时、平均/最慢耗时；只读重试、动作不重试；连续失败熔断；驱动版本回退；截图文件数和占用；截图清理策略；操作 journal；原子写。
- 现状：doctor 已有版本、最近截图/UIA 耗时、最近 20 次调用；缺聚合统计和熔断。
- 建议：doctor 增加 `metrics.calls/failures/timeouts/avgMs/maxMs` 和截图目录占用；失败熔断先做成可选配置；procedure/act 增加操作 journal。

### 4.9 动态画面录制与回看

- 来源：`dsh-world`。
- 做法：按间隔截帧（上限 600 秒/600 帧），长录制立即返回、可中途停；review 均匀取 12 帧拼图带秒数；录完尽力自动暂停；帧存临时目录，下次录制/关闭时清理。
- 现状：只有静态截图。
- 建议：P2 增加 `desktop_record` / `desktop_review`，复用现有截图与临时目录；先做窗口级，不做全屏。

### 4.10 缩放网格与输入细节

- 来源：`asdsa121/dsh-cua`（zoom 2–8 倍、10 像素网格）、`dsh-world`（swipe 路径、拖拽路线）、`Mrkennyhungry`（原生文本替换走键盘）、`dsh-computer-use-pro`（扫描码/前台升级）。
- 做法：区域放大 + 网格 + “屏幕坐标 = 原点 + 图中坐标/倍数”；滑动路径 2–20 点；拖拽画路线；按住时长；点击后红圈。
- 现状：2026-12-10 已把 `zoom`（1–8 倍最近邻）和 `grid`（每 10 屏幕像素）做成 `desktop_screenshot`/`observe` 参数，并返回坐标映射；drag 有 steps/holdMs，swipe 路径和路线绘制仍未做。
- 建议：下一步只剩 swipe/路线绘制等输入细节；缩放网格已完成，不再新增 `desktop_zoom` 工具。

### 4.11 可操作性：HUD、急停、信箱

- 来源：`dsh-world`、`asdsa121/dsh-cua`、`dsh-computer-use-pro`。
- 做法：顶部胶囊显示当前动作、窗口柔光边、双击 Esc 或按钮急停；按键浮窗显示组合键；任务栏/通知“信箱”安静 10 秒后汇总，忽略自身和指定程序。
- 现状：没有 HUD/急停；`desktop_terminal_stop` 目前只停异步终端。
- 建议：这些是体验项，不属于安全策略；优先做“急停覆盖 act/procedure/录制”，再做 HUD；信箱只在需要“等外部事件”时考虑。

### 4.12 程序化复合执行

- 来源：官方 `cua_run_code`、`dsh-world` 的 `procedure_run`。
- 做法：一次调用跑完 observe→act→verify，保留 app/window 对象；或 `procedure_run` 不调模型逐步回放。
- 现状：`desktop_act` 已支持多步；`procedure_run` 已支持回放。
- 建议：不急着做通用 `run_code`；先把 act 的证据和等待补强。确有高级客户端需求时，再加受限的 `run_steps`（只允许白名单动作）。

---

## 5. 明确不适用的担忧

### 5.1 抢鼠标/抢焦点

DesktopTwin MCP 的输入路径是：

```text
MCP 客户端 → DesktopTwin 主进程 → SessionAgent（子会话内）
→ SendInput/UIA/PostMessage → 分身桌面
```

因此：

- 默认观看模式下，MCP 不向宿主桌面发送键鼠，不会抢用户鼠标或焦点；
- 输入不依赖 RDP 控件是否在前台，用户在主桌面操作不会打断 Agent；
- `delivery=background` 的意义是**减少对子会话目标程序前台状态的打断**，不是“保护宿主”；
- 只有“外部 CUA 插件直接操作 RDP 控件窗口”或“手动切到控制模式”时，才需要讨论抢焦点、坐标偏移、剪贴板重定向等问题。这些属于外部方案的限制，不是 DesktopTwin 的默认风险。

### 5.2 RDP 控制模式的指针联动

控制模式下 RDP ActiveX 可能把远程指针位置联动到本机光标；这是观看模式存在的原因之一。它只在控制模式出现，不属于默认路径。

### 5.3 剪贴板

剪贴板工具作用于子会话剪贴板。启用 MCP 时程序会尽力关闭 RDP 剪贴板重定向；这是“尽力而为”，不是硬隔离。文本输入回退使用子会话剪贴板，不会覆盖宿主剪贴板。

### 5.4 多显示器/多会话

子会话是单一虚拟屏幕；当前一个 Windows 用户同时只有一个分身。多显示器、多会话不是现阶段的约束。

### 5.5 文件/网络隔离

DesktopTwin 是**桌面输入隔离**，不是文件/网络沙箱。子会话仍使用同一用户、同一文件权限和网络。需要更强隔离时应使用独立用户/目录/网络策略，而不是指望 MCP 工具层。

---

## 6. 路线图

### P0：直接提升成功率

| 项 | 理由 | 验收 | 状态 |
| --- | --- | --- | --- |
| act 每步证据 | 减少“点空/点了没生效”的误判 | 每步返回 `effect` + `evidence`（局部变化区域/目标状态前后值）；未知时明确 `unknown` 并给出原因 | ✅ 2026-12-09 |
| 同名控件 index + 候选表 | 同名控件是常态 | 命中多个时返回带序号的候选；越界明确报错 | ✅ 2026-12-09 |
| observe query/折叠 | 降低 token，提升模型注意力 | 带 query 时只返回匹配分支；同层同角色超过阈值自动折叠；可切 full | ✅ 2026-12-09 |
| 帧/快照绑定 | 旧坐标失效是误点主因 | 截图返回 `frameId`；act 拒绝过期 frame；窗口截图标记 `clickable` | ✅ 2026-12-09 |

### P1：稳定性与可维护性

| 项 | 理由 | 验收 | 状态 |
| --- | --- | --- | --- |
| 窗口生命周期 | 最小化/弹窗/无标题/替换窗口是 Windows 常见坑 | 启动后稳定确认；最小化自动恢复；点击后返回同进程新窗口候选 | ✅ 部分 2026-12-09（newWindowCandidates、ownerWindowId；稳定性改为 `stabilityMs` 默认 0；UWP 恢复未做） |
| procedure 增强 | 已有录制，增强成本低 | 支持 `check/extract/allowEmpty/outward`；失败可回退上一版；空结果算失败 | ❌ 未做（自动回退已回滚；`check/extract/allowEmpty/outward` 均未做） |
| doctor 调用画像 | 排查和熔断的基础 | 输出 calls/failures/timeouts/avg/max；可选失败熔断；截图目录占用 | ⚠️ 部分：tools/totals 已完成；熔断、截图清理待做 |
| act 长操作化 | 复杂任务需要 status/stop | act/procedure 超过阈值返回 `operationId`，`status/stop` 支持 | ❌ 未做 |

### P2：体验与扩展

| 项 | 理由 | 验收 | 状态 |
| --- | --- | --- | --- |
| 缩放网格 | 小目标定位/坐标校准 | 2–8 倍、网格、返回坐标映射 | ✅ 2026-12-10（作为 screenshot/observe 参数） |
| 录制/回看 | 看视频/动画 | 窗口级录帧 + 12 帧拼图 + 中途停止 | ❌ 不做（成本高、依赖长操作） |
| 急停/HUD | 可见、可停 | 双击 Esc 停止 act/procedure/录制；顶部提示当前动作 | ❌ 不做（演示属性） |
| 信箱 | 等外部事件 | 任务栏/通知安静 10 秒后汇总，忽略自身 | ❌ 不做（属于陪伴产品） |
| 受限 `run_steps` | 高级客户端 | 只允许白名单动作，不执行任意代码 | ❌ 不做（act 已有多步） |

### 验收标准（整体）

- “打开记事本 → 输入中文 → 截图确认”≤ 3 次调用完成。
- 点击/按键后能给出“生效/未生效/不确定”，不会把 `unverifiable` 当成成功。
- 同名控件、最小化窗口、弹窗菜单、UIA 空树都有明确结果。
- `desktop_wait_until` 能替代客户端 `sleep`。
- 长操作可 `status`、可 `stop`。
- JPEG q80 的 1280×720 截图 < 150 KB，PNG 仍可用。

---

## 7. 附录

### 7.1 外部项目更新记录

| 日期 | 项目 | 事件 |
| --- | --- | --- |
| 2026-10-16 | `fishcg/cua-computer-use` | 桥接 `cua-driver` MCP 进 DSH；最后一次提交 |
| 2026-11-09 | 官方 DSH | `cua-mcp` 引入；MCP 错误分类 |
| 2026-11-09 | `dsh-computer-use-pro` | 唯一一次提交，MCP 驱动封装 |
| 2026-11-24 | 官方 DSH | SDK `initialize` 等待 MCP server 首次连接（默认 30s） |
| 2026-11-25 | 官方 DSH | MCP manager 支持“一个 server 一行”，可单独 insert/disable |
| 2026-11-27 | `Mrkennyhungry/dsh-cua` | `0.5.16`：动作视觉证据、hover/scroll/drag/invoke 统一读回 |
| 2026-11-28 | `asdsa121/dsh-cua` | `0.1.9`：HUD 默认开 |
| 2026-11-30 | 官方 DSH | `cua-mcp` reset 指令只放在工具结果 |
| 2026-12-01 | 官方 DSH | Windows x64 CUA helper 随 Desktop/npm 发布 |
| 2026-12-04 | `dsh-world` | `0.8.8`：桌面模式收敛、急停、浏览器重连、procedure 不盲回退 |
| 2026-12-05 | 官方 DSH | `0.2.3-alpha.4` |
| 2026-12-09 | DesktopTwin | P0 完成：act 证据/`unknown`、同名 `index`、observe query/折叠、截图 `frameId` 与帧校验 |
| 2026-12-09 | DesktopTwin | P1 部分：`newWindowCandidates`、`ownerWindowId`、doctor 调用画像；launch 稳定性改为 `stabilityMs` 默认 0 |
| 2026-12-10 | DesktopTwin | P2：缩放网格作为 `screenshot`/`observe` 参数完成；录制/回看、HUD、信箱、`run_steps` 明确不做 |
| 2026-12-10 | DesktopTwin | 工具清理：删除 `uia_tree`/`session_status`，`get_text` 并入 `uia_get(includeText)`；act 增加 `move`；工具数 44 |

### 7.2 链接

- 官方 DSH：`https://github.com/deepseek-ai/deepseek-harness`
- `cua-mcp`：`packages/experimental/cua-mcp`
- `Mrkennyhungry/dsh-cua`：`https://github.com/Mrkennyhungry/dsh-cua`
- `dsh-computer-use-pro`：`https://github.com/huanghuangdaquan-beep/dsh-computer-use-pro`
- `dsh-world`：`https://github.com/chenkezhen480/dsh-world`
- `asdsa121/dsh-cua`：`https://github.com/asdsa121/dsh-cua`
- `fishcg/cua-computer-use`：`https://github.com/fishcg/cua-computer-use`

### 7.3 名词

- **CUA**：Computer Use Agent，能看屏幕并操作桌面的 Agent。
- **UIA**：Windows UI Automation，语义化控件树。
- **CDP**：Chrome DevTools Protocol。
- **effect**：动作结果语义，`confirmed/partial/unverifiable/suspected_noop/refused`。
- **帧/快照绑定**：把坐标和某一帧截图绑定，旧帧坐标失效。
- **procedure**：可录制、可回放的操作序列。

---

### 备注

- 原 `mcp-redesign-checklist.md` 的设计原则、路线图和验收标准已并入本文第 6 章；该文件保留为指向本文的入口。
- 本文不包含安全方案（只读、白名单、审计），按计划后续单独设计。
## 8. 外部 CUA 工具补充观察（2026-12-13）

- `ok-oldking/ok-use`：<https://github.com/ok-oldking/ok-use>
- Cua Driver 安装器：<https://cua.ai/driver/install.ps1>

### 8.1 ok-use

定位是 Windows computer use MCP，核心主张是“文本优先、后台操作、支持 UAC 窗口、单次批量”。它和 DesktopTwin 的边界不同（直接控制用户桌面，而我们是 RDP 子会话），但有几处值得借鉴。

| 做法 | 我们现状 | 建议 |
| --- | --- | --- |
| `inspect_window` 方法顾问：先判断窗口类型（Win32/WPF/Chromium/sparse/game/elevated），再告诉 Agent 用 UIA 还是截图 | 已落地：`observe`/`window_list` 返回 `appKind` 和 `backgroundDelivery`，不新增工具；不提供单一 `recommended` 结论，避免与实际投递结果矛盾 |
| 弹窗/对话框作为独立窗口：`find_elements` 同时读取窗口的 popups，模态对话框未处理时拒绝后台动作 | 目前只靠窗口列表；模态对话框容易被忽略，后台消息还可能绕过它 | `observe` 增加 `popups`；检测到模态对话框时拒绝该窗口的后台动作并提示 |
| `controllable` 标记：`list_windows` 直接标出 UIPI 不可控窗口 | 已落地：`window_list`/`observe` 返回 `controllable`（`yes`/`no`/`unknown`），按代理与目标进程的完整性级别判断 | 客户端可在动作前规避 UIPI 不可控窗口 |
| `allow_focus_change` 策略：默认不改焦点；提供方意外抢焦点时恢复原窗口并报告违规 | 有 `ensureForeground`/`focusFirst`，但没有“抢焦点后恢复并报告”的语义 | `act` 记录焦点违规；默认保持不改焦点，只有显式允许才切换 |
| 每类应用的操作指南 | 文档按工具分组，没有按应用类型给路径 | 在工具描述或随附 skill 中给出 Win32/Chromium/game 的推荐路径 |
| 持久浏览器会话 + CLI | 已有 `browser_launch/list/close`、`browsers.json`、端口/profile 管理 | 保持；不引入 Playwright 依赖，也不接管客户端 CDP |
| `batch` + 末尾截图 | 已有 `act` steps + `screenshotAfter` | 已对齐 |

不建议借鉴：内置 Playwright、自动批准所有动作、安装时替换客户端自带的 computer use。DesktopTwin 的目标是子会话隔离，不是接管用户桌面。

### 8.2 Cua Driver 安装器

| 做法 | 价值 | 建议 |
| --- | --- | --- |
| 版本目录 + 目录 junction：`releases/<version>` 不可变，`current` junction 原子重定向，升级/回滚只改 junction | 避免覆盖正在运行的 Agent；升级失败可直接回滚 | `SessionAgent` 部署改为 `Agent\releases\<version>` + `Agent\current` junction，保留最近 N 个版本（P1） |
| 安装锁文件（`FileShare.None`） | 防止并发安装互相覆盖 | 部署/替换 Agent 时加锁；替换仍保留现有的精确身份校验（P2） |
| 安装后 `connect` + `test` 自检 | 安装/升级后立即验证，而不是等第一次工具调用失败 | `deploy-agent.ps1` 增加 `-Verify`：重启后调用 `desktop_status`/`desktop_doctor`，再做一次 UIA 或截图（P2） |
| 自动写入 Claude Code / Codex / Cursor 配置（`connect`） | 减少手工粘贴 | 可选功能：用户明确确认后写入常见客户端配置；默认仍只提供“复制配置”（P2） |
| 登录时 `Interactive` + `RunLevel=Highest` 计划任务 | 保证 GUI 工具在交互会话中运行 | 已有临时计划任务执行终端/提权启动；Agent 自启仍跟随应用，暂不需要常驻任务 |
| 空闲退出、桥按需拉起 | 降低常驻占用 | 不适用：DesktopTwin 的 MCP 生命周期跟随应用和子会话 |
| 更新通道（补丁自动、特性询问）、撤回版本、内置版本号 | 升级可控、可回退 | 本地构建不适用；可借鉴“撤回版本”思路，维护 Agent 兼容性黑名单（P2） |
| 校验和 / Sigstore / Authenticode | 面向公网下载 | 我们是本地构建，不适用 |
| 安装脚本的 PowerShell 5.1 兼容处理（模块路径、编码） | 我们刚遇到无 BOM 脚本被按 ANSI 解析 | 脚本统一 UTF-8 BOM；不依赖 PowerShell 7 模块 |

结论：cua.ai 的可借鉴点主要在**部署与升级工程**，不在 MCP 工具语义。最值得做的是 Agent 的版本目录 + junction 原子升级/回滚，其次是安装锁和部署后自检；自动写客户端配置属于体验优化，需要显式确认。

### 8.3 cua-driver 源码分析

仓库：`trycua/cua` 的 `libs/cua-driver`（Rust）。和安装脚本相比，源码里有更多可直接借鉴的协议和运行时设计。

| 模块/文档 | 做法 | 对我们的启发 |
| --- | --- | --- |
| `platform-windows/src/input/delivery.rs` | 按“窗口类 + 事件类型”维护一张**后台投递静默丢弃矩阵**：Chromium/Electron、WPF、Tk、GTK、VCL 等对 PostMessage 的点击/按键/滚轮会返回成功但实际丢弃。命中时返回结构化 `background_unavailable` / `background_occluded` / `background_uipi_blocked`，而不是假装成功 | 已增加同类检测：命中不支持后台投递的窗口类时返回 `background_unavailable`/`background_occluded`，不再“成功但没生效” |
| 同上 | `delivery_mode` 只有 `background`（默认）和 `foreground`，删除了会静默抢焦点的 `auto` 回退；`foreground` 结束后恢复原前台 | 已删除 `auto`：`delivery` 只有 `background`/`foreground`，默认 `foreground`；显式 `background` 失败时返回明确错误，不回退前台 |
| `docs/action-result-contract.md` | `effect` 细分为 `confirmed/partial/unverifiable/suspected_noop/refused`，并带 `route`、`delivery.mode`、`evidence[]`、`hint`、`next_call`、`escalation`；只有 `confirmed` 才允许成功标记；`verify_state` 独立于动作结果 | 已改为 `confirmed/partial/unverifiable/suspected_noop/refused`，新增 `route`、`verification`、`hint`、`next_call`；`failed` 不再作为 effect |
| 同上 | 窗口目标解析：只给 PID 时，仅当该进程只有一个可用顶层窗口才自动绑定；多个窗口返回 `ambiguous_window_target` 和候选列表 | 我们默认回退到前台窗口，容易操作错窗口；建议多窗口时拒绝并给候选 |
| `platform-windows/src/capture_admission.rs` | `capture_id` 绑定会话、目标窗口、编码尺寸和原生尺寸；派发前重新校验，失败返回 `capture_target_mismatch`/`capture_frame_mismatch`/`capture_coordinate_invalid`/`capture_generation_mismatch`/`capture_not_found` | 我们的 `frameId` 已有窗口/几何校验；建议补充会话/代次绑定和更细的错误码，并在每个事件前复核 |
| `docs/action-support.md` | 按应用/框架记录“后台可投递 / 精确拒绝”矩阵，并要求 fixture 证据（焦点、z-order、光标、输入泄漏） | 我们的兼容性表可以升级为“预期结果 + 错误码”，测试也按这个矩阵跑 |
| `docs/mcp-protocol-and-skills.md` + skill | 随安装提供 agent skill：按应用类型给操作路径、批量建议、验证后行动 | 我们没有随 MCP 提供的 skill；可以补一个简短的 `mcp-usage` skill/prompt |
| `rust/fuzz` | 对 MCP 请求、工具参数、typed input 做 fuzz，覆盖伪造 session、冲突 target、空 hotkey 等 | 我们已有参数校验单测，可以补一组负向/模糊用例 |
| 权限模式（README） | `standard`（默认、无提示）/ `bounded`（只允许 manifest 内的工具和资源）/ `unrestricted`（需要显式绕过）；模式在进程启动时固定 | 后续做只读/白名单时，可以用“模式 + 能力清单”而不是零散开关 |
| `--text-only` | 服务端统一给所有 `include_screenshot` 传 `false`，并把残留图片替换成文字说明；`snapshot_id`/`element_token` 不变 | 我们只有单次 `includeImage`；可以增加服务级 text-only 开关，方便纯文本模型 |
| stdio 代理重连 | 守护进程重启时保持 MCP 连接，下一次调用再重连；**不重放中断的调用**；重启后要求刷新 snapshot/element token | 我们的 HTTP 请求是无状态的，但“不重放中断调用、重启后刷新引用”的语义值得写进文档 |
| Skill 源与发布 | `rust/Skills/cua-driver` 是唯一 skill 源，按平台拆分文档，发布到 ClawHub | 可以做一个随 MCP 提供的 usage skill，减少客户端自己摸索 |
| Computer History | 默认关闭、本地加密、只存严格元数据白名单；不存截图、输入文本、剪贴板、窗口标题、URL；读取需要权限 | 后续审计日志可以照这个边界做：只存元数据、默认关闭、权限门控 |
| 超时/取消语义 | 超时或取消后不再发送后续输入、释放已按下的按钮、恢复焦点；下一次输入等待 worker 停止，超时返回 `input_busy` | 我们的取消主要停在请求层；建议增加“输入排空”保护 |

结论：cua-driver 最值得借鉴的是**“后台投递能力检测 + 结构化拒绝 + 动作结果契约”**，其次是 `capture_id` 式帧绑定和窗口目标歧义处理。这些都能直接落到我们现有的 `act`、`delivery`、`frameId` 和错误码上。

### 8.4 借鉴项分级

| 级别 | 项目 | 借鉴项 | 理由 |
| --- | --- | --- | --- |
| **P0** | cua-driver | 后台投递静默丢弃检测 + `background_unavailable`/`background_occluded`/`background_uipi_blocked` 结构化拒绝 | 直接消除“返回成功但没生效”，改动集中在 delivery 层 |
| **P0** | cua-driver | 坐标动作前的命中测试（点击已做，继续覆盖 drag/scroll） | 防止点击/拖拽落到覆盖窗口，和现有 frame 校验互补 |
| **P0** | cua-driver | 窗口目标歧义拒绝：PID 多窗口时返回 `ambiguous_window_target` + 候选 | 避免默认回退到前台窗口导致操作错窗口 |
| **P0** | cua-driver | `effect` 补 `suspected_noop`/`refused`，并增加 `hint`/`next_call` | 让客户端知道“下一步该做什么”，而不是只看到失败 |
| **P0** | ok-use | 弹窗/模态对话框 `popups` + 后台动作阻断 | 模态框未处理时后台消息可能绕过它，属于正确性和安全问题 |
| **P1** | cua-driver | `capture_id` 式帧绑定：会话/目标/几何/代次 + `capture_*` 错误码 | 比现有 `frameId` 更严格，避免旧帧或跨会话误用 |
| **P1** | cua-driver | `effect` 与 `verify_state` 分离：动作事实 vs 后置条件 | 让“已发送”和“已达成目标”不再混在一个字段里 |
| **P1** | ok-use | `controllable` 标记、`appKind`、`backgroundDelivery`（已落地 2026-12-14） | 客户端可提前规避 UIPI 窗口，并选对 UIA/截图/前台路径 |
| **P1** | cua-driver | Agent 版本目录 + junction 原子升级/回滚 | 避免覆盖运行中的 Agent，升级失败可回滚 |
| **P1** | cua-driver | 权限模式 + 能力清单（`standard`/`bounded`/`unrestricted`） | 为后续只读/白名单提供清晰模型，而不是零散开关 |
| **P2** | ok-use | 焦点违规恢复与报告、随 MCP 提供的 usage skill | 提升“不抢焦点”的可验证性和客户端上手速度 |
| **P2** | cua-driver | 服务级 `text-only`（已落地）、按事件复核（已落地，代理侧）、并发控制通道 + 输入排空/取消（已落地）、每应用兼容性矩阵 | 纯文本模型、按应用预期和取消语义的体验优化 |
| **P2** | cua-driver | 部署锁、部署后自检、可选自动写客户端配置、Agent 兼容性黑名单 | 部署与运维便利性 |
| **P2** | cua-driver | 元数据型审计日志（只存白名单元数据、默认关闭、权限门控） | 为后续审计提供隐私友好的边界 |
| **P3** | — | Playwright 内置/CDP 代理、自动批准、公网签名校验、空闲退出、完整 Computer History | 与现有“子会话隔离 + 客户端直连 CDP”的设计冲突或成本过高 |

结论：**P0 集中在正确性（投递能力、命中、歧义窗口、动作语义、弹窗）**；P1 是协议和部署的结构性改进；P2 是体验与运维；P3 明确不做。

已落地（2026-12-14）：命中测试（点击/拖拽/滚动）、后台静默丢弃拒绝、`ambiguous_window_target`、`popups`/`blocked_by_modal_dialog`、错误 `hint`/`next_call`；`effect` 改为 `confirmed/partial/unverifiable/suspected_noop/refused` 并新增 `verification`；`delivery` 默认 `foreground`、显式 `background`、失败不回退；Agent API 为 2（PR 之前的未版本化协议视为 1）；`window_list`/`observe` 增加 `controllable`、`appKind`、`backgroundDelivery`；`textOnly` 服务级开关；坐标动作由代理在投递前复核帧窗口几何；代理支持并发连接、STA InputWorker 有界队列、请求 deadline/取消和控制面心跳自动重启。
