using Avalonia.Controls;
using Avalonia.Interactivity;

namespace HistoryManager.App.Views;

public partial class PreferencesWindow : UserControl
{
    public event Action? CloseRequested;

    public PreferencesWindow()
    {
        InitializeComponent();
    }

    public void SelectGeneralTab()
    {
        GeneralTabBtn.Classes.Set("selected", true);
        AboutTabBtn.Classes.Set("selected", false);
        GeneralPage.IsVisible = true;
        AboutPage.IsVisible = false;
        PageHeaderTitle.Text = "通用";
    }

    public void SelectAboutTab()
    {
        GeneralTabBtn.Classes.Set("selected", false);
        AboutTabBtn.Classes.Set("selected", true);
        GeneralPage.IsVisible = false;
        AboutPage.IsVisible = true;
        PageHeaderTitle.Text = "关于";
    }

    private void OnGeneralTabClick(object? sender, RoutedEventArgs e) => SelectGeneralTab();

    private void OnAboutTabClick(object? sender, RoutedEventArgs e) => SelectAboutTab();

    private void OnCloseClick(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
