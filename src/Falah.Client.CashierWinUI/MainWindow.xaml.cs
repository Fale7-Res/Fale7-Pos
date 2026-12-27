using System.ComponentModel;
using Falah.Client.CashierWinUI.Services;
using Falah.Client.CashierWinUI.ViewModels;
using Falah.Client.CashierWinUI.Views;
using Falah.Client.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace Falah.Client.CashierWinUI;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel();
        CloseNotice.DataContext = _viewModel;
        RecoveredNotice.DataContext = _viewModel;
        LockQuestion.DataContext = _viewModel;
        AppWindow.Closing += (_, args) => args.Cancel = !_viewModel.TryClose();
        Closed += (_, _) =>
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ThemeService.Instance.Changed -= OnThemeChanged;
            _viewModel.Stop();
        };

        HeaderHost.DataContext = _viewModel.Header;
        HeaderHost.LockRequested += (_, _) => _viewModel.LockCommand.Execute(null);
        HeaderHost.ExitRequested += (_, _) => RequestExit();
        HeaderHost.MinimizeRequested += (_, _) => Minimize();
        // Back from the taskbar after «تصغير»: full screen again.
        Activated += (_, args) => { if (args.WindowActivationState != WindowActivationState.Deactivated) StationWindow.Restored(AppWindow); };
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        var fullScreen = new KeyboardAccelerator { Key = Windows.System.VirtualKey.F11 };
        fullScreen.Invoked += (_, args) => { args.Handled = true; StationWindow.ToggleFullScreen(AppWindow); };
        RootGrid.KeyboardAccelerators.Add(fullScreen);
        // No «F11» key tip floating over the screen: the whole window owns this shortcut.
        RootGrid.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;

        // Applied before the rest of the tree is populated: RootGrid.RequestedTheme is inherited
        // by every descendant, so whatever is realised next (login screen or the full shell) is
        // already correct rather than flashing Light and then repainting.
        RootGrid.RequestedTheme = ThemeService.ToElementTheme(ThemeService.Instance.Current);
        ThemeService.Instance.Changed += OnThemeChanged;

        ApplyIsLoggedIn();
        ApplyIsOnline();
        ApplyCurrentView();
        // Maximize / full screen can show the native window and initiate layout. Attach its content and
        // bindings first; do not expose a partially initialized root to activation/layout.
        StationWindow.Prepare(AppWindow);
    }

    /// <summary>The header's «خروج» and the PIN screen's: the same guard as the title bar's X (an unresolved money
    /// operation keeps the program open and says why).</summary>
    private void RequestExit()
    {
        if (_viewModel.TryClose()) Close();
    }

    private void OnExitClicked(object sender, RoutedEventArgs e) => RequestExit();

    /// <summary>«تصغير» (owner request 2026-11-27): to the taskbar, still running - nothing is closed or lost.</summary>
    private void Minimize()
    {
        Falah.Client.Diagnostics.ClientLog.Write("INFO", "minimized to the taskbar");
        StationWindow.MinimizeToTaskbar(AppWindow);
    }

    private void OnMinimizeClicked(object sender, RoutedEventArgs e) => Minimize();

    /// <summary>Live theme switching, no restart: RequestedTheme on the root propagates to the
    /// whole subtree, and every `{ThemeResource}` binding in it re-resolves on its own. Raised off
    /// the UI thread is not expected (ThemeService.Set is only ever called from a command), but the
    /// dispatch keeps this safe even if that ever changes.</summary>
    private void OnThemeChanged(AppTheme theme) =>
        DispatcherQueue.TryEnqueue(() => RootGrid.RequestedTheme = ThemeService.ToElementTheme(theme));

    // This is real dedicated POS hardware (a ~15" touch terminal), not a resizable desktop tool window - it owns the
    // whole screen from launch (StationWindow: full screen over a maximized window, never a fixed pixel size, which
    // AppWindow.Resize takes in physical pixels and so clips at higher display scaling).

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsLoggedIn):
                ApplyIsLoggedIn();
                break;
            case nameof(MainViewModel.IsOnline):
                ApplyIsOnline();
                break;
            case nameof(MainViewModel.CurrentView):
                ApplyCurrentView();
                break;
        }
    }

    private void ApplyIsLoggedIn()
    {
        HeaderHost.Visibility = _viewModel.IsLoggedIn ? Visibility.Visible : Visibility.Collapsed;
        LoginExitButton.Visibility = _viewModel.IsLoggedIn ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyIsOnline() =>
        OfflineBanner.Visibility = _viewModel.IsOnline ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>WinUI/UWP's ContentControl has no WPF-style implicit "DataTemplate keyed by
    /// content's CLR type" resolution, so the matching this app needs (LoginViewModel -> LoginView,
    /// CashierViewModel -> CashierView) is done explicitly here instead of in XAML.</summary>
    private void ApplyCurrentView()
    {
        RootContent.Content = _viewModel.CurrentView switch
        {
            LoginViewModel vm => new LoginView { DataContext = vm },
            CashierViewModel vm => new CashierView { DataContext = vm },
            ShellViewModel vm => new ShellView { DataContext = vm },
            _ => null,
        };
    }
}
