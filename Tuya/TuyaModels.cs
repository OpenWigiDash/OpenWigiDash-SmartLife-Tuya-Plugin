using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenWigiDash.SmartLifePlugin.Tuya;

/// <summary>Categorias da Tuya que o plugin conhece (o campo <c>category</c> do dispositivo).</summary>
public static class TuyaCategory
{
    /// <summary>Lâmpada e fita de LED.</summary>
    public const string Light = "dj";
    /// <summary>Luz de teto, abajur e afins (mesmos data points da lâmpada).</summary>
    public const string CeilingLight = "xdd";
    public const string StripLight = "dd";
    /// <summary>Tomada.</summary>
    public const string Plug = "cz";
    /// <summary>Filtro de linha.</summary>
    public const string PowerStrip = "pc";
    /// <summary>Interruptor de parede.</summary>
    public const string Switch = "kg";
    /// <summary>Interruptor com dimmer (o Lustre Quarto).</summary>
    public const string Dimmer = "tdq";
    /// <summary>Sensor de temperatura e umidade.</summary>
    public const string TempHumidity = "wsdcg";
    /// <summary>Ar-condicionado por infravermelho (controle virtual num hub).</summary>
    public const string InfraredAc = "infrared_ac";
    /// <summary>Hub de infravermelho (a ponte dos controles virtuais).</summary>
    public const string InfraredHub = "wnykq";
    /// <summary>Fechadura: só o widget dela, que abre com toque longo e confirmação.</summary>
    public const string Lock = "ms";

    public static bool IsLight(string? category) => category is Light or CeilingLight or StripLight;

    public static bool IsLock(string? category) => category is Lock or "jtmspro" or "jtmsbh" or "videolock" or "photolock" or "mk";

    /// <summary>Controle virtual de infravermelho (ar, TV, ventilador, DIY): vive num hub e não tem data points.</summary>
    public static bool IsInfraredRemote(string? category) =>
        category is not null && (category.StartsWith("infrared_", StringComparison.Ordinal) || category == "qt");
}

/// <summary>Um data point a mandar: código e valor (JSON).</summary>
public sealed record TuyaCommand(string Code, JsonNode? Value)
{
    public static TuyaCommand Of(string code, bool value) => new(code, JsonValue.Create(value));

    public static TuyaCommand Of(string code, int value) => new(code, JsonValue.Create(value));

    public static TuyaCommand Of(string code, string value) => new(code, JsonValue.Create(value));
}

/// <summary>Um dispositivo da conta, com o último estado que a nuvem conhece.</summary>
public sealed record TuyaDevice(string Id, string Name, string Category, bool Online, IReadOnlyDictionary<string, JsonElement> Status)
{
    public string? ProductName { get; init; }

    public bool Has(string code) => Status.ContainsKey(code);

    public bool? Bool(string code) => Status.TryGetValue(code, out var v) ? Json.Bool(v) : null;

    public double? Number(string code) => Status.TryGetValue(code, out var v) ? Json.Number(v) : null;

    public string? Text(string code) => Status.TryGetValue(code, out var v) ? Json.Text(v) : null;

    /// <summary>O mesmo dispositivo com alguns data points trocados (o estado esperado logo depois de um comando).</summary>
    public TuyaDevice With(IEnumerable<TuyaCommand> commands)
    {
        var status = new Dictionary<string, JsonElement>(Status, StringComparer.Ordinal);
        foreach (var command in commands)
            status[command.Code] = JsonSerializer.SerializeToElement(command.Value);
        return this with { Status = status };
    }

    internal static TuyaDevice? Parse(JsonElement e)
    {
        var id = Json.Str(e, "id");
        if (string.IsNullOrEmpty(id))
            return null;
        var status = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (e.TryGetProperty("status", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (Json.Str(item, "code") is { Length: > 0 } code && item.TryGetProperty("value", out var value))
                    status[code] = value.Clone();
            }
        }
        var online = e.TryGetProperty("online", out var o) ? Json.Bool(o) ?? false
            : e.TryGetProperty("isOnline", out var o2) && (Json.Bool(o2) ?? false);
        return new TuyaDevice(id, Json.Str(e, "name") ?? id, Json.Str(e, "category") ?? "", online, status)
        {
            ProductName = Json.Str(e, "product_name"),
        };
    }
}

/// <summary>Faixa e tipo de um data point, da especificação do dispositivo.</summary>
public sealed record TuyaDataPoint(string Code, string Type)
{
    public double? Min { get; init; }
    public double? Max { get; init; }
    public double? Step { get; init; }
    /// <summary>O valor inteiro vale <c>valor / 10^Scale</c> (ex.: temperatura 235 com escala 1 = 23,5).</summary>
    public int Scale { get; init; }
    public string? Unit { get; init; }
    /// <summary>Opções de um <c>Enum</c> (ex.: <c>white</c>, <c>colour</c>).</summary>
    public IReadOnlyList<string> Range { get; init; } = [];
}

/// <summary>O que o dispositivo aceita (<c>functions</c>) e informa (<c>status</c>).</summary>
public sealed record TuyaSpecification(IReadOnlyDictionary<string, TuyaDataPoint> Functions, IReadOnlyDictionary<string, TuyaDataPoint> Status)
{
    public static TuyaSpecification Empty { get; } = new(new Dictionary<string, TuyaDataPoint>(), new Dictionary<string, TuyaDataPoint>());

    public TuyaDataPoint? Find(string code) => Functions.GetValueOrDefault(code) ?? Status.GetValueOrDefault(code);

    /// <summary>Valor de status com a escala aplicada (ex.: 235 → 23,5).</summary>
    public double? Scaled(TuyaDevice device, string code) =>
        device.Number(code) is { } raw ? raw / Math.Pow(10, Find(code)?.Scale ?? 0) : null;

    internal static TuyaSpecification Parse(JsonElement e) => new(Points(e, "functions"), Points(e, "status"));

    private static Dictionary<string, TuyaDataPoint> Points(JsonElement e, string name)
    {
        var points = new Dictionary<string, TuyaDataPoint>(StringComparer.Ordinal);
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array)
            return points;
        foreach (var item in list.EnumerateArray())
        {
            if (Json.Str(item, "code") is not { Length: > 0 } code)
                continue;
            var point = new TuyaDataPoint(code, Json.Str(item, "type") ?? "");
            // "values" vem como texto com JSON dentro: {"min":10,"max":1000,"scale":0,"step":1} ou {"range":["white","colour"]}.
            if (Json.Str(item, "values") is { Length: > 1 } values)
            {
                try
                {
                    using var doc = JsonDocument.Parse(values);
                    var v = doc.RootElement;
                    if (v.ValueKind == JsonValueKind.Object)
                    {
                        point = point with
                        {
                            Min = Json.Num(v, "min"),
                            Max = Json.Num(v, "max"),
                            Step = Json.Num(v, "step"),
                            Scale = (int)(Json.Num(v, "scale") ?? 0),
                            Unit = Json.Str(v, "unit"),
                            Range = v.TryGetProperty("range", out var range) && range.ValueKind == JsonValueKind.Array
                                ? [.. range.EnumerateArray().Select(r => r.ToString())]
                                : [],
                        };
                    }
                }
                catch (JsonException)
                {
                }
            }
            points[code] = point;
        }
        return points;
    }
}

/// <summary>Um controle virtual cadastrado num hub de infravermelho.</summary>
public sealed record IrRemote(string HubId, string RemoteId, string Name, int CategoryId, string? Brand)
{
    /// <summary>Categoria 5 do IR da Tuya = ar-condicionado.</summary>
    public bool IsAirConditioner => CategoryId == 5;

    internal static IrRemote? Parse(string hubId, JsonElement e)
    {
        var id = Json.Str(e, "remote_id");
        if (string.IsNullOrEmpty(id))
            return null;
        return new IrRemote(hubId, id, Json.Str(e, "remote_name") ?? id, (int)(Json.Num(e, "category_id") ?? 0), Json.Str(e, "brand_name"));
    }
}

/// <summary>Uma tecla de um controle de infravermelho: a padrão da Tuya (<c>KeyId</c>/<c>Key</c>) ou uma aprendida no app (<c>Code</c>).</summary>
public sealed record IrKey(string Name, string? Key, int? KeyId, string? Code)
{
    public bool IsLearned => Code is not null;

    internal static IrKey? ParseStandard(JsonElement e)
    {
        var key = Json.Str(e, "key");
        var id = Json.Num(e, "key_id");
        if (key is null && id is null)
            return null;
        return new IrKey(Json.Str(e, "key_name") ?? key ?? $"Tecla {id}", key, id is { } n ? (int)n : null, null);
    }

    internal static IrKey? ParseLearned(JsonElement e)
    {
        var code = Json.Str(e, "code");
        if (string.IsNullOrEmpty(code))
            return null;
        var name = Json.Str(e, "key_name") ?? Json.Str(e, "name") ?? Json.Str(e, "key") ?? Json.Str(e, "id") ?? "Tecla";
        return new IrKey(name, null, null, code);
    }
}

/// <summary>As teclas de um controle e a categoria dele no IR da Tuya (5 = ar, 2 = TV, 999 = DIY).</summary>
public sealed record IrKeys(int CategoryId, IReadOnlyList<IrKey> Keys)
{
    /// <summary>No ar: os modos, temperaturas e ventilações que a biblioteca de códigos dele tem (<c>key_range</c>).</summary>
    public AcRange? AcRange { get; init; }
}

/// <summary>
/// O que o controle de um ar aceita: cada modo com as temperaturas dele, e cada temperatura com as ventilações. Cada
/// marca tem a sua biblioteca de códigos; pedir uma combinação que não existe nela faz a Tuya recusar (ex.: 30100).
/// </summary>
public sealed record AcRange(IReadOnlyDictionary<int, IReadOnlyDictionary<int, IReadOnlyList<int>>> Modes)
{
    /// <summary>O estado mais perto do pedido que o controle tem: mesmo modo (ou o primeiro), temperatura mais perto, vento igual (ou o primeiro).</summary>
    public AcState Fit(AcState state)
    {
        if (Modes.Count == 0)
            return state;
        var mode = Modes.ContainsKey(state.Mode) ? state.Mode : Modes.Keys.Order().First();
        var temps = Modes[mode];
        if (temps.Count == 0)
            return state with { Mode = mode };
        var temp = temps.Keys.OrderBy(t => Math.Abs(t - state.Temperature)).ThenBy(t => t).First();
        var winds = temps[temp];
        var wind = winds.Count == 0 || winds.Contains(state.Wind) ? state.Wind : winds.Order().First();
        return state with { Mode = mode, Temperature = temp, Wind = wind };
    }

    /// <summary>Os modos que o controle tem, em ordem (para trocar de modo só entre eles).</summary>
    public IReadOnlyList<int> ModeList => [.. Modes.Keys.Order()];

    internal static AcRange? Parse(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("key_range", out var range) || range.ValueKind != JsonValueKind.Array)
            return null;
        var modes = new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyList<int>>>();
        foreach (var m in range.EnumerateArray())
        {
            if (Json.Num(m, "mode") is not { } mode)
                continue;
            var temps = new Dictionary<int, IReadOnlyList<int>>();
            if (m.TryGetProperty("temp_list", out var tl) && tl.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tl.EnumerateArray())
                {
                    if (Json.Num(t, "temp") is not { } temp)
                        continue;
                    temps[(int)temp] = t.TryGetProperty("fan_list", out var fl) && fl.ValueKind == JsonValueKind.Array
                        ? [.. fl.EnumerateArray().Select(f => Json.Num(f, "fan")).OfType<double>().Select(f => (int)f)]
                        : [];
                }
            }
            modes[(int)mode] = temps;
        }
        return modes.Count == 0 ? null : new AcRange(modes);
    }
}

/// <summary>
/// O ar-condicionado por infravermelho: o último comando mandado. <c>Mode</c>: 0 frio, 1 quente, 2 automático,
/// 3 ventilar, 4 desumidificar. <c>Wind</c>: 0 automático, 1 baixa, 2 média, 3 alta.
/// </summary>
public sealed record AcState(bool Power, int Mode, int Temperature, int Wind)
{
    public const int MinTemperature = 16;
    public const int MaxTemperature = 30;

    public static AcState Default { get; } = new(false, 0, 23, 0);

    public static IReadOnlyList<string> ModeNames { get; } = ["Frio", "Quente", "Automático", "Ventilar", "Desumidificar"];

    public static IReadOnlyList<string> WindNames { get; } = ["Automático", "Baixo", "Médio", "Alto"];

    public string ModeName => Mode >= 0 && Mode < ModeNames.Count ? ModeNames[Mode] : $"Modo {Mode}";

    public string WindName => Wind >= 0 && Wind < WindNames.Count ? WindNames[Wind] : $"Vento {Wind}";

    internal static AcState? Parse(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object)
            return null;
        var power = e.TryGetProperty("power", out var p) && (Json.Bool(p) ?? Json.Number(p) is > 0);
        return new AcState(power,
            (int)(Json.Num(e, "mode") ?? 0),
            (int)(Json.Num(e, "temp") ?? Default.Temperature),
            (int)(Json.Num(e, "wind") ?? 0));
    }
}

/// <summary>Leitura tolerante: a Tuya às vezes manda número como texto ("1", "23").</summary>
internal static class Json
{
    public static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? Text(v) : null;

    public static double? Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? Number(v) : null;

    public static string? Text(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.ToString(),
        _ => null,
    };

    public static double? Number(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => v.GetDouble(),
        JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        _ => null,
    };

    public static bool? Bool(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => v.GetDouble() != 0,
        JsonValueKind.String => v.GetString() switch
        {
            "true" or "1" => true,
            "false" or "0" => false,
            _ => null,
        },
        _ => null,
    };
}
