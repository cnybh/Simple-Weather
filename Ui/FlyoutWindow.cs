using System.Drawing;
using System.Drawing.Drawing2D;
using SimpleWeather.Core;
using SimpleWeather.Interop;

namespace SimpleWeather.Ui;

/// <summary>Shared GDI+ helpers for the rounded, shadowed Fluent-style surfaces.</summary>
internal static class Draw
{
    /// <summary>Single line, clipped with an ellipsis when it does not fit.</summary>
    public static StringFormat LeftEllipsis() => new(StringFormat.GenericTypographic)
    {
        FormatFlags = StringFormatFlags.NoWrap,
        Alignment = StringAlignment.Near,
        LineAlignment = StringAlignment.Near,
        Trimming = StringTrimming.EllipsisCharacter,
    };

    public static readonly StringFormat Left = new(StringFormat.GenericTypographic)
    {
        FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        Alignment = StringAlignment.Near,
        LineAlignment = StringAlignment.Near,
    };

    public static readonly StringFormat Right = new(StringFormat.GenericTypographic)
    {
        FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        Alignment = StringAlignment.Far,
        LineAlignment = StringAlignment.Near,
    };

    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var path = new GraphicsPath();

        if (d <= 0.5f)
        {
            path.AddRectangle(r);
            return path;
        }

        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>
    /// Soft drop shadow built from progressively larger, very faint rounded rectangles.
    /// A real Gaussian blur would mean pulling in a graphics stack this build deliberately avoids.
    /// The card itself is borderless, so the shadow is what separates it from the desktop.
    /// </summary>
    public static void Shadow(Graphics g, RectangleF card, float radius, Color color, int layers = 10)
    {
        int baseAlpha = color.A;
        for (int i = layers; i >= 1; i--)
        {
            // Falloff: each ring is fainter than the one inside it.
            int alpha = Math.Max(1, (int)(baseAlpha * (1.0 - ((double)i / (layers + 1))) / 2.0));
            var r = RectangleF.Inflate(card, i, i);
            using var path = RoundedRect(r, radius + i);
            using var brush = new SolidBrush(Color.FromArgb(alpha, color));
            g.FillPath(brush, path);
        }
    }
}

/// <summary>
/// The detail card opened from the strip: current conditions, humidity / wind / pressure and the
/// next three days. Drawn entirely with GDI+ onto a translucent layered surface.
///
/// Styling is the Windows 10 shell flyout, not a Fluent/Win11 one: square corners, a 1px edge,
/// content separated by hairlines rather than boxes. The surface is a 97%-opaque #28292A charcoal
/// veil modeled on the Windows date/time flyout (see <see cref="Theme.CardOpacity"/>) over a DWM
/// blur-behind, so the wallpaper shows faintly through it and is softly blurred underneath.
///
/// The card is anchored to the desktop, not to the strip: <see cref="Apply"/> parks it in the
/// bottom-right corner of the monitor work area so it never sits on the taskbar.
///
/// Every constant below is a 96-DPI native pixel: the card is 360 x 500 at 100% display scaling.
/// The surface follows the monitor DPI; text and glyph rectangles are snapped to whole device
/// pixels in <c>OnPaint</c>, and font sizes are rounded to whole pixels before rasterisation, so
/// the content stays crisp rather than landing on half-pixel positions.
/// </summary>
internal sealed class FlyoutWindow : LayeredWindow
{
    // 1.0.4 card metrics are native device pixels at 96 DPI: 360 x 500, seven forecast days incl.
    // Every text/glyph coordinate is snapped to whole pixels by SnapRect before drawing.
    private const float PadX = 18f;
    private const float PadTop = 16f;
    private const float PadBottom = 16f;

    /// <summary>Windows 10 flyouts have square corners; this is deliberately zero.</summary>
    private const float CardRadius = 0f;

    // Row heights, in design units, and their un-scaled values.
    //
    // They are fields rather than constants because the card has to fit the monitor's work area:
    // seven forecast rows plus four sections is taller than a 1080p work area once the DPI scale
    // is applied, and clipping the card off the top of the screen is worse than tightening it.
    // AdaptTo() shrinks the row scale until the whole card fits; with room to spare every value
    // below is exactly its design figure and the layout is unchanged.
    //
    // They are static because the card is a single instance and its row geometry is a property of
    // the surface, not of a particular window: the static drawing helpers below read them.

    private const float LocationRowBase = 30f;
    private const float DayRowBase = 32f;
    private const float FooterRowBase = 20f;

    /// <summary>
    /// Height of the humidity / wind / pressure row: a label above a value. Tightened from 50 to
    /// 44, then 42, and to 40 for the compact 1.0.4 card — three two-line columns, not a paragraph.
    /// </summary>
    private const float DetailRowBase = 42f;

    /// <summary>
    /// Space around a separator line. 20 was "give the sections air"; 1.0.4 tightens the gap to
    /// 6 so a separator reads as a hairline between compact blocks.
    /// </summary>
    private const float SeparatorGapBase = 6f;

    /// <summary>
    /// Space above every section (location / current / details / forecast). Reduced from 16 to 6
    /// and then to 5 for the compact 1.0.4 card.
    /// </summary>
    private const float SectionGapBase = 6f;

    // --- current-conditions block -------------------------------------------------------------

    /// <summary>Current-conditions glyph, enlarged for the new right-of-temperature layout.</summary>
    private const float GlyphSize = 60f;

    /// <summary>Gap between the glyph column and the text column beside it.</summary>
    private const float GlyphTextGap = 12f;

    /// <summary>Left edge of the large temperature, past the larger glyph.</summary>
    private const float TemperatureX = GlyphSize + GlyphTextGap;

    /// <summary>Width reserved for the large temperature (number + smaller unit).</summary>
    private const float TemperatureColumnWidth = 96f;

    /// <summary>Gap between the temperature column and the condition/feels/range column.</summary>
    private const float ColumnGap = 12f;

    /// <summary>Left edge of the right-hand stack (condition, feels like, low-to-high range).</summary>
    private const float RightColumnX = TemperatureX + TemperatureColumnWidth + ColumnGap;

    // Row offsets inside the current block, and the smallest block that can hold them.
    private const float CurrentConditionDyBase = 22f;
    private const float CurrentFeelsDyBase = 48f;
    private const float CurrentHighLowDyBase = 72f;

    /// <summary>
    /// Current block height. It must hold the enlarged 60px weather glyph and the three-line
    /// right-hand stack (condition at 22, feels-like at 48, range at 72, each drawn into a 20px+
    /// line box). The block is also a fixed part of the 360 x 500 card budget.
    /// </summary>
    private const float CurrentBlockMin = 114f;

    /// <summary>
    /// Current block height when there is room. <see cref="CurrentBlockMin"/> keeps the last row
    /// inside the block; the extra is what stops the four rows from reading as a stack.
    /// </summary>
    private const float CurrentBlockBase = CurrentBlockMin + 6f;

    /// <summary>
    /// Floor for the row scale. Below this the rows would collide with their own type; a card that
    /// cannot fit even at this scale is accepted rather than compressed further, and the layout
    /// section of the README records that case.
    /// </summary>
    private const float MinRowScale = 0.55f;

    private static float _rowScale = 1f;
    private static float _locationRow = LocationRowBase;
    private static float _dayRow = DayRowBase;
    private static float _footerRow = FooterRowBase;
    private static float _detailRow = DetailRowBase;
    private static float _separatorGap = SeparatorGapBase;
    private static float _sectionGap = SectionGapBase;
    private static float _currentBlock = CurrentBlockBase;
    private static float _currentConditionDy = CurrentConditionDyBase;
    private static float _currentFeelsDy = CurrentFeelsDyBase;
    private static float _currentHighLowDy = CurrentHighLowDyBase;

    /// <summary>
    /// How many forecast days the card shows. Matches WeatherService.ForecastDays - 1 so the
    /// request and the drawing cannot drift apart.
    /// </summary>
    private const int DayCount = 7;

    /// <summary>
    /// Visible card width in native pixels at 96 DPI: the requested 360. The forecast rows carry
    /// a condition name between a date column and a temperature-range column, and that table is
    /// what sets the width; the seven-day layout still fits "Thunderstorm" without ellipsising it.
    /// The window and the card are the same rectangle because the DWM blur-behind makes the window
    /// itself the visible surface.
    /// </summary>
    private const int CardWidth = 360;

    /// <summary>Timer that watches for a click landing outside the card.</summary>
    private const int OutsideClickTimerId = 2;
    private const int OutsideClickIntervalMs = 120;

    /// <summary>
    /// How long the strip ignores clicks after the card closes.
    ///
    /// The card sits in the corner of the desktop while the strip is on the taskbar, so a user who
    /// just closed the card and reaches back for the strip can easily double-click straight
    /// through it. Without this the second click would instantly re-open what was just closed,
    /// which reads as the widget being unable to make up its mind.
    /// </summary>
    private const int ReopenSuppressMs = 1000;

    private WeatherController? _controller;

    /// <summary>Tick at which the card last closed; 0 while it is open. Gates re-opening.</summary>
    private long _hiddenAt;

    /// <summary>
    /// True while a click on the strip must be ignored because the card was just closed.
    /// Stamped in <see cref="HideCard"/> — covering the outside click and the click-on-strip case
    /// alike — and cleared by <see cref="ShowCard"/>.
    /// </summary>
    public bool IsReopenSuppressed
        => _hiddenAt != 0 && Environment.TickCount64 - _hiddenAt < ReopenSuppressMs;

    public FlyoutWindow()
        // NoActivate: the card must never steal focus from the user's work, and it keeps the
        // strip's own no-activate behaviour consistent.
        : base("SimpleWeatherFlyout", WidthPx, ContentHeightPx(), noActivate: true)
    {
    }

    /// <summary>Design-space content height with the current row scale applied.</summary>
    private static float ContentHeightUnits() =>
        PadTop + _locationRow + _sectionGap + _currentBlock
        + _separatorGap + 1 + _separatorGap
        + _detailRow
        + _separatorGap + 1 + _separatorGap
        + (_dayRow * DayCount)
        + _sectionGap + _footerRow + PadBottom;

    private static int ContentHeightPx() => Metrics.RoundCard(ContentHeightUnits());

    private static int WidthPx => Metrics.RoundCard(CardWidth);

    /// <summary>
    /// Fits the card inside <paramref name="availablePx"/> by shrinking the row scale, never below
    /// <see cref="MinRowScale"/>.
    ///
    /// At high DPI or on a short work area, seven forecast rows can make the card taller than the
    /// screen. The alternative to tightening is a card whose top is off the screen, so the rows
    /// give way — first the gaps, then the row heights, all by the same factor, which keeps the
    /// layout proportional. Font sizes are untouched: text that is too small to read is a worse
    /// outcome than text with less air around it.
    ///
    /// The solution is searched rather than derived because the scale feeds back into the height
    /// through the rows.
    /// </summary>
    private static void AdaptTo(int availablePx)
    {
        _rowScale = 1f;
        ApplyRowScale(_rowScale);

        if (availablePx <= 0) return;
        if (TotalHeightPx() <= availablePx) return;

        // Smallest scale that still fits: walk the scale down until the card stops exceeding the
        // work area. 25 steps is fine-grained enough that the result is within a pixel or two of
        // the ideal, and this runs on show and on a DPI or work-area change, not per frame.
        for (float s = 0.99f; s >= MinRowScale; s -= 0.01f)
        {
            ApplyRowScale(s);
            if (TotalHeightPx() <= availablePx)
            {
                _rowScale = s;
                return;
            }
        }

        _rowScale = MinRowScale;
        ApplyRowScale(_rowScale);
    }

    /// <summary>Window height in device pixels at the current row scale.</summary>
    private static int TotalHeightPx() => ContentHeightPx();

    /// <summary>Writes one row scale into every row height and offset the drawing code reads.</summary>
    private static void ApplyRowScale(float s)
    {
        _locationRow = LocationRowBase * s;
        _dayRow = DayRowBase * s;
        _footerRow = FooterRowBase * s;
        _detailRow = DetailRowBase * s;
        _separatorGap = SeparatorGapBase * s;
        _sectionGap = SectionGapBase * s;

        _currentConditionDy = CurrentConditionDyBase * s;
        _currentFeelsDy = CurrentFeelsDyBase * s;
        _currentHighLowDy = CurrentHighLowDyBase * s;

        // The block always stays tall enough for its own last row, whatever the scale does to the
        // offsets: 102+20 at scale 1, and never less than the scaled requirement.
        _currentBlock = Math.Max(CurrentBlockMin * s, _currentHighLowDy + 20f);
    }

    /// <summary>
    /// Re-reads state from the controller, re-anchors the card, and repaints.
    ///
    /// The card is parked in the bottom-right corner of the monitor's <b>work area</b>. It used to
    /// open next to the strip (<c>PositionNear</c>); it is now anchored to the desktop instead. The
    /// work area — not the full monitor rectangle — is what keeps it out of the taskbar (and out of
    /// an auto-hidden bar), so the panel never lands on the bar.
    ///
    /// Re-anchoring on every call is not just for the first show: the work area shrinks when the
    /// taskbar grows a second row, and a monitor or DPI change moves it. <c>SetBounds</c> is a
    /// no-op when nothing moved, so the steady state costs nothing.
    /// </summary>
    public void Apply(WeatherController controller)
    {
        _controller = controller;

        var info = TaskbarBand.Probe();

        // Tighten the rows first — the card's height depends on them — then place the card so its
        // bottom-right corner lands on the work-area corner.
        if (info is not null) AdaptTo(info.WorkArea.Height);

        int width = WidthPx;
        int height = TotalHeightPx();

        int x = X;
        int y = Y;
        if (info is not null)
        {
            x = info.WorkArea.Right - width;
            y = info.WorkArea.Bottom - height;
        }

        // SetBounds re-renders internally, so the Render below only runs on the no-op path.
        if (X != x || Y != y || Width != width || Height != height)
        {
            SetBounds(x, y, width, height);
            return;
        }

        Render();
    }

    protected override void OnPaint(Graphics g, int width, int height)
    {
        // Everything from here on is written in 96-DPI design units; the transform maps them onto
        // the real surface, and GDI+ rasterises the fonts at the resulting size.
        float s = Metrics.CardScale;
        g.ScaleTransform(s, s);

        float w = width / s;
        float h = height / s;
        var card = new RectangleF(0, 0, w, h);

        // No drop shadow: it was what separated an opaque card from the desktop, but the fill is
        // translucent now and a translucent panel cannot have a convincing shadow drawn *under*
        // it — the shadow shows through the panel and reads as a dark vignette inside the card.
        // The 1px edge below does the separating job instead.

        // Translucent surface with a 1px edge.
        using (var path = Draw.RoundedRect(card, CardRadius))
        using (var fill = new SolidBrush(Theme.CardBackground))
        {
            g.FillPath(fill, path);
        }

        // The edge stays a true hairline: one device pixel, not one design pixel.
        using (var pen = new Pen(Theme.CardBorder, 1f / s))
        {
            var edge = RectangleF.Inflate(card, -0.5f / s, -0.5f / s);
            g.DrawRectangle(pen, edge.X, edge.Y, edge.Width, edge.Height);
        }

        float left = card.Left + PadX;
        float right = card.Right - PadX;
        float contentWidth = right - left;
        float y = card.Top + PadTop;

        var controller = _controller;
        var snapshot = controller?.Snapshot;

        y = DrawHeader(g, left, contentWidth, y, snapshot);
        y = DrawCurrent(g, left, contentWidth, y, controller, snapshot);
        y = DrawSeparator(g, left, right, y);
        y = DrawDetails(g, left, contentWidth, y, snapshot);
        y = DrawSeparator(g, left, right, y);
        y = DrawForecast(g, left, right, contentWidth, y, controller, snapshot);

        DrawFooter(g, left, right, contentWidth, y, snapshot);
    }

    /// <summary>
    /// Snaps a drawn rectangle (text or weather glyph) to whole device pixels. The card surface is
    /// scaled by a fractional factor (1.2 at 96 DPI), so an un-snapped top-left lands on something
    /// like 19.2 instead of 19 and GDI+ has to smear the edges across two pixel rows. Snapping in
    /// device space keeps the layout in design units while giving the rasteriser an integer
    /// destination.
    /// </summary>
    private static RectangleF SnapRect(RectangleF rect)
    {
        float s = Metrics.CardScale;
        float left = MathF.Round(rect.Left * s, MidpointRounding.AwayFromZero) / s;
        float top = MathF.Round(rect.Top * s, MidpointRounding.AwayFromZero) / s;
        float right = MathF.Round(rect.Right * s, MidpointRounding.AwayFromZero) / s;
        float bottom = MathF.Round(rect.Bottom * s, MidpointRounding.AwayFromZero) / s;

        if (right <= left) right = left + (1f / s);
        if (bottom <= top) bottom = top + (1f / s);
        return RectangleF.FromLTRB(left, top, right, bottom);
    }

    private static void DrawText(Graphics g, string text, Font font, Brush brush, RectangleF rect, StringFormat format)
        => g.DrawString(text, font, brush, SnapRect(rect), format);

    private static void DrawGlyph(Graphics g, int wmoCode, bool isDay, float x, float y, float size)
    {
        var dest = SnapRect(new RectangleF(x, y, size, size));
        int px = Math.Max(1, (int)MathF.Round(dest.Width * Metrics.CardScale, MidpointRounding.AwayFromZero));
        using var glyph = WeatherIcons.Render(wmoCode, isDay, Theme.CardUsesLightTheme, px);
        g.DrawImage(glyph, dest);
    }

    private static void DrawGlyph(Graphics g, WeatherKind kind, bool isDay, float x, float y, float size)
    {
        var dest = SnapRect(new RectangleF(x, y, size, size));
        int px = Math.Max(1, (int)MathF.Round(dest.Width * Metrics.CardScale, MidpointRounding.AwayFromZero));
        using var glyph = WeatherIcons.Render(kind, isDay, Theme.CardUsesLightTheme, px);
        g.DrawImage(glyph, dest);
    }

    // -------------------------------------------------------------- sections

    private static float DrawHeader(Graphics g, float left, float contentWidth, float y, WeatherSnapshot? snapshot)
    {
        using var font = Theme.CardTitleFont();
        using var brush = new SolidBrush(Theme.CardForeground);

        string location = snapshot?.Location.DisplayName ?? Loc.T("App.Name");
        DrawText(g, location, font, brush, new RectangleF(left, y, contentWidth, _locationRow), Draw.LeftEllipsis());

        return y + _locationRow + _sectionGap;
    }

    private static float DrawCurrent(Graphics g, float left, float contentWidth, float y, WeatherController? controller, WeatherSnapshot? snapshot)
    {
        var unit = controller?.Settings.Unit ?? TemperatureUnit.Celsius;

        if (snapshot is null)
        {
            string status = Loc.T(string.IsNullOrEmpty(controller?.StatusKey) ? "Status.Loading" : controller!.StatusKey);
            DrawGlyph(g, WeatherKind.Unknown, true, left, y + ((_currentBlock - GlyphSize) / 2f), GlyphSize);

            using var font = Theme.CardValueFont();
            using var brush = new SolidBrush(Theme.CardSubtle);
            // Centred on the block, like the loaded layout's headline row.
            DrawText(g, status, font, brush,
                new RectangleF(left + TemperatureX, y + 44, contentWidth - TemperatureX, 26), Draw.Left);
            return y + _currentBlock + _separatorGap;
        }

        // The enlarged icon gets its own vertical centre in the block. The large temperature sits
        // beside it, and the condition / feels-like / low-high stack is placed to the right of the
        // temperature rather than under it.
        float glyphTop = y + ((_currentBlock - GlyphSize) / 2f);

        DrawGlyph(g, snapshot.CurrentCode, snapshot.IsDay, left, glyphTop, GlyphSize);

        float tx = left + TemperatureX;
        float tempY = y + 32f;

        // 1. Current temperature — number at the large font, unit symbol two font steps smaller.
        using (var numberFont = Theme.CardLargeFont())
        using (var unitFont = Theme.CardTemperatureUnitFont())
        using (var brush = new SolidBrush(Theme.CardForeground))
        {
            string number = TemperatureUnits.FormatValue(snapshot.TemperatureC, unit);
            string symbol = TemperatureUnits.Symbol(unit);
            var numberSize = g.MeasureString(number, numberFont, new PointF(0, 0), StringFormat.GenericTypographic);

            DrawText(g, number, numberFont, brush,
                new RectangleF(tx, tempY, numberSize.Width + 2f, 48f), Draw.Left);
            DrawText(g, symbol, unitFont, brush,
                new RectangleF(tx + numberSize.Width, tempY + 4f, 44f, 44f), Draw.Left);
        }

        float rightX = left + RightColumnX;
        float rightWidth = Math.Max(40f, contentWidth - RightColumnX);

        // 2. Condition ("Overcast"), to the right of the temperature.
        using (var font = Theme.CardValueFont())
        using (var brush = new SolidBrush(Theme.CardSubtle))
        {
            DrawText(g, WeatherIcons.Describe(snapshot.CurrentCode), font, brush,
                new RectangleF(rightX, y + _currentConditionDy, rightWidth, 26), Draw.LeftEllipsis());
        }

        // 3 & 4. "Feels like" and the low-to-high range, both to the right of the temperature.
        using (var font = Theme.CardLabelFont())
        using (var brush = new SolidBrush(Theme.CardSubtle))
        {
            string line1 = $"{Loc.T("Label.FeelsLike")} {TemperatureUnits.Format(snapshot.ApparentC, unit)}";
            // The range is always low first, then high, in the Windows "7℃ - 3℃" style.
            string range = $"{TemperatureUnits.Format(snapshot.TodayMinC, unit)} - {TemperatureUnits.Format(snapshot.TodayMaxC, unit)}";
            DrawText(g, line1, font, brush, new RectangleF(rightX, y + _currentFeelsDy, rightWidth, 20), Draw.LeftEllipsis());
            DrawText(g, range, font, brush, new RectangleF(rightX, y + _currentHighLowDy, rightWidth, 20), Draw.LeftEllipsis());
        }

        return y + _currentBlock + _separatorGap;
    }

    private static float DrawSeparator(Graphics g, float left, float right, float y)
    {
        using var pen = new Pen(Theme.CardSeparator, 1f);
        g.DrawLine(pen, left, y, right, y);
        return y + 1 + _separatorGap;
    }

    private static float DrawDetails(Graphics g, float left, float contentWidth, float y, WeatherSnapshot? snapshot)
    {
        float column = contentWidth / 3f;
        string[] labels = [Loc.T("Label.Humidity"), Loc.T("Label.Wind"), Loc.T("Label.Pressure")];
        string[] values =
        [
            snapshot is null ? "--" : $"{snapshot.Humidity}%",
            snapshot is null ? "--" : $"{snapshot.WindKph:0.#} km/h",
            snapshot is null ? "--" : $"{snapshot.PressureHpa:0} hPa",
        ];

        for (int i = 0; i < 3; i++)
        {
            float cx = left + (column * i);

            using (var font = Theme.CardLabelFont())
            using (var brush = new SolidBrush(Theme.CardSubtle))
                DrawText(g, labels[i], font, brush, new RectangleF(cx, y, column - 6, 18), Draw.Left);

            using (var font = Theme.CardValueFont())
            using (var brush = new SolidBrush(Theme.CardForeground))
                DrawText(g, values[i], font, brush, new RectangleF(cx, y + 17, column - 6, 22), Draw.Left);
        }

        return y + _detailRow + _separatorGap;
    }

    /// <summary>Forecast rows: date, glyph, condition, temperature range.</summary>
    private static float DrawForecast(Graphics g, float left, float right, float contentWidth, float y, WeatherController? controller, WeatherSnapshot? snapshot)
    {
        var unit = controller?.Settings.Unit ?? TemperatureUnit.Celsius;

        if (snapshot is null || snapshot.Days.Count == 0)
        {
            using var font = Theme.CardValueFont();
            using var brush = new SolidBrush(Theme.CardSubtle);
            DrawText(g, Loc.T("Label.NextDays"), font, brush, new RectangleF(left, y + 6, contentWidth, 24), Draw.Left);
            return y + (_dayRow * DayCount) + _sectionGap;
        }

        var culture = Loc.IsChinese ? System.Globalization.CultureInfo.GetCultureInfo("zh-CN")
                                    : System.Globalization.CultureInfo.CurrentCulture;
        // "Sat 9/26" in English, "9/26 周六" in Chinese — the latter stays compact.
        string pattern = Loc.IsChinese ? "M/d ddd" : "ddd M/d";

        // The forecast table is the one place on the card that is short of horizontal room: seven
        // rows, each with a date, a condition name and a temperature range. Its type is two design
        // sizes below the shared label font (Theme.CardForecastValueFont / CardForecastLabelFont)
        // so all three columns fit whole rather than being ellipsised, and the date/range columns
        // are sized for the widest value each can hold at that size.
        const float glyphSize = 24f;
        const float dateWidth = 62f;
        // Two character cells of breathing room between the weekday/date column and the condition
        // text. The date font is 12px, so two characters are about 14-16px; 16 keeps the columns
        // visibly separate in both "Thu 12/24" and "12/24 周四" without crowding the range column.
        const float dateConditionGap = 16f;
        const float rangeWidth = 78f;

        float dateX = left + glyphSize + 8;
        float textX = dateX + dateWidth + dateConditionGap;
        float textWidth = Math.Max(20f, right - rangeWidth - 8 - textX);

        for (int i = 0; i < DayCount; i++)
        {
            float rowY = y + (i * _dayRow);

            if (i >= snapshot.Days.Count) break;
            var day = snapshot.Days[i];

            DrawGlyph(g, day.WeatherCode, true, left, rowY + ((_dayRow - glyphSize) / 2f), glyphSize);

            using (var font = Theme.CardForecastLabelFont())
            using (var brush = new SolidBrush(Theme.CardSubtle))
                DrawText(g, day.Date.ToString(pattern, culture), font, brush,
                    new RectangleF(dateX, rowY + 9, dateWidth, 18), Draw.Left);

            using (var font = Theme.CardForecastValueFont())
            using (var brush = new SolidBrush(Theme.CardForeground))
            {
                DrawText(g, WeatherIcons.Describe(day.WeatherCode), font, brush,
                    new RectangleF(textX, rowY + 8, textWidth, 22), Draw.LeftEllipsis());
                DrawText(g, TemperatureUnits.FormatRange(day.MinC, day.MaxC, unit), font, brush,
                    new RectangleF(right - rangeWidth, rowY + 8, rangeWidth, 22), Draw.Right);
            }
        }

        return y + (_dayRow * DayCount) + _sectionGap;
    }

    private static void DrawFooter(Graphics g, float left, float right, float contentWidth, float y, WeatherSnapshot? snapshot)
    {
        using var font = Theme.CardLabelFont();
        using var brush = new SolidBrush(Theme.CardSubtle);

        string updated = snapshot is null
            ? string.Empty
            : $"{Loc.T("Label.Updated")} {snapshot.ObservedAt.ToLocalTime():HH:mm}";

        // "Simple Weather" is wider than the "Open-Meteo" it replaced, so the right slot grew;
        // LeftEllipsis is still not used because a clipped product name would be worse than a
        // slightly wider rect, and the rect cannot collide with the timestamp on the left.
        const float RightSlot = 130f;

        DrawText(g, updated, font, brush, new RectangleF(left, y, contentWidth - RightSlot - 8, _footerRow), Draw.LeftEllipsis());
        DrawText(g, Loc.T("App.Name"), font, brush, new RectangleF(right - RightSlot, y, RightSlot, _footerRow), Draw.Right);
    }

    // ---------------------------------------------------------------- input

    protected override IntPtr OnMessage(uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32.WM_TIMER:
                if (wParam.ToInt64() == OutsideClickTimerId && IsClickOutside()) HideCard();
                return IntPtr.Zero;
        }

        return base.OnMessage(msg, wParam, lParam);
    }

    /// <summary>
    /// The card is WS_EX_NOACTIVATE, so it never receives WM_ACTIVATE and cannot rely on losing
    /// focus to dismiss itself. Polling the left mouse button and testing it against the card
    /// rectangle is the reliable equivalent.
    /// </summary>
    private bool IsClickOutside()
    {
        if ((Win32.GetAsyncKeyState(Win32.VK_LBUTTON) & 0x8000) == 0) return false;
        if (!Win32.GetCursorPos(out var pt)) return false;

        return pt.X < X || pt.X >= X + Width || pt.Y < Y || pt.Y >= Y + Height;
    }

    /// <summary>
    /// Shows the card and arms the outside-click watcher.
    ///
    /// There is deliberately no auto-dismiss timer: the card stays until it is dismissed by a click
    /// on the strip or a click outside it. (An earlier revision closed it after five seconds; that
    /// was removed at the user's request.)
    /// </summary>
    public void ShowCard()
    {
        // Enable blur behind before the first frame is shown, otherwise the initial paint is an
        // unblurred (sharp) desktop and the blur snaps in one frame later.
        try
        {
            if (!Win32.EnableBlurBehind(Handle))
                Log.Write("FlyoutWindow: blur-behind request was rejected");
        }
        catch (Exception ex)
        {
            // SetWindowCompositionAttribute is not a documented shell contract; on a build
            // without it the card still works, just with the plain 97% charcoal veil.
            Log.Write("FlyoutWindow: blur-behind unavailable", ex);
        }

        SetVisible(true);
        _hiddenAt = 0;

        Win32.SetTimer(Handle, OutsideClickTimerId, OutsideClickIntervalMs, IntPtr.Zero);
    }

    /// <summary>
    /// Hides the card, disarms the outside-click watcher, and starts the re-open grace period.
    ///
    /// Stamping the close here (rather than at the call sites) is what makes the grace period
    /// cover every way the card can go away: a click outside it and a click on the strip itself.
    /// Calling it twice is harmless — the stamp simply moves, and an already hidden window stays
    /// hidden.
    /// </summary>
    public void HideCard()
    {
        Win32.KillTimer(Handle, new IntPtr(OutsideClickTimerId));
        SetVisible(false);
        _hiddenAt = Environment.TickCount64;
    }
}
