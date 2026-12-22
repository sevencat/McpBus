using AwAUI.UI;
using McpBus.Shared;

namespace McpBus.Desktop;

/// <summary>
/// 主界面（设计 §10 / §11）：顶栏标题 + 状态徽标，工具栏（刷新 / 领任务 / 新建任务），
/// 左侧工作区列表，右侧当前任务 + 新建任务 + 日志，底部状态行。
/// </summary>
internal static class DeskView
{
    private static string _newTitle = "";
    private static string _newDesc = "";
    private static string _wsPath = "";
    private static string _lastMessage = "";

    public static Node BuildRoot(McpDeskState state) => Ui.Box("desk-root",
        BuildHeader(state),
        BuildToolbar(state),
        Ui.Box("desk-body",
            BuildWorkspaces(state),
            BuildMain(state)),
        BuildStatus(state));

    private static Node BuildHeader(McpDeskState state) => Ui.Box("desk-header",
        Ui.Txt("McpBus", "desk-title"),
        Ui.Txt("任务编排 · 测试门禁 · MCP 入口", "desk-muted"),
        Ui.Spacer(),
        Ui.Txt(state.Running ? $"内嵌服务已运行 · {state.Url}" : "内嵌服务未启动", "desk-badge"));

    private static Node BuildToolbar(McpDeskState state) => Ui.Box("desk-toolbar",
        Ui.Btn("刷新", () =>
        {
            state.Refresh();
            _lastMessage = "已刷新";
            Redraw(state);
        }, "desk-tool-btn"),
        Ui.Btn("领取下一个任务", () =>
        {
            _lastMessage = state.NextTask();
            Redraw(state);
        }, "desk-tool-btn", accent: true),
        Ui.Btn("新建示例任务", () =>
        {
            _lastMessage = state.CreateTask("新任务 " + DateTime.Now.ToString("HH:mm:ss"), "由桌面壳创建");
            Redraw(state);
        }, "desk-tool-btn"),
        Ui.Spacer(),
        Ui.Txt(string.IsNullOrEmpty(_lastMessage) ? "就绪" : _lastMessage, "desk-muted"));

    private static Node BuildWorkspaces(McpDeskState state)
    {
        var card = new Div { Class = "desk-card desk-shrink" };
        card.Children.Add(Ui.Txt("工作区", "desk-card-title"));
        card.Children.Add(Ui.Divider());
        card.Children.Add(Ui.Row(
            Ui.Input(_wsPath, v => _wsPath = v, "工作区目录路径", "desk-input desk-grow"),
            Ui.Btn("添加", () =>
            {
                if (!string.IsNullOrWhiteSpace(_wsPath))
                {
                    _lastMessage = state.AddWorkspace(_wsPath.Trim());
                    if (_lastMessage.StartsWith("已添加", StringComparison.Ordinal)) _wsPath = "";
                    Redraw(state);
                }
            }, "desk-tool-btn")));

        if (state.Workspaces.Count == 0)
        {
            card.Children.Add(Ui.Txt("还没有工作区：填一个目录后点「添加」。", "desk-muted"));
        }
        else
        {
            foreach (var ws in state.Workspaces)
            {
                var stats = state.Stats.FirstOrDefault(s => string.Equals(s.Path, ws.Path, StringComparison.OrdinalIgnoreCase));
                card.Children.Add(Ui.Box("desk-ws-item",
                    Ui.Txt(ws.Project, "desk-ws-name"),
                    Ui.Txt(ws.Path, "desk-muted"),
                    stats is null
                        ? Ui.Txt("", "desk-muted")
                        : Ui.Txt($"就绪 {stats.Ready} · 进行中 {stats.InProgress} · 阻塞 {stats.Blocked} · 已关 {stats.Closed} / 共 {stats.Total}", "desk-muted")));
            }
        }

        return card;
    }

    private static Node BuildMain(McpDeskState state)
    {
        var col = new Div { Class = "desk-col desk-grow" };

        var activeCard = new Div { Class = "desk-card" };
        activeCard.Children.Add(Ui.Txt("当前任务", "desk-card-title"));
        activeCard.Children.Add(Ui.Divider());
        activeCard.Children.Add(state.ActiveIssue is null
            ? Ui.Txt("暂无进行中的任务：点「领取下一个任务」开始。", "desk-muted")
            : Ui.Row(
                Ui.Txt(state.ActiveIssue.Id, "desk-issue-id"),
                Ui.Txt(state.ActiveIssue.Title, "desk-issue-title"),
                Ui.Txt($"优先级 P{state.ActiveIssue.Priority}", "desk-issue-priority")));
        activeCard.Children.Add(Ui.Divider());
        activeCard.Children.Add(Ui.Txt("新建任务", "desk-card-title"));
        activeCard.Children.Add(Ui.Row(
            Ui.Input(_newTitle, v => _newTitle = v, "标题", "desk-input desk-grow"),
            Ui.Btn("创建", () =>
            {
                _lastMessage = state.CreateTask(_newTitle, _newDesc);
                if (_lastMessage.StartsWith("已创建", StringComparison.Ordinal)) { _newTitle = ""; _newDesc = ""; }
                Redraw(state);
            }, "desk-tool-btn", accent: true)));
        activeCard.Children.Add(Ui.Input(_newDesc, v => _newDesc = v, "描述（可选）", "desk-input desk-grow"));
        col.Children.Add(activeCard);

        var log = new Div { Class = "desk-log" };
        log.Children.Add(Ui.Txt("日志", "desk-card-title"));
        foreach (var line in state.LogLines.Skip(Math.Max(0, state.LogLines.Count - 12)))
        {
            log.Children.Add(Ui.Txt(line, "desk-log-line"));
        }
        col.Children.Add(log);

        return col;
    }

    private static Node BuildStatus(McpDeskState state) => Ui.Box("desk-status",
        Ui.Txt($"数据目录: {state.DataDir}", "desk-status-line"),
        Ui.Txt($"token: {(state.Token is null ? "(未生成)" : state.Token[..Math.Min(8, state.Token.Length)] + "…")}  端口: {state.Url}", "desk-status-line"));

    /// <summary>请求界面重绘（状态已由 McpDeskState.Refresh 更新，这里只触发根组件重建）。</summary>
    private static void Redraw(McpDeskState state)
    {
        DeskRootComponent.Last?.Invalidate();
    }
}
