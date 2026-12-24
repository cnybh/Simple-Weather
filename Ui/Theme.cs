using System.Drawing;
using Microsoft.Win32;
using SimpleWeather.Core;

namespace SimpleWeather.Ui;

/// <summary>
/// Shell colours and fonts. Windows keeps two independent theme switches under one key:
/// <c>SystemUsesLightTheme</c> drives the taskbar, <c>AppsUseLightTheme</c> drives normal
/// windows. Reading only the latter is the classic mistake that leaves light content on a
/// dark taskbar.
///
/// The strip and the menu are <b>shell</b> surfaces — they hang off the taskbar and are read next
/// to the shell's own battery/network flyout and its context menus — so they follow
/// <c>SystemUsesLightTheme</c>. The weather card is deliberately different: it is always a
/// #28292A charcoal translucent veil with light content, in either theme, matching the Windows
/// date/time flyout. Measured on the reference machine
/// (Windows 10 22H2, dark taskbar with light apps) the shell draws those surfaces as:
///
/// <list type="bullet">
/// <item>taskbar context menu: fill #2B2B2B, 1px #A0A0A0 border, white 12px text, #414141 hover,
///       #808080 separators inset 10px, 32px rows, square corners;</item>
/// <item>battery flyout: square corners, a #2B2B2B base tint (its translucency is DWM acrylic;
///       the card below approximates it with per-pixel alpha over a DWM blur-behind).</item>
/// </list>
/// </summary>
internal static class Theme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    /// <summary>Read and logged for diagnostics; the shell surfaces below only use the system flag.</summary>
    public static bool AppsUseLightTheme { get; private set; }

    public static bool SystemUsesLightTheme { get; private set; }

    public static void Refresh()
    {
        AppsUseLightTheme = ReadDword("AppsUseLightTheme");
        SystemUsesLightTheme = ReadDword("SystemUsesLightTheme");
    }

    private static bool ReadDword(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey, writable: false);
            if (key?.GetValue(name) is int value) return value != 0;
        }
        catch
        {
            // Registry unavailable -> assume the Windows 10 default (dark shell).
        }

        return false;
    }

    /// <summary>
    /// GDI+ has weak font fallback, so the CJK-capable family is selected explicitly for the
    /// Chinese table instead of relying on substitution.
    /// </summary>
    public static string UiFontFamily => Loc.IsChinese ? "Microsoft YaHei UI" : "Segoe UI";

    // Font sizes are 96-DPI design values. The card and the menu additionally draw inside a scale
    // transform (see FlyoutWindow.OnPaint / MenuWindow.OnPaint), so their fonts stay in design
    // units; the strip has no transform, hence the explicit Metrics.Px below.
    /// <summary>Round a device font size to a whole pixel, halves away from zero (四舍五入).</summary>
    private static float RoundDevicePx(float devicePx)
        => MathF.Max(1f, MathF.Round(devicePx, MidpointRounding.AwayFromZero));

    /// <summary>Strip text size in whole device pixels; the strip only ever shrinks it by whole
    /// pixels too, so the taskbar widget's text never lands on a fractional font size.</summary>
    public static float StripFontSize => RoundDevicePx(Metrics.Px(15f));

    /// <summary>
    /// Card type sizes. The card is designed at native device pixels and its drawing transform is
    /// the monitor DPI only (no 1.2x design boost), so at 96 DPI these values are used directly.
    /// At other DPI settings the final device size is rounded to a whole pixel.
    /// </summary>
    private static float CardFontSize(float designPx)
    {
        float devicePx = designPx * Metrics.CardScale;
        return RoundDevicePx(devicePx) / Metrics.CardScale;
    }

    public static Font CardTitleFont() => new(UiFontFamily, CardFontSize(18f), FontStyle.Regular, GraphicsUnit.Pixel);
    public static Font CardValueFont() => new(UiFontFamily, CardFontSize(16f), FontStyle.Regular, GraphicsUnit.Pixel);
    public static Font CardLargeFont() => new(UiFontFamily, CardFontSize(40f), FontStyle.Regular, GraphicsUnit.Pixel);
    /// <summary>The degree/unit glyph beside the large current temperature. It is two 2px font
    /// steps smaller than the 40px number (36px), per the requested smaller Celsius marker.</summary>
    public static Font CardTemperatureUnitFont() => new(UiFontFamily, CardFontSize(36f), FontStyle.Regular, GraphicsUnit.Pixel);
    public static Font CardLabelFont() => new(UiFontFamily, CardFontSize(14f), FontStyle.Regular, GraphicsUnit.Pixel);

    /// <summary>
    /// The forecast table's type: two design sizes below <see cref="CardLabelFont"/>, so a date,
    /// a condition name and a temperature range all fit their columns without being ellipsised.
    /// The seven-day table is the one place where the card is genuinely short of horizontal room,
    /// so it gets its own size rather than shrinking the shared label font.
    /// </summary>
    public static Font CardForecastValueFont() => new(UiFontFamily, CardFontSize(14f), FontStyle.Regular, GraphicsUnit.Pixel);

    /// <summary>The forecast table's date column, two design sizes below <see cref="CardLabelFont"/>.</summary>
    public static Font CardForecastLabelFont() => new(UiFontFamily, CardFontSize(12f), FontStyle.Regular, GraphicsUnit.Pixel);

    /// <summary>
    /// Menu font, in design units. Windows draws menus with <c>NONCLIENTMETRICS.lfMenuFont</c>, which
    /// is Segoe UI at lfHeight -12 (9pt) on the reference machine, and menus are the one place where
    /// the shell's own font is noticeably smaller than the flyout body text.
    /// </summary>
    public static Font MenuFont()
        => new(UiFontFamily,
            RoundDevicePx(12f * Metrics.DpiScale) / Metrics.DpiScale,
            FontStyle.Regular, GraphicsUnit.Pixel);

    // ------------------------------------------------------------- colours

    public static Color StripForeground => SystemUsesLightTheme
        ? Color.FromArgb(0x1A, 0x1A, 0x1A)
        : Color.FromArgb(0xFF, 0xFF, 0xFF);

    /// <summary>
    /// Flyout surface: a 97%-opaque #28292A charcoal veil, matching the Windows date/time flyout,
    /// not an opaque theme colour. The card is a layered window; <c>UpdateLayeredWindow</c>
    /// composites the charcoal over the desktop and a DWM blur-behind softens what shows through
    /// the remaining 3%. This is deliberately the same surface in both shell themes; the content
    /// colours below are therefore the dark-panel set in every theme.
    /// </summary>
    public static Color CardBackground => Color.FromArgb(CardOpacity, 0x28, 0x29, 0x2A);

    /// <summary>Card fill opacity as a byte; 247/255 is the requested 97%.</summary>
    public const int CardOpacity = 247;

    /// <summary>
    /// The card is a dark veil in every theme, so its glyphs must use the dark-surface palette
    /// (light artwork) rather than the one selected for the taskbar's own light/dark theme.
    /// </summary>
    public const bool CardUsesLightTheme = false;

    /// <summary>
    /// Hairline around the card. #454748 is the frame colour measured on the Windows date/time
    /// flyout in the supplied reference image.
    /// </summary>
    public static Color CardBorder => Color.FromArgb(0x45, 0x47, 0x48);

    /// <summary>Colour of the soft drop shadow beneath the card.</summary>
    public static Color CardShadow => SystemUsesLightTheme
        ? Color.FromArgb(0x30, 0x00, 0x00, 0x00)
        : Color.FromArgb(0x60, 0x00, 0x00, 0x00);

    public static Color CardForeground => Color.FromArgb(0xFF, 0xFF, 0xFF);

    public static Color CardSubtle => Color.FromArgb(0xA8, 0xA8, 0xA8);

    /// <summary>Hairline separators between sections, #525354 from the same reference flyout.</summary>
    public static Color CardSeparator => Color.FromArgb(0x52, 0x53, 0x54);

    // ---------------------------------------------------------- menu colours
    // Values measured from this machine's own menus: the dark taskbar menu (hover #414141,
    // separator #808080) and the light desktop menu (#F0F0F0 fill with a lighter #F5F5F5 hover).

    /// <summary>Menu surface: opaque, square, 1px border — a plain Win32 menu, not a Fluent popup.</summary>
    public static Color MenuBackground => SystemUsesLightTheme
        ? Color.FromArgb(0xF0, 0xF0, 0xF0)
        : Color.FromArgb(0x2B, 0x2B, 0x2B);

    public static Color MenuForeground => SystemUsesLightTheme
        ? Color.FromArgb(0x00, 0x00, 0x00)
        : Color.FromArgb(0xFF, 0xFF, 0xFF);

    /// <summary>Menu frame, the shell's #A0A0A0 border in either theme.</summary>
    public static Color MenuBorder => Color.FromArgb(0xA0, 0xA0, 0xA0);

    /// <summary>Hovered row: a full-width lighter rectangle, no rounded corners.</summary>
    public static Color MenuHover => SystemUsesLightTheme
        ? Color.FromArgb(0xF5, 0xF5, 0xF5)
        : Color.FromArgb(0x41, 0x41, 0x41);

    /// <summary>Separator line, drawn 10px in from both edges as the shell does.</summary>
    public static Color MenuSeparator => SystemUsesLightTheme
        ? Color.FromArgb(0xA0, 0xA0, 0xA0)
        : Color.FromArgb(0x80, 0x80, 0x80);

    public static Color Accent => SystemUsesLightTheme
        ? Color.FromArgb(0x00, 0x5F, 0xB8)
        : Color.FromArgb(0x4C, 0xC2, 0xFF);
}
