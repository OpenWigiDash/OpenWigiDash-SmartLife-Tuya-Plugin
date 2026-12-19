using OpenWigi.Sdk;
using OpenWigiDash.SmartLifePlugin.Rendering;
using OpenWigiDash.SmartLifePlugin.Tuya;
using OpenWigiDash.SmartLifePlugin.Widgets;

[assembly: OpenWigiWidget(typeof(SensorWidget))]

namespace OpenWigiDash.SmartLifePlugin.Widgets;

/// <summary>Sensor de temperatura e umidade: só mostra.</summary>
public sealed class SensorWidget : SlWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("8e3d61b9-0a7c-4c25-a4f8-d95b2e17c6a3"), "Smart Life: Temperatura e umidade",
        "Mostra a temperatura e a umidade de um sensor do Smart Life, com a bateria dele.",
        WidgetSize.Small, WidgetSize.Wide);

    protected override (SlIcon Icon, string Label) Catalog => (SlIcon.Thermometer, "Sensor");

    protected override SlTileInstance CreateInstance(IWidgetContext context) => new SensorInstance(context);
}

public sealed class SensorInstance(IWidgetContext context) : SlTileInstance(context)
{
    internal static readonly string[] TemperatureCodes = ["va_temperature", "temp_current", "temp_indoor"];
    internal static readonly string[] HumidityCodes = ["va_humidity", "humidity_value", "humidity_indoor"];
    internal static readonly string[] BatteryCodes = ["battery_percentage", "va_battery", "battery_value"];

    protected override SlIcon Icon => SlIcon.Thermometer;

    public override string DeviceLabel => "Sensor";

    public override bool Accepts(TuyaDevice device) =>
        device.Category == TuyaCategory.TempHumidity || TemperatureCodes.Any(device.Has) || HumidityCodes.Any(device.Has);

    protected override TileVisual GetVisual() => Visual(Device!, Hub.Specification(Device!.Id));

    /// <summary>
    /// Lê com a escala da especificação (235 com escala 1 = 23,5 °C). Sem especificação ainda, um número acima de 100
    /// só pode ser décimos de grau.
    /// </summary>
    internal static double? Temperature(TuyaDevice d, TuyaSpecification spec)
    {
        if (TemperatureCodes.FirstOrDefault(d.Has) is not { } code || d.Number(code) is not { } raw)
            return null;
        if (spec.Find(code) is { } point)
            return raw / Math.Pow(10, point.Scale);
        return Math.Abs(raw) > 100 ? raw / 10 : raw;
    }

    internal static double? Humidity(TuyaDevice d, TuyaSpecification spec)
    {
        if (HumidityCodes.FirstOrDefault(d.Has) is not { } code || d.Number(code) is not { } raw)
            return null;
        if (spec.Find(code) is { } point)
            return raw / Math.Pow(10, point.Scale);
        return raw > 100 ? raw / 10 : raw;
    }

    internal static TileVisual Visual(TuyaDevice d, TuyaSpecification spec)
    {
        var readings = new List<Reading>();
        var temperature = Temperature(d, spec);
        if (temperature is { } t)
            readings.Add(new Reading(SlIcon.Thermometer, Number(t, 1), "°C"));
        if (Humidity(d, spec) is { } h)
            readings.Add(new Reading(SlIcon.Drop, Number(h, 0), "%"));
        string? detail = null;
        if (BatteryCodes.FirstOrDefault(d.Has) is { } batteryCode)
        {
            // va_battery de alguns sensores vem em 0..100, battery_state em low/middle/high: mostra o que vier.
            detail = d.Number(batteryCode) is { } battery ? $"Bateria {battery:0}%" : null;
            if (d.Number(batteryCode) is < 20)
                detail += " · trocar";
        }
        else if (d.Text("battery_state") is { } state)
        {
            detail = state switch { "low" => "Bateria fraca", "middle" => "Bateria média", _ => "Bateria boa" };
        }
        // A cor da temperatura: azul no frio, grafite no confortável, laranja no calor.
        var accent = temperature switch
        {
            < 18 => TilePalette.Cool,
            > 28 => TilePalette.Heat,
            _ => (System.Drawing.Color?)null,
        };
        return new TileVisual(SlIcon.Thermometer)
        {
            Layout = TileLayout.Sensor, Caption = d.Name, Readings = readings, Detail = detail, Accent = accent,
            MiniText = temperature is { } m ? Number(m, 0) + "°" : null,
            Big = readings.Count == 0 ? "Sem leitura" : null,
        };
    }

    protected override Task OnReadyTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        if (touch.Kind == TouchKind.Tap)
            Hub.RefreshNow(); // tocar relê na hora
        return Task.CompletedTask;
    }
}
