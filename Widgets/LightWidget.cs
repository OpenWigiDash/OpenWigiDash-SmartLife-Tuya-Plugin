using System.Drawing;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenWigi.Sdk;
using OpenWigiDash.SmartLifePlugin.Rendering;
using OpenWigiDash.SmartLifePlugin.Tuya;
using OpenWigiDash.SmartLifePlugin.Widgets;

[assembly: OpenWigiWidget(typeof(LightWidget))]

namespace OpenWigiDash.SmartLifePlugin.Widgets;

/// <summary>Lâmpada ou fita de LED: liga e desliga, brilho e cor.</summary>
public sealed class LightWidget : SlWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("5b0f2c7e-91d4-4a63-b8e1-2f6c0d9a7e41"), "Smart Life: Luz",
        "Toque liga e desliga a luz. Arraste para cima ou para baixo muda o brilho (no Wide e no Large, use o + e o −). " +
        "Nas luzes coloridas, arraste para os lados ou segure para trocar a cor.",
        WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide, WidgetSize.Large);

    protected override (SlIcon Icon, string Label) Catalog => (SlIcon.Bulb, "Luz");

    protected override SlTileInstance CreateInstance(IWidgetContext context) => new LightInstance(context);
}

/// <summary>Uma cor pronta para a troca com o gesto: <c>Hue</c> <c>null</c> = branco.</summary>
public sealed record LightPreset(string Name, int? Hue);

public sealed class LightInstance(IWidgetContext context) : SlTileInstance(context)
{
    /// <summary>Quanto o brilho anda a cada toque no + e no − (fração da faixa).</summary>
    internal const double BrightnessStep = 0.1;

    /// <summary>As cores do gesto, na ordem.</summary>
    public static IReadOnlyList<LightPreset> Presets { get; } =
    [
        new("Branco", null),
        new("Vermelho", 0),
        new("Laranja", 28),
        new("Amarelo", 52),
        new("Verde", 120),
        new("Ciano", 185),
        new("Azul", 228),
        new("Roxo", 275),
        new("Rosa", 320),
    ];

    protected override SlIcon Icon => SlIcon.Bulb;

    public override string DeviceLabel => "Luz";

    public override bool Accepts(TuyaDevice device) => TuyaCategory.IsLight(device.Category) || device.Has("switch_led");

    protected override bool HasLongPress => Device is { } d && Codes.Of(d).Colour is not null;

    /// <summary>Os códigos da luz: a geração v2 (brilho 10–1000) ou a antiga (25–255).</summary>
    internal sealed record Codes(string Switch, string? Bright, string? Colour, string? Mode)
    {
        public static Codes Of(TuyaDevice d) => new(
            d.Has("switch_led") ? "switch_led" : d.Has("switch_1") ? "switch_1" : "switch_led",
            d.Has("bright_value_v2") ? "bright_value_v2" : d.Has("bright_value") ? "bright_value" : null,
            d.Has("colour_data_v2") ? "colour_data_v2" : d.Has("colour_data") ? "colour_data" : null,
            d.Has("work_mode") ? "work_mode" : null);
    }

    /// <summary>A cor atual, se a luz está no modo colorido: matiz, saturação e brilho (0–1000 na v2).</summary>
    internal static (double H, double S, double V)? Colour(TuyaDevice d, Codes codes)
    {
        if (codes.Colour is null || codes.Mode is null || d.Text(codes.Mode) != "colour")
            return null;
        if (!d.Status.TryGetValue(codes.Colour, out var raw))
            return null;
        try
        {
            // No estado vem como texto com JSON dentro; depois de um comando nosso, como objeto.
            using var doc = raw.ValueKind == JsonValueKind.String ? JsonDocument.Parse(raw.GetString() is { Length: > 1 } t && t.TrimStart().StartsWith('{') ? t : "{}") : null;
            var e = doc?.RootElement ?? raw;
            if (Json.Num(e, "h") is not { } h)
                return null;
            var scale = codes.Colour == "colour_data" ? 1000.0 / 255 : 1; // v1: s e v vão de 0 a 255
            return (h, (Json.Num(e, "s") ?? 1000) * scale, (Json.Num(e, "v") ?? 1000) * scale);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Brilho de 0 a 1 dentro da faixa do dispositivo.</summary>
    internal double? Brightness(TuyaDevice d, Codes codes)
    {
        if (Colour(d, codes) is { } colour)
            return Math.Clamp(colour.V / 1000, 0, 1);
        if (codes.Bright is null || d.Number(codes.Bright) is not { } raw)
            return null;
        var (min, max) = Range(d, codes.Bright);
        return Math.Clamp((raw - min) / (max - min), 0, 1);
    }

    private (double Min, double Max) Range(TuyaDevice d, string code)
    {
        var spec = Hub.Specification(d.Id).Find(code);
        var min = spec?.Min ?? (code == "bright_value" ? 25 : 10);
        var max = spec?.Max ?? (code == "bright_value" ? 255 : 1000);
        return max > min ? (min, max) : (0, 1000);
    }

    protected override TileVisual GetVisual() => Visual(Device!, Codes.Of(Device!), Brightness(Device!, Codes.Of(Device!)), HasRoomForSteps);

    internal static TileVisual Visual(TuyaDevice d, Codes codes, double? brightness, bool steps)
    {
        var on = d.Bool(codes.Switch) ?? false;
        if (!on)
        {
            return new TileVisual(SlIcon.Bulb)
            {
                Caption = d.Name, Big = "Desligada", BigDim = true, MiniText = d.Name,
                Detail = "Toque para ligar", Steps = steps,
            };
        }
        var colour = Colour(d, codes);
        var accent = colour is { } c ? TilePalette.FromHsv(c.H, c.S, 1000) : TilePalette.Lamp;
        return new TileVisual(SlIcon.Bulb)
        {
            Caption = d.Name, Big = "Ligada", MiniText = d.Name, Accent = accent,
            Level = brightness, Detail = brightness is null ? "Toque para desligar" : null, Steps = steps,
        };
    }

    protected override async Task OnReadyTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        var d = Device!;
        var codes = Codes.Of(d);
        switch (touch.Kind)
        {
            case TouchKind.Tap when StepAt(touch) is var step and not 0:
                await StepBrightnessAsync(d, codes, step, cancellationToken).ConfigureAwait(false);
                break;
            case TouchKind.Tap:
                await Hub.SendAsync(d.Id, [TuyaCommand.Of(codes.Switch, !(d.Bool(codes.Switch) ?? false))], cancellationToken).ConfigureAwait(false);
                break;
            case TouchKind.SwipeUp or TouchKind.SwipeDown:
                await StepBrightnessAsync(d, codes, touch.Kind == TouchKind.SwipeUp ? 1 : -1, cancellationToken).ConfigureAwait(false);
                break;
            case TouchKind.SwipeLeft or TouchKind.SwipeRight or TouchKind.LongPress when codes.Colour is not null:
                await NextColourAsync(d, codes, touch.Kind == TouchKind.SwipeLeft ? -1 : 1, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Sobe ou desce o brilho um passo (e liga, se estava desligada).</summary>
    private async Task StepBrightnessAsync(TuyaDevice d, Codes codes, int direction, CancellationToken cancellationToken)
    {
        var current = Brightness(d, codes) ?? 1;
        var next = Math.Clamp(Math.Round((current + direction * BrightnessStep) * 10) / 10, 0.01, 1);
        var commands = new List<TuyaCommand>();
        if (!(d.Bool(codes.Switch) ?? false))
            commands.Add(TuyaCommand.Of(codes.Switch, true));
        if (Colour(d, codes) is { } colour)
        {
            commands.Add(ColourCommand(codes, colour.H, colour.S, Math.Max(10, next * 1000)));
        }
        else if (codes.Bright is { } bright)
        {
            var (min, max) = Range(d, bright);
            commands.Add(TuyaCommand.Of(bright, (int)Math.Round(min + next * (max - min))));
        }
        else
        {
            Flash("Sem brilho", ok: false);
            return;
        }
        await Hub.SendAsync(d.Id, commands, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Passa para a próxima cor pronta (branco, vermelho, laranja...), mantendo o brilho.</summary>
    private async Task NextColourAsync(TuyaDevice d, Codes codes, int direction, CancellationToken cancellationToken)
    {
        var colour = Colour(d, codes);
        var index = colour is { } c
            ? Presets.Select((p, i) => (p, i)).Where(x => x.p.Hue is not null).MinBy(x => HueDistance(x.p.Hue!.Value, c.H)).i
            : 0;
        var next = Presets[(index + direction + Presets.Count) % Presets.Count];
        var level = Brightness(d, codes) ?? 1;
        var commands = new List<TuyaCommand>();
        if (!(d.Bool(codes.Switch) ?? false))
            commands.Add(TuyaCommand.Of(codes.Switch, true));
        if (next.Hue is { } hue)
        {
            if (codes.Mode is { } mode)
                commands.Add(TuyaCommand.Of(mode, "colour"));
            commands.Add(ColourCommand(codes, hue, 1000, Math.Max(10, level * 1000)));
        }
        else if (codes.Mode is { } mode)
        {
            commands.Add(TuyaCommand.Of(mode, "white"));
        }
        await Hub.SendAsync(d.Id, commands, cancellationToken).ConfigureAwait(false);
        Flash(next.Name);
    }

    private static double HueDistance(double a, double b)
    {
        var d = Math.Abs(a - b) % 360;
        return Math.Min(d, 360 - d);
    }

    /// <summary>O comando de cor: na v2, h 0–360 e s/v 0–1000; na antiga, s/v 0–255.</summary>
    internal static TuyaCommand ColourCommand(Codes codes, double h, double s, double v)
    {
        var scale = codes.Colour == "colour_data" ? 255.0 / 1000 : 1;
        return new TuyaCommand(codes.Colour!, new JsonObject
        {
            ["h"] = (int)Math.Round(h),
            ["s"] = (int)Math.Round(s * scale),
            ["v"] = (int)Math.Round(v * scale),
        });
    }
}
