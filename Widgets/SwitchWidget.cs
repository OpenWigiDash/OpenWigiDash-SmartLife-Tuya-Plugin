using OpenWigi.Sdk;
using OpenWigiDash.SmartLifePlugin.Rendering;
using OpenWigiDash.SmartLifePlugin.Settings;
using OpenWigiDash.SmartLifePlugin.Tuya;
using OpenWigiDash.SmartLifePlugin.Widgets;

[assembly: OpenWigiWidget(typeof(SwitchWidget))]

namespace OpenWigiDash.SmartLifePlugin.Widgets;

/// <summary>Tomada, filtro de linha ou interruptor: liga e desliga.</summary>
public sealed class SwitchWidget : SlWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("c4a7e2d1-3b58-4f0e-9d26-7a1e5c8b3f92"), "Smart Life: Tomada ou interruptor",
        "Toque liga e desliga a tomada, o interruptor ou uma saída do filtro de linha.",
        WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide);

    protected override (SlIcon Icon, string Label) Catalog => (SlIcon.Plug, "Tomada");

    protected override SlTileInstance CreateInstance(IWidgetContext context) => new SwitchInstance(context);
}

public sealed class SwitchInstance(IWidgetContext context) : SlTileInstance(context)
{
    internal const string ChannelKey = "channel";

    /// <summary>Os códigos de liga/desliga que a Tuya usa, na ordem de preferência.</summary>
    internal static readonly string[] SwitchCodes =
        ["switch_1", "switch", "switch_2", "switch_3", "switch_4", "switch_5", "switch_6", "switch_usb1", "switch_usb2", "switch_led"];

    protected override SlIcon Icon => SlIcon.Plug;

    public override string DeviceLabel => "Tomada ou interruptor";

    public override Type? OptionsComponent => typeof(SwitchOptions);

    /// <summary>A saída escolhida (filtro de linha, USB), ou <c>null</c> para a primeira.</summary>
    public string? Channel { get; private set; }

    public override bool Accepts(TuyaDevice device) =>
        device.Category is TuyaCategory.Plug or TuyaCategory.PowerStrip or TuyaCategory.Switch or TuyaCategory.Dimmer
        || (!TuyaCategory.IsLight(device.Category) && Channels(device).Count > 0);

    /// <summary>As saídas de liga/desliga do dispositivo.</summary>
    public static IReadOnlyList<string> Channels(TuyaDevice device) =>
        [.. SwitchCodes.Where(code => device.Status.TryGetValue(code, out var v) && v.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)];

    /// <summary>Nome da saída para a tela: "Saída 1", "USB 1".</summary>
    public static string ChannelName(string code) => code switch
    {
        "switch" or "switch_led" => "Principal",
        _ when code.StartsWith("switch_usb", StringComparison.Ordinal) => "USB " + code["switch_usb".Length..],
        _ when code.StartsWith("switch_", StringComparison.Ordinal) => "Saída " + code["switch_".Length..],
        _ => code,
    };

    internal string? Code(TuyaDevice d) => Channel is { } c && d.Has(c) ? c : Channels(d).FirstOrDefault();

    protected override async ValueTask LoadSettingsAsync(CancellationToken cancellationToken) =>
        Channel = await Context.Settings.GetAsync(ChannelKey, cancellationToken).ConfigureAwait(false);

    public async Task SetChannelAsync(string? code)
    {
        Channel = string.IsNullOrEmpty(code) ? null : code;
        await SaveAsync(ChannelKey, Channel).ConfigureAwait(false);
    }

    protected override void OnDeviceChanged() => _ = SetChannelAsync(null);

    protected override TileVisual GetVisual() => Visual(Device!, Code(Device!), Channels(Device!).Count > 1);

    internal static TileVisual Visual(TuyaDevice d, string? code, bool showChannel)
    {
        var icon = d.Category is TuyaCategory.Plug or TuyaCategory.PowerStrip ? SlIcon.Plug : SlIcon.Switch;
        var caption = showChannel && code is not null ? $"{d.Name} · {ChannelName(code)}" : d.Name;
        if (code is null)
            return new TileVisual(icon) { Caption = caption, Big = "?", BigDim = true, Detail = "Sem liga/desliga" };
        var on = d.Bool(code) ?? false;
        return on
            ? new TileVisual(icon) { Caption = caption, Big = "Ligado", MiniText = d.Name, Accent = TilePalette.On, Detail = "Toque para desligar" }
            : new TileVisual(icon) { Caption = caption, Big = "Desligado", BigDim = true, MiniText = d.Name, Detail = "Toque para ligar" };
    }

    protected override async Task OnReadyTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        if (touch.Kind != TouchKind.Tap || Code(Device!) is not { } code)
            return;
        await Hub.SendAsync(Device!.Id, [TuyaCommand.Of(code, !(Device!.Bool(code) ?? false))], cancellationToken).ConfigureAwait(false);
    }
}
