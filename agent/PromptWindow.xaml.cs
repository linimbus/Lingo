using System.Windows;

namespace LingoAgent;

public partial class PromptWindow : Wpf.Ui.Controls.FluentWindow
{
    public PromptWindow(string title, string prompt, string defaultValue)
    {
        InitializeComponent();
        Title = title;
        WindowTitleBar.Title = title;
        PromptText.Text = prompt;
        ValueBox.Text = defaultValue;
        Loaded += (_, _) =>
        {
            ValueBox.Focus();
            ValueBox.SelectAll();
        };
    }

    public string Value => ValueBox.Text.Trim();

    public static string? Show(Window owner, string title, string prompt, string defaultValue = "")
    {
        var window = new PromptWindow(title, prompt, defaultValue) { Owner = owner };
        return window.ShowDialog() == true ? window.Value : null;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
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
