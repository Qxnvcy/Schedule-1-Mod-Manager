using System.Windows;
using S1MM.Core;

namespace S1MM.App;

/// <summary>Shows what a modpack will hold and asks for its name.</summary>
public partial class ModpackExportDialog : Window
{
    public sealed record Row(string Name, string? Version, string? Author, string Nexus);

    public string PackName => NameBox.Text.Trim();

    public ModpackExportDialog(ModpackManifest manifest, long totalBytes)
    {
        InitializeComponent();
        DarkTitleBar.Apply(this);
        NameBox.Text = manifest.Name;
        ModsGrid.ItemsSource = manifest.Mods
            .Select(m => new Row(m.Name, m.Version, m.Author, m.NexusModId != null ? "✔ linked" : "⚠ no Nexus link"))
            .ToList();
        SizeText.Text = $"{manifest.Mods.Count} mod(s), {FormatSize(totalBytes)} before compression.";
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / 1024d / 1024d:0.0} MB" : $"{Math.Max(1, (bytes + 1023) / 1024)} KB";

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (PackName.Length == 0)
        {
            NameBox.Focus();
            return;
        }
        DialogResult = true;
    }
}
