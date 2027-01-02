using System.Windows;

namespace LingoAgent;

public partial class App : Application
{
    public App()
    {
        // Software rendering keeps the pure-WPF UI reliable on remote desktops and
        // virtualized GPUs where hardware compositing can produce a blank window.
        System.Windows.Media.RenderOptions.ProcessRenderMode =
            System.Windows.Interop.RenderMode.SoftwareOnly;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "LinGo Agent 启动失败：" + ex.Message,
                "LinGo Agent",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
