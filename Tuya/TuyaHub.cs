using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace OpenWigiDash.SmartLifePlugin.Tuya;

/// <summary>Em que pé está a conversa com a Tuya.</summary>
public enum TuyaHubState
{
    /// <summary>Falta a chave do projeto na página do plugin.</summary>
    NotConfigured,
    Connecting,
    Ready,
    /// <summary>A Tuya recusou ou a rede caiu: ver <see cref="TuyaHub.ErrorText"/>.</summary>
    Error,
}

/// <summary>
/// A conexão com a Tuya Cloud de todos os widgets do plugin (uma só, porque a chave é do plugin). Lê a lista de
/// dispositivos com o estado de todos numa chamada, de tempos em tempos, enquanto algum widget está acordado na tela;
/// depois de um comando, lê de novo logo em seguida. O ar por infravermelho tem estado à parte (o último comando).
/// </summary>
public sealed class TuyaHub : IAsyncDisposable
{
    /// <summary>De quanto em quanto tempo relê os dispositivos. A cota da Tuya é por chamada: não vale ler mais rápido.</summary>
    internal static TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Depois de um comando, quanto esperar para ler o estado confirmado (lê de novo no dobro e no quádruplo).</summary>
    internal static TimeSpan ConfirmDelay { get; set; } = TimeSpan.FromSeconds(1.5);

    /// <summary>Por quanto tempo o valor mandado vale mais que o que a nuvem diz (o dispositivo pode demorar a avisar).</summary>
    internal static TimeSpan ExpectFor { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>O ar muda pouco (só pelo app ou por outro widget): relê a cada tantas voltas da lista.</summary>
    private const int AcEvery = 4;

    private static readonly TimeSpan RemotesFor = TimeSpan.FromMinutes(10);

    private static TuyaHub? _shared;

    private readonly Lock _lock = new();
    private readonly TuyaAccountStore _store;
    private readonly Func<TuyaAccount, TuyaClient> _clientFactory;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, TuyaSpecification> _specs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AcState> _ac = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AcRange?> _acRanges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _watchedAc = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _watchedLocks = new(StringComparer.Ordinal);
    /// <summary>Hora em que a fechadura avisou cada data point (para "aberta por digital às 14:32").</summary>
    private readonly Dictionary<string, IReadOnlyDictionary<string, DateTimeOffset>> _lockTimes = new(StringComparer.Ordinal);
    /// <summary>Os valores de abertura da última leitura: mudou, relê as horas na hora.</summary>
    private readonly Dictionary<string, string> _lockSeen = new(StringComparer.Ordinal);
    private IReadOnlyList<TuyaDevice> _devices = [];
    /// <summary>
    /// Comandos mandados há pouco, por dispositivo: o valor esperado vale até a nuvem confirmar (ou o prazo vencer).
    /// Sem isto, a leitura logo depois do toque ainda trazia o valor antigo e o tile voltava atrás por um ciclo.
    /// </summary>
    private readonly Dictionary<string, (List<TuyaCommand> Commands, DateTimeOffset Until)> _expected = new(StringComparer.Ordinal);
    private (IReadOnlyList<IrRemote> List, DateTimeOffset At)? _remotes;
    private TuyaClient? _client;
    private int _leases;
    private CancellationTokenSource? _loop;
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _round;

    public TuyaHub(TuyaAccountStore store, Func<TuyaAccount, TuyaClient>? clientFactory = null, TimeProvider? time = null)
    {
        _store = store;
        _clientFactory = clientFactory ?? (account => new TuyaClient(account));
        _time = time ?? TimeProvider.System;
        _store.Saved += OnAccountSaved;
        ResetClient();
    }

    /// <summary>A conexão de todos os widgets (os testes trocam por uma ligada a uma Tuya simulada).</summary>
    public static TuyaHub Shared
    {
        get => _shared ??= new TuyaHub(TuyaAccountStore.Default);
        internal set => _shared = value;
    }

    public static ILogger Logger { get; set; } = NullLogger.Instance;

    public TuyaHubState State { get; private set; } = TuyaHubState.NotConfigured;

    /// <summary>Código da Tuya do último erro (0 = rede ou outro).</summary>
    public int ErrorCode { get; private set; }

    /// <summary>O que deu errado, em português, com o caminho para resolver.</summary>
    public string? ErrorText { get; private set; }

    /// <summary>Quando a lista foi lida pela última vez.</summary>
    public DateTimeOffset? UpdatedAt { get; private set; }

    public TuyaAccountStore Store => _store;

    /// <summary>O data center em uso (o descoberto, quando a conta está em Automático).</summary>
    public TuyaDataCenter? DataCenter => _client?.DataCenter;

    public IReadOnlyList<TuyaDevice> Devices => _devices;

    /// <summary>Algo mudou: estado da conexão, dispositivos, ar.</summary>
    public event Action? Changed;

    public TuyaDevice? Find(string? id) => id is null ? null : _devices.FirstOrDefault(d => d.Id == id);

    public TuyaSpecification Specification(string deviceId)
    {
        lock (_lock)
            return _specs.GetValueOrDefault(deviceId) ?? TuyaSpecification.Empty;
    }

    public AcState? Ac(string remoteId)
    {
        lock (_lock)
            return _ac.GetValueOrDefault(remoteId);
    }

    /// <summary>Quando a fechadura avisou cada data point (vazio até a primeira leitura, ou se a conta não lê).</summary>
    public IReadOnlyDictionary<string, DateTimeOffset> LockTimes(string deviceId)
    {
        lock (_lock)
            return _lockTimes.GetValueOrDefault(deviceId) ?? EmptyTimes;
    }

    private static readonly IReadOnlyDictionary<string, DateTimeOffset> EmptyTimes = new Dictionary<string, DateTimeOffset>();

    // ------------------------------------------------------------------ quem está olhando

    /// <summary>Um widget acordado na tela (ou a página do plugin aberta): enquanto houver um, a lista é relida.</summary>
    public IDisposable Acquire()
    {
        lock (_lock)
        {
            _leases++;
            if (_leases == 1)
                StartLoop();
        }
        return new Lease(this);
    }

    /// <summary>O widget do ar quer o estado deste controle.</summary>
    public IDisposable WatchAc(string hubId, string remoteId)
    {
        var key = hubId + "/" + remoteId;
        lock (_lock)
            _watchedAc[key] = _watchedAc.GetValueOrDefault(key) + 1;
        _ = RefreshAcAsync(hubId, remoteId);
        return new WatchLease(this, _watchedAc, key);
    }

    /// <summary>O widget da fechadura quer a hora das aberturas desta fechadura.</summary>
    public IDisposable WatchLock(string deviceId)
    {
        lock (_lock)
            _watchedLocks[deviceId] = _watchedLocks.GetValueOrDefault(deviceId) + 1;
        _ = RefreshLockAsync(deviceId);
        return new WatchLease(this, _watchedLocks, deviceId);
    }

    private void Release()
    {
        lock (_lock)
        {
            _leases--;
            if (_leases == 0)
            {
                _loop?.Cancel();
                _loop = null;
            }
        }
    }

    private void StartLoop()
    {
        _loop = new CancellationTokenSource();
        _ = LoopAsync(_loop.Token);
    }

    /// <summary>Relê já (ex.: a pessoa salvou a chave ou tocou em "Testar").</summary>
    public void RefreshNow() => _wake.TrySetResult();

    private async Task LoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await PollAsync(token).ConfigureAwait(false);
                var wake = _wake.Task;
                await Task.WhenAny(wake, Task.Delay(PollInterval, _time, token)).ConfigureAwait(false);
                if (wake.IsCompleted)
                    _wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Uma volta: a lista de dispositivos e, de vez em quando, o ar.</summary>
    internal async Task PollAsync(CancellationToken token)
    {
        var client = _client;
        if (client is null)
        {
            SetState(TuyaHubState.NotConfigured);
            return;
        }
        if (State != TuyaHubState.Ready)
            SetState(TuyaHubState.Connecting);
        try
        {
            var devices = await client.ListDevicesAsync(token).ConfigureAwait(false);
            if (!ReferenceEquals(client, _client))
                return; // a chave mudou no meio
            _devices = WithExpected(devices);
            UpdatedAt = _time.GetUtcNow();
            ErrorCode = 0;
            ErrorText = null;
            SetState(TuyaHubState.Ready);
            await LoadSpecsAsync(client, devices, token).ConfigureAwait(false);
            var slow = _round++ % AcEvery == 0;
            if (slow)
            {
                string[] watched;
                lock (_lock)
                    watched = [.. _watchedAc.Keys];
                foreach (var key in watched)
                {
                    var parts = key.Split('/', 2);
                    await RefreshAcAsync(parts[0], parts[1], token).ConfigureAwait(false);
                }
            }
            await RefreshLocksAsync(devices, slow, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            Fail(ex);
        }
    }

    private void Fail(Exception ex)
    {
        (ErrorCode, ErrorText) = ex switch
        {
            TuyaApiException api => (api.Code, api.Hint),
            HttpRequestException or TaskCanceledException => (0, "Sem resposta da Tuya. Confira a internet deste PC."),
            _ => (0, ex.Message),
        };
        Logger.LogInformation("Tuya: {Error}", ex.Message);
        SetState(TuyaHubState.Error);
    }

    /// <summary>A especificação de cada dispositivo, uma vez (faixa do brilho, escala da temperatura).</summary>
    private async Task LoadSpecsAsync(TuyaClient client, IReadOnlyList<TuyaDevice> devices, CancellationToken token)
    {
        foreach (var device in devices)
        {
            if (device.Category is TuyaCategory.InfraredHub or TuyaCategory.InfraredAc || TuyaCategory.IsLock(device.Category))
                continue;
            lock (_lock)
            {
                if (_specs.ContainsKey(device.Id))
                    continue;
            }
            try
            {
                var spec = await client.GetSpecificationAsync(device.Id, token).ConfigureAwait(false);
                lock (_lock)
                    _specs[device.Id] = spec;
                Changed?.Invoke();
            }
            catch (TuyaApiException ex)
            {
                Logger.LogDebug("Tuya: sem especificação de {Device}: {Error}", device.Name, ex.Message);
                lock (_lock)
                    _specs[device.Id] = TuyaSpecification.Empty;
            }
        }
    }

    // ------------------------------------------------------------------ comandos

    /// <summary>A lista lida com os valores mandados há pouco que a nuvem ainda não confirmou.</summary>
    private IReadOnlyList<TuyaDevice> WithExpected(IReadOnlyList<TuyaDevice> devices)
    {
        lock (_lock)
        {
            if (_expected.Count == 0)
                return devices;
            var now = _time.GetUtcNow();
            return [.. devices.Select(device =>
            {
                if (!_expected.TryGetValue(device.Id, out var expected))
                    return device;
                // Confirmado o que a nuvem já diz igual; o resto continua esperado até o prazo.
                var missing = expected.Commands.Where(c => !Confirmed(device, c)).ToList();
                if (missing.Count == 0 || now > expected.Until)
                {
                    _expected.Remove(device.Id);
                    return device;
                }
                _expected[device.Id] = (missing, expected.Until);
                return device.With(missing);
            })];
        }
    }

    private static bool Confirmed(TuyaDevice device, TuyaCommand command)
    {
        if (!device.Status.TryGetValue(command.Code, out var current))
            return false;
        var wanted = System.Text.Json.JsonSerializer.SerializeToElement(command.Value);
        if (current.ValueKind == System.Text.Json.JsonValueKind.String && wanted.ValueKind == System.Text.Json.JsonValueKind.Object)
            return current.GetString() is { } text && Same(text, wanted);
        return current.ValueKind == wanted.ValueKind && current.GetRawText() == wanted.GetRawText()
            || current.ValueKind == System.Text.Json.JsonValueKind.String && wanted.ValueKind == System.Text.Json.JsonValueKind.String && current.GetString() == wanted.GetString();
    }

    /// <summary>Cor: a nuvem devolve texto com JSON, nós mandamos objeto. Compara campo a campo.</summary>
    private static bool Same(string text, System.Text.Json.JsonElement wanted)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            return wanted.EnumerateObject().All(p => doc.RootElement.TryGetProperty(p.Name, out var v) && v.GetRawText() == p.Value.GetRawText());
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Manda os comandos. O tile já mostra o estado esperado; a lista é relida logo depois para confirmar (ou
    /// desfazer, se o dispositivo não obedeceu).
    /// </summary>
    public async Task SendAsync(string deviceId, IReadOnlyList<TuyaCommand> commands, CancellationToken cancellationToken = default)
    {
        var client = _client ?? throw new InvalidOperationException("Configure a chave da Tuya na página do plugin.");
        var before = _devices;
        _devices = [.. before.Select(d => d.Id == deviceId ? d.With(commands) : d)];
        lock (_lock)
        {
            var merged = _expected.TryGetValue(deviceId, out var old)
                ? [.. old.Commands.Where(o => commands.All(c => c.Code != o.Code)), .. commands]
                : commands.ToList();
            _expected[deviceId] = (merged, _time.GetUtcNow() + ExpectFor);
        }
        Changed?.Invoke();
        try
        {
            await client.SendCommandsAsync(deviceId, commands, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_lock)
                _expected.Remove(deviceId);
            _devices = [.. _devices.Select(d => d.Id == deviceId ? before.FirstOrDefault(b => b.Id == deviceId) ?? d : d)];
            Changed?.Invoke();
            throw;
        }
        _ = ConfirmSoonAsync();
    }

    /// <summary>Lê de novo depois de 1,5 s, 3 s e 6 s: o dispositivo avisa a nuvem no tempo dele.</summary>
    private async Task ConfirmSoonAsync()
    {
        var waited = TimeSpan.Zero;
        foreach (var factor in new[] { 1, 2, 4 })
        {
            try
            {
                await Task.Delay(ConfirmDelay * factor - waited, _time).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            waited = ConfirmDelay * factor;
            RefreshNow();
        }
    }

    /// <summary>O que o controle do ar aceita, se já foi lido (ver <see cref="LoadAcRangeAsync"/>).</summary>
    public AcRange? AcRangeOf(string remoteId)
    {
        lock (_lock)
            return _acRanges.GetValueOrDefault(remoteId);
    }

    /// <summary>Lê uma vez os modos, temperaturas e ventilações que o controle do ar tem.</summary>
    public async Task<AcRange?> LoadAcRangeAsync(string hubId, string remoteId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_acRanges.TryGetValue(remoteId, out var known))
                return known;
        }
        if (_client is not { } client)
            return null;
        AcRange? range = null;
        try
        {
            range = (await client.GetRemoteKeysAsync(hubId, remoteId, cancellationToken).ConfigureAwait(false)).AcRange;
        }
        catch (Exception ex) when (ex is TuyaApiException or HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            Logger.LogDebug("Tuya: não li as teclas do ar {Remote}: {Error}", remoteId, ex.Message);
            return null; // tenta de novo na próxima vez
        }
        lock (_lock)
            _acRanges[remoteId] = range;
        return range;
    }

    /// <summary>
    /// Manda o estado ao ar: ligado vai inteiro (modo, temperatura, vento), ajustado ao que o controle tem; desligado
    /// vai só o "power". Devolve o estado que foi mandado.
    /// </summary>
    public async Task<AcState> SendAcAsync(string hubId, string remoteId, AcState state, CancellationToken cancellationToken = default)
    {
        var client = _client ?? throw new InvalidOperationException("Configure a chave da Tuya na página do plugin.");
        if (state.Power && await LoadAcRangeAsync(hubId, remoteId, cancellationToken).ConfigureAwait(false) is { } range)
            state = range.Fit(state);
        AcState? before;
        lock (_lock)
        {
            before = _ac.GetValueOrDefault(remoteId);
            _ac[remoteId] = state; // o tile já mostra; volta se a Tuya recusar
        }
        Changed?.Invoke();
        try
        {
            if (!state.Power)
                await client.SendAcCommandAsync(hubId, remoteId, "power", 0, cancellationToken).ConfigureAwait(false);
            else
            {
                try
                {
                    await client.SendAcSceneAsync(hubId, remoteId, state, cancellationToken).ConfigureAwait(false);
                }
                catch (TuyaApiException ex) when (ex.Code == TuyaErrors.IrNotSupported && AcRangeOf(remoteId) is null)
                {
                    // Sem a lista do controle para ajustar a combinação: ao menos liga com o que ele lembrar.
                    Logger.LogInformation("Tuya: o ar {Remote} recusou {State}; tentando só ligar.", remoteId, state);
                    await client.SendAcCommandAsync(hubId, remoteId, "power", 1, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            lock (_lock)
            {
                if (before is null)
                    _ac.Remove(remoteId);
                else
                    _ac[remoteId] = before;
            }
            Changed?.Invoke();
            throw;
        }
        return state;
    }

    private async Task RefreshAcAsync(string hubId, string remoteId, CancellationToken token = default)
    {
        if (_client is not { } client)
            return;
        try
        {
            if (await client.GetAcStatusAsync(hubId, remoteId, token).ConfigureAwait(false) is { } state)
            {
                bool changed;
                lock (_lock)
                {
                    changed = _ac.GetValueOrDefault(remoteId) != state;
                    _ac[remoteId] = state;
                }
                if (changed)
                    Changed?.Invoke();
            }
        }
        catch (Exception ex) when (ex is TuyaApiException or HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
        {
            Logger.LogDebug("Tuya: não li o ar {Remote}: {Error}", remoteId, ex.Message);
        }
    }

    /// <summary>
    /// As horas da fechadura: de vez em quando e logo que um valor de abertura muda na lista (alguém abriu a porta).
    /// </summary>
    private async Task RefreshLocksAsync(IReadOnlyList<TuyaDevice> devices, bool slow, CancellationToken token)
    {
        string[] watched;
        lock (_lock)
            watched = [.. _watchedLocks.Keys];
        foreach (var id in watched)
        {
            if (devices.FirstOrDefault(d => d.Id == id) is not { } device)
                continue;
            var seen = string.Join("|", device.Status.Where(p => p.Key.StartsWith("unlock_", StringComparison.Ordinal) || p.Key == "lock_motor_state")
                .OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value.GetRawText()));
            bool changed;
            lock (_lock)
            {
                changed = !_lockSeen.TryGetValue(id, out var before) || before != seen;
                _lockSeen[id] = seen;
            }
            if (slow || changed)
                await RefreshLockAsync(id, token).ConfigureAwait(false);
        }
    }

    private async Task RefreshLockAsync(string deviceId, CancellationToken token = default)
    {
        if (_client is not { } client)
            return;
        try
        {
            var times = await client.GetReportTimesAsync(deviceId, token).ConfigureAwait(false);
            lock (_lock)
                _lockTimes[deviceId] = times;
            Changed?.Invoke();
        }
        catch (Exception ex) when (ex is TuyaApiException or HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
        {
            Logger.LogDebug("Tuya: não li as horas da fechadura {Device}: {Error}", deviceId, ex.Message);
        }
    }

    /// <summary>
    /// Abre a porta. Confere antes se "abrir remotamente" está ligado no app (se a fechadura disser), para dar um
    /// aviso que a pessoa entende em vez de um erro da nuvem.
    /// </summary>
    public async Task UnlockAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        var client = _client ?? throw new InvalidOperationException("Configure a chave da Tuya na página do plugin.");
        bool? allowed = null;
        try
        {
            allowed = await client.GetRemoteUnlockAsync(deviceId, cancellationToken).ConfigureAwait(false);
        }
        catch (TuyaApiException ex) when (ex.Code is not (TuyaErrors.NoPermission or TuyaErrors.ApiNotAuthorized or TuyaErrors.TrialExpired))
        {
            Logger.LogDebug("Tuya: não li o desbloqueio remoto de {Device}: {Error}", deviceId, ex.Message);
        }
        if (allowed == false)
            throw new TuyaApiException(TuyaErrors.RemoteUnlockOff, "remote unlock disabled");
        await client.UnlockAsync(deviceId, cancellationToken).ConfigureAwait(false);
        Logger.LogInformation("Tuya: porta {Device} aberta pelo tile.", deviceId);
        _ = ConfirmSoonAsync();
    }

    /// <summary>
    /// Os controles de infravermelho de todos os hubs da conta (para a pessoa escolher o ar). Guarda por alguns
    /// minutos: a lista só muda quando alguém cadastra um controle no app.
    /// </summary>
    public async Task<IReadOnlyList<IrRemote>> ListRemotesAsync(CancellationToken cancellationToken = default)
    {
        if (_remotes is { } cached && _time.GetUtcNow() - cached.At < RemotesFor && cached.List.Count > 0)
            return cached.List;
        var client = _client ?? throw new InvalidOperationException("Configure a chave da Tuya na página do plugin.");
        if (_devices.Count == 0)
            _devices = await client.ListDevicesAsync(cancellationToken).ConfigureAwait(false);
        var remotes = new List<IrRemote>();
        foreach (var hub in _devices.Where(d => d.Category == TuyaCategory.InfraredHub))
        {
            try
            {
                remotes.AddRange(await client.ListRemotesAsync(hub.Id, cancellationToken).ConfigureAwait(false));
            }
            catch (TuyaApiException ex)
            {
                Logger.LogDebug("Tuya: sem controles no hub {Hub}: {Error}", hub.Name, ex.Message);
                if (ex.Code is TuyaErrors.ApiNotAuthorized or TuyaErrors.NoPermission or TuyaErrors.TrialExpired)
                    throw;
            }
        }
        _remotes = (remotes, _time.GetUtcNow());
        return remotes;
    }

    /// <summary>O controle de infravermelho com este id (e o hub dele), ou <c>null</c>.</summary>
    public async Task<IrRemote?> FindRemoteAsync(string remoteId, CancellationToken cancellationToken = default) =>
        (await ListRemotesAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(r => r.RemoteId == remoteId);

    /// <summary>
    /// As teclas de um controle: as padrão; se ele não tiver (DIY, categoria 999), as aprendidas no app.
    /// </summary>
    public async Task<IrKeys> ListIrKeysAsync(string hubId, string remoteId, CancellationToken cancellationToken = default)
    {
        var client = _client ?? throw new InvalidOperationException("Configure a chave da Tuya na página do plugin.");
        IrKeys standard;
        try
        {
            standard = await client.GetRemoteKeysAsync(hubId, remoteId, cancellationToken).ConfigureAwait(false);
        }
        catch (TuyaApiException ex) when (ex.Code is not (TuyaErrors.ApiNotAuthorized or TuyaErrors.NoPermission or TuyaErrors.TrialExpired))
        {
            standard = new IrKeys(999, []);
        }
        if (standard.Keys.Count > 0)
            return standard;
        var learned = await client.GetLearningCodesAsync(hubId, remoteId, cancellationToken).ConfigureAwait(false);
        return new IrKeys(standard.CategoryId == 0 ? 999 : standard.CategoryId, learned);
    }

    public Task SendIrKeyAsync(string hubId, string remoteId, int categoryId, IrKey key, CancellationToken cancellationToken = default)
    {
        var client = _client ?? throw new InvalidOperationException("Configure a chave da Tuya na página do plugin.");
        return client.SendIrKeyAsync(hubId, remoteId, categoryId, key, cancellationToken);
    }

    // ------------------------------------------------------------------ conta

    private void OnAccountSaved()
    {
        ResetClient();
        RefreshNow();
    }

    private void ResetClient()
    {
        var account = _store.Load();
        var old = _client;
        _client = account is { IsComplete: true } ? _clientFactory(account) : null;
        old?.Dispose();
        _devices = [];
        _remotes = null;
        lock (_lock)
        {
            _specs.Clear();
            _expected.Clear();
            _acRanges.Clear();
            _ac.Clear();
            _lockTimes.Clear();
            _lockSeen.Clear();
        }
        ErrorText = null;
        ErrorCode = 0;
        SetState(_client is null ? TuyaHubState.NotConfigured : TuyaHubState.Connecting, force: true);
    }

    /// <summary>
    /// Testa uma chave antes de salvar: pega o token (descobrindo o data center) e conta os dispositivos. Devolve o
    /// data center que respondeu.
    /// </summary>
    public async Task<(TuyaDataCenter? DataCenter, int Devices)> TestAsync(TuyaAccount account, CancellationToken cancellationToken = default)
    {
        using var client = _clientFactory(account);
        var devices = await client.ListDevicesAsync(cancellationToken).ConfigureAwait(false);
        return (client.DataCenter, devices.Count);
    }

    private void SetState(TuyaHubState state, bool force = false)
    {
        if (State == state && !force && state != TuyaHubState.Ready)
            return;
        State = state;
        Changed?.Invoke();
    }

    public ValueTask DisposeAsync()
    {
        _store.Saved -= OnAccountSaved;
        lock (_lock)
        {
            _loop?.Cancel();
            _loop = null;
        }
        _client?.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class Lease(TuyaHub hub) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                hub.Release();
        }
    }

    private sealed class WatchLease(TuyaHub hub, Dictionary<string, int> watched, string key) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            lock (hub._lock)
            {
                var left = watched.GetValueOrDefault(key) - 1;
                if (left <= 0)
                    watched.Remove(key);
                else
                    watched[key] = left;
            }
        }
    }
}
