using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Mcd.App;

/// <summary>
/// The style the program wears - standard, glass or classic, the same three
/// Master Audio Switcher has - and the accent that goes with it.
/// </summary>
/// <remarks>
/// <para>
/// The accent is the program's own, a teal, in the first two; classic takes
/// the one chosen in Windows. The framework's controls are given it by
/// changing the colour of the framework's own accent brushes, where they are:
/// everything already drawn with them follows at once, and an override of
/// SystemAccentColor would have waited for the next change of theme.
/// </para>
/// <para>
/// High contrast has a dictionary of its own and is not touched.
/// </para>
/// </remarks>
public static class Skin
{
    /// <summary>What each style is called in config.json, in the order offered.</summary>
    public static readonly string[] Names = ["standard", "glass", "classic"];

    /// <summary>The style worn now. Anything unknown is the classic one.</summary>
    public static string Worn { get; private set; } = string.Empty;

    public static bool Glass => Worn == "glass";

    private static readonly UISettings System = new();

    private static readonly AccessibilitySettings Access = new();

    /// <summary>High contrast has colours of its own, and they come before any style.</summary>
    public static bool Contrast => Access.HighContrast;

    private static DispatcherQueue? _ui;

    // Kept and recoloured rather than made anew: a reading that wears
    // Windows' accent follows it when it changes.
    private static readonly SolidColorBrush OnDark = new();
    private static readonly SolidColorBrush OnLight = new();

    /// <summary>The accent chosen in Windows, for a reading told to wear that one.</summary>
    public static Brush OfWindows(bool dark) => dark ? OnDark : OnLight;

    /// <summary>What is filled with the accent.</summary>
    public static Color Accent(bool dark) => Worn switch
    {
        "glass" => Hue(0x287E85),
        "classic" => System.GetColorValue(dark ? UIColorType.AccentLight2 : UIColorType.AccentDark1),
        _ => Hue(dark ? 0x38A3ABu : 0x1F6F76u),
    };

    /// <summary>What is written on it.</summary>
    public static Color OnAccent(bool dark) => Worn switch
    {
        "glass" => Hue(0xFFFFFF),
        "classic" => Hue(dark ? 0x000000u : 0xFFFFFFu),
        _ => Hue(dark ? 0x04191Bu : 0xFFFFFFu),
    };

    /// <summary>What is written or drawn in it, on the ground.</summary>
    private static Color Mark(bool dark) => Worn switch
    {
        "glass" => Hue(dark ? 0x3FA6ADu : 0x287E85u),
        "classic" => System.GetColorValue(dark ? UIColorType.AccentLight3 : UIColorType.AccentDark2),
        _ => Accent(dark),
    };

    /// <summary>Puts a style on. On the interface thread.</summary>
    public static void Wear(string? style)
    {
        string wanted = Array.IndexOf(Names, style) >= 0 ? style! : "classic";

        if (_ui is null)
        {
            _ui = DispatcherQueue.GetForCurrentThread();
            System.ColorValuesChanged += (_, _) => _ui.TryEnqueue(Paint);
        }

        if (Worn != wanted)
        {
            Worn = wanted;
            Paint();
        }
    }

    private static void Paint()
    {
        OnDark.Color = System.GetColorValue(UIColorType.AccentLight3);
        OnLight.Color = System.GetColorValue(UIColorType.AccentDark2);
        Paint(Application.Current.Resources);
    }

    private static void Paint(ResourceDictionary dictionary)
    {
        foreach ((string name, bool dark) in new[] { ("Default", true), ("Dark", true), ("Light", false) })
        {
            if (!dictionary.ThemeDictionaries.TryGetValue(name, out object? themed)
                || themed is not ResourceDictionary inTheme)
            {
                continue;
            }

            foreach (string key in new[]
            {
                "AccentFillColorDefaultBrush", "AccentFillColorSecondaryBrush", "AccentFillColorTertiaryBrush",
                "AccentFillColorSelectedTextBackgroundBrush", "SystemFillColorAttentionBrush",
            })
            {
                Set(inTheme, key, Accent(dark));
            }

            foreach (string key in new[]
            {
                "AccentTextFillColorPrimaryBrush", "AccentTextFillColorSecondaryBrush", "AccentTextFillColorTertiaryBrush",
            })
            {
                Set(inTheme, key, Mark(dark));
            }

            Color ink = OnAccent(dark);
            Set(inTheme, "TextOnAccentFillColorPrimaryBrush", ink);
            Set(inTheme, "TextOnAccentFillColorSecondaryBrush", Color.FromArgb(0xB3, ink.R, ink.G, ink.B));

            // The line under a field that is being typed in: its first stop is
            // the accent, the second the ordinary edge.
            if (inTheme.TryGetValue("TextControlElevationBorderFocusedBrush", out object? found)
                && found is LinearGradientBrush { GradientStops.Count: > 0 } line)
            {
                line.GradientStops[0].Color = Accent(dark);
            }
        }

        foreach (ResourceDictionary merged in dictionary.MergedDictionaries)
        {
            Paint(merged);
        }
    }

    private static void Set(ResourceDictionary dictionary, string key, Color colour)
    {
        if (dictionary.TryGetValue(key, out object? found) && found is SolidColorBrush brush)
        {
            brush.Color = colour;
        }
    }

    private static Color Hue(uint rgb) =>
        Color.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
}
