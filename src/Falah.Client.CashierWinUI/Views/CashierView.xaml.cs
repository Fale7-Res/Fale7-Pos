using Falah.Client.CashierWinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Falah.Client.CashierWinUI.Views;

public sealed partial class CashierView : UserControl
{
    // The cart column stays a fixed reading width regardless of order size (that's the point - it
    // must not grow/shrink with the cart's own content), but that width should still be
    // proportioned to the actual screen: too narrow on a 1366-wide POS crowds the order-type tabs
    // and price text, too wide on a 1920+ one steals rows from the product grid for no benefit.
    private const double CartWidthRatio = 0.30, CartMinWidth = 350, CartMaxWidth = 420;

    // Owner, 2026-11-25: the menu and its offers are re-read every minute while the till is shown.
    private readonly DispatcherTimer _menuRefresh = new() { Interval = CashierViewModel.MenuRefreshInterval };

    public CashierView()
    {
        InitializeComponent();
        _menuRefresh.Tick += (_, _) =>
        {
            if (ViewModel is { } vm && vm.RefreshMenuQuietlyCommand.CanExecute(null)) vm.RefreshMenuQuietlyCommand.Execute(null);
        };
        Loaded += (_, _) => { _menuRefresh.Start(); Attach(ViewModel); };
        Unloaded += (_, _) => { _menuRefresh.Stop(); Attach(null); };
        DataContextChanged += (_, _) => { if (IsLoaded) Attach(ViewModel); };
    }

    private CashierViewModel? ViewModel => DataContext as CashierViewModel;
    private CashierViewModel? _attached;

    /// <summary>Owner, 2026-12-25/26: the customer window takes the typing when it opens and gives it to the menu search when
    /// it closes; a customer chosen with something still missing keeps it on what is missing.</summary>
    private void Attach(CashierViewModel? vm)
    {
        if (ReferenceEquals(vm, _attached)) return;
        if (_attached is not null) { _attached.CustomerChosen -= OnCustomerChosen; _attached.PropertyChanged -= OnViewModelChanged; }
        _attached = vm;
        if (_attached is not null) { _attached.CustomerChosen += OnCustomerChosen; _attached.PropertyChanged += OnViewModelChanged; }
        if (_attached is { IsCustomerWindowOpen: true }) FocusCustomerWindowSoon();
        // The till just came on screen (after the PIN, or back from another screen): typing goes to the menu search,
        // not to the header button that was last pressed («قفل»), whose tooltip would then cover the search box.
        else if (_attached is not null)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_attached is { IsCustomerWindowOpen: false, CanUseWorkspaceShortcuts: true }) CategoryStrip.FocusSearch();
            });
    }

    /// <summary>The window may open before this screen is shown (the call center's first delivery opens with the shift, while
    /// the screen is still being built): the focus is put in it once it can take it, tried for about two seconds.</summary>
    private void FocusCustomerWindowSoon(int tries = 12)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_attached is not { IsCustomerWindowOpen: true } || !IsLoaded) return;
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
        if (_attached is { IsCustomerWindowOpen: true }) CustomerBar.FocusFirstMissing();
    }

    // The focus moves once the window has been shown or hidden, never from inside the change itself.
    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CashierViewModel.IsCustomerWindowOpen) || _attached is not { } vm) return;
        if (vm.IsCustomerWindowOpen) FocusCustomerWindowSoon();
        else DispatcherQueue.TryEnqueue(() => { if (vm.CanUseWorkspaceShortcuts) CategoryStrip.FocusSearch(); });
    }

    /// <summary>Owner, 2026-12-26: in the customer window Esc closes an open list, then the window, and F12 goes on to the
    /// payment once nothing is missing. Handled here: the window is outside the workspace grid that holds the shortcuts, and
    /// the boxes inside take Esc themselves.</summary>
    private void OnCustomerWindowKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_attached is not { } vm) return;
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            if (!CustomerBar.CloseOpenList()) vm.IsCustomerWindowOpen = false;
            e.Handled = true;
        }
        else if (e.Key == Windows.System.VirtualKey.F12)
        {
            e.Handled = true;
            if (!vm.IsDeliveryReady) return;   // the window already says what is missing
            vm.IsCustomerWindowOpen = false;
            if (vm.CanUseWorkspaceShortcuts && vm.CanOpenCheckout) vm.OpenCheckoutCommand.Execute(null);
        }
    }

    /// <summary>Esc closes the customer search list, then the customer window; anything else keeps its own Esc.</summary>
    private void OnEscapeAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel is not { } vm) return;
        if (vm.IsCustomerSearchOpen) { vm.IsCustomerSearchOpen = false; args.Handled = true; }
        else if (vm.IsCustomerWindowOpen) { vm.IsCustomerWindowOpen = false; args.Handled = true; }
    }

    /// <summary>Whether a function key should do anything right now. The accelerators live on the
    /// workspace grid, so a closed shift already rules them out; what remains is a modal or an
    /// in-flight operation sitting on top of the workspace, where a key that reached past it and
    /// changed the order underneath would be worse than a key that does nothing.</summary>
    private bool IsWorkspaceInteractive =>
        ViewModel?.CanUseWorkspaceShortcuts == true;

    private void OnSearchAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (!IsWorkspaceInteractive) return;
        CategoryStrip.FocusSearch();
    }

    private void OnOperationsAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (!IsWorkspaceInteractive) return;
        CashierOperationsButton.Flyout?.ShowAt(CashierOperationsButton);
    }

    private void OnCheckoutAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        // Deliberately routed through the same guard the button uses, so the key can never do what
        // the disabled button refuses to; IsWorkspaceInteractive additionally keeps it from
        // re-opening a checkout sheet that is already on screen.
        // Owner, 2026-12-26: F12 in a ready customer window closes it and goes on to the payment.
        if (ViewModel is { IsCustomerWindowOpen: true, IsDeliveryReady: true } ready) ready.IsCustomerWindowOpen = false;
        if (!IsWorkspaceInteractive) return;
        if (ViewModel is { CanOpenCheckout: true } vm) vm.OpenCheckoutCommand.Execute(null);
    }

    private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        // WorkspaceGrid starts Collapsed (no shift open yet) and this first fires the moment it
        // becomes Visible, from inside WinUI's own in-flight layout pass for that visibility change.
        // Setting ColumnDefinition.Width synchronously here - even followed by an explicit
        // InvalidateMeasure/UpdateLayout - does not make the CURRENT pass pick it up: WinUI ignores
        // reentrant layout requests raised from inside an active layout pass. The column ends up
        // rendered at its old XAML-declared width (390) even though ColumnDefinition.Width correctly
        // reports the new value - confirmed by direct inspection, not a guess. Deferring the actual
        // assignment to the next dispatcher tick (i.e. after this pass has fully finished) is what
        // makes it actually take effect on screen.
        DispatcherQueue.TryEnqueue(() =>
        {
            var target = Math.Clamp(width * CartWidthRatio, CartMinWidth, CartMaxWidth);
            CartColumn.Width = new GridLength(target);
        });
    }
}
