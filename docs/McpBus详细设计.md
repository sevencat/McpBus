# McpBus 详细设计文档

> 版本：v0.1（设计稿）　日期：2026-12-22
> 输入依据：`参考/设计.md`、`参考/设计2.md`、根目录 `备注.txt`
> 参考实现：`F:\github\aitools\codebuddy-desk`（CodeBuddyDesk，IDE 外部插件/桌面壳）、`F:\github\BeadSharp`（`bds` 任务管理，bd 1.3 兼容）

## 1. 定位

McpBus 是一台机器上的单例**编排中枢**：它把多个 CodeBuddy IDE 窗口、它们里面的对话（会话）以及 BeadSharp 任务（`bds`）放进同一套状态机里，按"贵模型写代码 → 便宜代理写测试/跑验证 → 门禁通过才关单 → 自动下发下一个任务"的流水线调度。它同时对外提供"MCP 汇聚（统一入口 + 按规则路由到外部 MCP）"的能力，让 IDE 只挂一个 `mcpbus` 服务，测试类工具和外部 MCP 按工作区/规则配置走。

McpBus 自己**不重写** CodeBuddyDesk 和 BeadSharp 已有的能力，而是复用/抽取它们（见 §2.4）。

**定位确认（双向调用）**：McpBus 是**顶层任务编排与调度管理者**——它手里有任务队列（BeadSharp）、Run 状态机、门禁和自动推进，能**主动编排**；同时它通过 MCP 暴露给现有 IDE 里的 Agent **按需调用**。两者同时成立，缺一不可：

- **IDE → McpBus（下行调用）**：IDE 里的 CodeBuddy Agent 经 `mcp.json` 挂 `mcpbus`（Proxy），调用 `beads_get_next_task` / `delegate_testing` / `beads_close_task` 等工具；这是"按需呼出"，QA 零轮询。
- **McpBus → IDE（上行编排）**：McpBus 主动通过 IDE 命名管道（`McpBus.Ide`）查询会话状态（`inflight`/`pendingPermissions`/`pendingQuestion`/`error`），并用 `prompt/submit` 向会话下发下一条任务指令、用 `permission/respond`、`question/respond` 应答阻塞项。自动推进（§6.5）就是这一方向的典型。

即 McpBus 不是"被动等 IDE 来调的工具"，而是"**既有队列在手、又能被 IDE 调用的编排中枢**"；§6、§10 的所有机制都围绕这对双向通道展开。

## 2. 参考系统梳理

### 2.1 CodeBuddyDesk（备注原文："这个是 codebuddy ide 插件"）

实际上它是一个 **AwAUI** 桌面程序（引 `AwAUI` 0.2.26 元包 + `AwAUI.Desktop.Windows` Win32/D3D11 后端 + `AwAUI.Arc.Markdown`，界面用 `AwA.Arc` 控件集编写；纯 C# 声明式节点树 + CSS flexbox 布局 + 自绘渲染器，只支持 win-x64），同时扮演三个角色：

| 角色 | 说明 | 关键文件 |
| --- | --- | --- |
| IDE 多实例客户端 | 每 3 秒扫描 `%USERPROFILE%\.codebuddy\ide-acp\<pid>.json`（命名管道名 + 令牌），每个实例一条命名管道 JSON-RPC 连接；调 `bridge/initialize`、`conversation/list`、`conversation/attach`、`conversation/detach`；每 5 秒重拉会话列表（每条连接最多 8 个订阅）；接收 `conversation/messages`、`conversation/state` 推送 | `IdeInstanceScanner.cs`、`IdeConnection.cs`、`DeskModel.cs`、`InstanceSync.cs`、`ConversationSync.cs` |
| 反控 IDE | `prompt/submit`（发消息）、`prompt/cancel`（停止回合）、`permission/respond`（审批）、`question/respond`（提问卡片作答） | 同上 |
| 远程暴露 | 通过 Octopus host（SecureChannel/中继）把会话和审批暴露给手机/远程客户端，本项目只实现 `IHostWorkspace` | `DeskWorkspace.cs`、`OctopusHostRunner.cs` |

它已经实现（McpBus 需要复用或对齐的语义）：

- **消息归一化**：ACP 消息块（text / reasoning / tool-call）→ `MessagePart`（正文 / `深度思考` / 工具单行摘要），工具参数不进消息流，路径缩略、命令剥编码样板、连续重复去重；每对话只留最近 32 条，**待审批/待回答永不裁剪**（`MessageParts.cs`、`DeskModel.MaxMessagesPerConversation`）。
- **会话状态判定**（`ApplyState(activity, inflight, pending, questions, errorText)`）：`inflight` 是否在跑、`pendingPermissions` 待审批、`pendingQuestion` 待回答、`state.error` 报错（字符串或 `{code,message,data}` 对象）。"空闲" = 非 inflight 且无待审批、无待回答、无报错、最后一条不是用户消息（避免在等回复时再发）。
- **审批详情反查**：`pendingPermissions[].requestId == content[].tool.id`，从消息流工具调用里取参数，区分命令/网址/`mcp__` 工具，截断到 2000/500 字符。
- **自动继续（`AutoContinue.cs`）**：每 5 秒评估；在实例 `cwd` 下执行 `bds ready --json`（解析 `{"issues":[…]}`，10 秒超时、结果缓存 12 秒、失败绝不催）；保护：冷却 45 秒、每小时 10 次、同批任务催 3 次无效即停（只在 signature 变化或人工发送时清零）、重入保护、空闲 ≥ 20 秒。
- **实例增量同步** `InstanceSync.Plan`：进程退出→移除；进程存活但文件没扫到→保持（防读到半写文件误杀）；端点变化→重连；完全一致→安静。
- **无障碍扩展点**：`IdeConnection` 的管道协议、`DeskModel` 是内存快照，整个程序没有对外 HTTP API，能力都绑在 UI 上；自动继续只能发"继续"，不会调度具体任务，也不懂测试委托/门禁。
- 其他工程经验可借鉴：配置跟 exe 走（exe 目录不可写回退 `%LOCALAPPDATA%`）、`settings.json`、轮询快照（UI 250ms）、所有按钮回调走 `AppLog.Run`、`messages.log` 抓包。

**对 McpBus 的结论**：IDE 发现、管道 JSON-RPC、消息归一化、空闲判定、`bds ready` 读取、保护策略——直接以库的形式复用（把 `IdeConnection`、`InstanceSync`、`ConversationSync`、`MessageParts`、`BeadsReady`、`AppLog` 等无 UI 依赖的代码抽成 `McpBus.Ide`），不要另写一份。

### 2.2 BeadSharp（备注原文："这个是用来做计划任务管理的"）

- CLI `bds`：`ready / list / show / create / update --claim / close / dep add / comment / label / export / import / sync` 等；`--json` 输出保持 `bd` 形状（list 类包 `{"issues":[…]}`，show/search 裸数组，时间 RFC3339 UTC 毫秒，字段缺省省略）；**AOT 干净**（源生成 JSON `BeadJsonContext`、手写 SQLite P/Invoke）。
- 数据：本地模式在 `<cwd 及以上最近目录>/.bdsharp/bdsharp.db`（SQLite，单写者，append-only 历史）；远程模式 `bds-server` 把所有项目收进一个 `bds.db`，按 `project` 列隔离，`/v1/rpc` 单端点 JSON-RPC，HTTP Basic 认证；客户端配置在 `.bdsharp/config.yaml`（`server/project/user/password`）或环境变量 `BEADS_SERVER/BEADS_PROJECT/BDSHARP_USER/BDSHARP_PASSWORD`。
- 工作区是"按目录"语义：同一命令在不同 cwd 看到不同库；从子目录会向上找 `.bdsharp`。**McpBus 调 `bds` 必须带 `cwd = 实例工作目录`**，不能用总线自己的目录。
- Agent 规则由 `bds init/setup/codebuddy` 写入 `AGENTS.md` / `.codebuddy/rules/bds.mdc` 的托管块；`bds prime` 输出完整上下文。
- `AGENTS.md` 的工作流约定可以直接作为 McpBus 门禁规则的事实来源：领取 `bds update <id> --status in_progress --claim`、收尾必须 `bds close <id> --reason "完成内容与测试结果"`、只 `git add` 不提交、体量过大先拆 epic / `discovered-from`。

**对 McpBus 的结论**：
1. 任务操作统一走 `bds` CLI（或远程模式走 `bds-server` 的 `/v1/rpc`），**不直连 SQLite 文件**——理由：`bds` 本身是单写者 + append-only 历史，直连会绕过它的业务规则（id 生成、依赖校验、历史事件），且 `.bdsharp` 路径解析、远程模式、AOT 兼容都是 CLI 处理好的。`参考/设计.md` 说"直连 Dolt/SQLite 消除 bd 锁冲突"，在本机场景下真正常见的多窗口冲突来自"多个窗口同时 `bds` 写"，所以 McpBus 用**按工作区串行化任务写操作**（§5）解决，而不是自己开库。
2. `bds` 是 NativeAOT 程序，调用走 `Process`（非交互参数、超时杀进程树、读 stdout/stderr，错误原因透传——沿用 `BeadsReady.cs` 的处理）。
3. 门禁状态（"这个 issue 已通过 QA"）McpBus 自己存，不污染 `bds` 的字段；关闭时把 QA 结论写进 `bds close --reason`，留痕在任务历史里。

### 2.3 两份参考文档的要点（保留）

- 双向触发闭环：CodeBuddy 主动调 `delegate_testing`（按需呼出，零轮询）；或后台巡检发现 IDE 空闲且任务已关，自动推下一条。
- 哑代理 `McpBus.Proxy`（stdio，无状态，只转发 HTTP）；常驻 `McpBus.Server`（:5188）管所有状态。
- 三层超时对齐 5 分钟：`mcp.json` 的 `timeout`、Proxy HttpClient、Server 子进程 `Kill(entireProcessTree: true)`。
- 便宜 QA 代理隔离：每次拉起前建临时 `CLINE_DIR`（`%TEMP%\mcpbus-cline\{guid}`），只复制基础配置，退出清理；工作区级互斥锁；工作区会话状态隔离。
- 关闭门禁硬校验：`/api/beads/close` 未验证直接拒绝。
- 只暴露少量高内聚 MCP 工具给模型；`CODEBUDDY.md` 规范约束行为。

### 2.4 两者合起来缺什么

| 缺口 | 现有状态 | McpBus 补上 |
| --- | --- | --- |
| 统一的状态服务 | Desk 只有 UI 内存模型，无 HTTP API | `McpBus.Server` 对外 REST + 事件流，状态落盘（SQLite） |
| 任务调度语义 | Desk 自动继续只发"继续" | 领取→QA→门禁→关单→推送下一条的完整状态机 |
| QA 委托 | 无 | `delegate_testing` 工具 + 可插拔执行器（Cline CLI 等） |
| 多 MCP 路由 | 无 | 统一 MCP 入口，按规则/工作区把工具路由到子 MCP（§9） |
| 外部助手/人工审批闭环 | Desk 有审批卡片 | 复用 Desk 的审批/提问语义，在总线里变成可查询、可策略自动放行/转人工的"阻塞项" |

## 3. 核心概念与术语

| 术语 | 定义 |
| --- | --- |
| 工作区 Workspace | 一个项目根目录（规范化为绝对路径、去尾分隔符，忽略大小写比较）。一个工作区可能有多个 IDE 实例、多个会话同时在用 |
| IDE 实例 Instance | 一个存活的 CodeBuddy IDE 进程：`pid`、`cwd`、管道端点、令牌 |
| 会话 Conversation | 实例内的一个对话（`conversationId`），McpBus 对所有操作的目标 |
| 任务 Issue | `bds` 里的一条 issue（`bd-xxxxxx`），属于某个工作区的 `.bdsharp` 库 |
| 调度单元 Run | 一次"领取任务 → 编码 → QA → 关单"的完整过程，绑定 `(workspace, issueId, conversationId)` |
| QA 委托 | 一次 `delegate_testing` 调用，产生一个 QA Job，有结论（通过/失败/超时/错误） |
| 门禁 Gate | 关单前必须满足的条件：当前 Run 有通过结论的 QA Job 且代码在测试通过后未被改动 |
| 阻塞项 Blocker | 会话当前在等某件事：审批（permission）、提问（question）、报错（error）。Agent 处于"等人"状态 |
| 驱动 Profile | QA/编码代理的一次性"外部代理配置"：模型、可执行文件、允许修改的目录、超时、提示词模板 |
| 路由器 Router | MCP 汇聚层按规则把 `tools/call` 分发给某个上游 MCP 或内部工具 |
| 双向通道 | McpBus 作为**顶层编排者**：向外（IDE Agent）暴露 MCP 工具供**按需调用**；向内（IDE 进程/会话）经命名管道**主动下发任务、推送消息、应答审批/提问**。两个方向在同一套 Run 状态机上闭环 |

## 4. 总体架构

```
┌────────────────────────────────────────────────────────────────────────────┐
│ CodeBuddy IDE 窗口 1 (项目A)        CodeBuddy IDE 窗口 2 (项目B)      ...      │
│  ├─ MCP: mcpbus (stdio) ─┐          ├─ MCP: mcpbus (stdio) ─┐              │
│  └─ .codebuddy/ide-acp    │          └─ .codebuddy/ide-acp    │              │
└───────────────────────────┼───────────────────────────────────┼────────────┘
                            ▼                                   ▼
                  ┌──────────────────┐  HTTP(S) 反向      ┌──────────────────┐
                  │ McpBus.Proxy(本地) │─── 隧道/直连 ───► │ McpBus.Proxy(远程) │
                  │ 透传：stdio ⇄ HTTP │                  │ 同源部署在一侧    │
                  └────────┬─────────┘                  └────────┬─────────┘
                           │   http(s)://<server>:5188           │
                           ▼                                     ▼
┌──────────────────────────────────────────────────────────────────────────────┐
│ McpBus.Server（内置在 Desktop 进程里；也可单独以服务方式运行）                    │
│   ┌──────────────────────────────────────────────────────────────────────┐   │
│   │ [HTTP API] /api/status /api/ide/* /api/qa/* /api/issues/* /api/orchestrate/*│   │
│   │            /api/runs/* /api/rules/* /api/events(SSE) /api/mcp/*       │   │
│   ├──────────────────────────────────────────────────────────────────────┤   │
│   │ [MCP 入口]  A. 内置 Router（REST 上游代理）   B. Proxy 透传/汇总模式  │   │
│   ├──────────────────────────────────────────────────────────────────────┤   │
│   │ [调度引擎 Scheduler] Run 状态机、门禁、空闲检测、自动推进               │   │
│   ├──────────────────────────────────────────────────────────────────────┤   │
│   │ [IDE 适配层]   ← 复用 Desk 的 IdeConnection/扫描/归一化（内置 Server 时）  │   │
│   ├──────────────────────────────────────────────────────────────────────┤   │
│   │ [任务层 bds-server 内嵌]  ← BeadSharp.Core 收纳进本仓库，直调 Core     │   │
│   ├──────────────────────────────────────────────────────────────────────┤   │
│   │ [执行器 Runner]  CodeBuddyHeadlessRunner(cbc) / ClineRunner / Shell   │   │
│   ├──────────────────────────────────────────────────────────────────────┤   │
│   │ [存储] SQLite(mcpbus.db) + 文件(DataDir/rules,mcp/)                     │   │
│   └──────────────────────────────────────────────────────────────────────┘   │
└──────────────────────────────────────────────────────────────────────────────┘
        ▲ 桌面 UI（同一进程、进程内引用） + 远程客户端 (REST/SSE/Proxy)
        ▲ 外部编排方/脚本（REST，可选）：领任务、改状态、读事件
        │  ⚠ 双向：既被 IDE Agent 经 MCP 调用（下行），也主动向 IDE 下发（上行）
        ▼
┌──────────────────────────────────────────────────────────────┐
│ CodeBuddyDesk 壳（AwAUI + Arc 控件）：现有标签页/审批/提问/发送│
│  + 新增页签：总线总览、阻塞项、规则/MCP、设置                   │
└──────────────────────────────────────────────────────────────┘
```

### 4.1 组件与部署单元

| 组件 | 形态 | 职责 | 参考来源 |
| --- | --- | --- | --- |
| `McpBus.Desktop` | **AwAUI**（`AwA.Arc` 控件集）桌面程序，**内置 Server**（进程内托管） | Desk 现有能力 + 新增总线页签；启动即开 5188；也可只以 Server 身份无界面运行（`--headless`） | CodeBuddyDesk 工程（`CodeBuddyDesk.csproj`） |
| `McpBus.Server` | 类库 + 可选无界面宿主（`McpBus.Server.exe` 或 Desktop 进程内） | 状态、调度、门禁、REST/SSE、MCP Router、内嵌 bds-server、IDE 管道连接 | 设计稿 McpBus.Server |
| `McpBus.Proxy` | stdio 进程，挂进 IDE 的 `mcp.json`；**纯透传**，不包含业务（**一期核心**：就是"包装 bds 为 MCP"的那个新程序） | 单配置 `--server <url>`：把所有 MCP 请求原样转给 Server 的 HTTP 端点（`/mcp`），包括 `tools/list`/`tools/call`/`initialize` 透传或协议适配（见 §4.2）。**不碰 SQLite、不跑 `bds.exe`、不直连 `bds-server`**——全部经 HTTP | 设计2 `Program.cs` |
| `McpBus.Core` | 类库 | 领域模型、状态机、门禁、规则引擎、存储 | 新建 |
| `McpBus.Ide` | 类库 | IDE 发现、管道 JSON-RPC、消息归一化、状态判定（从 Desk 抽出的无 UI 代码） | Desk `IdeConnection` 等 |
| `McpBus.Issues` | 类库，**内嵌 BeadSharp.Core** | 任务层：直接调用 BeadSharp Core 的服务/存储（不再通过 `bds` 进程或外部 `bds-server`）；同时复用其 HTTP RPC 形状对外暴露 | BeadSharp 源码并入 |
| `McpBus.Executors` | 类库 | QA/编码代理执行器（`CodeBuddyHeadlessRunner` 首选、`ClineRunner`、`ShellRunner`） | 设计2 `ClineQaRunner` |
| `McpBus.Router` | 类库 | MCP 入口两种模式：A. Server 内建 Router（REST 上游 + 规则） B. 透传 Proxy 的汇总模式 | 本设计 §9 |

### 4.2 本地 / 远程部署形态

同一套代码两种形态，`McpBus.Proxy` 是"任何 IDE 到 Server"的唯一通道：

```
形态 1：本机内置（默认）
  ┌ CodeBuddyDesk 进程 ──────────────────────────┐
  │  AwAUI UI    ◄──进程内──►  McpBus.Server     │
  │                               ▲ HTTP 127.0.0.1:5188
  │  IDE ──stdio──► McpBus.Proxy ─┘                │
  └───────────────────────────────────────────────┘

形态 2：远程 Server（以后把 Desktop/Server 放到远程机器或 Docker）
  远程 ┌ McpBus.Server (无 UI 或带 UI) ── 内嵌 bds-server ── 数据 ── Executors ─┐
        │   ▲  HTTPS  (可选 mTLS / 访问令牌)                                       │
  本地   │  McpBus.Proxy  ── stdio ──► IDE (CodeBuddy)                              │
        └───────────────────────────────────────────────────────────────────────┘
```

- **透传 Proxy**：Proxy 不做规则、不做业务、不缓存状态，只负责把 MCP 协议（stdio JSON-RPC）映射到 Server 的 HTTP 端点，并把 Server 的 `tools/list` 结果原样返回；Server 知道"当前是谁在调"靠 Proxy 透传的 `X-McpBus-*` 头（`workspace`、`conversation`、`client`、`version`），这些头来自 Proxy 启动参数或调用参数（`workspacePath` 等已足够，Proxy 不擅自解释业务）。
- **把"规则"留在 Server**：这样远程部署时，规则/上游/门禁都在远端，本地只需要 `mcp.json` 一条命令、一个 URL。
- **安全**：远程模式必须 HTTPS 或内网 + `--auth token`（`McpBus.Proxy --server https://host:5188 --token <token>`）；Server 不再只绑定 loopback，`--host 0.0.0.0` 时必须有 token，且不提供"无认证放行"默认值（参见 BeadSharp 的 `--user` 约束）。
- **SSE 回传**：Proxy 单连接做 stdio 请求-响应，远程的长任务（QA 5 分钟）由 Server 异步执行，Proxy 可轮询/SSE 获取进度并转成 MCP 的 progress notification（可选）。
- **同机默认不走网络跨进程**：内置形态下 Proxy 与本机 Server 走 `127.0.0.1`，延迟与稳定性与进程内无差。

### 4.3 部署约定

- **单例**：同一个 `DataDir` 只能有一个 Server 激活实例（`server.lock` + pid）。Desktop 内置 Server 时锁由 Desktop 持有；若检测到已有独立 Server 在跑，Desktop 改为 attach 到它（`--attach <url>`），不重复起。
- **数据目录**：`%LOCALAPPDATA%\McpBus\`（`--data-dir` 可覆盖）；Desktop 的外部配置（`settings.json` 等）仍沿用 exe 同目录策略。
- **权限**：Desktop 内置模式进程内直接调用；HTTP 写操作需 token；`--host` 非 loopback 时强制 token + 建议 TLS。
- **远程形态的职责切分**：

  | 职责 | 本机（IDE 所在机器，只有 Proxy） | 远程 Server |
  | --- | --- | --- |
  | MCP 协议桥（stdio ⇄ HTTP） | ✅ `McpBus.Proxy`（透传） | 端点 `/mcp` |
  | 路由/规则/上游 MCP 进程 | ❌ | ✅ 上游 MCP 也部署在远程（`servers.json` 的 `command` 是远程机器上的进程） |
  | 任务库（内嵌 bds-server） | ❌ | ✅ 远程 SQLite/`bds.db` |
  | Run/门禁/调度 | ❌ | ✅ |
  | QA 执行器（headless `codebuddy`/`cline`） | ❌ | ✅ 在远程工作区副本上跑（要求远程有工作区代码：git 检出或共享目录） |
  | IDE 实例管道/审批/提问/会话 | 需要本机进程接入 | ⚠ 远程 Server 直接连本机 IDE 命名管道不可行（管道是本机 IPC）；远程形态下 **IDE 侧审批/提问由 Proxy 以"elicitation"式旁路或本机仍常驻一个轻量 Agent 转发**（见下） |
  | Desktop UI | 可连接远程（`--attach`）或远程自带 Desktop 无头 | ✅ |

  **结论（远程模式的分工）**：
  - 远程 Server 负责"MCP 汇聚 + 任务/门禁/调度 + QA Runner"。
  - IDE 的审批/提问（`permission/respond`、`question/respond`）与消息推送依赖本机命名管道，远程无法直连。为此 `McpBus.Proxy` 可选挂一个**本机旁路**（`McpBus.Proxy --ide-bridge`）：它作为本机一个轻量进程，读写本机 `.codebuddy/ide-acp/*.json` 并把 IDE 事件通过 HTTP 推到 Server（`/api/ide/*`），Server 不直接连管道，只经 Proxy 转发。这是"透传 Proxy"的第二职责：MCP 透传 + 可选 IDE 事件透传。

---

## 5. 数据模型与存储

### 5.1 存储选型

- **SQLite**（`<DataDir>/mcpbus.db`，WAL 模式，`Microsoft.Data.Sqlite`）存运行态：Runs、QA Jobs、门禁结论、事件日志、路由调用审计。理由：单进程写、体积小、可查询、可做看板；与 `bds` 的 SQLite 文件无关，互不干扰。
- **JSON 文件**存用户维护的规则与子 MCP 目录（`rules/*.json`、`mcp/servers.json`），支持"复制文件夹即生效"，也方便用户 git 管理；Server 监听文件变化即时重载，校验失败保留上一次有效版本并报警（不中断正在跑的 QA）。
- **不在 McpBus 里复制任务数据**：Issue 的标题、状态、依赖以任务库（`.bdsharp/bdsharp.db`，经内嵌 BeadSharp Core 读写）为唯一事实来源，McpBus 只存"我们关联了什么"（`workspace ↔ issueId ↔ runId`）和对 issue 的备注引用（例如 QA 结论摘要、用例文件清单）。

### 5.2 表结构（核心）

```
workspace(id PK, path UNIQUE, display_name, bds_root, created_at, updated_at)
instance(pid PK, workspace_id, pipe_name, token_hash, cwd, started_at, last_seen_at, status)      -- 从扫描得出，非持久事实，启动时清空
conversation(instance_pid, conversation_id, workspace_id, title, status, last_activity_at,     -- 最近一次观察到的状态
             PRIMARY KEY(instance_pid, conversation_id))                                        -- 用于映射 issue ↔ conversation

run(id PK, workspace_id, issue_id, conversation_id, instance_pid, state, owner,
    claimed_at, qa_started_at, verified_at, closed_at, close_reason, build_hash,                -- 见 §6.1
    retry_count, last_error, FOREIGN KEY(workspace_id))
run_event(id PK AUTOINCREMENT, run_id, ts, kind, payload_json)                                   -- 状态迁移留痕

qa_job(id PK, run_id, executor, status, exit_code, report_summary, report_path,                   -- 完整报告落盘，摘要进库
       started_at, finished_at, attempts, timeout_ms, work_dir, model)
qa_verdict(id PK, qa_job_id, run_id, issue_id, workspace_id, passed, build_status,
           tests_added_json, test_files_json, build_hash_after, decided_at, source)              -- 门禁只认这张表

route_rule(id, name, priority, enabled, match_json, target_json, description)                     -- 规则存 JSON 文件，这份是加载后的索引
invocation_audit(id PK, ts, conversation_id, workspace_id, tool, upstream, ok, duration_ms, error) -- 可选，记录调用去向

settings(key, value)                                                                              -- 少量运行参数（端口已由启动参数决定，存文件）
```

### 5.3 状态与生命周期

- `instance.status`：`online / reconnecting / offline`（扫描每 3 秒，沿用 Desk `InstanceSync.Plan`：进程退出→offline；进程存活但文件半写→保持不变；端点变了→reconnect）。
- 服务重启：所有 `instance` 置 offline 后重新扫描；`run.state` 中 `*_RUNNING / QA_RUNNING` 的变成 `INTERRUPTED`，需人工或策略重试（§6.4）。

---

## 6. 核心工作流与状态机

### 6.1 单个任务的 Run 状态机

```
                         ┌────────────── 用户/工具创建或自动推进 ─────────────┐
                         ▼                                                   │
 [OPEN/READY] ── claim ──► CLAIMED ──(agent开始改代码, 可选)──► CODING ──┐       │
                             │                                         │       │
                             │ delegate_testing(成功)                  ▼       │
                             └──────────────────────────────────► QA_RUNNING
                                                                     │
                        ┌──────────────┬───────────────┬─────────────┘
                        ▼              ▼               ▼
                    QA_PASSED      QA_FAILED        QA_ERROR（执行器/超时/进程错误）
                        │              │               │
            beads_close │     修复代码 ◄─┘（回到 CODING） └─► 重试/人工（不改变门禁）
                        ▼
                      CLOSED ──► 自动推进：推送下一条任务（若开启）
                    
 任意状态：ABANDONED（人工放弃 / 超时无进展）；INTERRUPTED（Server 重启后发现的悬空运行，可重试）
```

**关键不变式**：

1. `QA_PASSED` 只在**当前 Run**、**工作区代码自 QA 开始后未被外部修改**、且 QA 结论是 `passed=true` 时成立。
2. `CLOSED` 只能从 `QA_PASSED` 迁移（门禁）。任何声称"已通过但结论表里没有对应 verdict"的状态迁移都拒绝。
3. 一个 `conversation_id` 同一时间最多一个 `CLAIMED/CODING/QA_RUNNING` 的 Run；一个 `issue_id` 同一时间最多一个非终态 Run。
4. **变更检测**：`QA_PASSED` 时记录比较指纹（§6.3 的 `build_hash`，取变更文件的路径+大小+修改时间+可选内容哈希的稳定摘要）；`beads_close` 前重新计算，不一致则把 Run 退回 `CODING` 并提示"测试通过后代码又改了，请重新 delegate_testing"。这样不用 git，也不怕 agent 偷偷改代码后拿旧结论关单。
5. QA 执行器**只允许改测试目录**：执行前记录测试目录外的文件指纹，结束后若测试目录外被改则判 `QA_ERROR`（越界），不产生 verdict；测试目录本身不受此限制（它要改）。目录外变更由 `--read-only`/沙箱策略在提示词 + 事后审计双保险实现（详见 §7.2）。

### 6.2 Run 创建与认领

- **手动/模型**：`beads_get_next_task(workspacePath, conversationId?)` → 经内嵌 `ITaskService` 取 ready 列表第一个（priority 升序、创建时间升序，等价 `bds ready`）→ 认领（等价 `bds update <id> --status in_progress --claim`）→ 建 Run（state=`CLAIMED`）。若无 `conversationId` 且该工作区只有一个活跃会话，自动绑定；否则写入"待绑定"并在 Desktop/SSE 里显示。**若该工作区已有活跃 Run**（`CLAIMED/CODING/QA_FAILED`，例如由自动推进刚创建并已推送任务），则直接返回该 Run 的 issue，不再认领新任务（幂等，模型重复调用不产生第二条 Run）。
- **自动推进**：见 §6.5。

### 6.3 delegate_testing 详细流程

请求：`delegate_testing(workspacePath, conversationId, featureSummary, changedFiles?, issueId?)`。
服务端：

1. 定位 workspace 与 Run：若显式 `issueId` 则用；否则找该会话当前 `CLAIMED/CODING/QA_FAILED` 的 Run。**必须有活动 Run**——找不到就直接返回错误 `NO_ACTIVE_RUN` 并提示"先调用 `beads_get_next_task` 领取任务"，不会在无 Run 的情况下执行 QA（该场景已确认暂不做，§14 决定 4）。契约上 `beads_get_next_task` 与 `delegate_testing` 是两步：先领任务、模型编码，再调 `delegate_testing`；后者不替前者领任务。**一期过渡**：Run 状态机尚未落地时，先按"该工作区当前唯一 in_progress 的 issue + 该会话为 `conversationId`"合成一个临时 Run（或直接记 verdict 到 issue）继续委托；`NO_ACTIVE_RUN` 的严格语义在 M2 Run 落地后生效。
2. 获取该工作区的**写锁**（`WorkspaceGate` 按规范路径的 `SemaphoreSlim(1,1)`）；若该工作区有 Run 正在 `QA_RUNNING`，后来的请求**排队**并返回"排队中"，超时（同 5 分钟上限）则 `QA_ERROR(timeout)`。
3. 计算执行前指纹（见 §6.3-4）：`pre_hash = Hash(非测试目录文件清单)`。
4. 生成 QA 任务：
   - 准备隔离执行目录：每个执行器有 `home`（模型/授权配置）与 `work` 隔离策略（见 §7）。
   - 提示词模板（可配置）+ `featureSummary` + `changedFiles`（若未传：用 `bds` 当前任务描述里的文件提示，或空）+ 约束：只能读源码，只能在测试目录（`tests/`、`*.Tests` 等，按规则配置）新建/修改，跑构建/测试，输出结构化报告。
5. 启动执行器子进程，超时默认 300s（可配），超时杀进程树。
6. 解析结果：执行器输出末尾的**结构化报告块**（约定格式，见 §8.2 工具返回约定）；构建/测试命令的退出码；执行前后指纹比较；执行后指纹 `post_hash`。
   - 执行器显式报告 passed，且测试命令确实执行且退出码 0，且非测试目录指纹不变 → `QA_PASSED`，写 `qa_verdict(passed=1, build_hash_after=post_hash)`。
   - 否则 `QA_FAILED`（测试不通过、有失败用例）或 `QA_ERROR`（越界修改、执行器崩溃、超时、无法解析报告）。
7. 返回给模型一份**精简报告**（≤ 约 4500 字符，参考设计2 的截断；全文落盘 `qa_reports/<runId>/<jobId>.md`），供其修复或关单。同一 Run 连续 `delegate_testing` 次数计入 `retry_count`；超过上限（默认 5）时 Run 进入 `BLOCKED`，需要人工介入（避免死循环烧钱）。

### 6.4 失败与重试

| 情形 | 处理 |
| --- | --- |
| `QA_FAILED`（测试真失败） | 返回堆栈摘要；模型修复后再次 `delegate_testing`；Run 计数 +1 |
| `QA_ERROR` 可重试（超时、执行器启动失败、网络） | 不产生 verdict；允许再次调用；计数 +1；连续失败 3 次标记 `QA_UNAVAILABLE` 并通过 UI/SSE 告警，**不得**因此放行关单 |
| `QA_ERROR` 不可重试（越界修改业务文件、执行器账号无配置） | 返回明确原因，要求模型/用户处理；不放行 |
| Server 重启导致 `QA_RUNNING` 中断 | 子进程由 Server 托管；重启时扫描并杀残留执行器（按进程组/标记环境变量 `MCPBUS_JOB=<id>`），Run 置 `INTERRUPTED`，人工点重试后回到 `CODING` |
| 同工作区另一个会话也要 QA | 排队，按到达顺序串行；每个请求有排队超时 |

### 6.5 自动推进（无人值守）

沿用 Desk `AutoContinue` 的保护策略，但动作从"发继续"升级为"领取并推送任务"：

1. 每 5 秒评估所有在线实例的会话。
2. 当会话满足：`!inflight`、无 pending permission、无 pendingQuestion、无 error、最后一条消息是 assistant（不是用户）、连续空闲 ≥ 20 秒。
3. 查该会话所属工作区：若该会话已有进行中的 Run → 不重复推；若刚推送/正在 QA → 跳过。
4. 以 `cwd`=实例工作目录定位 `.bdsharp` 库，经内嵌 `ITaskService` 取 ready 列表（等价 `bds ready --json`）：有可执行任务 → **claim**（等价 `bds update <id> --status in_progress --claim`）+ 建 Run → `prompt/submit` 发送一条任务指令（模板可配："领取并执行任务 <id> <title>（已认领为 in_progress）；完成后必须调用 delegate_testing 并通过后再 beads_close_task"）。若 ready 为空 → 不推。（任务已在总线侧 claim，避免模型再领一次导致重复认领；`beads_get_next_task` 看到已有进行中 Run 时直接返回该 Run，不再领新任务。）
5. 保护：同会话冷却 45 秒、每小时最多 10 次（可配）、同一批 ready 任务推送 3 次仍无状态变化则停止直到 ready 集合 signature 变化、重入保护、用户手动发送会 `Forget` 重置计数、**同一工作区的自动推进只在没有其他会话占用该工作区写锁时进行**。
6. 模式开关：`off / suggest / auto`；**默认 `on`**（即 `auto`，自动领取并推送；已确认，§14 决定 7）。`suggest` 只在 Desktop/SSE 里提示"可领取 bd-xxx"但不自动发送；`off` 完全关闭。（启用 `auto` 时建议把 Desk 原 `autoContinue` 默认关掉，避免两条自动推送打架，见 §14 待确认 2。）

### 6.6 阻塞项（审批 / 提问 / 报错）

| 阻塞项 | 来源 | McpBus 行为 |
| --- | --- | --- |
| 审批 `pendingPermissions[]` | IDE 推送 `conversation/state` | 存为 Blocker(kind=permission, requestId, tool, detail)；默认需人工处理（可在 Desktop 里通过或拒绝） |
| 提问 `pendingQuestion` | 同上 | Blocker(kind=question)，Desktop 渲染选项，答案 `question/respond` |
| 报错 `state.error` | 同上 | Blocker(kind=error, text)；上下文超限类提示"压缩上下文或新会话" |

在 Run 视角：会话有 Blocker 时，Run 的"进展"暂停计时；自动推进不触发（Desk `Waiting` 语义）。`auto_approve` 规则（可选，默认关）：仅匹配白名单的命令/工具（例如只读命令、`dotnet test`）时自动放行，且必须配置在白名单里，**不能**默认放行写操作。

---

## 7. QA / 编码代理执行器

### 7.1 执行器接口

```
interface IAgentExecutor {
  string Name { get; }                                  // "cline" / "codebuddy" / "shell"
  Task<ExecutorResult> RunAsync(ExecutorRequest req, CancellationToken ct);
}
ExecutorRequest: workspacePath, prompt, model, allowedWriteDirs[], timeout, envOverrides,
                 isolation: { mode: "dir-copy"|"env", baseProfile },
                 onOutputLine(Action<string>)            // 流式日志给 SSE/日志
ExecutorResult: exitCode, stdoutTail, stderrTail, reportJson?, startedAt, finishedAt,
                killedByTimeout, violationDetected
```

实现：

- **CodeBuddyHeadlessRunner（默认）**：使用 `E:\misedat\shims\codebuddy.exe`（= `cbc.exe`，CodeBuddy Code，非交互 CLI）。已确认的能力（`codebuddy --help` 实测）：
  - 非交互输出：`codebuddy -p "<prompt>" --output-format json`（单条最终结果）或 `--output-format stream-json`（实时流，供 SSE/日志逐行转发）；
  - 结构化输出：`--json-schema '<schema>'`（QA 报告可强制为 JSON，而不是解析自由文本）；
  - 权限：`-y / --dangerously-skip-permissions` 或 `--permission-mode <acceptEdits|bypassPermissions|dontAsk|...>`；`--allowedTools / --disallowedTools` 可限制内置工具（例如只允许 `Read/Grep/Glob/Bash(dotnet test:*) Edit` 测试目录）；`--tools` 限定工具集；
  - 模型：`--model <id>` 选便宜模型（实测支持列表含 `deepseek-v4.1-flash`、`glm-5.3-flash`、`hy4flash-free`、`minimax-m3.1-flash` 等）、`--fallback-model` 过载切换；
  - 会话隔离：`--no-session-persistence`（不落盘，避免污染用户会话历史）、`--session-id <uuid>`（本次 job id 作为 session id，便于在 McpBus 里对上日志）；
  - 工具/配置来源：`--settings <file|json>`、`--mcp-config <file|json>`（可给 QA 单独挂"测试配置"的外部 MCP！与 §9 呼应）、`--strict-mcp-config`（忽略其它 MCP 配置）；
  - 预算：`--max-turns <n>`、`--effort <low|medium|...>`、`--context-window`、`--autocompact`；
  - 系统提示：`--system-prompt-file <path>`（QA 的"只能改测试目录"约束放这里，避免与 prompt 混在一起）。
  - 调用方式：`Process.Start` + `ArgumentList`（不经过 `cmd /c`），`cwd = workspace`，环境变量沿用用户的 `PATH` 能找到 shims 目录（配置 `Executors:CodeBuddy:ExePath`，默认从 `PATH` 解析 `codebuddy`/`cbc`，找不到时回退 `E:\misedat\shims\codebuddy.exe` 仅作为本机开发默认，不进文档默认值——文档写 `codebuddy`，由用户 `settings` 指定）。
  - 模型默认：`deepseek-v4.1-flash` 或 `glm-5.3-flash`（配置项 `qa.model`），`coding.model` 可单独配。
  - `E:\misedat\shims` 里还有 `codebuddy-acp-server.exe`、`opencode.exe`、`mcp.exe` 等，可后续作为其它执行器/上游 MCP 使用，不在本期。
- **ClineRunner**（备选）：`cline -y "<prompt>"`。隔离：每次运行在 `%TEMP%\mcpbus\<job>\` 建 session dir，只复制基础 profile；`CLINE_DIR` 指向它；结束后清理（错误时保留最多 1 天供排查）。
- **ShellRunner**：只跑现成测试命令（`dotnet test`、`pytest` 等，按工作区规则配置），不写新测试；适合作为 QA 的兜底策略 "只验证不补测"。
- **测试目录规则**：`testDirs: ["tests/", "*.Tests/", "test_*.py", "*_test.go"]`，按工作区配置；越界改写由执行后指纹检测发现。

QA 用 `codebuddy` 的调用样例（示意，实际参数在 `ExecutorRequest` 映射）：

```
codebuddy -p "<QA prompt>" --output-format stream-json --json-schema <qa-report.schema.json>
  --model deepseek-v4.1-flash --fallback-model glm-5.3-flash
  -y --permission-mode acceptEdits
  --allowedTools "Read Grep Glob Bash(dotnet test:*) Edit"
  --no-session-persistence --session-id <job-uuid>
  --system-prompt-file <baseDir>\prompts\qa-system.md
  --settings <baseDir>\executors\codebuddy-qa.settings.json
  --mcp-config <DataDir>\jobs\<jobId>\qa-mcp.json --strict-mcp-config
```

（`qa-mcp.json` 由 Server 根据 §9 的规则为本次 QA 生成，只包含测试阶段允许的外部 MCP；不使用 `--mcp-config` 时 QA 进程会用用户全局 MCP 配置，这是不希望的。）

### 7.2 越界与副作用防护

1. **执行前快照**：对工作区（排除 `.git`、`bin`、`obj`、`node_modules`、`.bdsharp`、测试目录本身）记录 `(相对路径, 大小, mtime)`。
2. **执行后比较**：忽略规则内允许的目录/文件以及构建产物；任何其他变更 → `violationDetected=true`（`QA_ERROR`，不产生 verdict），报告里列出被改的文件。
3. **锁**：QA 运行期间整个工作区处于写锁内（`WorkspaceGate`），同一工作区不允许并行 QA/关单/自动推进认领；任务写入按工作区排队（内嵌 bds-server 的单写者语义，见 §8.3）。
4. **git 状态**：不要求工作区是 git 仓库；如果存在 `.git`，QA 报告的"新增用例文件"可以在结束时 `git status --porcelain -- <testDirs>` 辅助补充，但不做自动 `git add`（是否暂存由 `AGENTS.md` 约定由编码 agent 负责；McpBus 不代替用户做提交）。
5. **超时**：`job timeout` 默认 300 s，`Kill(entireProcessTree: true)`，并用环境变量标记 `MCPBUS_JOB=<jobId>` 便于残留清理；超时属于 `QA_ERROR(timeout)`。
6. **指纹开关**：指纹检测默认开启；可在设置中 `gate.useFileFingerprint` 关闭（仅用 git/或不做文件比对时），以及 `gate.fingerprintMode: "full" | "git"`（见 §11 与 §6.6）。

---

## 8. 暴露给模型的 MCP 工具（`mcpbus`）

工具面保持精简（参考 mcp-use/MetaMCP 的"少而高内聚"），除路由层额外暴露的工具外，业务工具如下：

| 工具 | 参数 | 返回 | 说明 |
| --- | --- | --- | --- |
| `beads_get_next_task` | `workspacePath`, `conversationId?` | `{issue: {id,title,description,priority,labels,type} \| null, runId?}` | 领取最高优先级无阻塞任务并 claim（内嵌 Core）；空则返回 `issue:null` 并附 `blocked` 概要 |
| `beads_show_task` | `issueId` | issue 详情 + 该任务的历史 QA verdict | 只读 |
| `delegate_testing` | `workspacePath`, `featureSummary`, `changedFiles?`, `conversationId?`, `issueId?` | `{ success, status: "passed"\|"failed"\|"error", report, qaJobId, verdictId? }` | 见 §6.3；**必须先有当前活动 Run**（由 `beads_get_next_task` 或自动领取产生），没有则直接返回 `NO_ACTIVE_RUN` 并提示先领取任务 |
| `beads_close_task` | `workspacePath`, `issueId`, `summary`, `conversationId?` | `{ closed, rejected?, reason }` | 门禁检查后关单（内嵌 BeadSharp Core 的 close），reason 写入 `"<summary>\| QA: <verdict 摘要>"`；被拒绝时返回明确原因（"未通过 delegate_testing" / "测试通过后代码有变更，请重新 delegate_testing"） |
| `beads_create_task` | `workspacePath`, `title`, `description?`, `priority?`, `type?`, `parentId?`, `dependsOn?: []` | `{ issue }` | 内嵌 Core：create + 可选 dep add |
| `beads_add_comment` | `workspacePath`, `issueId`, `text` | `{ ok }` | 记录 QA 结论/失败原因到任务评论（可选） |
| `mcpbus_status` | `workspacePath?` | 当前 Run 状态、最近 QA 结论、待处理阻塞项数量 | 给模型自检"是否已验证"；不暴露其它项目细节 |

约定：

- **工具描述要短**，详细规则放在工具的 `outputSchema`/错误消息里按需出现，避免撑爆上下文；工具名称与 `参考/设计.md` 一致（`beads_get_next_task` / `delegate_testing` / `beads_close_task` / `beads_create_task`）。
- `beads_get_next_task` 带 `conversationId` 时优先绑定该会话；不传且本地有多个会话时，先用最近活跃会话并标记"待确认"，Desktop 里可改绑定。
- `delegate_testing` 的返回文本**以机器可解析的结论行开头**，例如首行 `[MCPBUS-QA] status=PASSED job=12 verdict=7`，后面是人类可读报告；门禁只信数据库 verdict，不信模型转述。
- `beads_close_task` 成功与否以返回体 `closed` 字段为准，不使用"HTTP 错误"让模型猜测；被门禁拒绝时是正常内容返回 `closed:false, rejected:true, reason:"..."`。
- 工具全部支持 `workspacePath` 归属校验：只允许规则中登记的 workspace（`allowUnregistered` 默认 false，未登记则提示先 `mcpbus workspace add`）。

### 8.1 服务端 REST API（Proxy 与 Desktop/CLI 使用）

```
GET  /api/status                        所有工作区/实例/会话/Run/阻塞项 汇总（不含大段报告）
GET  /api/workspaces                    已登记工作区
POST /api/workspaces                    {path, displayName?} 登记
GET  /api/ide/instances                 实例列表（pid, cwd, workspace, online, 会话数）
GET  /api/ide/conversations?instance=   会话列表与状态（activity, inflight, pending, questions, error）
POST /api/ide/prompt                    {instancePid, conversationId, text}   转发 prompt/submit
POST /api/ide/cancel                    {instancePid, conversationId}
POST /api/ide/permission/respond        {instancePid, conversationId, requestId, optionId}
POST /api/ide/question/respond          {instancePid, conversationId, requestId, answers}
GET  /api/runs?workspace=&state=        Run 列表（分页）
GET  /api/runs/{id}                     Run 详情（含 qa_jobs、verdict、事件）
POST /api/runs/{id}/retry               重试 INTERRUPTED/QA_UNAVAILABLE
POST /api/runs/{id}/abandon             放弃
POST /api/qa/test                       等价 delegate_testing（Proxy 调用）
GET  /api/qa/jobs/{id}/report           全文报告
POST /api/issues/next                   {workspacePath, conversationId?}
POST /api/issues/close                  门禁 + 关单
POST /api/issues/create                 建单
POST /api/issues/comment                评论
POST /api/orchestrate/assign            {workspacePath, issueId, instancePid?, conversationId?}  人工/外部编排：直接建 Run 并推送任务（不经自动推进）
POST /api/orchestrate/advance           手动触发一次自动推进评估（等价一次巡检 tick）
POST /api/orchestrate/pause | resume    暂停/恢复自动推进（全局或按工作区）
GET  /api/rules                         mcp 路由规则 + 回退规则（**仅当前生效版本，无热更新；修改后需重启生效**）
PUT  /api/rules/{name}                  写规则文件（**校验后落盘，下次重启生效**；Server 返回"已保存，重启后生效"）
GET  /api/mcp/upstreams                 上游 MCP 列表与健康状态、工具目录（已发现工具）
POST /api/mcp/refresh                   重新发现上游工具
GET  /api/mcp/catalog?workspace=        当前 Proxytools/list 需要的可见工具清单（轻量）
POST /mcp                               Proxy 透传入口（JSON-RPC over HTTP；§4.2、§9.4）
GET  /api/events                        SSE：run.*、qa.*、blocker.*、instance.*
GET  /api/health                        健康检查
```

写入类路由（`POST/PUT`）要求在 `Authorization: Bearer <localToken>` 或 `X-McpBus-Token` 中提供本机 token（从 `<DataDir>/server.token` 读取，启动时生成 0600 权限）。内置 Desktop 模式下进程内调用不走 HTTP；远程模式下 Server 必须配置 token 或账号（`--auth token --token ...`；内嵌的 bds-server 账号体系沿用 BeadSharp 的 `users.json`，见 §8.4）。

**调用方向说明**（与 §1 的"双向调用"对应）：

- **下行（IDE → McpBus）**：`/mcp` 与 `/api/qa/test`、`/api/issues/*`、`/api/runs/*` 等由 IDE Agent、Proxy、Desktop 调用；其中 Agent 只能调 MCP 工具，不能直接调 REST。
- **上行（McpBus → IDE）**：`/api/ide/prompt`、`/api/ide/cancel`、`/api/ide/permission/respond`、`/api/ide/question/respond` 以及 `/api/orchestrate/*`，由调度引擎/自动推进/外部编排方发起，经 `McpBus.Ide` 的命名管道落到具体 IDE 会话。远程形态下这些请求经 Proxy 的 `--ide-bridge` 落到本机 IDE（§4.3）。
- **两边进的是同一套状态机**：上行推送产生的 Run 与下行 `beads_get_next_task` 创建的 Run 共用 `(workspace, issueId, conversationId)` 唯一性约束（§6.1 不变式 3），不会出现"推了一次、模型又领了一次"的双 Run。

### 8.2 工具错误码与返回约定

- 统一信封 `{ok:boolean, data?:any, error?:{code,message,retryable}}`，Proxy 只把它们转成正常 MCP 文本结果；只有 Server 无法连通时返回 `[McpBus连接失败] ...` 文本。
- 常见 `code`：`WORKSPACE_UNKNOWN`, `NO_READY_TASK`, `NO_ACTIVE_RUN`, `GATE_NOT_VERIFIED`, `STALE_VERDICT`, `QA_BUSY`, `QA_TIMEOUT`, `QA_VIOLATION`, `IDE_OFFLINE`, `CONVERSATION_NOT_FOUND`, `ISSUES_ERROR`（附内嵌 Core 的错误摘要）, `ROUTE_NO_MATCH`。

### 8.3 连接方式

1. IDE 的 `mcp.json` 挂 `mcpbus` → `McpBus.Proxy`（stdio）→ HTTP to Server。超时按三层对齐：`mcp.json` `"timeout": 300000`（或各客户端对应字段），Proxy `HttpClient.Timeout = TimeSpan.FromMinutes(5)+30s 余量`，Server 子进程硬上限 300 s。
2. **Proxy 的 MCP 侧**：Proxy 是**透传**的——它把 stdio MCP 的每个 JSON-RPC 消息转发给 Server 的 `/mcp`，把 Server 返回的 `tools/list`（业务工具 + 规则选出的外部 MCP 工具）原样返回，模型只需挂一个 `mcpbus` 就能用到外部 MCP 过滤后的工具子集（§9.4）。
3. Server 自身也以同一个 HTTP 端点 `/mcp` 暴露 MCP（JSON-RPC over HTTP，可 Streamable HTTP）；Proxy 与本机直连是同一个协议适配器，不做双份实现（Router 在 `McpBus.Core`）。

### 8.4 内嵌 bds-server（任务层，一期并入）

按决定：**把 `F:\github\BeadSharp` 的 `BeadSharp.Server` 功能和代码直接合并进 McpBus（一期就做，不再单独部署 `bds-server`）**，`McpBus.Server` 就是唯一的 HTTP 入口（§13 第 1 行"调用一个 HTTP 接口"指的就是它）；McpBus 运行时也不再以子进程方式调用 `bds`（§6.2/§6.5 中"调 `bds ready`/claim"均经内嵌 Core 完成）。

- **代码形态**：把 BeadSharp 的 `src/BeadSharp.Core` 与 `src/BeadSharp.Server` 的核心逻辑（`BeadService`、`IStore`、SQLite 存储、RPC 分发、`Auth/UserStore`、`ProjectRegistry`、`ServerAuthorizer`、`Workspace`）作为源码纳入本仓库 `src/McpBus.Issues/BeadSharp/`（保留原目录结构与命名空间，便于以后同步上游），`McpBus.Issues` 在其上封装 `ITaskService` 供调度引擎调用；原 `BeadSharp.Server` 的端点映射以 Minimal API 形式挂到 `McpBus.Server` 宿主下。
- **一份数据、两个入口**（保持与 BeadSharp 兼容）：
  - McpBus 自身通过 `ITaskService` 直接调 Core（进程内，无 HTTP、无子进程、无文件锁竞争）；
  - 对外仍暴露 `bds-server` 的既有 HTTP 端点（`GET /health`、`GET /v1/context`、`GET /v1/projects`、`POST /v1/rpc`，`Authorization: Basic` + `X-BeadSharp-Project`），路径前缀 `/beads`，让现有 `bds` 客户端/看板能连过来；
  - 本地 `.bdsharp/` 目录语义不变（`config.yaml` 只存 server/project/user/password，`bdsharp.db` 或远程 `bds.db`+`project` 列隔离）；**绝不读写 `.beads/`**。
- **路径解析**：对每个工作区，按 BeadSharp 的规则从 `cwd` 向上找 `.bdsharp/config.yaml`；本地模式直接开 `<root>/.bdsharp/bdsharp.db`；`config.yaml` 指向 server 模式时，走内嵌的 `bds-server` 的 `bds.db`（同一份数据，不再发 HTTP 请求），保持"多项目共用 `<root>/bds.db`、按 `project` 列隔离"的模型。
- **单写者**：SQLite 写入仍串行化（Core 内部 + McpBus 的按工作区 `IssuesLock`）；McpBus 和外部 `bds` CLI 同时写同一库时仍然冲突——因此合并后在文档和提示词里明确：**该工作区的任务只通过 McpBus 读写**；外部 `bds` 仅允许只读查询（`ready/list/show`）。
- **CLI 的保留**：`bds.exe` 仍可作为独立工具存在（用户习惯），但 McpBus 不依赖它；内嵌 Core 的 API 与 `bds --json` 输出形状一致（复用 `BeadJsonContext`、`JsonContractTests` 迁入 `tests/McpBus.Tests` 守护）。
- **AOT**：McpBus **不使用 AOT**（不设 `PublishAot`/`PublishTrimmed`，普通 JIT 发布，目标 `net10.0`）；内嵌的 BeadSharp.Core 原为 AOT 干净代码，照常可用但不依赖 AOT 特性；JSON 仍用源生成（`BeadJsonContext` 复用，新增可序列化类型加 `[JsonSerializable]`），仅为启动快与兼容旧契约。**合并时注意**：原 `BeadSharp.Server.csproj` 带有 `<PublishAot>true</PublishAot>`，源码并入本仓库后必须移除（或由 Directory.Build.props 统一覆盖为 false），否则与"不使用 AOT"冲突。
- **与原 `bds-server` 的关系**：合并后 `bds-server` 不再是独立部署项；原 `bds-server` 的 `/v1/rpc`、`/health`、`/v1/context`、`/v1/projects` 与认证方式原样保留在 `McpBus.Server` 上（见 §13 第 3 行），既有 `bds` 客户端只需把地址指向 McpBus 即可。

### 8.6 Proxy 透传约定（本地与远程形态）

- 启动参数：`McpBus.Proxy --server <url> [--workspace <path>] [--token <token>] [--ide-bridge]`；`--server` 缺省 `http://127.0.0.1:5188`，token 缺省读 `<DataDir>/server.token`（远程模式下由 `--token` 或环境变量 `MCPBUS_TOKEN` 提供）。
- 透传含义：Proxy **不解释**任何工具语义——`tools/list`、`tools/call`、`initialize`、`notifications/*` 全部经 `/mcp` 端到端转发；唯一的介入是给请求补 `X-McpBus-Client`（进程名/版本/pid）与可选的 `X-McpBus-Workspace`（来自 `--workspace`）头，以及把 Server 的 SSE 进度事件转换成 MCP `notifications/progress`（可选，失败不影响主流程）。
- 错误处理：Server 不可达时，`tools/call` 返回 `[McpBus连接失败] 请确认 McpBus.Server 已在 <url> 运行。错误: ...`（设计2 风格）；`tools/list` 返回空列表 + 错误日志，不崩溃，IDE 里不会因为总线挂了而整体不可用（可配置 `--fail-open` 在远程连不上时直接返回空工具集）。
- 可选 `--ide-bridge`：远程形态下由 Proxy 在本机承担 IDE 事件转发（§4.3 表格）；内置形态下不需要。

---

## 9. 外部 MCP 汇聚与配置规则

> 这是本次需求里"各种配置规则（比如要把测试配置使用外部mcp）"的重点。**两种形态都支持**（见 §9.5）。

### 9.1 目标

- IDE 只登记一个 `mcpbus`，实际可用的工具集合 = McpBus 业务工具 + 路由器按**当前工作区/规则**选择的外部 MCP 工具；
- 不同的工作区、甚至不同的"任务阶段"（写业务代码 vs QA 测试）可以使用不同的外部 MCP；例如：QA 阶段用外部 `playwright` MCP 做浏览器验证、用项目的 `test-runner` MCP 跑测试，而写代码阶段只看到文件类工具；
- 规则可配置、可审计；**不做热更新**——`servers.json`/`rules.json` 改完保存后**重启 Server（或 Desktop）生效**，界面提示"已保存，重启后生效"，避免运行中的 QA/Run 在规则切换中状态漂移。外部 MCP 的失败不会拖垮整个 `mcpbus` 连接。

### 9.2 配置文件

`<DataDir>/mcp/servers.json` —— 上游 MCP 进程定义（结构兼容主流 `mcp.json`，方便直接从 IDE 配置粘贴）：

```json
{
  "servers": {
    "playwright": {
      "type": "stdio",
      "command": "npx",
      "args": ["@playwright/mcp@latest"],
      "env": { "BROWSER": "chromium" },
      "cwd": "${workspace}",
      "tools": { "mode": "all" },                 // "all" | "allowlist" | "regex"
      "startup": "lazy",                           // "lazy"(首次调用时启动) | "eager"
      "idleTimeoutSec": 900,                       // 空闲回收
      "callTimeoutMs": 120000
    },
    "docs": { "type": "http", "url": "http://127.0.0.1:7777/mcp", "headers": {} },
    "test-runner": {
      "type": "stdio",
      "command": "node",
      "args": ["${workspace}/tools/test-mcp.js"],
      "env": { "MCPBUS_JOB": "${jobId}" },
      "tools": { "mode": "allowlist", "names": ["run_tests", "get_failure_report"] }
    }
  }
}
```

占位符：`${workspace}`（当前调用所属工作区路径）、`${workspaceName}`、`${env.NAME}`、`${jobId}`（仅 QA 阶段生效，其它情况空串）、`${dataDir}`。环境变量**默认不透传密钥**：上游 MCP 只拿到 `servers.json` 里显式写的 `env` 加上白名单基础变量（`PATH`、`SYSTEMROOT`、`TEMP` 等），避免把 McpBus/IDE 的 token 透给第三方的 MCP 进程。

`<DataDir>/mcp/rules.json` —— 路由规则（有序，先匹配先生效；支持命名规则集，便于"测试配置"整体启用/关闭）：

```json
{
  "ruleSets": {
    "testing": {
      "description": "测试/QA 阶段使用的工具",
      "rules": [
        {
          "match": { "stage": ["qa"], "tool": ["playwright.*", "mcp__playwright__.*", "run_tests", "get_failure_report"] },
          "route": { "server": "test-runner", "stripPrefix": true }
        },
        {
          "match": { "stage": ["qa"], "tool": ["browser_*"] },
          "route": { "server": "playwright" }
        }
      ]
    },
    "coding": {
      "rules": [
        { "match": { "stage": ["coding"], "tool": ["mcp__*"] }, "route": { "server": "by-prefix" } }
      ]
    }
  },
  "workspaceOverrides": {
    "f:\\github\\myproj": { "enabledRuleSets": ["coding", "testing"], "extraServers": ["docs"] }
  },
  "default": { "stageRules": { "coding": ["coding"], "qa": ["testing"] } }
}
```

匹配维度（`match` 内全部为与关系，数组为或关系，支持 glob）：

| 维度 | 取值 | 来源 |
| --- | --- | --- |
| `workspace` | 工作区路径 glob | 调用方传入的 `workspacePath`，或 `X-McpBus-Workspace` 头 |
| `conversationId` | 会话 id glob | 调用方传入 / IDE 上下文 |
| `stage` | `coding` / `qa` / `any` | 由 Server 按"调用归属"推导：调用方传了 `conversationId` 且该会话当前 Run 为 `QA_RUNNING` → `qa`；QA 执行器启动的上游 MCP 调用（请求头 `X-McpBus-JobId` 属于进行中的 QA job）→ `qa`；其余任务阶段 → `coding`。`_stage` 显式覆盖只接受 Server 内部来源（Proxy/Desktop 凭 token），模型不可用 |
| `tool` | 原始工具名 glob | 路由器收到的请求 |
| `server` | 上游名 | 已有上游 |
| `issue` | 任务 id / label glob | 无上下文时为空，不参与匹配 |

路由目标 `route`：

- `{ "server": "<name>" }`：转发到指定上游（工具名原样或按上游 `tools` 规则改名）；
- `{ "server": "by-prefix" }`：按工具名前缀匹配上游（`mcp__<server>__<tool>`、`<server>__<tool>`、`<server>.<tool>`）——用于把原来 IDE 里多个 mcp server 的调用平滑迁过来；
- `{ "builtin": "<tool>" }`：转给 McpBus 内置业务工具（允许规则把某个外部名别名到内置工具）；
- `{ "deny": true }`：明确屏蔽（优先级高于允许，用于给测试阶段屏蔽危险工具，如 `Write`/`Edit` 类 MCP 工具）。

**回退**：没有命中任何规则时 → `ROUTE_NO_MATCH`（默认，不静默转发）；可配 `"fallback": "by-prefix"` 恢复宽松行为。
**优先级**：`deny` > 显式 `server` 规则 > `by-prefix` > 回退；同名工具冲突时按规则顺序取第一个；每个上游工具在 `tools/list` 中只出现一次（名字冲突时记录并告警）。

### 9.3 工具目录与可见性

- 启动时（或首次需要时）对每个 `lazy` 上游做 `initialize` + `tools/list`，缓存目录（名称、描述、inputSchema、hash）到 SQLite；`notifications/tools/list_changed` 或 `POST /api/mcp/refresh` 时刷新；上游不可用则沿用上次缓存并在 `GET /api/mcp/upstreams` 里标红。
- 对模型暴露的 `tools/list` = 内置业务工具 + 所有规则**可能命中**（不按当前 stage 过滤，因为 MCP 客户端在会话开始时就拉取工具列表）的外部工具，再按 `tools.mode`（`all/allowlist/regex`）裁剪。描述前缀写明来源，如 `[playwright] browser_navigate — ...`；总数量超过 `maxExposedTools`（默认 40）时按规则顺序截断并记录告警。
- 对 `tools/call`：先按规则解析目标（§9.2），再转发；若目标属于尚未启动的上游，先启动（受 `startupTimeoutMs` 约束），再调用。
- 上游返回 `isError`/异常时，把上游错误文本包装成 `[<server>] <原文>` 返回给模型，不抛出到 MCP 层；上游进程崩溃记一次 health，>3 次/5 分钟熔断降级（仅返回错误，直到 `refresh` 或冷却 60 s 后半开）。

### 9.4 Proxy 侧汇总（透传）

- Proxy **不缓存**工具目录：每次 `tools/list` 都转发给 Server 的 `/mcp`，Server 从内存中的当前规则（启动时加载）生成清单；因此本机/远程行为一致，也不存在"Proxy 和 Server 版本不一致"的问题。清单可选缓存（`--cache-tools-ms`，默认 0=不缓存），仅用于减少重复请求。
- **为什么由 Server 持有上游连接**：多个 IDE 窗口共享一个上游进程池，避免每个窗口起一份 `playwright`；QA 阶段的 `${jobId}` 等上下文也只有 Server 知道。

### 9.5 两种形态都支持

| 形态 | 做法 | 适用 |
| --- | --- | --- |
| **A. Proxy 汇总**（主） | IDE `mcp.json` 只挂 `mcpbus` → Proxy 透传 → Server 按规则路由，外部 MCP 由 Server 进程池启动 | 本地内置 Desktop（默认）与远程 Server |
| **B. 配置生成** | `mcpbus render-mcp-config --workspace <path> --stage qa` 输出一份可直接写进 IDE `mcp.json` 的配置（含业务工具 + 指定外部 MCP）；`--write <path>` 可直接写，`--out` 打印，IDE 重启后生效 | 用户不想挂 Proxy、或 IDE 原生多 MCP 更顺手时 |

两种形态共用同一份 `servers.json/rules.json`（B 只读取规则，不启动上游）；B 注意：生成的 `mcp.json` 里外部 MCP 是 IDE 自己起的进程，**不经过 Server 的调用审计**，且 `stage` 维度在 IDE 侧无法表达（生成时按指定 stage 固定），所以 B 建议用于"长期稳定、不区分 stage"的场景。CLI 也可 `mcpbus rules render --stage qa` 输出 B 形态 JSON（供脚本集成）。

### 9.6 生效策略（不做热更新）与鉴权安全

- `servers.json` 里的密钥只写在这里（不进日志）；`GET /api/mcp/upstreams` 永远不返回 header/env 值，只返回名称与是否已配置。
- 上游 stdio 进程的 `cwd` 默认 `${workspace}`；QA 阶段可配置 `cwd: "${jobWorkDir}"` 把外部测试 MCP 放到隔离工作目录。
- Proxy 与 Server 之间的本机 token 存 `<DataDir>/server.token`；`mcp.json` 里不写 token（Proxy 自动读）。远程部署必须配置 token，见 §4.2。
- 规则**不做热更新**：`PUT /api/rules` 写文件后 Server 记录 `rules.saved` 并提示重启；重启后生效的规则在 `GET /api/rules` 和 Desktop 规则页显示生效时间。规则文件在启动时解析，解析失败时启动报错并拒绝启动（fail fast），不做"保留旧版"的静默降级——以免用户以为改了规则。

### 9.7 外部 MCP 的几种典型配置

| 场景 | 配置 |
| --- | --- |
| QA 阶段用项目的 test-runner MCP 跑测试 | `servers.json` 加 `test-runner`（`allowlist: ["run_tests","get_failure_report"]`）；`rules.json` 的 `ruleSets.testing` 匹配 `stage=qa` + 工具名；`ruleSets.coding` 不含它，写代码时模型看不到 |
| QA 阶段用浏览器 MCP | `playwright` 懒启动，仅 `ruleSets.testing` 暴露；`tools.mode: allowlist` 限制到读/截图类，不给写文件类 |
| 以前直接挂在 IDE 里的多个 MCP 迁到总线 | 把 IDE `mcp.json` 里的 `mcpServers` 原样粘进 `servers.json`，加 `by-prefix` 规则；IDE 只保留 `mcpbus` |
| 测试阶段屏蔽危险工具 | `ruleSets.testing.rules` 顶部加 `{ "match": { "stage": ["qa"], "tool": ["mcp__git__push", "mcp__fs__write_file"] }, "route": { "deny": true } }` |
| 某项目专属 MCP | `servers.json` 里 `cwd: "${workspace}"` + `rules.json` 的 `workspaceOverrides` |
| 不给 QA 进程用用户全局 MCP | `CodeBuddyHeadlessRunner` 用 `--mcp-config <job>/qa-mcp.json --strict-mcp-config`，由 Server 按规则生成（§7.1） |

---

## 10. 界面（McpBus.Desktop / 复用 CodeBuddyDesk）

### 10.1 形态选择（已定）

**Desktop 内置 Server**（决定 1）：在现有 CodeBuddyDesk 工程上加一个"总线"页签，进程内托管 `McpBus.Server`（Kestrel 监听 `127.0.0.1:5188`），IDE 管道连接由 Server 持有，Desk UI 通过进程内引用读 `DeskModel`/事件；`mcpbus` Proxy 连的就是它。整个程序就是"服务器（带 UI）"。

- **界面技术栈（已定，决定 9）**：沿用 `F:\github\aitools\codebuddy-desk\CodeBuddyDesk` 当前实际使用的 **AwAUI**——`AwAUI` 元包（0.2.26）+ `AwAUI.Desktop.Windows`（Win32 窗口 + Direct3D 11，失败退回软件光栅，仅 win-x64）+ `AwAUI.Arc.Markdown`（0.1.17），新页面/控件用 **`AwA.Arc` 控件集**（`using AwA.Arc;`）编写，不引入 Avalonia/WPF/WinUI。**所有工程统一 `net10.0`，不使用 AOT**（已实测：AwAUI 0.2.26 的 NuGet 包提供 `net10.0` 资产，`McpBus.Desktop` 直接以 `net10.0` 编译通过）。
- **界面无头验证（已落地）**：`McpBus.Desktop --uicheck` 使用 `AwAUI.Headless` 无头包（`AwAppBuilder.Create().UsePlatform(new AwAUI.Headless.HeadlessPlatform())`）跑完界面冒烟，在输出目录生成 `uicheck.log`（各窗口 `Opened`/`Closed` 与检查结果）和 `uicheck.png`（渲染截图）；Win32 与 Headless 两种平台均已实跑验证，中文渲染正常。

- 远程部署时（决定 1 的第二句）：同一套代码以"无 UI Server"运行（`McpBus.Server.exe` 或 Desktop `--headless`，Windows 服务/计划任务/容器），本机 IDE 只配 `McpBus.Proxy --server https://... --token ...`（透传，§4.2）；IDE 事件转发用 Proxy 的 `--ide-bridge` 可选旁路。
- 若检测到已有独立 Server 在跑（`server.lock`），Desktop 以 `--attach <url>` 形式连过去，不再自起。
- Desk 现有能力（实例标签页、会话、消息归一化、审批/提问/发送、3 秒扫描）全部保留；其底层（`IdeConnection`、`DeskModel`）抽到 `McpBus.Ide` 供 Server 共用。

### 10.2 主要页面

| 页面 | 内容 |
| --- | --- |
| 实例/会话（现有） | 不变；会话 tab 上已有 ⚠ 计数、出错标记；增加"QA 中"徽标 |
| 总线总览 | 工作区 × Run 看板：Run 状态、当前 issue、QA job 结果/耗时、最近事件；点击 Run 看 QA 报告全文与门禁 verdict；操作：重试、放弃、手动领取、推送任务 |
| 阻塞项 | 所有会话的待审批/待提问/报错聚合；审批卡片复用现有详情反查（命令用等宽框）；提问卡片复用三态 |
| 规则/MCP | `servers.json` 列表（名称、类型、健康、工具数、启用/停止）、`rules.json` 规则集编辑（表格式：stage/workspace/tool → server/deny）、"试算"输入 `(工作区, stage, 工具名)` 得到命中的规则（调试路由非常实用）、工具总览（当前暴露给模型的工具清单）、**"已保存，重启后生效"提示 + 重启按钮**（规则不做热更新） |
| 设置 | 数据目录、QA 执行器 profile（`codebuddy` 路径/模型/超时/测试目录规则/预算、Cline 备选基础目录）、自动推进模式与限额（默认 `on`）、指纹检测开关与模式（`gate.useFileFingerprint` / `gate.fingerprintMode: full|git`）、token（远程） |

### 10.3 安全与权限

- 内置模式 Server 只监听 loopback；HTTP 写操作需要本机 token（Desktop 进程内调用免 token）。
- 远程模式必须配置 token/账号（§4.2）；非 loopback 绑定拒绝无认证启动。
- 审批自动放行只有显式白名单规则才生效（§6.6）；默认全人工。
- 日志：`log.txt`（沿用 Desk 的轮转/崩溃钩子）+ `qa_reports/` 全文 + 调用审计表；消息抓包沿用 `messages.log`。
- 内嵌 bds-server 的认证沿用 BeadSharp（`users.json` PBKDF2，`/v1/rpc` 用 HTTP Basic + `X-BeadSharp-Project`）。

---

## 11. 非功能需求

| 项 | 要求 |
| --- | --- |
| 并发 | 不同工作区、不同会话：读写互不阻塞；同工作区：QA/关单/认领串行（写锁），任务数据通过内嵌 Core 串行写入（`IssuesLock`） |
| 时延 | `tools/list`（含路由清单）< 200 ms（Server 内存目录）；`delegate_testing` 等到结论返回（最长 5 分钟，期间可 SSE 看进度） |
| 超时 | QA 300 s 默认（可配到 15 分钟，mcp.json/Proxy 同步调大）；路由 `tools/call` 默认 120 s 可配 |
| 健壮性 | Server 重启后恢复 Run，残留执行器按 `MCPBUS_JOB` 环境变量/进程树清理；上游 MCP 崩溃熔断；规则文件启动时 fail fast |
| 兼容性 | **全部工程目标 `net10.0`，不使用 AOT**（JIT 发布，不设 `PublishAot`/`PublishTrimmed`）；JSON 用源生成；Windows 优先，路径处理用 `Path.GetFullPath` + 大小写不敏感比较；内嵌 BeadSharp Core 保持 `bds --json` 契约 |
| 可观测 | SSE 事件流 + `messages.log`/`log.txt` + QA 报告归档 + 审计表；`--selfcheck` 自检开关（沿用 Desk 的 `--xxxcheck` 习惯） |
| 成本控制 | QA 用便宜模型（`codebuddy --model deepseek-v4.1-flash` 等，`--max-turns` 限制）；单 Run 重试上限、每小时自动推进上限、QA 输出截断 |
| 代码改动检测 | `gate.useFileFingerprint` 开关（默认开）；`gate.fingerprintMode: "full"`（文件清单大小+mtime，默认）/ `"git"`（`git status/diff` 增量，大仓库快），见 §6.3-4 |

---

## 12. 工程结构（建议）

```
src/
  McpBus.Shared/        DTO、错误码、JSON 上下文
  McpBus.Ide/           (从 CodeBuddyDesk 抽取) 扫描、管道连接、消息归一化、状态判定、bds ready
  McpBus.Issues/        内嵌 BeadSharp.Core（src/BeadSharp.Core 源码并入）+ ITaskService 封装
  McpBus.Executors/     IAgentExecutor + CodeBuddyHeadlessRunner(默认) / ClineRunner / ShellRunner
  McpBus.Router/        上游 MCP 客户端（stdio/http）、工具目录、规则匹配、/mcp 端点
  McpBus.Core/          状态机、门禁、调度、WorkspaceGate、存储（SQLite）
  McpBus.Server/        Minimal API 宿主（Desktop 进程内托管，或 --headless 独立宿主）
  McpBus.Proxy/         stdio MCP 透传（--server / --token / --ide-bridge）
  McpBus.Cli/           mcpbus 命令（含 render-mcp-config）
desktop/                （复用 F:\github\aitools\codebuddy-desk\CodeBuddyDesk：AwAUI + Arc 控件集，内置 Server + 总线页签；目标 net10.0，非 AOT）
tests/
  McpBus.Tests/         状态机、门禁、指纹、规则匹配、Proxy 透传（用假 Server）、JsonContract
  McpBus.Router.Tests/  用内存 MCP 假上游测路由
  McpBus.Ide.Tests/     扫描/增量同步/消息归一化（从 Desk 自检逻辑迁来）
docs/                   本文件、ADR、协议附录
```

---

## 13. 一期范围（P1 最小闭环，已锁定）

一期**只做三件事**，其余（MCP 汇聚路由、自动推进、远程形态、完整的 Run 状态机与 QA 执行器演进等）留到后续阶段（见 §13.1 路线图 M2 之后）：

| # | 一期事项 | 做法 | 验收（可观察） |
| --- | --- | --- | --- |
| 1 | **把 `bds` 包成 MCP** | 新写一个程序、换个名字（不叫 bds），在 CodeBuddy IDE 的 `mcp.json` 里挂 `mcpbus`（`McpBus.Proxy`，stdio ⇄ HTTP 透传）。工具就是 bds 的任务读写（`beads_get_next_task` / `beads_show_task` / `beads_close_task` / `beads_create_task` / `beads_add_comment` 等，§8 工具表去掉 QA 相关）。**实现是调用一个 HTTP 接口**：Proxy 不碰 SQLite、不跑 `bds.exe`，只把 MCP 请求转给**我们自己的 Server**（`McpBus.Server` 的 `/mcp` 或 `/api/*`，JSON-RPC over HTTP；**不是**独立的 `bds-server`——其功能与代码在一期直接并入 `McpBus.Server`，§8.4），由 Server 侧调内嵌 BeadSharp Core | IDE 里模型能列出并调用 `mcpbus` 工具；`beads_get_next_task` 能领到任务、`beads_close_task` 能关单；Proxy 只做 HTTP 转发，不直接读写 `.bdsharp/` |
| 2 | **让 CodeBuddy IDE 在"需要测试的地方"调用我们的 MCP** | 提供 `delegate_testing` 工具并把它写进项目规范/提示词（`CODEBUDDY.md`/`AGENTS.md` 托管块，§7.1）：模型完成编码后**必须**调用 `delegate_testing` 委托 QA；一期先走最简执行器（默认 `CodeBuddyHeadlessRunner` 最小参数，Cline 作备选，`ShellRunner` 兜底，§7.1），报告精简返回给模型。门禁在 `beads_close_task` 里先行生效（未通过 QA 不得关单）。**一期不要求 Run 状态机完整落地**：`delegate_testing` 可先对当前工作区"最近被领取/最近活跃"的 issue 做委托，verdict 记库供门禁查询；Run 化在 M2 再做（即一期在 `NO_ACTIVE_RUN` 契约上取"有当前 issue 即继续"的宽松版，见 §6.3 第 1 步） | 一个真实工作区：改代码 → `delegate_testing` → 返回报告 → 通过后 `beads_close_task` 成功、未通过时被拒 |
| 3 | **沿用各自的现有功能** | CodeBuddyDesk 现有能力（实例/会话/审批/提问/自动继续等）**原样保留**；`bds-server` 的功能和代码**直接合并进 `McpBus.Server`**（§8.4），其既有端点（`/health`、`/v1/context`、`/v1/projects`、`/v1/rpc` 等）由 `McpBus.Server` 原样暴露（不做反向代理，不再单独部署 bds-server）。一期不做原则性改造、不做迁移重写 | Desk 原有自检 `--scancheck/--convcheck/--errorcheck` 通过；bds-server 既有 HTTP 客户端把地址指向 `McpBus.Server` 后能连上 |

一期明确**不做**：外部 MCP 汇聚路由（形态 A/B）、自动推进、代码指纹/`full|git` 开关、远程 `--headless` + `--ide-bridge`、桌面新增总线页签（只保留现有页签）。这些在后续里程碑再做，不阻塞一期。

---

## 13.1 实施路线图（P1 之后的完整路线）

| 阶段 | 内容 | 验收 |
| --- | --- | --- |
| **P1（一期）** | **即 §13 的三件事**：包装 bds 为 MCP（新程序 `McpBus.Proxy`、换名 `mcpbus`、Proxy 走 HTTP 透传，**HTTP 端就是我们自己的 `McpBus.Server`**）；`bds-server` 的功能和代码**直接合并进 `McpBus.Server`**（§8.4）；IDE 在需要测试处调用 `delegate_testing`（+ 关单门禁）；CodeBuddyDesk 现有功能保留 | IDE 里调用 `mcpbus` 工具完成"领任务 → 编码 → delegate_testing → 通过后关单"；Desk 既有自检通过；bds-server 既有端点由 `McpBus.Server` 原样提供 |
| M0 骨架 | 解决方案、`Shared`、`Proxy` 透传（`/mcp`）、`Server` 内置宿主 + `/api/status` + 文件锁 + token（P1 已覆盖大半） | IDE 经 Proxy 连上内置 Server 并返回 `mcpbus_status` |
| M1 IDE 适配 | 从 CodeBuddyDesk 抽 `McpBus.Ide`；Server 发现实例/会话、推送状态、审批/提问/发送 API；Desktop 内置 Server | 与 Desk 现有自检 `--scancheck/--convcheck/--errorcheck` 对齐通过 |
| M2 任务与门禁 | **（一期已并入：BeadSharp Core/Server 源码与 `/v1/rpc` 端点、`McpBus.Issues`、`beads_*` 工具、一期门禁）**；本阶段补齐：Run 状态机（严格 `NO_ACTIVE_RUN`）、SQLite 持久化、指纹检测（含 `full/git` 开关）、审批/权限流转 | 未 QA 关单被拒；QA 后改代码关单被拒；通过后可关单；任务历史里可见原因 |
| M2.5 内嵌 bds-server 加固 | 独立的 `bds-server` 部署退役；`McpBus.Server` 上的 bds-server 端点兼容层补测试（`/health`、`/v1/context`、`/v1/projects`、`/v1/rpc`，Basic + `X-BeadSharp-Project`、`X-Api-Key`、PBKDF2 缓存），`ProjectRegistry` 共享库路径解析 | 原 `bds-server` 客户端回归用例（指向 `McpBus.Server`）全部通过 |
| M3 QA 执行器 | `CodeBuddyHeadlessRunner`（`codebuddy -p --json-schema --no-session-persistence --strict-mcp-config`）+ 越界检测 + 报告解析；`delegate_testing` | 一个真实工作区：改代码 → delegate → 失败 → 修复 → 通过 → 关单 |
| M4 MCP 汇聚 | `servers.json`、上游客户端池、`rules.json`、`stage=qa/coding`、路由 & 试算 API、`/mcp` 清单；`render-mcp-config`（形态 B） | 测试阶段能看到外部 test-runner/playwright 工具，编码阶段看不到；deny 生效；两种形态可用 |
| M5 自动推进 | 自动领取 + 推送、保护策略、阻塞项感知；默认 `on` | 连续 3 个任务无人值守闭环；冷却/限额/重复保护触发 |
| M6 远程形态 | `--headless` Server、Proxy `--ide-bridge`、HTTPS+token（兼容端点 P1 已随 bds-server 并入提供） | 本机只有 Proxy、Server 在另一台机器时端到端跑通 |
| M7 桌面与 CLI 打磨 | CodeBuddyDesk 总线页签（总览/阻塞项/规则/MCP 试算/重启生效）、`mcpbus` CLI、审计、崩溃恢复、成本统计、`CODEBUDDY.md` 模板 | 自检脚本全绿 |

---

## 14. 已确认决定（用户拍板）

| # | 问题 | 决定 |
| --- | --- | --- |
| 1 | UI/Server 形态 | **Desktop 内置 Server**；同时写一套**透传 Proxy**，以后可把 Server 部署到远程机器、本机只留 Proxy |
| 2 | `bds` 访问方式 | **把 `bds-server`（BeadSharp）功能直接合并进 McpBus**，进程内调用 Core，不再单独部署/子进程调用（§8.4） |
| 3 | QA 执行器 | 有非交互 CodeBuddy CLI（`E:\misedat\shims\codebuddy.exe` / `cbc.exe`，`-p`/`--output-format` 等，§7.1），作为 `CodeBuddyHeadlessRunner` 默认执行器；Cline 保留为备选；`ShellRunner` 保留为兜底 |
| 4 | "无活动 Run 时 `delegate_testing`" | 暂不做：**必须先有活动 Run**，否则 `NO_ACTIVE_RUN`（§8 工具表） |
| 5 | `mcpbus` 汇聚形态 | **两种都支持**：A. Proxy 透传汇总；B. `render-mcp-config` 生成 `mcp.json`（§9.5） |
| 6 | 规则热更新 | **不需要**：改了 `servers.json`/`rules.json` 保存后重启生效，界面给出提示与重启按钮（§9.6） |
| 7 | 自动推进默认值 | **默认 `on`**（`auto` 模式）；保护策略照旧生效（冷却/限额/重复/阻塞项） |
| 8 | 代码改动检测 | 增加开关：`gate.useFileFingerprint`（开/关）与 `gate.fingerprintMode: full | git`（§7.2-6、§11） |
| 9 | 技术栈 | **统一 `net10.0`，不使用 AOT**（JIT 发布，不设 `PublishAot`/`PublishTrimmed`）；桌面界面用 `CodeBuddyDesk` 现用的 **AwAUI + `AwA.Arc` 控件集**（`AwAUI` 0.2.26 / `AwAUI.Desktop.Windows` / `AwAUI.Arc.Markdown` 0.1.17），不用 Avalonia/WPF/WinUI（§10.1、§12） |
| 10 | 产品定位 | **顶层任务编排管理调度 + 被现有 IDE 的 MCP 调用**：双向——既由 McpBus 主动编排（领任务、推送给 IDE 会话、审批应答、自动推进），也由 IDE Agent 经 `mcpbus` 工具按需调用（§1、§8.1 调用方向说明） |
| 11 | 一期范围 | **只做三件**（§13）：1) 把 bds 包成 MCP——另写程序、换名，IDE 里直接调，**底层调用我们自己的 Server 的 HTTP 接口**（Proxy 透传，不碰 SQLite/不起 `bds.exe`；bds-server 的功能与代码一期直接合并进 `McpBus.Server`）；2) 让 IDE 在需要测试的地方调用我们的 MCP（`delegate_testing` + 关单门禁）；3) CodeBuddyDesk 现有功能保留 + bds-server 现有端点由 `McpBus.Server` 原样提供 |
| 12 | 新程序命名 | 确认："另写个程序、换个名字"就是 **`McpBus.Proxy`**（目录/工程名），对外在 IDE 里统一挂名 **`mcpbus`**；它同时承担"把 bds 包成 MCP"的职责（一期核心） |
| 13 | 一期 HTTP 接口 | 确认：是**我们自己的 `McpBus.Server`**（`127.0.0.1:5188` 的 `/mcp` 或 `/api/*`），**不是**现有 `bds-server`；`bds-server` 的功能和代码在一期**直接合并**进 `McpBus.Server`（源码并入，§8.4），不再独立部署、不做反向代理 |

### 仍待确认（不阻塞开工）

1. `Desktop --headless` 作为 Windows 服务/计划任务，还是容器部署？远程模式 IDE 事件是否需要 `--ide-bridge` 旁路（若远程只做 MCP 汇聚+任务+QA，可以先不做 IDE 审批转发）。
2. 自动推进默认 `on` 时，是否同时把 `autoContinue`（Desk 原有的"发继续"）保留且默认 off，避免两条自动推送打架？（建议：McpBus 自动推进接管后 Desk 的 `autoContinue` 默认关闭）
3. QA 默认便宜模型选 `deepseek-v4.1-flash` 还是 `glm-5.3-flash`？`--max-turns` / `--effort` 默认值？
4. BeadSharp 源码并入方式：保留原 `BeadSharp.Core` / `BeadSharp.Server` 目录按源码复制（便于同步上游），还是以 NuGet 子模块/链接文件方式引入（仓库更小）？
5. ~~AwAUI 0.2.26 是否提供 `net10.0` 资产~~ 已确认：提供 `net10.0` 资产，Desktop 直接以 `net10.0` 编译通过；`--uicheck` 用 `AwAUI.Headless.HeadlessPlatform` 无头验证（§10.1）。
6. ~~新程序命名~~ 已确认（决定 12：`McpBus.Proxy`，对外 `mcpbus`）。
7. ~~一期 HTTP 接口~~ 已确认（决定 13：我们自己的 `McpBus.Server`；bds-server 一期直接并入）。
