using System.Text;
using AwAUI.Desktop;
using AwAUI.UI;
using McpBus.Desktop;

// 启动参数：--uicheck 无头渲染自检；--hold 自检完成后不退出；
// --data-dir/--port/--host 覆盖；--attach <url> [--token <token>] 连接远程 Server（不启动本地宿主）。
var hold = args.Contains("--hold");
var uiCheck = args.Contains("--uicheck");

DeskEnv.Parse(args);
var state = new McpDeskState();

void FinishCheck()
{
    if (hold)
    {
        Console.Error.WriteLine("--hold：保留窗口，关闭后退出");
        return;
    }

    Ui.Shutdown();
}

if (uiCheck)
{
    // 无头自检：切到 AwAUI.Headless 平台（不开真实窗口），等界面把数据渲染出来，
    // 写一份报告并尽量存一张截图，然后退出。
    DeskApp.Headless = true;
    DeskApp.Ready = root =>
    {
        var window = DeskApp.Window!;
        window.Opened += _ => RunCheckAsync();

        async void RunCheckAsync()
        {
            try
            {
                await Task.Delay(1500);

                var log = Path.Combine(DeskEnv.StateDirectory, "uicheck.log");
                Directory.CreateDirectory(DeskEnv.StateDirectory);

                var sb = new StringBuilder();
                sb.AppendLine("McpBus.Desktop uicheck");
                sb.AppendLine("url=" + state.Url);
                sb.AppendLine("dataDir=" + state.DataDir);
                sb.AppendLine("running=" + state.Running);
                sb.AppendLine("attached=" + state.Attached);
                sb.AppendLine("workspaces=" + state.Workspaces.Count);
                sb.AppendLine("tokenLen=" + (state.Token?.Length ?? 0));
                sb.AppendLine("font=" + Ui.DefaultFontFamily);
                sb.AppendLine("active=" + (state.ActiveIssue is null ? "(none)" : state.ActiveIssue.Id + " " + state.ActiveIssue.Title));
                foreach (var line in state.LogLines) sb.AppendLine("log: " + line);

                try
                {
                    var host = window.Host;
                    sb.AppendLine("host=" + (host is null ? "(null)" : "ok"));

                    if (host is not null)
                    {
                        using var snapshot = host.CaptureSnapshot(1);
                        if (snapshot is not null)
                        {
                            var png = AwAUI.Imaging.PngCodec.Encode(snapshot);
                            var shotPath = Path.Combine(DeskEnv.StateDirectory, "uicheck.png");
                            File.WriteAllBytes(shotPath, png);
                            sb.AppendLine("shot=" + shotPath);
                        }
                    }
                }
                catch (Exception error)
                {
                    sb.AppendLine("shot-error=" + error.Message);
                }

                File.WriteAllText(log, sb.ToString());
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("[uicheck] " + error);
            }

            FinishCheck();
        }
    };
}

try
{
    await state.StartAsync();

    // 正常启动：示例种子（仅当工作区为空且存在工作区时由用户手动添加）。
    if (!uiCheck) state.Refresh();

    DeskApp.Run(args, state);
    await state.DisposeAsync();
}
catch (Exception error)
{
    Console.Error.WriteLine("[desktop] " + error.Message);
    return error.Message.Contains("--attach", StringComparison.Ordinal) ? 2 : 1;
}

return 0;
