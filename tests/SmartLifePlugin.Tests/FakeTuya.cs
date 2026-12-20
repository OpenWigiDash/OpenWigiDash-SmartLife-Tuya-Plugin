using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenWigiDash.SmartLifePlugin.Tuya;

namespace SmartLifePlugin.Tests;

/// <summary>Uma Tuya Cloud de mentira: responde token, lista, especificação, comandos e IR, e guarda as chamadas.</summary>
internal sealed class FakeTuya : HttpMessageHandler
{
    public sealed record Call(string Method, string Host, string PathAndQuery, string Body, IReadOnlyDictionary<string, string> Headers);

    public ConcurrentQueue<Call> Calls { get; } = new();

    /// <summary>Dispositivos da conta, no formato da Tuya (id, name, category, online, status).</summary>
    public List<JsonObject> Devices { get; } = [];

    /// <summary>Especificações por id (o JSON do "result").</summary>
    public Dictionary<string, JsonObject> Specs { get; } = [];

    /// <summary>Controles por hub (o JSON do "result").</summary>
    public Dictionary<string, JsonArray> Remotes { get; } = [];

    public Dictionary<string, JsonObject> AcStatus { get; } = [];

    /// <summary>Teclas padrão por controle (o "result" de /keys).</summary>
    public Dictionary<string, JsonObject> Keys { get; } = [];

    /// <summary>Teclas aprendidas por controle (o "result" de /learning-codes).</summary>
    public Dictionary<string, JsonArray> Learned { get; } = [];

    /// <summary>Só este host aceita a chave (os outros respondem como data center errado).</summary>
    /// <summary>Fechadura: data points com hora (shadow), por dispositivo.</summary>
    public Dictionary<string, JsonArray> Shadow { get; } = [];

    /// <summary>Fechadura: "abrir remotamente sem senha" ligado (ausente = a fechadura não diz).</summary>
    public Dictionary<string, bool> RemoteUnlock { get; } = [];

    /// <summary>Fechadura que recusa o door-operate e só abre pelo endpoint antigo.</summary>
    public bool DoorOperateUnsupported { get; set; }

    /// <summary>Quantas vezes a porta foi aberta.</summary>
    public int Opened { get; private set; }

    public string Host { get; set; } = "openapi.tuyaus.com";

    /// <summary>Erro forçado em qualquer chamada que não seja o token (ex.: 28841002).</summary>
    public int? FailWith { get; set; }

    public IEnumerable<Call> Commands => Calls.Where(c => c.Method == "POST");

    public static TuyaAccount Account => new("cid", "sec", null);

    public TuyaClient Client(TuyaAccount? account = null) => new(account ?? Account, this);

    public static JsonObject Device(string id, string name, string category, bool online = true, params (string Code, JsonNode? Value)[] status) => new()
    {
        ["id"] = id,
        ["name"] = name,
        ["category"] = category,
        ["online"] = online,
        ["status"] = new JsonArray([.. status.Select(s => (JsonNode)new JsonObject { ["code"] = s.Code, ["value"] = s.Value?.DeepClone() })]),
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
        var uri = request.RequestUri!;
        Calls.Enqueue(new Call(request.Method.Method, uri.Host, uri.PathAndQuery, body, headers));

        if (uri.Host != Host)
            return Json(Fail(TuyaErrors.WrongDataCenter, "wrong data center"));
        var path = uri.AbsolutePath;
        if (path == "/v1.0/token")
            return Json(Ok(new JsonObject { ["access_token"] = "tok", ["expire_time"] = 7200, ["refresh_token"] = "r" }));
        if (FailWith is { } code)
            return Json(Fail(code, "forced"));
        if (path == "/v1.0/iot-01/associated-users/devices")
            return Json(Ok(new JsonObject { ["devices"] = new JsonArray([.. Devices.Select(d => (JsonNode)d.DeepClone())]), ["has_more"] = false }));
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (path.EndsWith("/specification", StringComparison.Ordinal))
            return Json(Specs.TryGetValue(parts[3], out var spec) ? Ok(spec.DeepClone()) : Fail(2008, "no spec"));
        if (path.EndsWith("/commands", StringComparison.Ordinal))
        {
            Apply(parts[3], JsonNode.Parse(body)!["commands"]!.AsArray());
            return Json(Ok(JsonValue.Create(true)));
        }
        if (path.StartsWith("/v2.0/infrareds/", StringComparison.Ordinal))
        {
            var hub = parts[2];
            if (parts.Length == 4 && parts[3] == "remotes")
                return Json(Ok(Remotes.TryGetValue(hub, out var list) ? list.DeepClone() : new JsonArray()));
            if (path.EndsWith("/keys", StringComparison.Ordinal))
                return Json(Keys.TryGetValue(parts[4], out var keys) ? Ok(keys.DeepClone()) : Fail(2008, "no keys"));
            if (request.Method == HttpMethod.Get && path.EndsWith("/learning-codes", StringComparison.Ordinal))
                return Json(Ok(Learned.TryGetValue(parts[4], out var learned) ? learned.DeepClone() : new JsonArray()));
            if (request.Method == HttpMethod.Post && (path.EndsWith("/raw/command", StringComparison.Ordinal) || path.EndsWith("/learning-codes", StringComparison.Ordinal)))
                return Json(Ok(JsonValue.Create(true)));
            if (path.EndsWith("/ac/status", StringComparison.Ordinal))
                return Json(AcStatus.TryGetValue(parts[4], out var st) ? Ok(st.DeepClone()) : Fail(2008, "no status"));
            if (request.Method == HttpMethod.Post)
            {
                var remote = parts[4];
                var sent = JsonNode.Parse(body)!.AsObject();
                if (path.EndsWith("/scenes/command", StringComparison.Ordinal))
                    AcStatus[remote] = new JsonObject { ["power"] = sent["power"]!.ToString(), ["mode"] = sent["mode"]!.ToString(), ["temp"] = sent["temp"]!.ToString(), ["wind"] = sent["wind"]!.ToString() };
                else if (AcStatus.TryGetValue(remote, out var current))
                    current[sent["code"]!.GetValue<string>()] = sent["value"]!.ToString();
                return Json(Ok(JsonValue.Create(true)));
            }
        }
        if (path.StartsWith("/v2.0/cloud/thing/", StringComparison.Ordinal) && path.EndsWith("/shadow/properties", StringComparison.Ordinal))
            return Json(Ok(new JsonObject { ["properties"] = Shadow.TryGetValue(parts[3], out var props) ? props.DeepClone() : new JsonArray() }));
        if (path.EndsWith("/door-lock/remote-unlocks", StringComparison.Ordinal))
        {
            var list = new JsonArray();
            if (RemoteUnlock.TryGetValue(parts[2], out var open))
                list.Add(new JsonObject { ["remote_unlock_type"] = "remoteUnlockWithoutPwd", ["open"] = open });
            return Json(Ok(list));
        }
        if (path.EndsWith("/door-lock/password-ticket", StringComparison.Ordinal))
            return Json(Ok(new JsonObject { ["ticket_id"] = "tk" + Calls.Count, ["ticket_key"] = "x", ["expire_time"] = 300 }));
        if (path.EndsWith("/password-free/door-operate", StringComparison.Ordinal))
        {
            if (DoorOperateUnsupported)
                return Json(Fail(2009, "not support this device"));
            Opened++;
            return Json(Ok(JsonValue.Create(true)));
        }
        if (path.EndsWith("/door-lock/password-free/open-door", StringComparison.Ordinal))
        {
            Opened++;
            return Json(Ok(JsonValue.Create(true)));
        }
        return Json(Fail(1100, "unknown " + path));
    }

    private void Apply(string id, JsonArray commands)
    {
        var device = Devices.FirstOrDefault(d => d["id"]!.GetValue<string>() == id);
        if (device is null)
            return;
        var status = device["status"]!.AsArray();
        foreach (var command in commands)
        {
            var code = command!["code"]!.GetValue<string>();
            var existing = status.FirstOrDefault(s => s!["code"]!.GetValue<string>() == code);
            if (existing is not null)
                existing["value"] = command["value"]?.DeepClone();
            else
                status.Add(new JsonObject { ["code"] = code, ["value"] = command["value"]?.DeepClone() });
        }
    }

    private static JsonObject Ok(JsonNode? result) => new() { ["success"] = true, ["result"] = result, ["t"] = 1 };

    private static JsonObject Fail(int code, string msg) => new() { ["success"] = false, ["code"] = code, ["msg"] = msg, ["t"] = 1 };

    private static HttpResponseMessage Json(JsonObject json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json") };
}

/// <summary>Protetor sem DPAPI: só marca o texto (os testes rodam em qualquer sistema).</summary>
internal sealed class FakeProtector : ISecretProtector
{
    public string Protect(string secret) => "x" + secret;
    public string Unprotect(string stored) => stored.StartsWith('x') ? stored[1..] : throw new FormatException();
}

/// <summary>Monta uma conexão ligada à Tuya de mentira, com a conta já salva num arquivo temporário.</summary>
internal static class TestHub
{
    public static (TuyaHub Hub, FakeTuya Tuya) Create(bool configured = true)
    {
        var tuya = new FakeTuya();
        var store = new TuyaAccountStore(Path.Combine(Path.GetTempPath(), "owd-sl-" + Guid.NewGuid().ToString("N"), "account.json"), new FakeProtector());
        if (configured)
            store.Save(FakeTuya.Account);
        var hub = new TuyaHub(store, account => new TuyaClient(account, tuya));
        return (hub, tuya);
    }
}
