using System.Drawing;
using Microsoft.Extensions.Logging;
using OpenWigi.Sdk;
using OpenWigiDash.SmartLifePlugin.Rendering;
using OpenWigiDash.SmartLifePlugin.Settings;
using OpenWigiDash.SmartLifePlugin.Tuya;

// Chave do projeto da Tuya IoT Platform: na página do plugin no manager, uma vez para todos os widgets.
[assembly: OpenWigiPluginSettings(typeof(SlPluginSettings))]

namespace OpenWigiDash.SmartLifePlugin.Widgets;

/// <summary>
/// Base dos widgets do Smart Life. Cada tipo de dispositivo (luz, tomada, sensor, ar) é um widget próprio no catálogo;
/// todos usam a mesma conexão com a Tuya (<see cref="TuyaHub"/>).
/// </summary>
public abstract class SlWidgetBase : IWidget
{
    protected const string Website = "https://github.com/OpenWigiDash/OpenWigiDash-SmartLife-Tuya-Plugin";

    private IWidgetHost? _host;

    public abstract WidgetManifest Manifest { get; }

    /// <summary>Ícone e nome curto do catálogo "Adicionar widget".</summary>
    protected abstract (SlIcon Icon, string Label) Catalog { get; }

    internal TileVisual CatalogVisual => new(Catalog.Icon) { Layout = TileLayout.Catalog, Big = Catalog.Label };

    protected abstract SlTileInstance CreateInstance(IWidgetContext context);

    public ValueTask LoadAsync(IWidgetHost host, CancellationToken cancellationToken)
    {
        _host = host;
        TuyaHub.Logger = host.LoggerFactory.CreateLogger("SmartLife");
        return ValueTask.CompletedTask;
    }

    public async ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken)
    {
        var instance = CreateInstance(context);
        await instance.LoadAsync(cancellationToken).ConfigureAwait(false);
        instance.Start();
        return instance;
    }

    public ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(TileRenderer.Render(pixelSize, _host?.Theme ?? new WidgetTheme(), CatalogVisual));

    protected static WidgetManifest CreateManifest(Guid id, string name, string description, params WidgetSize[] sizes) => new()
    {
        Id = id,
        Name = name,
        Version = typeof(SlWidgetBase).Assembly.GetName().Version ?? new Version(1, 0, 0),
        Author = "Victor Perez",
        Website = Website,
        Description = description,
        SupportedSizes = sizes,
    };
}

/// <summary>
/// Um tile do Smart Life na tela. Mostra o estado da conexão e do dispositivo escolhido até estar tudo pronto e só então
/// passa desenho e toques para o widget concreto. Cuida também da barra do long-press e do aviso curto depois de um toque.
/// </summary>
public abstract class SlTileInstance : IWidgetInstance
{
    private static readonly TimeSpan FeedbackLength = TimeSpan.FromSeconds(2.5);

    /// <summary>Chave do dispositivo escolhido nas configurações da instância.</summary>
    internal const string DeviceKey = "device";

    /// <summary>Chave do título escolhido para o tile (no lugar do nome do dispositivo).</summary>
    internal const string TitleKey = "title";

    private readonly CancellationTokenSource _stop = new();
    private IDisposable? _lease;
    private double? _press;
    private (string Text, bool Ok, DateTimeOffset Until)? _feedback;
    private bool _asleep;
    private bool _started;

    protected SlTileInstance(IWidgetContext context)
    {
        Context = context;
        _asleep = context.IsAsleep;
    }

    /// <summary>A conexão com a Tuya (os testes trocam por uma ligada a uma Tuya simulada).</summary>
    internal static TuyaHub? HubOverride { get; set; }

    public TuyaHub Hub => HubOverride ?? TuyaHub.Shared;

    protected IWidgetContext Context { get; }

    public string? DeviceId { get; private set; }

    /// <summary>Título do tile escolhido pela pessoa; <c>null</c> = o nome do dispositivo no app.</summary>
    public string? Title { get; private set; }

    public async Task SetTitleAsync(string? title)
    {
        Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        await SaveAsync(TitleKey, Title).ConfigureAwait(false);
    }

    /// <summary>O dispositivo escolhido, com o último estado lido.</summary>
    public TuyaDevice? Device => Hub.Find(DeviceId);

    protected DateTimeOffset Now => Context.Host.Time.GetUtcNow();

    protected bool IsMini => Context.PixelSize.Height < 100;

    /// <summary>Largo o bastante para a coluna de "+" e "−" (Wide e Large).</summary>
    protected bool HasRoomForSteps => Context.PixelSize.Width >= 300 && !IsMini;

    /// <summary>Algo que a tela de configurações mostra mudou.</summary>
    public event Action? Changed;

    /// <summary>Ícone usado nos estados sem dispositivo.</summary>
    protected abstract SlIcon Icon { get; }

    /// <summary>Que tipo de dispositivo serve a este widget (filtra a lista da tela de configurações).</summary>
    public abstract bool Accepts(TuyaDevice device);

    /// <summary>Texto da escolha do dispositivo (ex.: "Luz", "Tomada ou interruptor").</summary>
    public abstract string DeviceLabel { get; }

    /// <summary>Componente Razor com as opções do widget (parâmetro <c>Instance</c>), ou <c>null</c>.</summary>
    public virtual Type? OptionsComponent => null;

    /// <summary>O widget escolhe o dispositivo na lista comum (o ar escolhe o controle de infravermelho no lugar).</summary>
    public virtual bool UsesDevicePicker => true;

    public Type? SettingsComponent => typeof(SlSettings);

    /// <summary>
    /// Os dispositivos que a pessoa pode escolher. A fechadura só entra no widget dela, que pede confirmação antes de
    /// abrir (no Comando, um toque abriria a porta).
    /// </summary>
    public IReadOnlyList<TuyaDevice> Candidates => [.. Hub.Devices.Where(d => TuyaCategory.IsLock(d.Category) == ForLocks && Accepts(d)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>Widget de fechadura (só ele lista fechaduras).</summary>
    protected virtual bool ForLocks => false;

    /// <summary>Tem ação no long-press (desenha a barra enchendo).</summary>
    protected virtual bool HasLongPress => false;

    internal async ValueTask LoadAsync(CancellationToken cancellationToken)
    {
        DeviceId = await Context.Settings.GetAsync(DeviceKey, cancellationToken).ConfigureAwait(false);
        Title = await Context.Settings.GetAsync(TitleKey, cancellationToken).ConfigureAwait(false);
        await LoadSettingsAsync(cancellationToken).ConfigureAwait(false);
    }

    protected virtual ValueTask LoadSettingsAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>A pessoa escolheu o dispositivo.</summary>
    public async Task SetDeviceAsync(string? deviceId)
    {
        DeviceId = string.IsNullOrEmpty(deviceId) ? null : deviceId;
        await SaveAsync(DeviceKey, DeviceId).ConfigureAwait(false);
        OnDeviceChanged();
    }

    protected virtual void OnDeviceChanged()
    {
    }

    internal void Start()
    {
        Hub.Changed += NotifyChanged;
        _started = true;
        OnAwakeChanged(!_asleep);
    }

    /// <summary>Acordado na tela: segura a conexão (a lista é relida enquanto houver alguém olhando).</summary>
    protected virtual void OnAwakeChanged(bool awake)
    {
        if (awake && _lease is null && _started)
            _lease = Hub.Acquire();
        else if (!awake)
        {
            _lease?.Dispose();
            _lease = null;
        }
    }

    public ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken) =>
        ValueTask.FromResult(TileRenderer.Render(Context.PixelSize, Context.Theme, CurrentVisual()));

    /// <summary>Por que o tile não está pronto (sem chave, erro, sem dispositivo), ou <c>null</c> se está.</summary>
    protected virtual (string Text, Color Dot, string? Caption)? NotReady()
    {
        switch (Hub.State)
        {
            case TuyaHubState.NotConfigured:
                return ("Configure a Tuya", TilePalette.Warn, null);
            case TuyaHubState.Error when Hub.Devices.Count == 0:
                return (TuyaErrors.Short(Hub.ErrorCode), TilePalette.Error, null);
            case TuyaHubState.Connecting when Hub.Devices.Count == 0:
                return ("Conectando…", TilePalette.Cool, null);
        }
        if (DeviceId is null)
            return ($"Escolha {DeviceLabel.ToLowerInvariant()}", TilePalette.Warn, null);
        if (Device is not { } device)
            return Hub.Devices.Count == 0 ? ("Conectando…", TilePalette.Cool, null) : ("Não achei o dispositivo", TilePalette.Error, null);
        // Controle de infravermelho é virtual: quem fica offline é o hub (o online dele na lista não diz nada).
        if (!device.Online && !TuyaCategory.IsInfraredRemote(device.Category))
            return ("Offline", TilePalette.Faint, device.Name);
        return null;
    }

    /// <summary>O que o tile mostra agora (os testes conferem isto sem desenhar).</summary>
    public TileVisual CurrentVisual()
    {
        TileVisual visual;
        if (NotReady() is var (text, dot, caption))
        {
            var detail = _feedback is { } shown && Now < shown.Until ? shown.Text : text;
            visual = new TileVisual(Icon) { Layout = TileLayout.Offline, Detail = detail, StatusDot = dot, Caption = caption, MiniText = caption };
        }
        else
        {
            visual = GetVisual();
            if (_feedback is { } feedback && Now < feedback.Until)
            {
                visual = feedback.Ok
                    ? visual with { Detail = feedback.Text, Level = null }
                    : visual with { Accent = TilePalette.Error, Detail = feedback.Text, Level = null };
            }
        }
        if (Title is { } title)
        {
            // O título vai no lugar do nome do dispositivo: no rótulo de cima e, no Mini, no texto embaixo do ícone.
            var name = Device?.Name;
            visual = visual with
            {
                Caption = visual.Caption is null ? null : title,
                MiniText = visual.MiniText is { } mini && (mini == name || mini == visual.Caption) ? title : visual.MiniText,
            };
        }
        return _press is { } press ? visual with { Press = press } : visual;
    }

    /// <summary>Desenho com o dispositivo pronto.</summary>
    protected abstract TileVisual GetVisual();

    /// <summary>Toque com o dispositivo pronto.</summary>
    protected abstract Task OnReadyTouchAsync(TouchEvent touch, CancellationToken cancellationToken);

    public async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        if (NotReady() is not null)
        {
            if (touch.Kind == TouchKind.Tap && Hub.State == TuyaHubState.Error)
                Hub.RefreshNow(); // tocar no erro tenta de novo
            return;
        }
        if (HasLongPress)
        {
            switch (touch.Kind)
            {
                case TouchKind.PressProgress when touch.Progress > 0.15:
                    _press = touch.Progress;
                    Context.RequestRender();
                    break;
                case TouchKind.LongPress or TouchKind.PressEnded or TouchKind.Tap:
                    if (_press is not null)
                    {
                        _press = null;
                        Context.RequestRender();
                    }
                    break;
            }
        }
        if (!touch.IsGesture)
            return;
        _feedback = null; // o aviso do toque anterior sai quando vem outro
        // A nuvem leva meio segundo ou mais. Se o toque esperasse aqui, o host só redesenharia depois (ele não chama
        // RenderAsync enquanto OnTouchAsync não volta). Então o comando segue em segundo plano, um de cada vez, e o
        // tile já mostra o estado esperado.
        _last = SendInBackgroundAsync(touch);
    }

    private readonly SemaphoreSlim _sending = new(1, 1);
    private Task _last = Task.CompletedTask;

    /// <summary>Termina quando os comandos dos toques já feitos foram mandados (para os testes).</summary>
    internal Task Idle => _last;

    private async Task SendInBackgroundAsync(TouchEvent touch)
    {
        var token = _stop.Token;
        try
        {
            await _sending.WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }
        try
        {
            await OnReadyTouchAsync(touch, token).ConfigureAwait(false);
        }
        catch (TuyaApiException ex)
        {
            Context.Logger.LogInformation("Tuya recusou: {Code} {Message}", ex.Code, ex.TuyaMessage);
            Flash(TuyaErrors.Short(ex.Code), ok: false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
        {
            Context.Logger.LogInformation(ex, "Falha ao falar com a Tuya.");
            Flash("Sem resposta", ok: false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Context.Logger.LogWarning(ex, "Falha no comando do Smart Life.");
            Flash("Falhou", ok: false);
        }
        finally
        {
            try
            {
                _sending.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>Em qual botão da coluna de "+"/"−" o toque caiu: +1, −1, ou 0 (fora da coluna ou sem coluna).</summary>
    protected int StepAt(TouchEvent touch)
    {
        if (!HasRoomForSteps)
            return 0;
        var size = Context.PixelSize;
        if (touch.X < size.Width - TileRenderer.StepsWidth(size))
            return 0;
        return touch.Y < size.Height / 2 ? 1 : -1;
    }

    /// <summary>Aviso curto no lugar do detalhe (normal = deu certo, vermelho = falhou).</summary>
    protected void Flash(string text, bool ok = true)
    {
        _feedback = (text, ok, Now + FeedbackLength);
        Context.RequestRender();
        _ = ClearFeedbackAsync();
    }

    private async Task ClearFeedbackAsync()
    {
        try
        {
            await Task.Delay(FeedbackLength + TimeSpan.FromMilliseconds(100), Context.Host.Time, _stop.Token).ConfigureAwait(false);
            Context.RequestRender();
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public ValueTask OnSleepAsync(CancellationToken cancellationToken)
    {
        _asleep = true;
        OnAwakeChanged(false);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnWakeAsync(CancellationToken cancellationToken)
    {
        _asleep = false;
        OnAwakeChanged(true);
        return ValueTask.CompletedTask;
    }

    public virtual ValueTask DisposeAsync()
    {
        _stop.Cancel();
        Hub.Changed -= NotifyChanged;
        _started = false;
        OnAwakeChanged(false);
        _stop.Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    /// <summary>Salva uma opção da instância, avisa a tela de configurações e redesenha.</summary>
    protected async Task SaveAsync(string key, string? value)
    {
        if (string.IsNullOrEmpty(value))
            await Context.Settings.RemoveAsync(key).ConfigureAwait(false);
        else
            await Context.Settings.SetAsync(key, value).ConfigureAwait(false);
        NotifyChanged();
    }

    protected void NotifyChanged()
    {
        Changed?.Invoke();
        Context.RequestRender();
    }

    protected static string Number(double value, int decimals) =>
        value.ToString("N" + decimals, System.Globalization.CultureInfo.GetCultureInfo("pt-BR"));
}
