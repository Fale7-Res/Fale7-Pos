using Xunit;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-27: «هنشيل الجزء اللي فالسله اللي تحت اللي بيتضاف كل ما اضيف منتج ده و في واجهه تسجيل الدخول شيل الوان
/// الرينبو ... و تشيل اثر الرينبو من قائمه الانتظار و من اي شئ جوه السيستم». No screen of either app draws the coloured layers any more
/// (the strip under the basket, the sign-in background, the waiting-list column heads, the payment band, the dashboard, the line marks).
/// The section icons and the food drawings stay.</summary>
public sealed class NoLayersOnScreenTests
{
    public static TheoryData<string> Screens()
    {
        var data = new TheoryData<string>();
        foreach (var app in new[] { "Falah.Client.CashierWinUI", "Falah.Client.CallCenterWinUI" })
            foreach (var file in Directory.EnumerateFiles(Source(app, "Views"), "*.xaml", SearchOption.AllDirectories))
                data.Add(Path.GetRelativePath(Source(), file));
        return data;
    }

    [Theory]
    [MemberData(nameof(Screens))]
    public void No_screen_draws_the_layers(string screen)
    {
        var text = File.ReadAllText(Source(screen));
        Assert.DoesNotContain("LayersView", text);
        Assert.DoesNotContain("SignInSkyBrush", text);
    }

    [Theory]
    [InlineData("Falah.Client.CashierWinUI", "CartPanelView.xaml.cs")]
    [InlineData("Falah.Client.CallCenterWinUI", "CallCenterOrderPanelView.xaml.cs")]
    [InlineData("Falah.Client.CashierWinUI", "CheckoutView.xaml.cs")]
    public void No_code_sizes_a_drawing_that_is_gone(string app, string file)
    {
        var text = File.ReadAllText(Source(app, "Views", file));
        Assert.DoesNotContain("OrderStrata", text);
        Assert.DoesNotContain("OrderBand", text);
    }

    private static string Source(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Falah.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(new[] { dir!.FullName, "src" }.Concat(parts).ToArray());
    }
}
