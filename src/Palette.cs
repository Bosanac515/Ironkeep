using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Ironkeep;

/// <summary>Basalt and brushed steel (dark), limestone and forged iron (light). High contrast uses Windows' own colors.</summary>
static class Palette
{
    enum Part { Back, Fore, Accent, OnAccent }

    static readonly (string Name, string Dark, string Light, Part Contrast)[] Colors =
    [
        ("Win", "#15181C", "#F3F2EE", Part.Back),
        ("Stage", "#1B1F25", "#FAF9F6", Part.Back),
        ("Card", "#22272F", "#FFFFFF", Part.Back),
        ("Inset", "#181C21", "#ECEAE4", Part.Back),
        ("Hover", "#29303A", "#E7E4DC", Part.Back),
        ("Active", "#273647", "#E1E7EE", Part.Back),
        ("Line", "#313843", "#DDDAD1", Part.Fore),
        ("LineStrong", "#566173", "#A8A395", Part.Fore),
        ("Ink", "#EFF2F5", "#1B1E23", Part.Fore),
        ("Soft", "#A8B1BD", "#525864", Part.Fore),
        ("Accent", "#6BA0D6", "#2B4C6F", Part.Accent),
        ("AccentFill", "#3B70A8", "#2B4C6F", Part.Accent),   // dark enough for white words on it
        ("OnAccent", "#FFFFFF", "#FFFFFF", Part.OnAccent),
        ("AccentSoft", "#1E2E40", "#E5EDF5", Part.Back),
        ("Good", "#5BC496", "#1F6B4D", Part.Fore),
        ("GoodBack", "#182C24", "#EAF4EF", Part.Back),
        ("Warn", "#E5A94C", "#8A4F0C", Part.Accent),
        ("WarnBack", "#2E2517", "#FBF3E7", Part.Back),
        ("Bad", "#F0867A", "#A6372C", Part.Accent),
        ("BadBack", "#321D1B", "#FCEEEB", Part.Back),
        ("Dim", "#9AA3B2", "#5E6673", Part.Fore),
        ("DimBack", "#22262D", "#EFEFF2", Part.Back),
        ("GlyphInk", "#15181C", "#FFFFFF", Part.Back),       // the mark inside a status sign
        // The keep's stones
        ("StoneTop", "#2B313B", "#E6E3DA", Part.Back), ("StoneBottom", "#22272F", "#D9D5CA", Part.Back),
        ("GoodTop", "#1E332A", "#E3EDE8", Part.Back), ("GoodBottom", "#182922", "#D5E5DD", Part.Back),
        ("WarnTop", "#33291A", "#F7ECDC", Part.Back), ("WarnBottom", "#292014", "#EFE0C8", Part.Back),
        ("BadTop", "#38211F", "#F7E4E1", Part.Back), ("BadBottom", "#2D1A18", "#EED4D0", Part.Back),
        ("StoneEmpty", "#1C2026", "#F5F4F0", Part.Back),
        ("StoneEdge", "#6B7789", "#8A8579", Part.Fore),
        ("Mortar", "#39414E", "#C8C3B6", Part.Fore),
        ("Gate", "#0F1216", "#343A44", Part.Back),
        // Pixel drawings
        ("ArtLine", "#8494A9", "#3E4957", Part.Fore), ("ArtBody", "#3A4454", "#C6CDD6", Part.Back), ("ArtLit", "#E3EAF2", "#FFFFFF", Part.Back),
        ("ArtAccent", "#4B83BD", "#4F7FB0", Part.Accent), ("ArtGreen", "#5BC496", "#2E8C66", Part.Fore), ("ArtAmber", "#E5A94C", "#D9962F", Part.Accent), ("ArtRed", "#C8685D", "#B9574B", Part.Accent),
    ];

    static bool Dark => Store.Settings.Theme switch
    {
        "Light" => false,
        "Windows" => Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0,
        _ => true
    };

    static Color Pick((string Name, string Dark, string Light, Part Contrast) c) => !SystemParameters.HighContrast ? (Color)ColorConverter.ConvertFromString(Dark ? c.Dark : c.Light) : c.Contrast switch
    {
        Part.Back => SystemColors.WindowColor, Part.Fore => SystemColors.WindowTextColor, Part.OnAccent => SystemColors.HighlightTextColor, _ => SystemColors.HighlightColor
    };

    public static void Apply()
    {
        var all = Application.Current.Resources;
        var colors = Colors.ToDictionary(c => c.Name, Pick);
        foreach (var (name, color) in colors) all[name] = new SolidColorBrush(color);
        foreach (var name in new[] { "Stone", "Good", "Warn", "Bad" }) all[name + "Course"] = new LinearGradientBrush(colors[name + "Top"], colors[name + "Bottom"], 90);
        // Stones settle and pages fade in only if Windows animations are on.
        var moves = SystemParameters.ClientAreaAnimation;
        all["Settle"] = new Duration(TimeSpan.FromMilliseconds(moves ? 320 : 0));
        all["Quick"] = new Duration(TimeSpan.FromMilliseconds(moves ? 140 : 0));
    }

    /// <summary>Repaints the parts that are drawn by hand, after the colors change.</summary>
    public static void Repaint(DependencyObject from)
    {
        if (from is Pixels or StorageWall) ((UIElement)from).InvalidateVisual();
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(from); i++) Repaint(VisualTreeHelper.GetChild(from, i));
    }

    /// <summary>Blends the Windows 11 title bar into the window. Older versions ignore it.</summary>
    public static void ColorTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var ground = Pick(Colors[0]);
        int dark = Dark ? 1 : 0, caption = ground.R | ground.G << 8 | ground.B << 16;
        _ = DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));    // DWMWA_USE_IMMERSIVE_DARK_MODE
        _ = DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int)); // DWMWA_CAPTION_COLOR
    }

    [DllImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
