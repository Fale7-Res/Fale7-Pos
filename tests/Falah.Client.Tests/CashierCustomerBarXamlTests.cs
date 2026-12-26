using System.Xml.Linq;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-25: the till takes a delivery's customer in the same bar as the call center, above the menu, when
/// the order type is delivery; the delivery dialog is gone and the cart panel says «جاهز» instead of a details button.</summary>
public sealed class CashierCustomerBarXamlTests
{
    /// <summary>The old delivery dialog stays gone: its place is the customer window with the bar (owner, 2026-12-26).</summary>
    [Fact]
    public void The_old_delivery_dialog_is_gone()
    {
        var view = Load("CashierView.xaml");
        Assert.DoesNotContain(view.Descendants(), e => e.Name.LocalName == "DeliveryDetailsView");
        Assert.False(File.Exists(CallCenterCustomerBarXamlTests.Source("Falah.Client.CashierWinUI", "Views", "DeliveryDetailsView.xaml")));
    }

    [Fact]
    public void Every_control_of_the_bar_is_there_once_and_no_repeat_order()
    {
        var ids = Load("CustomerBarView.xaml").Descendants()
            .Select(e => (string?)e.Attribute("AutomationProperties.AutomationId")).Where(id => id is not null).ToList();

        foreach (var id in CallCenterCustomerBarXamlTests.BarIds) Assert.Equal(1, ids.Count(i => i == id));
        Assert.DoesNotContain("Bar_RepeatLastOrder", ids);
    }

    [Fact]
    public void The_search_and_the_address_line_are_bound_both_ways_as_they_are_typed()
    {
        var bar = Load("CustomerBarView.xaml").Descendants().ToList();
        var search = bar.Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "Bar_Search");
        var line = bar.Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "Bar_AddressLine");

        Assert.Contains("CustomerSearchText", (string?)search.Attribute("Text"));
        Assert.Equal("False", (string?)search.Attribute("UpdateTextOnSelect"));
        Assert.Contains("DeliveryAddressLine", (string?)line.Attribute("Text"));
        Assert.Contains("UpdateSourceTrigger=PropertyChanged", (string?)line.Attribute("Text"));
    }

    [Fact]
    public void F12_and_Escape_are_on_the_till()
    {
        var keys = Load("CashierView.xaml").Descendants().Where(e => e.Name.LocalName == "KeyboardAccelerator")
            .Select(e => (string?)e.Attribute("Key")).ToList();

        Assert.Contains("F12", keys);
        Assert.Contains("Escape", keys);
    }

    [Fact]
    public void The_cart_panel_shows_the_readiness_line_instead_of_the_details_button()
    {
        var panel = Load("CartPanelView.xaml");

        Assert.Contains(panel.Descendants(), e => e.Name.LocalName == "TextBlock" && ((string?)e.Attribute("Text") ?? "").Contains("Readiness.Text"));
        Assert.DoesNotContain("OpenDeliveryEditorCommand", panel.ToString());
    }

    private static XDocument Load(string view) => XDocument.Load(CallCenterCustomerBarXamlTests.Source("Falah.Client.CashierWinUI", "Views", view));
}
