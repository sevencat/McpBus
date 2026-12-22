using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.Themes.Fluent;
using AwAUI.UI;

namespace McpBus.Desktop;

/// <summary>AwAUI 应用入口；主窗口在 <see cref="OnFrameworkInitializationCompleted"/> 里创建。</summary>
internal sealed class DeskApp : Application
{
    public static Window? Window { get; private set; }

    public static Action<DeskRootComponent>? Ready;

    /// <summary>是否使用 AwAUI.Headless 无头平台（界面自检 --uicheck / 测试用）。</summary>
    public static bool Headless { get; set; }

    public static int Run(string[] args, McpDeskState state)
    {
        var builder = AwAppBuilder.Create();
        if (Headless) builder = builder.UsePlatform(new AwAUI.Headless.HeadlessPlatform());

        return builder
            .ConfigureHost((host, context) =>
            {
                host.UseFluentTheme();
                host.AddStyleSheet(DeskStyles.Css, "mcpbus.css");
                Ui.AttachPlatform(host.Dispatcher ?? throw new InvalidOperationException("AwAUI 平台缺少 Dispatcher"), context.TextEngine);
            })
            .RunApplication(new DeskApp(state), args);
    }

    private readonly McpDeskState _state;

    public DeskApp(McpDeskState state) => _state = state;

    public override void OnFrameworkInitializationCompleted()
    {
        if (Lifetime is DesktopApplicationLifetime desktop)
        {
            var window = new Window(new WindowOptions
            {
                Title = "McpBus",
                Size = new Size(1120, 720),
                MinWidth = 860,
                MinHeight = 560,
            });

            Window = window;
            var root = new DeskRootComponent(_state);
            window.Content = root;
            window.Closed += _ =>
            {
                if (ReferenceEquals(Window, window)) Window = null;
            };

            desktop.MainWindow = window;
            Ready?.Invoke(root);
        }
    }

    public static void RequestExit()
    {
        Application.Current?.Lifetime?.Shutdown(0);
    }
}

/// <summary>把状态绑定到 AwAUI 响应式重绘的根组件。</summary>
internal sealed class DeskRootComponent : Component
{
    private readonly McpDeskState _state;
    private readonly State<int> _revision = new(0);

    /// <summary>最近一次创建的根组件（单窗口应用），供界面事件触发重绘。</summary>
    public static DeskRootComponent? Last { get; private set; }

    public DeskRootComponent(McpDeskState state)
    {
        _state = state;
        Last = this;
    }

    public new void Invalidate() => _revision.Value++;

    protected override Node Build()
    {
        _ = _revision.Value;
        return DeskView.BuildRoot(_state);
    }
}
