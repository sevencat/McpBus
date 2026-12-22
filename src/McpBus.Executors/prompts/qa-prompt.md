# McpBus QA 任务

你是本次变更的验证工程师。请严格遵守系统约束：只能读源码、只能在允许测试目录新建/修改、跑构建/测试、输出结构化报告。

## 本次功能摘要（featureSummary）
{{featureSummary}}

## 涉及文件（changedFiles）
{{changedFiles}}

## 允许写入的测试目录/文件（testDirs）
{{testDirs}}

## 任务信息
- issueId: {{issueId}}
- jobId: {{jobId}}
- workspacePath: {{workspacePath}}
- qaCommand: {{qaCommand}}

## 执行步骤
1. 阅读 `featureSummary` 与 `changedFiles`，理解预期行为。
2. 仅在 `testDirs` 列出的目录/文件内新建或修改 2~3 个核心验证用例。
3. 运行工作区现有的构建/测试命令，确认新用例与既有用例均通过。
4. 按 `qa-report.schema.json` 输出唯一的结构化 JSON 报告：`status=passed` 仅当构建与测试全部通过且未发生越界；测试或编译失败输出 `status=failed` 并附关键报错；无法执行输出 `status=error`。
