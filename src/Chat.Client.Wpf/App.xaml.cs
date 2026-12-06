using System.Configuration;
using System.Data;
using System.Windows;

namespace Chat.Client.Wpf;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // M3-T5: apply the persisted theme before the first window is
        // created so startup never flashes the wrong palette.
        ThemeManager.Initialize();
        base.OnStartup(e);
    }
}

