using System.Windows;

namespace S1MM.App;

/// <summary>Asks for one line of text, such as a profile name.</summary>
public partial class TextPromptDialog : Window
{
    private TextPromptDialog(string title, string label, string initial)
    {
        InitializeComponent();
        DarkTitleBar.Apply(this);
        Title = title;
        LabelText.Text = label;
        InputBox.Text = initial;
        Loaded += (_, _) =>
        {
            InputBox.Focus();
            InputBox.SelectAll();
        };
    }

    /// <summary>The trimmed text, or null when cancelled or left blank.</summary>
    public static string? Ask(Window owner, string title, string label, string initial)
    {
        var dlg = new TextPromptDialog(title, label, initial) { Owner = owner };
        if (dlg.ShowDialog() != true) return null;
        var text = dlg.InputBox.Text.Trim();
        return text.Length == 0 ? null : text;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
