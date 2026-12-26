using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Falah.Client.Design;

/// <summary>
/// Shows an item, a section or a whole order as paper-cut layers (see <see cref="IngredientPalette"/>). Decoration: it is
/// hidden from screen readers, takes no input, and the words beside it always say the same thing. One bitmap per
/// drawing, shared by every card that shows it.
/// </summary>
public sealed class LayersView : Grid
{
    private static readonly Dictionary<string, WriteableBitmap> Cache = new();
    private const int CacheLimit = 240;

    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private string? _shown;
    private bool _queued;

    public LayersView()
    {
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Children.Add(_image);
        SizeChanged += (_, _) => Queue();
        Loaded += (_, _) => Queue();
    }

    private static DependencyProperty Register(string name, Type type, object? value) =>
        DependencyProperty.Register(name, type, typeof(LayersView), new PropertyMetadata(value, (d, _) => ((LayersView)d).Queue()));

    /// <summary>What to draw (a <see cref="LayerRecipe"/>).</summary>
    public object? Recipe { get => GetValue(RecipeProperty); set => SetValue(RecipeProperty, value); }
    public static readonly DependencyProperty RecipeProperty = Register(nameof(Recipe), typeof(object), null);

    /// <summary>A named drawing (<see cref="IngredientPalette.Scene"/>), used where there is no item.</summary>
    public string? Scene { get => (string?)GetValue(SceneProperty); set => SetValue(SceneProperty, value); }
    public static readonly DependencyProperty SceneProperty = Register(nameof(Scene), typeof(string), "");

    /// <summary>Gives two items of the same ingredients different waves.</summary>
    public string? Seed { get => (string?)GetValue(SeedProperty); set => SetValue(SeedProperty, value); }
    public static readonly DependencyProperty SeedProperty = Register(nameof(Seed), typeof(string), "");

    /// <summary>Behind the first layer; none leaves it transparent.</summary>
    public Brush? Sky { get => (Brush?)GetValue(SkyProperty); set => SetValue(SkyProperty, value); }
    public static readonly DependencyProperty SkyProperty = Register(nameof(Sky), typeof(Brush), null);

    /// <summary>The last layer: the surface the drawing runs into.</summary>
    public Brush? Base { get => (Brush?)GetValue(BaseProperty); set => SetValue(BaseProperty, value); }
    public static readonly DependencyProperty BaseProperty = Register(nameof(Base), typeof(Brush), null);

    /// <summary>Where the first and the last layer start, as fractions of the height.</summary>
    public double From { get => (double)GetValue(FromProperty); set => SetValue(FromProperty, value); }
    public static readonly DependencyProperty FromProperty = Register(nameof(From), typeof(double), 0.16);
    public double To { get => (double)GetValue(ToProperty); set => SetValue(ToProperty, value); }
    public static readonly DependencyProperty ToProperty = Register(nameof(To), typeof(double), 0.84);

    /// <summary>When set, every layer is this thick and they stack upward from <see cref="To"/>: an order grows by a layer.</summary>
    public double Thickness { get => (double)GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }
    public static readonly DependencyProperty ThicknessProperty = Register(nameof(Thickness), typeof(double), 0d);

    /// <summary>Height of the waves, as a fraction of the height.</summary>
    public double Wave { get => (double)GetValue(WaveProperty); set => SetValue(WaveProperty, value); }
    public static readonly DependencyProperty WaveProperty = Register(nameof(Wave), typeof(double), 0.055);

    /// <summary>A change of what is drawn settles in from above (unless Windows animations are off).</summary>
    public bool Settles { get; set; }

    private void Queue()
    {
        if (_queued) return;
        _queued = true;
        if (!DispatcherQueue.TryEnqueue(() => { _queued = false; Draw(); })) _queued = false;
    }

    private void Draw()
    {
        if (ActualWidth < 2 || ActualHeight < 2 || XamlRoot is null) return;
        var recipe = Recipe as LayerRecipe ?? (string.IsNullOrEmpty(Scene) ? LayerRecipe.Empty : IngredientPalette.Scene(Scene));
        var colors = new List<uint>();
        if (recipe.Bread) colors.Add(IngredientPalette.Bread);
        colors.AddRange(recipe.Colors);
        var ground = Rgb(Base);
        if (ground is { } last) colors.Add(last);
        if (colors.Count == 0) { _image.Source = null; _shown = null; return; }

        // Whole device pixels; very large areas (the sign-in screen) are painted at half size: soft shapes lose nothing.
        var scale = XamlRoot.RasterizationScale * (ActualWidth * ActualHeight > 700_000 ? 0.5 : 1);
        int w = (int)Math.Round(ActualWidth * scale), h = (int)Math.Round(ActualHeight * scale);
        var tops = new double[colors.Count];
        for (var i = 0; i < tops.Length; i++)
            tops[i] = tops.Length == 1 ? (Thickness > 0 ? To : From)
                : Thickness > 0 ? To - (tops.Length - 1 - i) * Thickness / ActualHeight
                : From + (To - From) * i / (tops.Length - 1);
        var plan = new LayerPlan(colors, tops, Seed ?? "", Rgb(Sky), ground is not null, recipe.Bread, Wave);
        var key = $"{w}x{h}@{scale:0.##}|{recipe.Key}|{plan.Sky:X}|{ground:X}|{Seed}|{From}|{To}|{Thickness}|{Wave}";
        if (key == _shown) return;

        if (!Cache.TryGetValue(key, out var bitmap))
        {
            var pixels = LayerPainter.Paint(w, h, scale, plan);
            bitmap = new WriteableBitmap(w, h);
            using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels, 0, pixels.Length);
            bitmap.Invalidate();
            if (Cache.Count >= CacheLimit) Cache.Clear();
            Cache[key] = bitmap;
        }
        var changed = _shown is not null;
        _shown = key;
        _image.Source = bitmap;
        if (changed && Settles) Settle();
    }

    private void Settle()
    {
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;
        var move = new TranslateTransform();
        _image.RenderTransform = move;
        var drop = new DoubleAnimation { From = -12, To = 0, Duration = TimeSpan.FromMilliseconds(240), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Storyboard.SetTarget(drop, move); Storyboard.SetTargetProperty(drop, "Y");
        var board = new Storyboard(); board.Children.Add(drop); board.Begin();
    }

    private static uint? Rgb(Brush? brush) => brush is SolidColorBrush { Color: var c } && c.A > 0 ? (uint)(c.R << 16 | c.G << 8 | c.B) : null;
}
