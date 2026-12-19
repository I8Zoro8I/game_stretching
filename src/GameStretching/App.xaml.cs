using System.Windows;
using WindowProbe;

namespace GameStretching;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var profile = e.Args.Length == 0 ? "fixture" : e.Args is ["--game", var id] ? id : "";
        if (profile != "fixture" && !Profile.Games.Any(g => g.Id == profile))
        {
            MessageBox.Show("请直接打开程序，或使用 probes 下的三个入口。", "窗口验证");
            Shutdown(2);
            return;
        }
        new MainWindow(profile).Show();
    }
}
