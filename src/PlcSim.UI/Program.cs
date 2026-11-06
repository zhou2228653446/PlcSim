using Avalonia;
using Avalonia.Headless;
using PlcSim.Core;

namespace PlcSim.UI;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // 无窗口自检：验证 UI 背后的编排层与业务链路，不启动 Avalonia 桌面生命周期。
        if (args.Contains("--vmcheck") || args.Contains("--headless"))
        {
            // WinExe 附加到控制台时默认用本地 ANSI 代码页，显式切 UTF-8 避免中文乱码。
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { /* 无控制台 */ }
            return args.Contains("--headless") ? HeadlessCheck() : SelfCheck();
        }
        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace()
            .StartWithClassicDesktopLifetime(args);
    }

    /// <summary>不弹窗，用 Avalonia Headless 真正加载 XAML 并验证绑定与命令链路。</summary>
    private static int HeadlessCheck()
    {
        try
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions())
                .SetupWithoutStarting();

            var window = new MainWindow();
            window.Show();
            var vm = window.DataContext as MainViewModel
                     ?? throw new InvalidOperationException("DataContext 未绑定 MainViewModel");

            Console.WriteLine($"XAML 加载 OK：协议行 {vm.Protocols.Count}，监视点位 {vm.Watch.Count}，场景 {vm.Scenarios.Count}，故障 {vm.Faults.Count}");
            vm.SelectDefaultCommand.Execute(null);
            var enabled = vm.Protocols.Count(r => r.Enabled);
            vm.TriggerCommand.Execute(null);
            vm.ClearLogCommand.Execute(null);
            Console.WriteLine($"命令链路 OK：默认勾选 {enabled} 项，手动触发 / 清空日志可执行");
            vm.Dispose();
            window.Close();
            return enabled == 4 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Headless 校验失败：{ex}");
            return 1;
        }
    }

    private static int SelfCheck()
    {
        var config = SimulatorSession.LoadConfig();
        var session = new SimulatorSession(config);
        session.Log += message => Console.WriteLine(message);

        var port = 31001;
        foreach (var row in session.Rows)
            if (row.Enabled) row.Port = port++;

        var result = session.Start();
        var runningCount = session.Adapters.Count;
        Thread.Sleep(1200);
        var heartbeat = session.GetWord(config.Behavior.Points.HeartbeatFromPlc);
        session.ManualTrigger(1);
        Thread.Sleep(1700);
        var resultCode = session.GetWord(config.Behavior.Points.ResultInv);
        var productCode = session.GetWord(config.Behavior.Points.ProductCodeInv);
        session.Stop();
        session.Dispose();

        Console.WriteLine($"启动={result.Ok}  运行协议={runningCount}  心跳={heartbeat}  结果码={resultCode}  产品码=0x{productCode:X4}");
        var passed = result.Ok && heartbeat > 0 && resultCode == 1 && productCode != 0;
        Console.WriteLine(passed ? "UI 编排层自检通过（未打开窗口）" : "UI 编排层自检失败");
        return passed ? 0 : 1;
    }
}
