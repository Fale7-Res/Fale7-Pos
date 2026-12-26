using System.Xml.Linq;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-25: the call center takes a delivery's customer in a bar across the top of the order screen, above
/// the menu - one search box, the name, the address in one line with what the program understood, the service - and the
/// order panel says «جاهز» or what is missing above «تسجيل». F12 registers the order.</summary>
public sealed class CallCenterCustomerBarXamlTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    internal static readonly string[] BarIds =
    {
        "Bar_Search", "Bar_Name", "Bar_NameBox", "Bar_Address", "Bar_Service", "Bar_CustomerWarning",
        "Bar_AddressLine", "Bar_Chips", "Bar_SaveFix", "Bar_SaveAsNew", "Bar_CancelFix",
    };

    /// <summary>Owner, 2026-12-26 («خليه زي ما كان»): not above the menu - a line in the order panel opens the bar in a window,
    /// as the delivery details opened before 2026-12-25.</summary>
    [Theory]
    [InlineData("Falah.Client.CallCenterWinUI", "CallCenterView.xaml", "CallCenterCustomerBarView", "CallCenterOrderPanelView.xaml")]
    [InlineData("Falah.Client.CashierWinUI", "CashierView.xaml", "CustomerBarView", "CartPanelView.xaml")]
    public void The_bar_opens_in_a_window_from_a_line_in_the_order_panel(string project, string screen, string barView, string panelView)
    {
        var view = XDocument.Load(Source(project, "Views", screen));
        var bar = Single(view, barView);
        var strip = Single(view, "CategoryStripView");
        var window = bar.Ancestors().First(a => ((string?)a.Attribute("Visibility") ?? "").Contains("IsCustomerWindowOpen"));

        Assert.DoesNotContain(strip, window.Descendants());
        Assert.DoesNotContain(bar, strip.Parent!.Descendants());   // nothing of it above the menu any more
        Assert.Contains("OverlayBrush", (string?)window.Attribute("Background"));
        // Seen on screen 2026-12-26: the boxes inside kept Esc from the screen's shortcuts - the window takes its own keys.
        Assert.Equal("OnCustomerWindowKeyDown", (string?)window.Attribute("PreviewKeyDown"));
        var all = window.Descendants().ToList();
        Assert.Contains(all, e => ((string?)e.Attribute("CloseCommand") ?? "").Contains("CloseCustomerWindowCommand"));
        var done = all.Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "CustomerWindow_Done");
        Assert.Contains("FinishCustomerWindowCommand", (string?)done.Attribute("Command"));
        Assert.Contains(all, e => e.Name.LocalName == "TextBlock" && ((string?)e.Attribute("Text") ?? "").Contains("Readiness.Text"));

        var panel = XDocument.Load(Source(project, "Views", panelView)).Descendants().ToList();
        var line = panel.Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "Order_CustomerLine");
        Assert.Contains("OpenCustomerWindowCommand", (string?)line.Attribute("Command"));
        Assert.Contains("IsDelivery", (string?)line.Attribute("Visibility"));
        Assert.Contains(line.Descendants(), e => ((string?)e.Attribute("Text") ?? "").Contains("CustomerSideLine"));
    }

    [Fact]
    public void Every_control_of_the_bar_is_there_once()
    {
        var ids = Load("CallCenterCustomerBarView.xaml").Descendants()
            .Select(e => (string?)e.Attribute("AutomationProperties.AutomationId")).Where(id => id is not null).ToList();

        foreach (var id in BarIds.Append("Bar_RepeatLastOrder")) Assert.Equal(1, ids.Count(i => i == id));
    }

    [Fact]
    public void The_search_and_the_address_line_are_bound_both_ways_as_they_are_typed()
    {
        var bar = Load("CallCenterCustomerBarView.xaml").Descendants().ToList();
        var search = bar.Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "Bar_Search");
        var line = bar.Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "Bar_AddressLine");

        Assert.Equal("AutoSuggestBox", search.Name.LocalName);
        Assert.Contains("CustomerSearchText", (string?)search.Attribute("Text"));
        Assert.Contains("Mode=TwoWay", (string?)search.Attribute("Text"));
        // Arrowing through the rows must not put a row's text in the box (that would be another search).
        Assert.Equal("False", (string?)search.Attribute("UpdateTextOnSelect"));
        Assert.Contains("DeliveryAddressLine", (string?)line.Attribute("Text"));
        Assert.Contains("Mode=TwoWay", (string?)line.Attribute("Text"));
        Assert.Contains("UpdateSourceTrigger=PropertyChanged", (string?)line.Attribute("Text"));
    }

    [Fact]
    public void F12_registers_and_Escape_closes_the_search()
    {
        var keys = Load("CallCenterView.xaml").Descendants().Where(e => e.Name.LocalName == "KeyboardAccelerator")
            .Select(e => (string?)e.Attribute("Key")).ToList();

        Assert.Contains("F12", keys);
        Assert.Contains("Escape", keys);
    }

    [Fact]
    public void The_order_panel_shows_the_readiness_line_and_registers_only_when_ready()
    {
        var panel = Load("CallCenterOrderPanelView.xaml").Descendants().ToList();

        Assert.Contains(panel, e => e.Name.LocalName == "TextBlock" && ((string?)e.Attribute("Text") ?? "").Contains("Readiness.Text"));
        var submit = panel.Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "SubmitCallCenterOrderButton");
        Assert.Contains("CanRegisterOrder", (string?)submit.Attribute("IsEnabled"));
    }

    /// <summary>Seen on screen 2026-12-25: the saved-addresses list opened empty. A flyout is a popup outside the control's
    /// tree, so «ElementName=Root» finds nothing there; the list takes the button's data and its buttons go through the
    /// code-behind.</summary>
    [Theory]
    [InlineData("Falah.Client.CallCenterWinUI", "CallCenterCustomerBarView.xaml")]
    [InlineData("Falah.Client.CashierWinUI", "CustomerBarView.xaml")]
    public void The_saved_addresses_list_binds_nothing_through_an_element_name(string project, string view)
    {
        var flyout = Assert.Single(XDocument.Load(Source(project, "Views", view)).Descendants(), e => e.Name.LocalName == "Flyout");
        var bindings = flyout.DescendantsAndSelf().SelectMany(e => e.Attributes()).Select(a => a.Value).Where(v => v.StartsWith("{Binding")).ToList();

        Assert.DoesNotContain(bindings, b => b.Contains("ElementName"));
        Assert.DoesNotContain(flyout.Descendants().SelectMany(e => e.Attributes()), a => a.Name.LocalName == "DataContext");
        var panel = flyout.Elements().Single(e => !e.Name.LocalName.Contains('.'));   // the content, not Flyout.FlyoutPresenterStyle
        Assert.Equal("RightToLeft", (string?)panel.Attribute("FlowDirection"));
    }

    /// <summary>2026-12-25 a ready bar folded into one line above the menu; inside the window (owner, 2026-12-26) the bar is
    /// always whole and the window, not the focus, decides when it goes.</summary>
    [Theory]
    [InlineData("Falah.Client.CallCenterWinUI", "CallCenterCustomerBarView")]
    [InlineData("Falah.Client.CashierWinUI", "CustomerBarView")]
    public void The_bar_in_the_window_has_no_folded_line(string project, string view)
    {
        var xaml = File.ReadAllText(Source(project, "Views", view + ".xaml"));
        var code = File.ReadAllText(Source(project, "Views", view + ".xaml.cs"));

        foreach (var gone in new[] { "IsCustomerBarCollapsed", "Bar_Expand", "Bar_Summary", "LosingFocus", "GettingFocus" })
            Assert.DoesNotContain(gone, xaml);
        Assert.DoesNotContain("CustomerBarFocusChanged", code);
    }

    /// <summary>Seen on screen 2026-12-25: the till's bar always had an empty line under it - its error line showed while
    /// a property the till does not have was null. A message line is shown by the same text it shows.</summary>
    [Theory]
    [InlineData("Falah.Client.CallCenterWinUI", "CallCenterCustomerBarView.xaml")]
    [InlineData("Falah.Client.CashierWinUI", "CustomerBarView.xaml")]
    public void A_message_line_shows_only_with_its_own_text(string project, string view)
    {
        static string? PathOf(string? binding) => binding is null ? null
            : System.Text.RegularExpressions.Regex.Match(binding, @"\{Binding\s+([\w.]+)").Groups[1].Value;
        var lines = XDocument.Load(Source(project, "Views", view)).Descendants()
            .Where(e => e.Name.LocalName == "TextBlock" && ((string?)e.Attribute("Visibility") ?? "").Contains("NullToCollapsedConverter")).ToList();

        Assert.NotEmpty(lines);
        foreach (var line in lines) Assert.Equal(PathOf((string?)line.Attribute("Text")), PathOf((string?)line.Attribute("Visibility")));
    }

    private static XElement Single(XDocument doc, string localName) => Assert.Single(doc.Descendants(), e => e.Name.LocalName == localName);
    private static int Row(XElement e) => int.TryParse((string?)e.Attribute("Grid.Row"), out var r) ? r : 0;

    private static XDocument Load(string view) => XDocument.Load(Source("Falah.Client.CallCenterWinUI", "Views", view));

    internal static string Source(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Falah.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(new[] { dir!.FullName, "src" }.Concat(parts).ToArray());
    }
}
