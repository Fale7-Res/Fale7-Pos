using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>A resource key that exists in one client and not in the other compiles, then closes the program when the screen
/// is first measured (redesign 2026-12-26: the basket tabs copied from the till, on the first open shift at the call center).
/// Every key a view names must exist in its own client.</summary>
public class XamlResourceKeyTests
{
    [Theory]
    [InlineData("Falah.Client.CashierWinUI")]
    [InlineData("Falah.Client.CallCenterWinUI")]
    public void Every_resource_a_view_names_exists_in_its_own_client(string client)
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "src", client));
        var files = Directory.EnumerateFiles(root, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar)[0].Equals("bin", StringComparison.OrdinalIgnoreCase)
                     && !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar)[0].Equals("obj", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(f => Path.GetRelativePath(root, f), f => Regex.Replace(File.ReadAllText(f), "<!--.*?-->", "", RegexOptions.Singleline));
        Assert.NotEmpty(files);
        var shared = files.Where(f => f.Key == "App.xaml" || f.Key.StartsWith("Styles")).SelectMany(f => Keys(f.Value)).ToHashSet();

        var missing = files.SelectMany(f =>
        {
            var own = Keys(f.Value).ToHashSet();
            return Used(f.Value).Where(k => !FromWinUi.Contains(k) && !shared.Contains(k) && !own.Contains(k)).Distinct().Select(k => $"{f.Key}: {k}");
        }).ToList();

        Assert.True(missing.Count == 0, string.Join(Environment.NewLine, missing));
    }

    /// <summary>Keys WinUI itself defines (XamlControlsResources); proven by opening a screen that uses them.</summary>
    private static readonly HashSet<string> FromWinUi = ["DefaultAutoSuggestBoxStyle", "DefaultCheckBoxStyle"];

    private static IEnumerable<string> Keys(string xaml) => Regex.Matches(xaml, "x:Key=\"([^\"]+)\"").Select(m => m.Groups[1].Value);

    private static IEnumerable<string> Used(string xaml) =>
        Regex.Matches(xaml, @"\{(?:Static|Theme)Resource (\w+)\}").Concat(Regex.Matches(xaml, "ResourceKey=\"(\\w+)\"")).Select(m => m.Groups[1].Value)
            // BoolToBrushConverter's «selected|unselected» pair of brush keys.
            .Concat(Regex.Matches(xaml, @"ConverterParameter='?(\w+Brush)\|(\w+Brush)").SelectMany(m => new[] { m.Groups[1].Value, m.Groups[2].Value }));

    private static string Here([CallerFilePath] string path = "") => path;
}
