using System.Windows;

namespace LingoAgent;

public partial class ContextManagementWindow : Wpf.Ui.Controls.FluentWindow
{
    public ContextManagementWindow(ContextUsageInfo usage, SessionRecord session)
    {
        InitializeComponent();
        PercentText.Text = usage.Percent + "%";
        TokenText.Text = $"{usage.UsedTokens:N0} / {usage.ContextWindow:N0} tokens";
        DetailText.Text =
            $"活动消息：{usage.ActiveMessages} 条 · 已压缩消息：{usage.CompressedMessages} 条\n" +
            $"模型上下文窗口：{usage.ContextWindow:N0} tokens";
        string summary = (session.ContextSummary ?? string.Empty).Trim();
        SummaryPreviewText.Text = summary.Length == 0
            ? "当前没有历史摘要。"
            : "当前历史摘要：" + (summary.Length > 260 ? summary[..260] + "…" : summary);
    }

    public static bool Show(Window owner, ContextUsageInfo usage, SessionRecord session)
    {
        var window = new ContextManagementWindow(usage, session) { Owner = owner };
        return window.ShowDialog() == true;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
