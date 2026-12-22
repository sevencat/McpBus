using AwAUI.Text;
using AwAUI.Threading;
using AwAUI.UI;
using ButtonCtl = AwAUI.Controls.Button;
using TextBoxCtl = AwAUI.Controls.TextBox;
using UiText = AwAUI.UI.Text;

namespace McpBus.Desktop;

/// <summary>AwAUI 侧的小工具与全局样式表（CSS，flexbox 布局）。</summary>
internal static class Ui
{
    private static IDispatcher? _dispatcher;
    private static TextEngine? _textEngine;

    public static void AttachPlatform(IDispatcher dispatcher, TextEngine? textEngine)
    {
        _dispatcher = dispatcher;
        _textEngine = textEngine;
    }

    public static IDispatcher? Dispatcher => _dispatcher;

    public static string DefaultFontFamily =>
        _textEngine is { } engine && engine.DefaultFontFamilies.Count > 0
            ? string.Join(", ", engine.DefaultFontFamilies)
            : "(unknown)";

    public static void Post(Action action)
    {
        if (_dispatcher is { } dispatcher)
        {
            if (dispatcher.CheckAccess()) SafeRun(action);
            else dispatcher.Post(() => SafeRun(action));
            return;
        }

        SafeRun(action);
    }

    private static void SafeRun(Action action)
    {
        try { action(); }
        catch (Exception ex) { Console.Error.WriteLine("[ui] " + ex); }
    }

    public static IDisposable Every(int milliseconds, Action action)
    {
        var timer = new System.Threading.Timer(_ => Post(action), null, milliseconds, milliseconds);
        return new TimerHandle(timer);
    }

    private sealed class TimerHandle : IDisposable
    {
        private System.Threading.Timer? _timer;
        public TimerHandle(System.Threading.Timer timer) => _timer = timer;
        public void Dispose() => Interlocked.Exchange(ref _timer, null)?.Dispose();
    }

    public static void Shutdown()
    {
        Post(() =>
        {
            if (DeskApp.Window is { } window)
            {
                try { window.Close(); } catch { }
            }
            DeskApp.RequestExit();
        });
    }

    // ---- 节点简写 ----

    public static ButtonCtl Btn(string text, Action onClick, string? extraClass = null, bool accent = false, bool enabled = true, string? id = null)
    {
        var button = new ButtonCtl
        {
            Children = [new UiText(text)],
            OnClick = _ => onClick(),
            IsAccent = accent,
            IsEnabled = enabled,
        };
        if (id is not null) button.Id = id;
        if (extraClass is not null) button.Class = extraClass;
        return button;
    }

    public static UiText Txt(string? text, string? cls = null) =>
        new(text ?? string.Empty) { Class = cls ?? "desk-text" };

    public static Div Box(string cls, params Node?[] children) =>
        new() { Class = cls, Children = [.. children] };

    public static Div Col(params Node?[] children) =>
        new() { Class = "desk-col", Children = [.. children] };

    public static Div Row(params Node?[] children) =>
        new() { Class = "desk-row", Children = [.. children] };

    public static Div Spacer() => new() { Class = "desk-grow" };

    public static Div Divider() => new() { Class = "desk-divider" };

    public static TextBoxCtl Input(string value, Action<string> onChanged, string? watermark = null, string? cls = null, Action? onSubmit = null, string? id = null, bool multiline = false)
    {
        var box = new TextBoxCtl
        {
            Text = value,
            TextChanged = onChanged,
            Watermark = watermark,
        };
        if (id is not null) box.Id = id;
        if (cls is not null) box.Class = cls;
        if (multiline) box.AcceptsReturn = true;
        if (onSubmit is not null) box.OnSubmit = _ => onSubmit();
        return box;
    }
}

/// <summary>全局样式表（AwAUI CSS）。</summary>
internal static class DeskStyles
{
    public const string Css = """
        * { box-sizing: border-box; }

        .desk-root {
            width: 100%;
            height: 100%;
            display: flex;
            flex-direction: column;
            padding: 8px;
            gap: 6px;
            background-color: #F7F8FA;
            color: #1F1F1F;
            font-size: 13px;
            overflow: hidden;
        }

        .desk-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
        }

        .desk-col {
            display: flex;
            flex-direction: column;
            gap: 4px;
            min-width: 0;
        }

        .desk-grow { flex: 1 1 0; }
        .desk-shrink { flex-shrink: 0; }

        .desk-divider {
            height: 1px;
            margin: 2px 0;
            background-color: #E3E6EB;
            flex-shrink: 0;
        }

        .desk-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            padding: 8px 12px;
            border: 1px solid #E3E6EB;
            border-radius: 8px;
            background-color: #FFFFFF;
            flex-shrink: 0;
        }

        .desk-title {
            font-size: 16px;
            font-weight: 600;
            color: #1F1F1F;
        }

        .desk-badge {
            display: flex;
            align-items: center;
            padding: 2px 10px;
            border: 1px solid #E3E6EB;
            border-radius: 999px;
            background-color: #F0F7FF;
            color: #0057B8;
            font-size: 12px;
            white-space: nowrap;
        }

        .desk-tabbtn {
            min-height: 28px;
            padding: 3px 12px;
            font-size: 12px;
            border-radius: 6px;
        }

        .desk-toolbar {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            align-items: center;
            gap: 6px;
            padding: 6px 8px;
            border: 1px solid #E3E6EB;
            border-radius: 8px;
            background-color: #FFFFFF;
            flex-shrink: 0;
        }

        .desk-tool-btn {
            min-height: 28px;
            padding: 3px 12px;
            font-size: 12px;
            border-radius: 6px;
        }

        .desk-body {
            display: flex;
            flex-direction: row;
            flex: 1 1 auto;
            gap: 8px;
            min-height: 0;
            overflow: hidden;
        }

        .desk-card {
            display: flex;
            flex-direction: column;
            gap: 6px;
            padding: 10px 12px;
            border: 1px solid #E3E6EB;
            border-radius: 8px;
            background-color: #FFFFFF;
            min-width: 0;
        }

        .desk-card-title {
            font-size: 13px;
            font-weight: 600;
            color: #1F1F1F;
        }

        .desk-text {
            font-size: 13px;
            color: #1F1F1F;
            white-space: pre-wrap;
            overflow-wrap: anywhere;
        }

        .desk-muted {
            font-size: 11px;
            color: #616161;
            white-space: pre-wrap;
            overflow-wrap: anywhere;
        }

        .desk-ws-item {
            display: flex;
            flex-direction: column;
            gap: 2px;
            padding: 6px 8px;
            border: 1px solid #E3E6EB;
            border-radius: 6px;
            background-color: #FAFBFC;
        }

        .desk-ws-name {
            font-size: 13px;
            font-weight: 600;
            color: #1F1F1F;
        }

        .desk-issue-item {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            padding: 6px 10px;
            border: 1px solid #E3E6EB;
            border-radius: 6px;
            background-color: #FAFBFC;
        }

        .desk-issue-id {
            font-size: 12px;
            color: #0057B8;
            font-weight: 600;
            white-space: nowrap;
        }

        .desk-issue-title {
            font-size: 13px;
            color: #1F1F1F;
            flex: 1 1 0;
            min-width: 0;
            overflow: hidden;
        }

        .desk-issue-priority {
            font-size: 11px;
            color: #616161;
            white-space: nowrap;
        }

        .desk-status {
            display: flex;
            flex-direction: column;
            gap: 1px;
            flex-shrink: 0;
        }

        .desk-status-line {
            font-size: 11px;
            color: #616161;
            white-space: pre-wrap;
            overflow-wrap: anywhere;
        }

        .desk-log {
            display: flex;
            flex-direction: column;
            gap: 2px;
            padding: 8px 10px;
            border: 1px solid #E3E6EB;
            border-radius: 8px;
            background-color: #FFFFFF;
            flex-shrink: 0;
            max-height: 180px;
            overflow: hidden;
        }

        .desk-log-line {
            font-size: 11px;
            color: #1F1F1F;
            white-space: pre-wrap;
            overflow-wrap: anywhere;
        }

        .desk-input {
            min-height: 28px;
            padding: 3px 8px;
            font-size: 12px;
            border: 1px solid #D0D4DA;
            border-radius: 6px;
            background-color: #FFFFFF;
        }
        """;
}
