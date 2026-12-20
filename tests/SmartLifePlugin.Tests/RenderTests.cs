using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using OpenWigi.Sdk;
using OpenWigiDash.SmartLifePlugin.Rendering;
using OpenWigiDash.SmartLifePlugin.Tuya;
using OpenWigiDash.SmartLifePlugin.Widgets;

namespace SmartLifePlugin.Tests;

/// <summary>
/// Desenha cada tile nos tamanhos dele (só no Windows, onde o System.Drawing roda) e salva as prévias em PNG na pasta
/// <c>previews</c> da saída dos testes. O CI publica essa pasta como artefato, para conferir o visual sem o aparelho.
/// </summary>
public class RenderTests
{
    private static readonly string Folder = Environment.GetEnvironmentVariable("SMARTLIFE_PREVIEWS") ?? Path.Combine(AppContext.BaseDirectory, "previews");

    private static TuyaDevice Device(string name, string category, params (string Code, object Value)[] status) =>
        new("x", name, category, true, status.ToDictionary(s => s.Code, s => System.Text.Json.JsonSerializer.SerializeToElement(s.Value)));

    public static IEnumerable<object[]> Cases()
    {
        var lampOn = Device("Luminária", "dj", ("switch_led", true), ("work_mode", "white"), ("bright_value_v2", 700));
        var lampColour = Device("Cama Bella", "dj", ("switch_led", true), ("work_mode", "colour"), ("colour_data_v2", """{"h":275,"s":1000,"v":800}"""));
        var lampOff = Device("Luz Banheiro", "dj", ("switch_led", false));
        var codes = new LightInstance.Codes("switch_led", "bright_value_v2", "colour_data_v2", "work_mode");
        var plug = Device("PC de Casa", "cz", ("switch_1", true));
        var sensor = Device("Quarto Casal", "wsdcg", ("va_temperature", 235), ("va_humidity", 61), ("va_battery", 80));
        var spec = new TuyaSpecification(new Dictionary<string, TuyaDataPoint>(), new Dictionary<string, TuyaDataPoint> { ["va_temperature"] = new("va_temperature", "Integer") { Scale = 1 } });

        var door = Device("Porta Principal", "ms", ("residual_electricity", 90), ("unlock_fingerprint", 1));
        var doorNow = new DateTimeOffset(2026, 12, 19, 23, 0, 0, TimeSpan.Zero);
        var doorTimes = new Dictionary<string, DateTimeOffset> { ["unlock_fingerprint"] = doorNow.AddHours(-8.5) };

        var all = new (string Name, Func<bool, TileVisual> Visual, WidgetSize[] Sizes)[]
        {
            ("luz-ligada", steps => LightInstance.Visual(lampOn, codes, 0.7, steps), [WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide, WidgetSize.Large]),
            ("luz-colorida", steps => LightInstance.Visual(lampColour, codes, 0.8, steps), [WidgetSize.Small, WidgetSize.Wide]),
            ("luz-desligada", steps => LightInstance.Visual(lampOff, codes, null, steps), [WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide]),
            ("tomada", _ => SwitchInstance.Visual(plug, "switch_1", false), [WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide]),
            ("sensor", _ => SensorInstance.Visual(sensor, spec), [WidgetSize.Small, WidgetSize.Wide]),
            ("ar-ligado", steps => AcInstance.Visual("Ar da Bella", new AcState(true, 0, 23, 0), steps), [WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide, WidgetSize.Large]),
            ("ar-desligado", steps => AcInstance.Visual("Ar da Sala", new AcState(false, 1, 26, 2), steps), [WidgetSize.Small, WidgetSize.Wide]),
            ("comando", _ => CommandInstance.Visual(plug, "child_lock", null, "Trava", SlIcon.Bolt), [WidgetSize.Mini, WidgetSize.Small]),
            ("fechadura", _ => LockInstance.Visual(door, doorTimes, null, doorNow, TimeZoneInfo.Utc), [WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide]),
            ("fechadura-confirmar", _ => new TileVisual(SlIcon.LockOpen) { Caption = "Porta Principal", Big = "Abrir?", MiniText = "Abrir?", Accent = TilePalette.Warn, Detail = "Toque para confirmar" }, [WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide]),
            ("offline", _ => new TileVisual(SlIcon.Plug) { Layout = TileLayout.Offline, Caption = "Árvore de Natal", Detail = "Offline", StatusDot = TilePalette.Faint }, [WidgetSize.Small]),
            ("catalogo-luz", _ => new TileVisual(SlIcon.Bulb) { Layout = TileLayout.Catalog, Big = "Luz" }, [WidgetSize.Small]),
            ("catalogo-ar", _ => new TileVisual(SlIcon.AirConditioner) { Layout = TileLayout.Catalog, Big = "Ar" }, [WidgetSize.Small]),
        };
        foreach (var (name, visual, sizes) in all)
            foreach (var size in sizes)
                yield return [name, visual, size];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Renders(string name, Func<bool, TileVisual> visual, WidgetSize size)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var pixels = TileFrame.Default.ContentSize(size.CellSpan);
        var frame = TileRenderer.Render(pixels, new WidgetTheme(), visual(pixels.Width >= 300 && pixels.Height >= 100));
        Assert.Equal(pixels, frame.Size);
        Directory.CreateDirectory(Folder);
        Save(frame, Path.Combine(Folder, $"{name}-{size.Columns}x{size.Rows}.png"));
    }

    private static void Save(WidgetFrame frame, string path)
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var bitmap = new Bitmap(frame.Size.Width, frame.Size.Height, PixelFormat.Format32bppArgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var stride = frame.Stride;
            var source = frame.Pixels.ToArray();
            for (var y = 0; y < frame.Size.Height; y++)
                Marshal.Copy(source, y * stride, data.Scan0 + y * data.Stride, frame.Size.Width * 4);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
        bitmap.Save(path, ImageFormat.Png);
    }
}
