using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using OpenWigi.Sdk;

namespace OpenWigiDash.SmartLifePlugin.Rendering;

/// <summary>
/// Desenha um <see cref="TileVisual"/> na área de conteúdo (o host pinta moldura e canto). As medidas partem do
/// Small (198x143) e escalam com o tamanho; Mini (altura abaixo de 100) mostra só ícone e um texto curto. Por baixo de
/// tudo vai o símbolo do Smart Life grande, em degradê, um tom acima do fundo.
/// </summary>
public static class TileRenderer
{
    private const float RefWidth = 198, RefHeight = 143;

    public static WidgetFrame Render(PixelSize size, WidgetTheme theme, TileVisual visual)
    {
        using var bitmap = new Bitmap(Math.Max(1, size.Width), Math.Max(1, size.Height), PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            var fonts = new Fonts(theme);
            var background = visual.Accent is { } accent && visual.Layout is TileLayout.Standard or TileLayout.Sensor
                ? TilePalette.Tint(accent, 0.22)
                : TilePalette.Background;
            g.Clear(background);
            // O símbolo do Smart Life no canto, como o ícone do app: casa branca sobre o quadrado azul. Misturado ao fundo
            // (LogoStrength) para marcar o tile sem brigar com o valor grande; as cores de estado ficam no fundo do tile.
            DrawLogo(g, size, background);

            var mini = size.Height < 100;
            var wide = size.Width >= size.Height * 2.2f;
            switch (visual.Layout)
            {
                case TileLayout.Offline:
                    DrawOffline(g, size, fonts, visual, mini);
                    break;
                case TileLayout.Catalog:
                    DrawCatalog(g, size, fonts, visual, background);
                    break;
                case TileLayout.Sensor when !mini:
                    DrawSensor(g, size, fonts, visual, background, wide);
                    break;
                default:
                    if (mini)
                    {
                        DrawMini(g, size, fonts, visual, background);
                        break;
                    }
                    var body = size;
                    if (visual.Steps)
                        body = DrawSteps(g, size, fonts, visual);
                    if (body.Width >= body.Height * 2.2f)
                        DrawStandardWide(g, body, fonts, visual, background);
                    else
                        DrawStandardSmall(g, body, fonts, visual, background);
                    break;
            }

            if (visual.Press is { } press and > 0)
            {
                using var brush = new SolidBrush(Color.FromArgb(220, 255, 255, 255));
                g.FillRectangle(brush, 0, size.Height - 4, (float)(size.Width * Math.Clamp(press, 0, 1)), 4);
            }
        }
        return ToFrame(bitmap);
    }

    /// <summary>Largura da coluna de "+" e "−" (os toques usam a mesma conta).</summary>
    public static float StepsWidth(PixelSize size) => Math.Min(size.Width * 0.24f, 54 * Math.Max(1f, size.Height / RefHeight));

    // ---- layouts ----

    private static void DrawCatalog(Graphics g, PixelSize size, Fonts fonts, TileVisual v, Color background)
    {
        // O Manager reduz o quadro inteiro para a caixa do catálogo (88x64), seja Mini, Small ou Large: as medidas são
        // proporcionais à altura, para o rótulo sair do mesmo tamanho na tela.
        var labelHeight = Math.Max(12, size.Height / 5f);
        var hasLabel = !string.IsNullOrEmpty(v.Big);
        var textBlock = hasLabel ? labelHeight + size.Height * 0.05f : 0;
        var top = size.Height * 0.04f;
        var iconArea = new RectangleF(0, top, size.Width, size.Height - textBlock - top);
        var side = Math.Min(iconArea.Height * 0.95f, size.Width * 0.72f) * 24f / 19f;
        SlGlyphs.Draw(g, v.Icon, new RectangleF((size.Width - side) / 2, iconArea.Y + (iconArea.Height - side) / 2, side, side),
            v.Accent ?? TilePalette.Ink, background: background);
        if (hasLabel)
        {
            using var font = fonts.Semibold(labelHeight * 0.8f);
            DrawText(g, v.Big!, font, TilePalette.Ink, new RectangleF(4, size.Height - textBlock, size.Width - 8, labelHeight + 2), StringAlignment.Center);
        }
    }

    private static void DrawMini(Graphics g, PixelSize size, Fonts fonts, TileVisual v, Color background)
    {
        var hasText = !string.IsNullOrEmpty(v.MiniText);
        var iconSide = Math.Min(size.Height * (hasText ? 0.42f : 0.5f), size.Width * 0.45f);
        var textHeight = hasText ? size.Height * 0.2f : 0;
        var top = (size.Height - iconSide - textHeight - (hasText ? 3 : 0)) / 2;
        SlGlyphs.Draw(g, v.Icon, new RectangleF((size.Width - iconSide) / 2, top, iconSide, iconSide), IconColor(v), v.Slashed, background);
        if (hasText)
        {
            using var font = fonts.Bold(Math.Max(11f, size.Height * 0.17f));
            DrawText(g, v.MiniText!, font, TilePalette.Ink, new RectangleF(2, top + iconSide + 2, size.Width - 4, textHeight + 4), StringAlignment.Center);
        }
    }

    private static void DrawStandardSmall(Graphics g, PixelSize size, Fonts fonts, TileVisual v, Color background)
    {
        var k = Math.Min(size.Width / RefWidth, size.Height / RefHeight);
        k = Math.Max(k, 0.75f);
        var padX = 14 * k;
        var padY = 12 * k;
        var iconSide = 24 * k;

        DrawCaption(g, fonts, v, new RectangleF(padX, padY, size.Width - padX * 2 - iconSide - 6, iconSide), k);
        SlGlyphs.Draw(g, v.Icon, new RectangleF(size.Width - padX - iconSide, padY, iconSide, iconSide), IconColor(v), v.Slashed, background);

        if (!string.IsNullOrEmpty(v.Big))
        {
            var em = BigSize(v.Big!, size.Width - padX * 2, k, fonts, g);
            using var font = fonts.Bold(em);
            var middle = new RectangleF(padX - 2 * k, padY + iconSide, size.Width - padX * 2 + 4 * k, size.Height - padY * 2 - iconSide - 18 * k);
            DrawText(g, v.Big!, font, v.BigDim ? TilePalette.Dim : TilePalette.Ink, middle, StringAlignment.Near);
        }

        var bottom = new RectangleF(padX, size.Height - padY - 16 * k, size.Width - padX * 2, 16 * k);
        if (v.Level is { } level)
            DrawLevel(g, fonts, v, bottom, level, k);
        else if (!string.IsNullOrEmpty(v.Detail))
        {
            using var font = fonts.Regular(Math.Max(11f, 12.5f * k));
            DrawText(g, v.Detail!, font, TilePalette.Dim, bottom, StringAlignment.Near);
        }
    }

    private static void DrawStandardWide(Graphics g, PixelSize size, Fonts fonts, TileVisual v, Color background)
    {
        var k = size.Height / RefHeight;
        var pad = 18 * k;
        var circle = Math.Min(76 * k, size.Height - 24 * k);
        var circleRect = new RectangleF(pad, (size.Height - circle) / 2, circle, circle);
        var active = v.Accent is not null;
        var circleColor = active ? TilePalette.Tint(v.Accent!.Value, 0.5) : TilePalette.Panel;
        using (var brush = new SolidBrush(circleColor))
            g.FillEllipse(brush, circleRect);
        var iconSide = circle * 0.53f;
        SlGlyphs.Draw(g, v.Icon, RectangleF.Inflate(circleRect, -(circle - iconSide) / 2, -(circle - iconSide) / 2),
            active ? Color.White : TilePalette.IconRest, v.Slashed, circleColor);

        var x = circleRect.Right + 18 * k;
        var width = size.Width - pad - x;
        var captionHeight = 18 * k;
        var bigEm = !string.IsNullOrEmpty(v.Big) ? BigSize(v.Big!, width, k * 1.12f, fonts, g) : 0;
        var bigHeight = bigEm * 1.15f;
        var detailHeight = string.IsNullOrEmpty(v.Detail) && v.Level is null ? 0 : 18 * k;
        var gap = 7 * k;
        var total = captionHeight + gap + bigHeight + (detailHeight > 0 ? gap + detailHeight : 0);
        var y = (size.Height - total) / 2;

        DrawCaption(g, fonts, v, new RectangleF(x, y, width, captionHeight), k);
        y += captionHeight + gap;
        if (bigEm > 0)
        {
            using var font = fonts.Bold(bigEm);
            DrawText(g, v.Big!, font, v.BigDim ? TilePalette.Dim : TilePalette.Ink, new RectangleF(x - 2 * k, y, width + 4 * k, bigHeight), StringAlignment.Near);
            y += bigHeight + gap;
        }
        if (v.Level is { } level)
            DrawLevel(g, fonts, v, new RectangleF(x, y, width, detailHeight), level, k);
        else if (detailHeight > 0)
        {
            using var font = fonts.Regular(Math.Max(11f, 12.5f * k));
            DrawText(g, v.Detail!, font, TilePalette.Dim, new RectangleF(x, y, width, detailHeight), StringAlignment.Near);
        }
    }

    /// <summary>Sensor: nome em cima e as leituras (temperatura, umidade) com ícone, empilhadas ou lado a lado.</summary>
    private static void DrawSensor(Graphics g, PixelSize size, Fonts fonts, TileVisual v, Color background, bool wide)
    {
        var k = Math.Max(0.75f, Math.Min(size.Width / (wide ? 400f : RefWidth), size.Height / RefHeight));
        var pad = 14 * k;
        var iconSide = 22 * k;
        DrawCaption(g, fonts, v, new RectangleF(pad, pad, size.Width - pad * 2, iconSide), k);
        var readings = v.Readings ?? [];
        var top = pad + iconSide + 4 * k;
        var bottomPad = string.IsNullOrEmpty(v.Detail) ? pad : pad + 18 * k;
        var area = new RectangleF(pad, top, size.Width - pad * 2, size.Height - top - bottomPad);
        if (readings.Count > 0)
        {
            var columns = wide ? readings.Count : 1;
            var rows = wide ? 1 : readings.Count;
            var cellW = area.Width / columns;
            var cellH = area.Height / rows;
            for (var i = 0; i < readings.Count; i++)
            {
                var cell = new RectangleF(area.X + (wide ? i * cellW : 0), area.Y + (wide ? 0 : i * cellH), cellW, cellH);
                var first = i == 0;
                var em = Math.Min(cell.Height * (wide ? 0.62f : 0.78f), (first ? 34 : 24) * k * (wide ? 1.3f : 1f));
                var glyph = Math.Min(em * 0.9f, cell.Height * 0.8f);
                SlGlyphs.Draw(g, readings[i].Icon, new RectangleF(cell.X - 3 * k, cell.Y + (cell.Height - glyph) / 2, glyph, glyph),
                    first ? v.Accent ?? TilePalette.IconRest : TilePalette.Dim, background: background);
                var x = cell.X + glyph + 4 * k;
                var room = cell.Right - x;
                // Número e unidade medidos e desenhados com o mesmo formato (sem a folga do GDI+), e o número diminui
                // até os dois caberem: antes a folga cortava "23,5" em "2…".
                float valueWidth, unitWidth;
                while (true)
                {
                    using var probe = fonts.Bold(em);
                    using var probeUnit = fonts.Regular(em * 0.5f);
                    valueWidth = Tight(g, readings[i].Value, probe);
                    unitWidth = Tight(g, readings[i].Unit, probeUnit);
                    if (valueWidth + unitWidth + 3 * k <= room || em <= 12)
                        break;
                    em -= 1;
                }
                using var font = fonts.Bold(em);
                using var unitFont = fonts.Regular(em * 0.5f);
                DrawTight(g, readings[i].Value, font, first ? TilePalette.Ink : TilePalette.IconRest, new RectangleF(x, cell.Y, room, cell.Height));
                DrawTight(g, readings[i].Unit, unitFont, TilePalette.Dim,
                    new RectangleF(x + valueWidth + 3 * k, cell.Y + em * 0.12f, Math.Max(1, room - valueWidth - 3 * k), cell.Height));
            }
        }
        if (!string.IsNullOrEmpty(v.Detail))
        {
            using var font = fonts.Regular(Math.Max(11f, 12f * k));
            DrawText(g, v.Detail!, font, TilePalette.Dim, new RectangleF(pad, size.Height - pad - 16 * k, size.Width - pad * 2, 16 * k), StringAlignment.Near);
        }
    }

    private static void DrawOffline(Graphics g, PixelSize size, Fonts fonts, TileVisual v, bool mini)
    {
        var iconSide = mini ? Math.Min(30f, size.Height * 0.45f) : Math.Min(40f * size.Height / RefHeight, size.Height * 0.35f);
        var hasCaption = !mini && !string.IsNullOrEmpty(v.Caption);
        var textHeight = mini || string.IsNullOrEmpty(v.Detail) ? 0 : 20f;
        var captionHeight = hasCaption ? 18f : 0;
        var top = (size.Height - iconSide - (textHeight > 0 ? textHeight + 8 : 0) - (hasCaption ? captionHeight + 4 : 0)) / 2;
        var iconRect = new RectangleF((size.Width - iconSide) / 2, top, iconSide, iconSide);
        SlGlyphs.Draw(g, v.Icon, iconRect, TilePalette.Faint);
        if (v.StatusDot is { } dot)
        {
            var d = Math.Max(7f, iconSide * 0.22f);
            using var brush = new SolidBrush(dot);
            g.FillEllipse(brush, iconRect.Right - d * 0.6f, iconRect.Top - d * 0.2f, d, d);
        }
        var y = iconRect.Bottom + 8;
        if (hasCaption)
        {
            using var font = fonts.Semibold(13f * Math.Max(1f, size.Height / RefHeight));
            DrawText(g, v.Caption!, font, TilePalette.IconRest, new RectangleF(6, y, size.Width - 12, captionHeight), StringAlignment.Center);
            y += captionHeight + 4;
        }
        if (textHeight > 0)
        {
            using var font = fonts.Regular(12.5f * Math.Max(1f, size.Height / RefHeight));
            DrawText(g, v.Detail!, font, TilePalette.Dim, new RectangleF(6, y, size.Width - 12, textHeight), StringAlignment.Center);
        }
    }

    /// <summary>Coluna de "+" em cima e "−" embaixo, à direita. Devolve o tamanho que sobra para o resto.</summary>
    private static PixelSize DrawSteps(Graphics g, PixelSize size, Fonts fonts, TileVisual v)
    {
        var width = StepsWidth(size);
        var k = Math.Max(0.75f, size.Height / RefHeight);
        var pad = 6 * k;
        var x = size.Width - width;
        var h = (size.Height - pad * 3) / 2;
        using var font = fonts.Regular(Math.Min(30 * k, h * 0.6f));
        using var brush = new SolidBrush(Color.FromArgb(34, 255, 255, 255));
        for (var i = 0; i < 2; i++)
        {
            var rect = new RectangleF(x, pad + i * (h + pad), width - pad, h);
            using (var path = SlGlyphs.Rounded(rect, Math.Min(10 * k, rect.Width / 3)))
                g.FillPath(brush, path);
            DrawText(g, i == 0 ? "+" : "−", font, TilePalette.Ink, rect, StringAlignment.Center);
        }
        return new PixelSize((int)Math.Floor(x), size.Height);
    }

    /// <summary>Barra do brilho, na cor da luz, com a porcentagem à direita.</summary>
    private static void DrawLevel(Graphics g, Fonts fonts, TileVisual v, RectangleF row, double level, float k)
    {
        using var font = fonts.Semibold(Math.Max(11f, 12.5f * k));
        var text = v.Detail ?? $"{Math.Round(level * 100)}%";
        var textWidth = g.MeasureString(text, font).Width + 2;
        DrawText(g, text, font, TilePalette.Dim, new RectangleF(row.Right - textWidth, row.Y, textWidth, row.Height), StringAlignment.Far);
        var barWidth = row.Width - textWidth - 8 * k;
        if (barWidth <= 4)
            return;
        var bar = new RectangleF(row.X, row.Y + (row.Height - 6 * k) / 2, barWidth, 6 * k);
        using (var track = SlGlyphs.Rounded(bar, bar.Height / 2))
        using (var brush = new SolidBrush(Color.FromArgb(56, 255, 255, 255)))
            g.FillPath(brush, track);
        if (level > 0)
        {
            using var done = SlGlyphs.Rounded(bar with { Width = Math.Max(bar.Height, (float)(bar.Width * Math.Clamp(level, 0, 1))) }, bar.Height / 2);
            using var brush = new SolidBrush(v.Accent ?? TilePalette.Ink);
            g.FillPath(brush, done);
        }
    }

    private static void DrawCaption(Graphics g, Fonts fonts, TileVisual v, RectangleF rect, float k)
    {
        if (string.IsNullOrEmpty(v.Caption))
            return;
        using var captionFont = fonts.Bold(Math.Max(10.5f, 11f * k));
        DrawText(g, v.Caption!.ToUpperInvariant(), captionFont, v.Accent ?? TilePalette.Dim, rect, StringAlignment.Near);
    }

    // ---- símbolo do fundo ----

    private static readonly Lazy<Bitmap> LogoMask = new(LoadLogoMask);
    private static readonly ConcurrentDictionary<(int W, int H, int A, int B), Bitmap> Logos = new();

    /// <summary>Símbolo do Smart Life (branco sobre preto, 512 px) como máscara: o brilho vira transparência.</summary>
    private static Bitmap LoadLogoMask()
    {
        using var stream = typeof(TileRenderer).Assembly.GetManifestResourceStream("OpenWigiDash.SmartLifePlugin.Rendering.smartlife-logo-mask.png")!;
        using var source = new Bitmap(stream);
        return new Bitmap(source);
    }

    /// <summary>Quanto do ícone do app aparece sobre o fundo (1 = cores cheias).</summary>
    internal const double LogoStrength = 0.55;

    /// <summary>Azul de cima e de baixo do quadrado do ícone do Smart Life.</summary>
    private static readonly Color LogoBlueTop = Color.FromArgb(0x3A, 0x9A, 0xFF);
    private static readonly Color LogoBlueBottom = Color.FromArgb(0x10, 0x6A, 0xF0);

    /// <summary>O ícone do app no canto inferior direito, saindo um pouco do tile: quadrado azul e casa branca.</summary>
    private static void DrawLogo(Graphics g, PixelSize size, Color background)
    {
        var side = (int)Math.Round(size.Height * 0.95f);
        var rect = new RectangleF(size.Width - side * 0.78f, size.Height - side * 0.78f, side, side);
        var top = TilePalette.Blend(background, LogoBlueTop, LogoStrength);
        var bottom = TilePalette.Blend(background, LogoBlueBottom, LogoStrength);
        using (var path = SlGlyphs.Rounded(rect, side * 0.23f))
        using (var brush = new LinearGradientBrush(new PointF(0, rect.Top - 1), new PointF(0, rect.Bottom + 1), top, bottom))
            g.FillPath(brush, path);
        var houseSide = (int)Math.Round(side * 0.64f);
        var house = TilePalette.Blend(background, Color.White, LogoStrength);
        var key = (houseSide, houseSide, house.ToArgb(), house.ToArgb());
        if (Logos.Count > 48)
            Logos.Clear(); // poucos tamanhos e cores na prática; isto só evita crescer sem fim
        var logo = Logos.GetOrAdd(key, _ => Colorize(houseSide, house, house));
        lock (logo)
            g.DrawImage(logo, new RectangleF(rect.X + side * 0.18f, rect.Y + side * 0.17f, houseSide, houseSide));
    }

    /// <summary>O símbolo pintado com o degradê (diagonal, de cima à esquerda para baixo à direita).</summary>
    private static Bitmap Colorize(int side, Color top, Color bottom)
    {
        var result = new Bitmap(side, side, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(result))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            var mask = LogoMask.Value;
            lock (mask)
                g.DrawImage(mask, new Rectangle(0, 0, side, side));
        }
        var rect = new Rectangle(0, 0, side, side);
        var data = result.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            var pixels = new byte[data.Stride * side];
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            for (var y = 0; y < side; y++)
            {
                for (var x = 0; x < side; x++)
                {
                    var i = y * data.Stride + x * 4;
                    var t = (x + y) / (2f * side);
                    var alpha = pixels[i + 2] * pixels[i + 3] / 255; // brilho da máscara (canal R) vezes a opacidade
                    pixels[i] = (byte)(top.B + (bottom.B - top.B) * t);
                    pixels[i + 1] = (byte)(top.G + (bottom.G - top.G) * t);
                    pixels[i + 2] = (byte)(top.R + (bottom.R - top.R) * t);
                    pixels[i + 3] = (byte)alpha;
                }
            }
            Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
        }
        finally
        {
            result.UnlockBits(data);
        }
        return result;
    }

    // ---- texto ----

    private static Color IconColor(TileVisual v) => v.Accent ?? TilePalette.IconRest;

    /// <summary>O maior tamanho (até 34 no Small) em que o texto cabe na largura.</summary>
    private static float BigSize(string text, float width, float k, Fonts fonts, Graphics g)
    {
        var em = (text.Length <= 8 ? 34f : text.Length <= 12 ? 26f : 20f) * k;
        while (em > 12)
        {
            using var font = fonts.Bold(em);
            if (g.MeasureString(text, font, PointF.Empty, StringFormat.GenericTypographic).Width <= width)
                break;
            em -= 1;
        }
        return em;
    }

    private static StringFormat TightFormat()
    {
        var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.LineAlignment = StringAlignment.Center;
        format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
        return format;
    }

    /// <summary>Largura do texto sem a folga que o GDI+ põe dos lados.</summary>
    private static float Tight(Graphics g, string text, Font font)
    {
        using var format = TightFormat();
        return g.MeasureString(text, font, PointF.Empty, format).Width;
    }

    /// <summary>Texto à esquerda, sem folga, centrado na altura (número e unidade do sensor).</summary>
    private static void DrawTight(Graphics g, string text, Font font, Color color, RectangleF rect)
    {
        using var brush = new SolidBrush(color);
        using var format = TightFormat();
        g.DrawString(text, font, brush, rect, format);
    }

    private static void DrawText(Graphics g, string text, Font font, Color color, RectangleF rect, StringAlignment alignment)
    {
        using var brush = new SolidBrush(color);
        using var format = new StringFormat
        {
            Alignment = alignment,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
        };
        g.DrawString(text, font, brush, rect, format);
    }

    internal static WidgetFrame ToFrame(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var pixels = new byte[data.Stride * bitmap.Height];
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            return new WidgetFrame(new PixelSize(bitmap.Width, bitmap.Height), FramePixelFormat.Bgra32, pixels, data.Stride);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    /// <summary>Fontes do tema (Segoe UI no Windows), em pixels.</summary>
    private sealed class Fonts(WidgetTheme theme)
    {
        public Font Regular(float px) => new(theme.PrimaryFontFamily, px, FontStyle.Regular, GraphicsUnit.Pixel);
        public Font Semibold(float px) => new(theme.SecondaryFontFamily, px, FontStyle.Regular, GraphicsUnit.Pixel);
        public Font Bold(float px) => Semibold(px);
    }
}
