using System.Windows;
using System.Windows.Input;

namespace SwitchSaveAssistant.App;

public partial class EmulatorSelectionWindow : Window
{
    public EmulatorSelectionWindow(string? preferredEmulator)
    {
        InitializeComponent();
        if (preferredEmulator == "Eden")
            FocusManager.SetFocusedElement(this, EdenButton);
        else if (preferredEmulator == "NxEmu")
            FocusManager.SetFocusedElement(this, NxEmuButton);
    }

    private void OpenEden_Click(object sender, RoutedEventArgs e)
    {
        new EmulatorFolderWindow { Owner = this }.ShowDialog();
    }

    private void OpenNxEmu_Click(object sender, RoutedEventArgs e)
    {
        new NxEmuCatalogWindow { Owner = this }.ShowDialog();
    }
}
