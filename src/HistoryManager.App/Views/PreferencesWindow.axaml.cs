using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using HistoryManager.App.ViewModels;

namespace HistoryManager.App.Views;

public partial class PreferencesWindow : Window
{
    private readonly MainWindowViewModel _viewModel;

    public PreferencesWindow()
    {
        InitializeComponent();
        _viewModel = null!;
    }

    public PreferencesWindow(MainWindowViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;
    }

    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnGeneralTabClick(object? sender, RoutedEventArgs e)
    {
        GeneralTabBtn.Classes.Set("selected", true);
        AboutTabBtn.Classes.Set("selected", false);
        GeneralPage.IsVisible = true;
        AboutPage.IsVisible = false;
        PageHeaderTitle.Text = "通用";
    }

    private void OnAboutTabClick(object? sender, RoutedEventArgs e)
    {
        GeneralTabBtn.Classes.Set("selected", false);
        AboutTabBtn.Classes.Set("selected", true);
        GeneralPage.IsVisible = false;
        AboutPage.IsVisible = true;
        PageHeaderTitle.Text = "关于";
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
