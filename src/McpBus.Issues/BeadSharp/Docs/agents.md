<!-- bds-agent-instructions-v1 -->

## 任务追踪（BeadSharp / `bds`）

本项目用 `bds`（BeadSharp，bd 兼容的轻量任务追踪器）管理任务、依赖与进度，状态存放在 `.bdsharp/`（`bdsharp.db` 加 `issues.jsonl` 导出） [0.1.1]。
- **严禁**手工编辑 `.bdsharp/` 里的任何文件，也不要操作旧的 `.beads/` 目录 [0.1.1]。
- **单一事实来源**：所有待办与拆分均记录在 `bds` 中，不要在工作区额外创建 `TODO.md` 或临时进度清单。
- **非交互执行**：在终端调用 `bds` 或 git 命令时，优先使用非交互参数（如 `-y` / `--force` / `--reason`），避免脚本卡在确认提示。

### 常用命令速查
- `bds ready` — 查看无阻塞的可执行任务（每次会话起点） [0.1.1]
- `bds list --status=open` / `bds show <id>` / `bds search "<文本>"` — 查询与检视详情 [0.1.1]
- `bds create "<标题>" -t <task|bug|feature|epic> -p <0-4> --description "..."` — 创建新任务
- `bds update <id> --status in_progress` — 认领任务 [0.1.1]
- `bds close <id> --reason "完成内容与验证结果"` — 验收通过后关闭任务 [0.1.1]
- `bds dep add <被阻塞ID> <阻塞ID>` — 建立阻塞依赖关系（支持 `--parent <epic-id>` 归属史诗任务） [0.1.1]
- `bds sync --flush-only` — 刷新 `.bdsharp/issues.jsonl` 导出文件，确保可随代码暂存 [0.1.1]
- `bds prime` — 打印完整、实时的工作流与拆分规范上下文 [0.1.1]

### 自动拆分与依赖规则
- **超大任务拆分**：单次任务若涉及超过 32 个独立文件修改、跨模块重构或预计耗时过长，先拆分为一个 `epic` 和多个原子子任务（单任务单会话可闭环），用 `bds dep add` 排好顺序后再从首个无阻塞子任务开始执行 [0.1.1]。
- **执行中发现新问题**：开发过程中顺带发现的 Bug 或重构项，不要在当前任务里强行顺手改完；立即 `bds create` 建新单并记录依赖，保持当前任务边界纯粹。

### 快捷执行指令（“继续” / “go”）

当用户仅回复“继续”、“go”、“continue”或“next”时，无需二次确认，严格按以下闭环执行单任务：

1. **检查断点**：运行 `bds list --status=in_progress`；若存在进行中任务，执行 `bds show <id>` 读取上下文并继续完成 [0.1.1]。
2. **领取新任务**：若无进行中任务，运行 `bds ready`；若队列为空，列出当前被阻塞的任务 ID 及阻塞原因后停止 [0.1.1]。
3. **认领并评估**：执行 `bds update <id> --status in_progress` 并 `bds show <id>` 通读完整需求；若体量过大，按“自动拆分规则”拆解后执行第一个子任务 [0.1.1]。
4. **编码与验证**：完成实现后，必须运行项目编译与相关测试（确认无新增编译错误或测试失败）。
5. **关闭与刷新导出**：验证通过后立即执行 `bds close <id> --reason "改动摘要与测试通过情况"`，并运行 `bds sync --flush-only` 同步最新状态到 `.bdsharp/issues.jsonl` [0.1.1]。
6. **暂存并汇报**：将本次改动的代码与 `.bdsharp/issues.jsonl` 执行 `git add`，输出简明汇报（含任务 ID、改动文件、验证结果与下一步建议）。**严禁执行 `git commit` 或 `git push`**，停下等待用户确认 [0.1.1]。

详细命令与拆分规则见 `bds prime` [0.1.1]。

<!-- end-bds-agent-instructions -->
