using Microsoft.UI.Xaml.Controls;
namespace Falah.Client.CashierWinUI.Views;
public sealed partial class CheckoutView : UserControl
{
    public CheckoutView()
    {
        InitializeComponent();
        // The keypad and the amount come first: on a short till the drawing gives them its room.
        SizeChanged += (_, e) => OrderBand.Height = e.NewSize.Height >= 860 ? 84 : e.NewSize.Height >= 740 ? 40 : 0;
    }
}
