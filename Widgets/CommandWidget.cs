using System.Text.Json;
using System.Text.Json.Nodes;
using OpenWigi.Sdk;
using OpenWigiDash.SmartLifePlugin.Rendering;
using OpenWigiDash.SmartLifePlugin.Settings;
using OpenWigiDash.SmartLifePlugin.Tuya;
using OpenWigiDash.SmartLifePlugin.Widgets;

[assembly: OpenWigiWidget(typeof(CommandWidget))]

namespace OpenWigiDash.SmartLifePlugin.Widgets;

/// <summary>Botão livre: manda um comando (data point) qualquer a um dispositivo.</summary>
public sealed class CommandWidget : SlWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("f17b3e85-4c9a-4d02-8b6e-91a0c5d7e2f4"), "Smart Life: Comando",
        "Botão para qualquer dispositivo do Smart Life: escolha o comando e o valor (ex.: modo de cena, timer, " +
        "trava de criança). Sem valor, um comando de liga/desliga alterna.",
        WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide);

    protected override (SlIcon Icon, string Label) Catalog => (SlIcon.Bolt, "Comando");

    protected override SlTileInstance CreateInstance(IWidgetContext context) => new CommandInstance(context);
}

public sealed class CommandInstance(IWidgetContext context) : SlTileInstance(context)
{
    internal const string CodeKey = "code";
    internal const string ValueKey = "value";
    internal const string LabelKey = "label";
    internal const string IconKey = "icon";

    /// <summary>Os ícones que a pessoa pode escolher para o botão.</summary>
    public static IReadOnlyList<(SlIcon Icon, string Name)> Icons { get; } =
    [
        (SlIcon.Bolt, "Raio"),
        (SlIcon.Power, "Liga/desliga"),
        (SlIcon.Bulb, "Lâmpada"),
        (SlIcon.Plug, "Tomada"),
        (SlIcon.Switch, "Interruptor"),
        (SlIcon.Fan, "Ventilador"),
        (SlIcon.Snowflake, "Frio"),
        (SlIcon.Sun, "Sol"),
        (SlIcon.Home, "Casa"),
    ];

    protected override SlIcon Icon => ButtonIcon;

    public override string DeviceLabel => "Dispositivo";

    public override Type? OptionsComponent => typeof(CommandOptions);

    public override bool Accepts(TuyaDevice device) => device.Category != TuyaCategory.InfraredHub;

    public string? Code { get; private set; }

    /// <summary>O valor em JSON (true, 30, "scene"); vazio = alternar.</summary>
    public string? Value { get; private set; }

    public string? Label { get; private set; }

    public SlIcon ButtonIcon { get; private set; } = SlIcon.Bolt;

    protected override async ValueTask LoadSettingsAsync(CancellationToken cancellationToken)
    {
        Code = await Context.Settings.GetAsync(CodeKey, cancellationToken).ConfigureAwait(false);
        Value = await Context.Settings.GetAsync(ValueKey, cancellationToken).ConfigureAwait(false);
        Label = await Context.Settings.GetAsync(LabelKey, cancellationToken).ConfigureAwait(false);
        if (Enum.TryParse<SlIcon>(await Context.Settings.GetAsync(IconKey, cancellationToken).ConfigureAwait(false), out var icon))
            ButtonIcon = icon;
    }

    /// <summary>Os comandos que o dispositivo aceita (da especificação), ou os do estado se ela não veio.</summary>
    public IReadOnlyList<TuyaDataPoint> AvailableCodes(TuyaDevice device)
    {
        var spec = Hub.Specification(device.Id);
        if (spec.Functions.Count > 0)
            return [.. spec.Functions.Values.OrderBy(p => p.Code, StringComparer.Ordinal)];
        return [.. device.Status.Keys.OrderBy(c => c, StringComparer.Ordinal).Select(c => new TuyaDataPoint(c, ""))];
    }

    public async Task SetAsync(string? code, string? value, string? label, SlIcon icon)
    {
        Code = string.IsNullOrWhiteSpace(code) ? null : code.Trim();
        Value = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        ButtonIcon = icon;
        await SaveAsync(CodeKey, Code).ConfigureAwait(false);
        await SaveAsync(ValueKey, Value).ConfigureAwait(false);
        await SaveAsync(LabelKey, Label).ConfigureAwait(false);
        await SaveAsync(IconKey, icon.ToString()).ConfigureAwait(false);
    }

    /// <summary>O valor a mandar: o texto como JSON (true, 30, {"h":0}); se não for JSON, vai como texto.</summary>
    internal static JsonNode? Parse(string value)
    {
        try
        {
            return JsonNode.Parse(value);
        }
        catch (JsonException)
        {
            return JsonValue.Create(value);
        }
    }

    protected override TileVisual GetVisual() => Visual(Device!, Code, Value, Label, ButtonIcon);

    internal static TileVisual Visual(TuyaDevice d, string? code, string? value, string? label, SlIcon icon)
    {
        var title = label ?? code ?? "Comando";
        if (code is null)
            return new TileVisual(icon) { Caption = d.Name, Big = title, BigDim = true, Detail = "Escolha o comando", MiniText = title };
        var toggle = value is null;
        var current = d.Status.TryGetValue(code, out var raw) ? raw : (JsonElement?)null;
        if (toggle && current is { ValueKind: JsonValueKind.True or JsonValueKind.False } b)
        {
            var on = b.ValueKind == JsonValueKind.True;
            return new TileVisual(icon)
            {
                Caption = d.Name, Big = title, MiniText = title, Accent = on ? TilePalette.On : null,
                Detail = on ? "Ligado · toque para desligar" : "Desligado · toque para ligar",
            };
        }
        // Valor fixo: aceso quando o dispositivo já está nele (ex.: o modo da cena escolhida).
        var active = value is not null && current is { } c && Same(c, Parse(value));
        return new TileVisual(icon)
        {
            Caption = d.Name, Big = title, MiniText = title, Accent = active ? TilePalette.Brand : null,
            Detail = current is { } now ? $"{code}: {Show(now)}" : "Toque para mandar",
        };
    }

    private static bool Same(JsonElement current, JsonNode? wanted)
    {
        if (wanted is null)
            return false;
        var a = current.ValueKind == JsonValueKind.String ? current.GetString() : current.GetRawText();
        var b = wanted is JsonValue v && v.TryGetValue<string>(out var s) ? s : wanted.ToJsonString();
        return a == b;
    }

    private static string Show(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => "ligado",
        JsonValueKind.False => "desligado",
        JsonValueKind.String => value.GetString() ?? "",
        _ => value.GetRawText(),
    };

    protected override async Task OnReadyTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        if (touch.Kind != TouchKind.Tap || Code is not { } code)
            return;
        var d = Device!;
        JsonNode? value;
        if (Value is null)
        {
            if (d.Bool(code) is not { } current)
            {
                Flash("Falta o valor", ok: false);
                return;
            }
            value = JsonValue.Create(!current);
        }
        else
        {
            value = Parse(Value);
        }
        await Hub.SendAsync(d.Id, [new TuyaCommand(code, value)], cancellationToken).ConfigureAwait(false);
        if (Value is not null)
            Flash("Enviado");
    }
}
