using System.Windows;
using S1MM.Core;

namespace S1MM.App;

/// <summary>Shows what a modpack would install next to what you have, and lets you keep your own versions.</summary>
public partial class ModpackImportDialog : Window
{
    public sealed class Row
    {
        private readonly PackModPreview _preview;

        public Row(PackModPreview preview) => _preview = preview;

        public string Name => _preview.Mod.Name;
        public string? Version => _preview.Mod.Version;
        public string? Author => _preview.Mod.Author;
        public string Status => _preview.Status switch
        {
            PackModStatus.New => "New",
            PackModStatus.Identical => "Already installed",
            _ => "You have a different version",
        };
        /// <summary>Only a different version is a choice: new mods are needed and identical ones change nothing.</summary>
        public bool CanChoose => _preview.Status == PackModStatus.Different;
        public bool Install
        {
            get => _preview.Install;
            set => _preview.Install = value;
        }
    }

    public bool OverwriteConfigs => OverwriteConfigsBox.Visibility == Visibility.Visible && OverwriteConfigsBox.IsChecked == true;

    public ModpackImportDialog(ModpackPreview preview)
    {
        InitializeComponent();
        DarkTitleBar.Apply(this);
        HeadingText.Text = $"Install \"{preview.Manifest.Name}\"?";
        ModsGrid.ItemsSource = preview.Mods.Select(m => new Row(m)).ToList();
        if (preview.Mods.Any(m => m.Status == PackModStatus.Different)) ReplaceNote.Visibility = Visibility.Visible;
        WarningsList.ItemsSource = preview.Warnings.Select(w => "⚠ " + w).ToList();
        if (preview.ExistingConfigs.Count > 0) OverwriteConfigsBox.Visibility = Visibility.Visible;
    }

    private void Install_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
