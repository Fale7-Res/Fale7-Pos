using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace Falah.Client.Design;

/// <summary>
/// Owner, 2026-12-27: what a card with no photo shows - a drawing of a sandwich, a rolled bread, a plate, a skewer or a
/// drink (<see cref="FoodKinds"/>), filled with the colour of what is in the item. Decoration: hidden from screen readers,
/// takes no input; the card's own words say what the item is.
/// </summary>
public sealed class FoodView : Grid
{
    private const uint Crust = 0xD2883A, Crumb = 0xE2A456, Shine = 0xF3C584, Seed = 0xF7E2BC, Pita = 0xE9B878,
        PitaShine = 0xF6D7A6, Spot = 0xC78A46, Dish = 0xFFFFFF, DishEdge = 0xD9D0C2, DishWell = 0xF2ECE2, Stick = 0x8A6A4A,
        Onion = 0xF4F0E6, OnionEdge = 0xE1D6C2, Tomato = 0xE8553E, Glass = 0xEEF6F9, GlassEdge = 0xBFD3DB, Straw = 0xD7262E;

    private readonly Canvas _canvas = new() { Width = 140, Height = 80 };
    private FoodPicture? _shown;

    public FoodView()
    {
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = _canvas });
    }

    /// <summary>What to draw (a <see cref="FoodPicture"/>).</summary>
    public object? Picture { get => GetValue(PictureProperty); set => SetValue(PictureProperty, value); }
    public static readonly DependencyProperty PictureProperty = DependencyProperty.Register(nameof(Picture), typeof(object),
        typeof(FoodView), new PropertyMetadata(null, (d, _) => ((FoodView)d).Draw()));

    private void Draw()
    {
        var picture = Picture as FoodPicture;
        if (Equals(picture, _shown)) return;
        _shown = picture;
        _canvas.Children.Clear();
        if (picture is null) return;
        var fill = picture.Fill;
        Add(Oval(70, 72, 50, 5, Paint(0x000000, 36)));
        switch (picture.Kind)
        {
            case FoodKind.Sandwich:
                Add(Box(14, 40, 112, 24, 12, Paint(Crumb)));
                Add(Curve("M18,43 Q26,34 34,43 Q42,52 50,43 Q58,34 66,43 Q74,52 82,43 Q90,34 98,43 Q106,52 114,43 Q118,38 122,43", Paint(fill), 10));
                Add(Solid("M14,41 C14,14 126,14 126,41 Z", Paint(Crust)));
                Add(Curve("M32,27 Q70,15 108,27", Paint(Shine), 4));
                foreach (var (x, y) in new[] { (50, 31), (72, 26), (94, 31) }) Add(Oval(x, y, 1.8, 1.8, Paint(Seed)));
                break;
            case FoodKind.Wrap:
                Add(Curve("M26,60 Q70,34 114,60", Paint(fill), 14));
                Add(Solid("M20,64 A50,44 0 0 1 120,64 Z", Paint(Pita)));
                Add(Curve("M34,52 A40,34 0 0 1 106,52", Paint(PitaShine), 4));
                foreach (var (x, y) in new[] { (56, 42), (78, 36), (92, 50), (46, 56) }) Add(Oval(x, y, 2.4, 2.4, Paint(Spot)));
                break;
            case FoodKind.Plate:
                Add(Oval(70, 58, 58, 16, Paint(Dish), Paint(DishEdge), 2));
                Add(Oval(70, 57, 42, 10, Paint(DishWell)));
                Add(Solid("M38,57 Q70,14 102,57 Z", Paint(fill)));
                Add(Curve("M54,40 Q68,28 82,40", Paint(0xFFFFFF, 115), 4));
                Add(Oval(60, 50, 3, 3, Paint(0xF0D27A)));
                Add(Oval(80, 46, 3, 3, Paint(Tomato)));
                Add(Oval(70, 36, 3, 3, Paint(0x7FA34A)));
                break;
            case FoodKind.Skewer:
                Add(Curve("M8,46 L132,46", Paint(Stick), 4));
                foreach (var x in new[] { 22, 62, 102 }) Add(Box(x, 33, 20, 26, 7, Paint(fill)));
                Add(Oval(52, 46, 9, 9, Paint(Onion), Paint(OnionEdge), 2));
                Add(Oval(92, 46, 9, 9, Paint(Tomato)));
                Add(Curve("M26,38 L38,38 M66,38 L78,38 M106,38 L118,38", Paint(0xFFFFFF, 90), 3));
                break;
            case FoodKind.Drink:
                Add(Curve("M80,4 L72,42", Paint(Straw), 5));
                Add(Solid("M48,16 L92,16 L85,70 L55,70 Z", Paint(Glass), Paint(GlassEdge), 2));
                Add(Solid("M51,32 L89,32 L85,70 L55,70 Z", Paint(fill)));
                Add(Curve("M57,36 L60,64", Paint(0xFFFFFF, 100), 4));
                Add(Oval(68, 44, 2, 2, Paint(0xFFFFFF, 150)));
                Add(Oval(76, 54, 1.6, 1.6, Paint(0xFFFFFF, 150)));
                break;
        }
    }

    private void Add(UIElement element) => _canvas.Children.Add(element);

    private static SolidColorBrush Paint(uint rgb, byte alpha = 255) =>
        new(Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    private static Geometry Geo(string data) => (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data);

    private static Path Solid(string data, Brush fill, Brush? stroke = null, double thickness = 0) =>
        new() { Data = Geo(data), Fill = fill, Stroke = stroke, StrokeThickness = thickness };

    private static Path Curve(string data, Brush stroke, double thickness) => new()
    {
        Data = Geo(data), Stroke = stroke, StrokeThickness = thickness,
        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
    };

    private static Ellipse Oval(double cx, double cy, double rx, double ry, Brush fill, Brush? stroke = null, double thickness = 0)
    {
        var e = new Ellipse { Width = rx * 2, Height = ry * 2, Fill = fill, Stroke = stroke, StrokeThickness = thickness };
        Canvas.SetLeft(e, cx - rx);
        Canvas.SetTop(e, cy - ry);
        return e;
    }

    private static Rectangle Box(double x, double y, double w, double h, double r, Brush fill)
    {
        var rect = new Rectangle { Width = w, Height = h, RadiusX = r, RadiusY = r, Fill = fill };
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        return rect;
    }
}
