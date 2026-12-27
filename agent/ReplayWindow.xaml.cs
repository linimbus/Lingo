using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace LingoAgent;

public partial class ReplayWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly SessionRecord _session;

    public ReplayWindow(SessionRecord session)
    {
        _session = session;
        InitializeComponent();
        Title = "会话回放 - " + session.Title;
        WindowTitleBar.Title = "会话回放 - " + session.Title;
        Loaded += (_, _) =>
        {
            var items = new List<string>();
            foreach (ChatMessage message in session.Messages)
            {
                string content = message.Content.Replace("\r", " ").Replace("\n", " ");
                if (content.Length > 52)
                {
                    content = content[..52] + "…";
                }

                items.Add($"[{message.Timestamp:HH:mm:ss}] [{message.Role}] {content}");
            }

            MessageList.ItemsSource = items;
            if (items.Count > 0)
            {
                MessageList.SelectedIndex = 0;
            }
        };
    }

    private void MessageList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int index = MessageList.SelectedIndex;
        if (index < 0 || index >= _session.Messages.Count)
        {
            return;
        }

        ChatMessage message = _session.Messages[index];
        DetailText.Text = $"[{message.Timestamp:yyyy-MM-dd HH:mm:ss}] {message.Role}\n\n{message.Content}";
        ScreenshotImage.Source = null;
        string? screenshotPath = message.ScreenshotPath;
        if (!string.IsNullOrWhiteSpace(screenshotPath) && File.Exists(screenshotPath))
        {
            ScreenshotLabel.Text = "截图：" + screenshotPath;
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = new Uri(screenshotPath, UriKind.Absolute);
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.EndInit();
                bitmap.Freeze();
                ScreenshotImage.Source = bitmap;
            }
            catch
            {
                ScreenshotImage.Source = null;
            }
        }
        else
        {
            ScreenshotLabel.Text = "该步骤没有截图记录";
        }
    }
}
