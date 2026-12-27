using System.Windows;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;

namespace LingoAgent;

public partial class ActionChainProposalWindow : Wpf.Ui.Controls.FluentWindow
{
    public ActionChainProposalWindow(LearnedChainCandidate candidate, bool willUpdateExisting)
    {
        InitializeComponent();
        NameBox.Text = candidate.Name;
        SummaryBox.Text = candidate.Summary;
        ChainJsonBox.Text = candidate.ChainJson;
        MetaText = willUpdateExisting
            ? "已存在同名动作链记忆，保存后将更新该记忆。"
            : "将新建一条动作链长期记忆。";
        HintText.Text = $"成功步骤 {candidate.StepCount} 个" +
                        (candidate.FailedAttempts > 0 ? $"，已剔除 {candidate.FailedAttempts} 次失败/重试" : string.Empty) +
                        $"；{MetaText} 可修改后保存。";
        Loaded += (_, _) => NameBox.Focus();
    }

    private string MetaText { get; }

    public string ResultName => NameBox.Text.Trim();

    public string ResultSummary => SummaryBox.Text.Trim();

    public string ResultChainJson => ChainJsonBox.Text.Trim();

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ResultName))
        {
            MessageBox.Show(this, "动作链名称不能为空。", "LinGo Agent", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (ResultName.Length > 120)
        {
            MessageBox.Show(this, "动作链名称不能超过 120 个字符。", "LinGo Agent", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (string.IsNullOrWhiteSpace(ResultSummary))
        {
            MessageBox.Show(this, "动作链概要不能为空。", "LinGo Agent", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!ActionChainMemoryStore.ValidateChainJson(ResultChainJson, out _, out _, out string error))
        {
            MessageBox.Show(this, error, "LinGo Agent", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
