using System.Windows;
namespace IptvPlayer;
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        try { Ui.SetLanguage(PlayerSettings.Read(AppPaths.SettingsPath).Language); }
        catch { Ui.SetLanguage("ru"); }
        base.OnStartup(e);
    }
}
