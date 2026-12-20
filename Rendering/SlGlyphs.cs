using System.Drawing;
using System.Drawing.Drawing2D;

namespace OpenWigiDash.SmartLifePlugin.Rendering;

/// <summary>Ícones do plugin. Desenhos próprios em traço numa grade de 24x24.</summary>
public enum SlIcon
{
    Bulb,
    Plug,
    Power,
    Thermometer,
    Drop,
    Snowflake,
    Sun,
    Fan,
    AirConditioner,
    Bolt,
    Switch,
    Home,
    Battery,
    /// <summary>Cadeado fechado (fechadura trancada).</summary>
    Lock,
    /// <summary>Cadeado aberto (fechadura destrancada ou abrindo).</summary>
    LockOpen,
}

/// <summary>Desenha um <see cref="SlIcon"/> dentro de uma caixa quadrada, com traço de 1,8 em 24.</summary>
internal static class SlGlyphs
{
    public static void Draw(Graphics g, SlIcon icon, RectangleF box, Color color, bool slashed = false, Color? background = null)
    {
        var side = Math.Min(box.Width, box.Height);
        var k = side / 24f;
        var ox = box.X + (box.Width - side) / 2;
        var oy = box.Y + (box.Height - side) / 2;
        PointF P(float x, float y) => new(ox + x * k, oy + y * k);
        RectangleF R(float x, float y, float w, float h) => new(ox + x * k, oy + y * k, w * k, h * k);

        using var pen = new Pen(color, 1.8f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var brush = new SolidBrush(color);
        switch (icon)
        {
            case SlIcon.Bulb:
            {
                using var path = new GraphicsPath();
                path.AddArc(R(5, 2.5f, 14, 14), 140, 260);
                path.AddLine(P(15, 15.5f), P(15, 18));
                path.AddLine(P(15, 18), P(9, 18));
                path.AddLine(P(9, 18), P(9, 15.5f));
                path.CloseFigure();
                g.DrawPath(pen, path);
                g.DrawLine(pen, P(9.5f, 21), P(14.5f, 21));
                break;
            }
            case SlIcon.Plug:
                g.DrawLine(pen, P(9, 3), P(9, 8));
                g.DrawLine(pen, P(15, 3), P(15, 8));
                using (var path = new GraphicsPath())
                {
                    path.AddLine(P(5.5f, 8), P(18.5f, 8));
                    path.AddLine(P(18.5f, 8), P(18.5f, 11));
                    path.AddArc(R(5.5f, 4.5f, 13, 13), 0, 180);
                    path.AddLine(P(5.5f, 11), P(5.5f, 8));
                    path.CloseFigure();
                    g.DrawPath(pen, path);
                }
                g.DrawLine(pen, P(12, 17.5f), P(12, 21.5f));
                break;
            case SlIcon.Power:
                g.DrawArc(pen, R(4, 4.5f, 16, 16), -60, 300);
                g.DrawLine(pen, P(12, 2.5f), P(12, 11.5f));
                break;
            case SlIcon.Thermometer:
                using (var path = new GraphicsPath())
                {
                    path.AddArc(R(9.5f, 2, 5, 5), 180, 180);
                    path.AddLine(P(14.5f, 4.5f), P(14.5f, 13.8f));
                    path.AddArc(R(7.5f, 12.5f, 9, 9), -50, 280);
                    path.AddLine(P(9.5f, 13.8f), P(9.5f, 4.5f));
                    path.CloseFigure();
                    g.DrawPath(pen, path);
                }
                g.FillEllipse(brush, R(10, 15, 4, 4));
                g.DrawLine(pen, P(12, 9), P(12, 15));
                break;
            case SlIcon.Drop:
                using (var path = new GraphicsPath())
                {
                    path.AddLine(P(12, 2.5f), P(17.2f, 10.5f));
                    path.AddArc(R(5.8f, 8.3f, 12.4f, 12.4f), -30, 240);
                    path.AddLine(P(6.8f, 10.5f), P(12, 2.5f));
                    path.CloseFigure();
                    g.DrawPath(pen, path);
                }
                break;
            case SlIcon.Snowflake:
                for (var i = 0; i < 6; i++)
                {
                    var a = Math.PI / 3 * i - Math.PI / 2;
                    var (c, s) = ((float)Math.Cos(a), (float)Math.Sin(a));
                    g.DrawLine(pen, P(12, 12), P(12 + c * 9.5f, 12 + s * 9.5f));
                    // Dois raminhos em V a 60% do braço, abrindo para a ponta.
                    var (tx, ty) = (12 + c * 6.2f, 12 + s * 6.2f);
                    foreach (var turn in new[] { -Math.PI / 4, Math.PI / 4 })
                        g.DrawLine(pen, P(tx, ty), P(tx + (float)Math.Cos(a + turn) * 3, ty + (float)Math.Sin(a + turn) * 3));
                }
                break;
            case SlIcon.Sun:
                g.DrawEllipse(pen, R(7.5f, 7.5f, 9, 9));
                for (var i = 0; i < 8; i++)
                {
                    var a = Math.PI / 4 * i;
                    var (c, s) = ((float)Math.Cos(a), (float)Math.Sin(a));
                    g.DrawLine(pen, P(12 + c * 7, 12 + s * 7), P(12 + c * 9.5f, 12 + s * 9.5f));
                }
                break;
            case SlIcon.Fan:
                g.FillEllipse(brush, R(10.5f, 10.5f, 3, 3));
                for (var i = 0; i < 3; i++)
                {
                    using var path = new GraphicsPath();
                    path.AddBezier(P(12, 12), P(12, 6), P(14, 2.5f), P(16.5f, 3.5f));
                    path.AddBezier(P(16.5f, 3.5f), P(19, 5), P(17, 10), P(12, 12));
                    using var m = new Matrix();
                    m.RotateAt(120 * i, P(12, 12));
                    path.Transform(m);
                    g.DrawPath(pen, path);
                }
                break;
            case SlIcon.AirConditioner:
                using (var path = Rounded(R(2.5f, 5, 19, 9), 2 * k))
                    g.DrawPath(pen, path);
                g.DrawLine(pen, P(6, 11), P(18, 11));
                g.DrawLine(pen, P(8, 17), P(7, 20));
                g.DrawLine(pen, P(12, 17), P(12, 20.5f));
                g.DrawLine(pen, P(16, 17), P(17, 20));
                break;
            case SlIcon.Bolt:
                using (var path = new GraphicsPath())
                {
                    path.AddLines([P(13.5f, 2.5f), P(5.5f, 13.5f), P(11.5f, 13.5f), P(10.5f, 21.5f), P(18.5f, 10.5f), P(12.5f, 10.5f)]);
                    path.CloseFigure();
                    g.DrawPath(pen, path);
                }
                break;
            case SlIcon.Switch:
                using (var path = Rounded(R(5, 2.5f, 14, 19), 2.5f * k))
                    g.DrawPath(pen, path);
                using (var path = Rounded(R(9, 6.5f, 6, 11), 1.5f * k))
                    g.DrawPath(pen, path);
                g.FillRectangle(brush, R(9.8f, 7.3f, 4.4f, 4.4f));
                break;
            case SlIcon.Home:
                using (var path = new GraphicsPath())
                {
                    path.AddLines([P(3, 11), P(12, 3), P(21, 11)]);
                    g.DrawPath(pen, path);
                }
                using (var path = new GraphicsPath())
                {
                    path.AddLines([P(5.5f, 9.5f), P(5.5f, 21), P(18.5f, 21), P(18.5f, 9.5f)]);
                    g.DrawPath(pen, path);
                }
                g.DrawArc(pen, R(8.5f, 11.5f, 7, 5.5f), 20, 140);
                break;
            case SlIcon.Battery:
                using (var path = Rounded(R(2.5f, 7, 17, 10), 2 * k))
                    g.DrawPath(pen, path);
                g.DrawLine(pen, P(21.5f, 10.5f), P(21.5f, 13.5f));
                g.FillRectangle(brush, R(5, 9.5f, 8, 5));
                break;
            case SlIcon.Lock:
            case SlIcon.LockOpen:
                using (var path = Rounded(R(4.5f, 10.5f, 15, 11), 2.2f * k))
                    g.DrawPath(pen, path);
                using (var path = new GraphicsPath())
                {
                    // Haste: fechada desce dos dois lados; aberta sobe e solta do lado direito.
                    var right = icon == SlIcon.Lock ? 10.5f : 6.5f;
                    path.AddLine(P(8, 10.5f), P(8, 7));
                    path.AddArc(R(8, 3, 8, 8), 180, 180);
                    path.AddLine(P(16, 7), P(16, right));
                    g.DrawPath(pen, path);
                }
                g.DrawLine(pen, P(12, 14.8f), P(12, 17.2f));
                break;
        }

        if (slashed)
        {
            using var gap = new Pen(background ?? Color.Black, 4.2f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(gap, P(3.5f, 3.5f), P(20.5f, 20.5f));
            g.DrawLine(pen, P(3.5f, 3.5f), P(20.5f, 20.5f));
        }
    }

    public static GraphicsPath Rounded(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Max(0.1f, Math.Min(radius * 2, Math.Min(rect.Width, rect.Height)));
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
