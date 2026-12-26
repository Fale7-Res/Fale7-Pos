using Falah.Client.CallCenterWinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Falah.Client.CallCenterWinUI.Views;

public sealed partial class CallCenterView : UserControl
{
    // Owner, 2026-11-25: the menu and its offers are re-read every minute while the desk is shown.
    private readonly DispatcherTimer _menuRefresh = new() { Interval = CallCenterViewModel.MenuRefreshInterval };
    private CallCenterViewModel? _vm;

    public CallCenterView()
    {
        InitializeComponent();
        _menuRefresh.Tick += (_, _) =>
        {
            if (DataContext is CallCenterViewModel vm && vm.RefreshMenuQuietlyCommand.CanExecute(null)) vm.RefreshMenuQuietlyCommand.Execute(null);
        };
        Loaded += (_, _) => { _menuRefresh.Start(); Attach(DataContext as CallCenterViewModel); };
        Unloaded += (_, _) => { _menuRefresh.Stop(); Attach(null); };
        DataContextChanged += (_, _) => { if (IsLoaded) Attach(DataContext as CallCenterViewModel); };
    }

    /// <summary>Owner, 2026-12-25/26: the customer window takes the typing when it opens and gives it to the menu search when
    /// it closes; a customer chosen with something still missing keeps it on what is missing.</summary>
    private void Attach(CallCenterViewModel? vm)
    {
        if (ReferenceEquals(vm, _vm)) return;
        if (_vm is not null) { _vm.CustomerChosen -= OnCustomerChosen; _vm.PropertyChanged -= OnViewModelChanged; }
        _vm = vm;
        if (_vm is not null) { _vm.CustomerChosen += OnCustomerChosen; _vm.PropertyChanged += OnViewModelChanged; }
        if (_vm is { IsCustomerWindowOpen: true }) FocusCustomerWindowSoon();
    }

    /// <summary>The window may open before this screen is shown (the call center's first delivery opens with the shift, while
    /// the screen is still being built): the focus is put in it once it can take it, tried for about two seconds.</summary>
    private void FocusCustomerWindowSoon(int tries = 12)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_vm is not { IsCustomerWindowOpen: true } || !IsLoaded) return;
            if (CustomerBar.FocusFirstMissing() || tries <= 0) return;
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(150);
            timer.IsRepeating = false;
            timer.Tick += (_, _) => FocusCustomerWindowSoon(tries - 1);
            timer.Start();
        });
    }

    private void OnCustomerChosen(object? sender, EventArgs e)
    {
        if (_vm is { IsCustomerWindowOpen: true }) CustomerBar.FocusFirstMissing();
    }

    // The focus moves once the window has been shown or hidden, never from inside the change itself.
    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CallCenterViewModel.IsCustomerWindowOpen) || _vm is not { } vm) return;
        if (vm.IsCustomerWindowOpen) FocusCustomerWindowSoon();
        else DispatcherQueue.TryEnqueue(() => { if (vm.IsShiftOpen && !vm.IsCustomerWindowOpen) CategoryStrip.FocusSearch(); });
    }

    /// <summary>F12 registers the order, as the till's F12 opens its payment - from the customer window too once it is ready.</summary>
    private async void OnRegisterAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (DataContext is not CallCenterViewModel vm) return;
        if (vm.IsCustomerWindowOpen && !vm.IsDeliveryReady) return;   // the window already says what is missing
        if (!vm.CanRegisterByKey) return;
        vm.IsCustomerWindowOpen = false;
        if (vm.SubmitOrderCommand.CanExecute(null)) await vm.SubmitOrderCommand.ExecuteAsync(null);
    }

    /// <summary>Owner, 2026-12-26: Esc in the customer window closes an open list, then the window. Handled here, before the
    /// boxes inside take the key (seen on screen: the search box kept Esc from the screen's shortcut).</summary>
    private void OnCustomerWindowKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape || _vm is not { } vm) return;
        if (!CustomerBar.CloseOpenList()) vm.IsCustomerWindowOpen = false;
        e.Handled = true;
    }

    /// <summary>Esc closes the customer search list, then the customer window; anything else keeps its own Esc.</summary>
    private void OnEscapeAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (DataContext is not CallCenterViewModel vm) return;
        if (vm.IsCustomerSearchOpen) { vm.IsCustomerSearchOpen = false; args.Handled = true; }
        else if (vm.IsCustomerWindowOpen) { vm.IsCustomerWindowOpen = false; args.Handled = true; }
    }
}
