using System.Windows;
using S1MM.Core;

namespace S1MM.App;

/// <summary>Lists the saves of every inactive profile so one can be copied into the active profile.</summary>
public partial class CopySaveDialog : Window
{
    /// <summary>A save slot ("7656\SaveGame_2") kept aside for an inactive profile.</summary>
    public sealed record SaveChoice(Profile Owner, string Slot, string Modified)
    {
        public string ProfileName => Owner.Name;
    }

    public SaveChoice? Chosen { get; private set; }

    public CopySaveDialog(IEnumerable<SaveChoice> saves)
    {
        InitializeComponent();
        DarkTitleBar.Apply(this);
        SavesGrid.ItemsSource = saves.ToList();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (SavesGrid.SelectedItem is not SaveChoice choice) return;
        Chosen = choice;
        DialogResult = true;
    }
}
