using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SuiteCreatorAvalonia.Services;
using SuiteCreatorAvalonia.ViewModels;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
namespace SuiteCreatorAvalonia.Views;

public partial class MainView : UserControl
{
    private Window? _subscribedWindow;
    private bool _autoRecoveryChecked = false;

    public MainView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        AttachedToVisualTree += OnAttachedToVisualTree;
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_autoRecoveryChecked) return;
        _autoRecoveryChecked = true;

        // Post to end of UI queue so DialogHost has fully registered before we try to show a dialog
        Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is MainViewModel mVM)
                _ = mVM.CheckAutoRecoveryAsync();
        }, DispatcherPriority.Loaded);
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        Services.HelpService.Instance.PageHost = PageContentControl;
        Window? window = TopLevel.GetTopLevel(this) as Window;
        if (window != null && window != _subscribedWindow)
        {
            if (_subscribedWindow != null)
                _subscribedWindow.Closing -= OnWindowClosing;
            _subscribedWindow = window;
            _subscribedWindow.Closing += OnWindowClosing;
        }
    }

    private async void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (DataContext is not MainViewModel mVM) return;

        e.Cancel = true; // Always cancel first; we will close manually if confirmed

        bool canClose = await mVM.ConfirmCloseAsync();
        if (canClose && _subscribedWindow != null)
        {
            _subscribedWindow.Closing -= OnWindowClosing;
            _subscribedWindow.Close();
        }
    }

    // Built in full before showing: items added from the flyout's Opening event are never laid out,
    // which leaves the menu open but zero-sized
    private void ShowOpenMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not MainViewModel vm) return;

        MenuFlyout flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        flyout.Items.Add(new MenuItem { Header = "Open...", Command = vm.OpenProjectCommand });
        flyout.Items.Add(new Separator());

        List<string> recent = RecentProjects.Get();
        if (recent.Count == 0)
        {
            flyout.Items.Add(new MenuItem { Header = "No recent projects", IsEnabled = false });
        }

        foreach (string path in recent)
        {
            // A TextBlock header stops underscores in file names being read as access keys
            MenuItem item = new MenuItem { Header = new TextBlock { Text = Path.GetFileName(path) } };
            ToolTip.SetTip(item, path);
            item.Click += async (_, _) => await vm.OpenRecentProjectAsync(path);
            flyout.Items.Add(item);
        }

        if (recent.Count > 0)
        {
            flyout.Items.Add(new Separator());
            MenuItem clear = new MenuItem { Header = "Clear recent projects" };
            clear.Click += (_, _) => RecentProjects.Clear();
            flyout.Items.Add(clear);
        }

        flyout.ShowAt(button);
    }

    private void ToggleSplitPane(object? sender, PointerEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            if (vm.SettingsCtrl.GetIsManualPaneControl()) { return; }
            if (SplitViewPaneGrid.IsPointerOver)
            {
                MainSuiteSplitView.IsPaneOpen = true;
                MainSuiteSplitViewPaneScrollViewer.AllowAutoHide = false;
            }
            else
            {
                MainSuiteSplitView.IsPaneOpen = false;
                MainSuiteSplitViewPaneScrollViewer.AllowAutoHide = true;
            }
        }
    }

    private void MoveWindowOnPress(object? sender, PointerPressedEventArgs e)
    {
        ((Window)TopLevel.GetTopLevel(this)).BeginMoveDrag(e);
    }

    private void OnPointerPressed(object sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            var pointerKind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
            switch (pointerKind)
            {
                case PointerUpdateKind.XButton1Pressed:
                    vm.GoBack();
                    break;
                case PointerUpdateKind.XButton2Pressed:
                    vm.GoForward();
                    break;
                default:
                    return;
            }
        }
    }

    private void TitleDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            if (window.WindowState == WindowState.Maximized)
                window.WindowState = WindowState.Normal;
            else
                window.WindowState = WindowState.Maximized;
        }
    }

}