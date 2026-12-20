using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenWigiDash.SmartLifePlugin.Tuya;

/// <summary>A Tuya respondeu com erro (<c>success: false</c>).</summary>
public sealed class TuyaApiException(int code, string? message)
    : Exception($"Tuya {code}: {message}")
{
    public int Code { get; } = code;

    public string? TuyaMessage { get; } = message;

    /// <summary>O que fazer, em português, para os erros conhecidos.</summary>
    public string Hint => TuyaErrors.Hint(Code) ?? TuyaMessage ?? $"Erro {Code}";
}

/// <summary>Os erros da Tuya que a pessoa resolve sozinha, com o caminho na Tuya IoT Platform.</summary>
public static class TuyaErrors
{
    public const int SignInvalid = 1004;
    public const int TokenInvalid = 1010;
    public const int NoPermission = 1106;
    public const int CommandNotSupported = 2008;
    public const int WrongDataCenter = 2017;
    public const int TrialExpired = 28841002;
    public const int ApiNotAuthorized = 28841105;
    /// <summary>Infravermelho: a combinação pedida não existe na biblioteca de códigos do controle.</summary>
    public const int IrNotSupported = 30100;
    /// <summary>Nosso: a fechadura está com "abrir remotamente" desligado no app.</summary>
    public const int RemoteUnlockOff = -10;
    /// <summary>Nosso: a nuvem aceitou a chamada mas a fechadura não abriu.</summary>
    public const int LockRefused = -11;

    public static string? Hint(int code) => code switch
    {
        SignInvalid => "Access ID ou Access Secret errado. Copie de novo da aba Overview do projeto na Tuya IoT Platform.",
        TokenInvalid => "Sessão da Tuya vencida. Tente de novo.",
        NoPermission => "Sem permissão: vincule a conta do app (Devices > Link App Account) e autorize IoT Core e Smart Home Basic Service.",
        CommandNotSupported => "O dispositivo não aceita esse comando.",
        WrongDataCenter => "Data center errado para este projeto. Deixe em Automático ou escolha o do projeto.",
        TrialExpired => "O período grátis do IoT Core venceu. Na Tuya IoT Platform: Cloud > Cloud Services > IoT Core > Extend Trial Period.",
        ApiNotAuthorized => "Falta autorizar a API no projeto (Cloud > Development > projeto > Service API). Para o ar, o IR Control Hub Open Service; para a fechadura, o Smart Lock Open Service.",
        IrNotSupported => "O controle deste aparelho não tem esse comando (modo, temperatura ou ventilação fora da biblioteca de códigos dele).",
        RemoteUnlockOff => "A fechadura não deixa abrir à distância. No app Smart Life: fechadura > Configurações > ative \"Desbloqueio remoto\" (sem senha).",
        LockRefused => "A fechadura não abriu. Confira se ela está online e com \"Desbloqueio remoto\" ativo no app.",
        _ => null,
    };

    /// <summary>Texto curto para o tile.</summary>
    public static string Short(int code) => code switch
    {
        SignInvalid => "Chave errada",
        NoPermission or ApiNotAuthorized => "Sem permissão",
        TrialExpired => "Renove o teste",
        WrongDataCenter => "Data center errado",
        CommandNotSupported or IrNotSupported => "Não aceito",
        RemoteUnlockOff => "Ative no app",
        LockRefused => "Não abriu",
        _ => $"Erro {code}",
    };
}

/// <summary>
/// Cliente da Tuya Cloud API (OpenAPI). Assina cada chamada com HMAC-SHA256 no formato novo (stringToSign), pega e
/// renova o token sozinho e descobre o data center do projeto quando a conta não diz qual é.
/// </summary>
public sealed class TuyaClient : IDisposable
{
    private static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions BodyJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly HttpClient _http;
    private readonly TuyaAccount _account;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _baseUrl;
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public TuyaClient(TuyaAccount account, HttpMessageHandler? handler = null, TimeProvider? time = null)
    {
        _account = account;
        _time = time ?? TimeProvider.System;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(15);
        _baseUrl = TuyaDataCenter.Find(account.DataCenter)?.BaseUrl;
    }

    /// <summary>O data center em uso (o da conta ou o descoberto), ou <c>null</c> antes da primeira conexão.</summary>
    public TuyaDataCenter? DataCenter => TuyaDataCenter.All.FirstOrDefault(d => d.BaseUrl == _baseUrl);

    public void Dispose()
    {
        _http.Dispose();
        _tokenLock.Dispose();
    }

    // ------------------------------------------------------------------ dispositivos

    /// <summary>Todos os dispositivos das contas do app vinculadas ao projeto, já com o estado de cada um.</summary>
    public async Task<IReadOnlyList<TuyaDevice>> ListDevicesAsync(CancellationToken cancellationToken)
    {
        var devices = new List<TuyaDevice>();
        string? lastRow = null;
        for (var page = 0; page < 20; page++)
        {
            var path = lastRow is null
                ? "/v1.0/iot-01/associated-users/devices?size=100"
                : $"/v1.0/iot-01/associated-users/devices?last_row_key={Uri.EscapeDataString(lastRow)}&size=100";
            var result = await SendAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
            if (result.TryGetProperty("devices", out var list) && list.ValueKind == JsonValueKind.Array)
                devices.AddRange(list.EnumerateArray().Select(TuyaDevice.Parse).OfType<TuyaDevice>());
            var more = result.TryGetProperty("has_more", out var hasMore) && hasMore.ValueKind == JsonValueKind.True;
            lastRow = more && result.TryGetProperty("last_row_key", out var key) ? key.GetString() : null;
            if (string.IsNullOrEmpty(lastRow))
                break;
        }
        return devices;
    }

    /// <summary>O que o dispositivo aceita e informa (faixas de brilho, escala da temperatura...).</summary>
    public async Task<TuyaSpecification> GetSpecificationAsync(string deviceId, CancellationToken cancellationToken)
    {
        var result = await SendAsync(HttpMethod.Get, $"/v1.0/iot-03/devices/{Uri.EscapeDataString(deviceId)}/specification", null, cancellationToken).ConfigureAwait(false);
        return TuyaSpecification.Parse(result);
    }

    /// <summary>Manda um ou mais comandos (data points) ao dispositivo.</summary>
    public Task SendCommandsAsync(string deviceId, IReadOnlyList<TuyaCommand> commands, CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["commands"] = new JsonArray([.. commands.Select(c => (JsonNode)new JsonObject { ["code"] = c.Code, ["value"] = c.Value?.DeepClone() })]),
        };
        return SendAsync(HttpMethod.Post, $"/v1.0/iot-03/devices/{Uri.EscapeDataString(deviceId)}/commands", body, cancellationToken);
    }

    // ------------------------------------------------------------------ fechadura (Smart Lock Open Service)

    /// <summary>
    /// Os data points com a hora em que o dispositivo avisou cada um (a lista comum não traz a hora). Na fechadura é
    /// assim que se sabe quando e como ela foi aberta pela última vez.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> GetReportTimesAsync(string deviceId, CancellationToken cancellationToken)
    {
        var result = await SendAsync(HttpMethod.Get, $"/v2.0/cloud/thing/{Uri.EscapeDataString(deviceId)}/shadow/properties", null, cancellationToken).ConfigureAwait(false);
        var times = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("properties", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in list.EnumerateArray())
            {
                if (Json.Str(p, "code") is { Length: > 0 } code && Json.Num(p, "time") is { } ms && ms > 0)
                    times[code] = DateTimeOffset.FromUnixTimeMilliseconds((long)ms);
            }
        }
        return times;
    }

    /// <summary>
    /// "Abrir remotamente sem senha" ligado no app? <c>null</c> = a fechadura não diz (aí tenta abrir assim mesmo).
    /// </summary>
    public async Task<bool?> GetRemoteUnlockAsync(string deviceId, CancellationToken cancellationToken)
    {
        var result = await SendAsync(HttpMethod.Get, $"/v1.0/devices/{Uri.EscapeDataString(deviceId)}/door-lock/remote-unlocks", null, cancellationToken).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var item in result.EnumerateArray())
        {
            if (Json.Str(item, "remote_unlock_type") == "remoteUnlockWithoutPwd")
                return item.TryGetProperty("open", out var open) ? Json.Bool(open) : null;
        }
        return null;
    }

    /// <summary>
    /// Abre a porta: pede um ticket de uso único e manda abrir sem senha. Algumas fechaduras recusam o endpoint novo
    /// (door-operate) e aceitam o antigo (password-free/open-door): nesse caso tenta o antigo com outro ticket. O
    /// primeiro foi recusado, então não abre duas vezes.
    /// </summary>
    public async Task UnlockAsync(string deviceId, CancellationToken cancellationToken)
    {
        var id = Uri.EscapeDataString(deviceId);
        try
        {
            var ticket = await GetLockTicketAsync(id, cancellationToken).ConfigureAwait(false);
            await SendAsync(HttpMethod.Post, $"/v1.0/smart-lock/devices/{id}/password-free/door-operate",
                new JsonObject { ["ticket_id"] = ticket, ["open"] = true }, cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (TuyaApiException ex) when (ex.Code is not (TuyaErrors.NoPermission or TuyaErrors.ApiNotAuthorized or TuyaErrors.TrialExpired or TuyaErrors.SignInvalid))
        {
            // segue para o endpoint antigo
        }
        var second = await GetLockTicketAsync(id, cancellationToken).ConfigureAwait(false);
        var result = await SendAsync(HttpMethod.Post, $"/v1.0/devices/{id}/door-lock/password-free/open-door",
            new JsonObject { ["ticket_id"] = second }, cancellationToken).ConfigureAwait(false);
        if (result.ValueKind == JsonValueKind.False)
            throw new TuyaApiException(TuyaErrors.LockRefused, "open-door returned false");
    }

    private async Task<string> GetLockTicketAsync(string escapedId, CancellationToken cancellationToken)
    {
        var result = await SendAsync(HttpMethod.Post, $"/v1.0/devices/{escapedId}/door-lock/password-ticket", null, cancellationToken).ConfigureAwait(false);
        return (result.ValueKind == JsonValueKind.Object ? Json.Str(result, "ticket_id") : null)
            ?? throw new TuyaApiException(TuyaErrors.LockRefused, "no ticket_id");
    }

    // ------------------------------------------------------------------ infravermelho

    /// <summary>Os controles (ar, TV, DIY) cadastrados num hub de infravermelho.</summary>
    public async Task<IReadOnlyList<IrRemote>> ListRemotesAsync(string hubId, CancellationToken cancellationToken)
    {
        var result = await SendAsync(HttpMethod.Get, $"/v2.0/infrareds/{Uri.EscapeDataString(hubId)}/remotes", null, cancellationToken).ConfigureAwait(false);
        return result.ValueKind == JsonValueKind.Array
            ? [.. result.EnumerateArray().Select(r => IrRemote.Parse(hubId, r)).OfType<IrRemote>()]
            : [];
    }

    /// <summary>O último comando mandado ao ar pela nuvem ou pelo app (infravermelho não tem volta).</summary>
    public async Task<AcState?> GetAcStatusAsync(string hubId, string remoteId, CancellationToken cancellationToken)
    {
        var result = await SendAsync(HttpMethod.Get,
            $"/v2.0/infrareds/{Uri.EscapeDataString(hubId)}/remotes/{Uri.EscapeDataString(remoteId)}/ac/status", null, cancellationToken).ConfigureAwait(false);
        return AcState.Parse(result);
    }

    /// <summary>Liga o ar já com modo, temperatura e ventilação (o controle manda tudo de uma vez).</summary>
    public Task SendAcSceneAsync(string hubId, string remoteId, AcState state, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["power"] = state.Power ? 1 : 0, ["mode"] = state.Mode, ["temp"] = state.Temperature, ["wind"] = state.Wind };
        return SendAsync(HttpMethod.Post,
            $"/v2.0/infrareds/{Uri.EscapeDataString(hubId)}/air-conditioners/{Uri.EscapeDataString(remoteId)}/scenes/command", body, cancellationToken);
    }

    /// <summary>Um comando só ao ar (ex.: <c>power</c> 0 para desligar).</summary>
    public Task SendAcCommandAsync(string hubId, string remoteId, string code, int value, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["code"] = code, ["value"] = value };
        return SendAsync(HttpMethod.Post,
            $"/v2.0/infrareds/{Uri.EscapeDataString(hubId)}/air-conditioners/{Uri.EscapeDataString(remoteId)}/command", body, cancellationToken);
    }

    /// <summary>As teclas padrão de um controle (TV, ventilador, ar...).</summary>
    public async Task<IrKeys> GetRemoteKeysAsync(string hubId, string remoteId, CancellationToken cancellationToken)
    {
        var result = await SendAsync(HttpMethod.Get,
            $"/v2.0/infrareds/{Uri.EscapeDataString(hubId)}/remotes/{Uri.EscapeDataString(remoteId)}/keys", null, cancellationToken).ConfigureAwait(false);
        var keys = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("key_list", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(IrKey.ParseStandard).OfType<IrKey>().ToList()
            : [];
        return new IrKeys((int)(Json.Num(result, "category_id") ?? 0), keys) { AcRange = AcRange.Parse(result) };
    }

    /// <summary>As teclas aprendidas no app (controle DIY).</summary>
    public async Task<IReadOnlyList<IrKey>> GetLearningCodesAsync(string hubId, string remoteId, CancellationToken cancellationToken)
    {
        var result = await SendAsync(HttpMethod.Get,
            $"/v2.0/infrareds/{Uri.EscapeDataString(hubId)}/remotes/{Uri.EscapeDataString(remoteId)}/learning-codes", null, cancellationToken).ConfigureAwait(false);
        var list = result.ValueKind == JsonValueKind.Array ? result
            : result.ValueKind == JsonValueKind.Object && result.TryGetProperty("list", out var inner) ? inner : default;
        return list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray().Select(IrKey.ParseLearned).OfType<IrKey>()] : [];
    }

    /// <summary>Aperta uma tecla do controle: a padrão pela categoria e tecla, a aprendida pelo código.</summary>
    public Task SendIrKeyAsync(string hubId, string remoteId, int categoryId, IrKey key, CancellationToken cancellationToken)
    {
        var path = $"/v2.0/infrareds/{Uri.EscapeDataString(hubId)}/remotes/{Uri.EscapeDataString(remoteId)}";
        if (key.Code is { } code)
            return SendAsync(HttpMethod.Post, path + "/learning-codes", new JsonObject { ["code"] = code }, cancellationToken);
        var body = new JsonObject { ["category_id"] = categoryId };
        if (key.KeyId is { } id)
            body["key_id"] = id;
        if (key.Key is { } name)
            body["key"] = name;
        return SendAsync(HttpMethod.Post, path + "/raw/command", body, cancellationToken);
    }

    // ------------------------------------------------------------------ chamada assinada

    /// <summary>Chama a API e devolve o <c>result</c>; erro da Tuya vira <see cref="TuyaApiException"/>.</summary>
    public async Task<JsonElement> SendAsync(HttpMethod method, string pathAndQuery, JsonNode? body, CancellationToken cancellationToken)
    {
        var token = await EnsureTokenAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await CallAsync(_baseUrl!, method, pathAndQuery, body, token, cancellationToken).ConfigureAwait(false);
        }
        catch (TuyaApiException ex) when (ex.Code == TuyaErrors.TokenInvalid)
        {
            // Token vencido antes da hora (outro cliente pediu um novo): pega outro e tenta uma vez mais.
            _token = null;
            token = await EnsureTokenAsync(cancellationToken).ConfigureAwait(false);
            return await CallAsync(_baseUrl!, method, pathAndQuery, body, token, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string> EnsureTokenAsync(CancellationToken cancellationToken)
    {
        if (_token is { } current && _time.GetUtcNow() < _tokenExpires - TokenMargin)
            return current;
        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_token is { } again && _time.GetUtcNow() < _tokenExpires - TokenMargin)
                return again;
            JsonElement result;
            if (_baseUrl is { } known)
            {
                result = await CallAsync(known, HttpMethod.Get, "/v1.0/token?grant_type=1", null, null, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                (_baseUrl, result) = await DetectAsync(cancellationToken).ConfigureAwait(false);
            }
            _token = result.GetProperty("access_token").GetString() ?? throw new TuyaApiException(0, "Token vazio");
            var seconds = result.TryGetProperty("expire_time", out var expire) && expire.TryGetInt32(out var s) ? s : 7200;
            _tokenExpires = _time.GetUtcNow().AddSeconds(seconds);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>Tenta os data centers em ordem até um aceitar a chave (como o script da prova de conceito).</summary>
    private async Task<(string BaseUrl, JsonElement Result)> DetectAsync(CancellationToken cancellationToken)
    {
        Exception? last = null;
        foreach (var center in TuyaDataCenter.All)
        {
            try
            {
                var result = await CallAsync(center.BaseUrl, HttpMethod.Get, "/v1.0/token?grant_type=1", null, null, cancellationToken).ConfigureAwait(false);
                return (center.BaseUrl, result);
            }
            catch (TuyaApiException ex) when (ex.Code == TuyaErrors.SignInvalid)
            {
                throw; // chave errada não muda com o data center
            }
            catch (Exception ex) when (ex is TuyaApiException or HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                last = ex;
            }
        }
        throw last ?? new TuyaApiException(0, "Nenhum data center respondeu");
    }

    private async Task<JsonElement> CallAsync(string baseUrl, HttpMethod method, string pathAndQuery, JsonNode? body, string? token, CancellationToken cancellationToken)
    {
        var json = body is null ? "" : body.ToJsonString(BodyJson);
        var t = _time.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Guid.NewGuid().ToString("N");
        var sign = Sign(_account.AccessId, _account.Secret, token, t, nonce, method.Method, json, pathAndQuery);

        using var request = new HttpRequestMessage(method, baseUrl + pathAndQuery);
        request.Headers.TryAddWithoutValidation("client_id", _account.AccessId);
        request.Headers.TryAddWithoutValidation("sign", sign);
        request.Headers.TryAddWithoutValidation("t", t);
        request.Headers.TryAddWithoutValidation("sign_method", "HMAC-SHA256");
        request.Headers.TryAddWithoutValidation("nonce", nonce);
        request.Headers.TryAddWithoutValidation("lang", "pt");
        if (token is not null)
            request.Headers.TryAddWithoutValidation("access_token", token);
        if (body is not null)
            request.Content = new StringContent(json, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(text);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new HttpRequestException($"Resposta inesperada da Tuya ({(int)response.StatusCode}).");
        }
        if (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True)
            return root.TryGetProperty("result", out var result) ? result : default;
        var code = root.TryGetProperty("code", out var c) && c.TryGetInt32(out var n) ? n : (int)response.StatusCode;
        var message = root.TryGetProperty("msg", out var m) ? m.GetString() : null;
        throw new TuyaApiException(code, message);
    }

    /// <summary>
    /// Assinatura da Tuya: HMAC-SHA256 (chave = Secret) de <c>client_id + access_token + t + nonce + stringToSign</c>,
    /// com <c>stringToSign = método \n SHA256(corpo) \n \n url</c>, a url com os parâmetros em ordem alfabética.
    /// </summary>
    internal static string Sign(string clientId, string secret, string? token, string t, string nonce, string method, string body, string pathAndQuery)
    {
        var bodyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        var stringToSign = $"{method}\n{bodyHash}\n\n{CanonicalUrl(pathAndQuery)}";
        var text = clientId + (token ?? "") + t + nonce + stringToSign;
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>A url como a Tuya assina: parâmetros da query ordenados pela chave.</summary>
    internal static string CanonicalUrl(string pathAndQuery)
    {
        var q = pathAndQuery.IndexOf('?');
        if (q < 0)
            return pathAndQuery;
        var parts = pathAndQuery[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries)
            .OrderBy(p => p.Split('=', 2)[0], StringComparer.Ordinal);
        return pathAndQuery[..q] + "?" + string.Join('&', parts);
    }
}
