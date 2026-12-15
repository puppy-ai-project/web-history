using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace HistoryManager.App.Views;

public partial class PreferencesWindow : UserControl
{
    public event Action? CloseRequested;

    public PreferencesWindow()
    {
        InitializeComponent();
        RoundedShell.SizeChanged += (_, e) => UpdateShellClip(e.NewSize);
    }

    private void UpdateShellClip(Size size)
    {
        if (size.Width <= 0 || size.Height <= 0)
            return;

        RoundedShell.Clip = new RectangleGeometry(new Rect(size), 18, 18);
    }

    public void SelectGeneralTab() => SelectPage(GeneralTabBtn, GeneralPage, "通用");
    public void SelectCollectionTab() => SelectPage(CollectionTabBtn, CollectionPage, "采集与启动");
    public void SelectHistoryTab() => SelectPage(HistoryTabBtn, HistoryPage, "浏览记录");
    public void SelectAboutTab() => SelectPage(AboutTabBtn, AboutPage, "关于");

    private void SelectPage(Button selected, Control page, string title)
    {
        foreach (var button in new[] { GeneralTabBtn, CollectionTabBtn, HistoryTabBtn, AboutTabBtn })
            button.Classes.Set("selected", button == selected);
        foreach (var item in new Control[] { GeneralPage, CollectionPage, HistoryPage, AboutPage })
            item.IsVisible = item == page;
        PageHeaderTitle.Text = title;
    }

    private void OnGeneralTabClick(object? sender, RoutedEventArgs e) => SelectGeneralTab();
    private void OnCollectionTabClick(object? sender, RoutedEventArgs e) => SelectCollectionTab();
    private void OnHistoryTabClick(object? sender, RoutedEventArgs e) => SelectHistoryTab();
    private void OnAboutTabClick(object? sender, RoutedEventArgs e) => SelectAboutTab();
    private void OnCloseClick(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
