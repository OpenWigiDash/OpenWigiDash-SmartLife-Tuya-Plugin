using System.Drawing;
using OpenWigi.Sdk;
using OpenWigiDash.SmartLifePlugin.Rendering;
using OpenWigiDash.SmartLifePlugin.Settings;
using OpenWigiDash.SmartLifePlugin.Tuya;
using OpenWigiDash.SmartLifePlugin.Widgets;

[assembly: OpenWigiWidget(typeof(AcWidget))]

namespace OpenWigiDash.SmartLifePlugin.Widgets;

/// <summary>Ar-condicionado por infravermelho (controle virtual num hub de IR do Smart Life).</summary>
public sealed class AcWidget : SlWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("2d9c4f6a-7e1b-4b83-a05c-6f8e3d2b19c7"), "Smart Life: Ar-condicionado (IR)",
        "Liga e desliga o ar pelo hub de infravermelho. Arraste para cima ou para baixo muda a temperatura (no Wide e no " +
        "Large, use o + e o −), para os lados troca o modo e segurar troca a ventilação. Infravermelho não tem volta: " +
        "o tile mostra o último comando mandado.",
        WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide, WidgetSize.Large);

    protected override (SlIcon Icon, string Label) Catalog => (SlIcon.AirConditioner, "Ar");

    protected override SlTileInstance CreateInstance(IWidgetContext context) => new AcInstance(context);
}

public sealed class AcInstance(IWidgetContext context) : SlTileInstance(context)
{
    internal const string HubKey = "hub";
    internal const string NameKey = "name";
    internal const string LastKey = "last";

    private IDisposable? _watch;
    private AcState? _local;

    protected override SlIcon Icon => SlIcon.AirConditioner;

    public override string DeviceLabel => "Ar-condicionado";

    public override bool UsesDevicePicker => false;

    public override Type? OptionsComponent => typeof(AcOptions);

    protected override bool HasLongPress => true;

    public override bool Accepts(TuyaDevice device) => device.Category == TuyaCategory.InfraredAc;

    /// <summary>O hub de infravermelho que manda os comandos.</summary>
    public string? HubId { get; private set; }

    /// <summary>Nome do controle (guardado na escolha: o ar pode não aparecer na lista de dispositivos).</summary>
    public string? RemoteName { get; private set; }

    /// <summary>
    /// O último comando: o que a nuvem lembra, ou o que este widget mandou por último. Com o ar desligado, vale a
    /// escolha guardada aqui (temperatura e modo para quando ligar).
    /// </summary>
    public AcState State
    {
        get
        {
            var cloud = DeviceId is { } id ? Hub.Ac(id) : null;
            if (_local is { Power: false } pending && cloud is null or { Power: false })
                return pending;
            return cloud ?? _local ?? AcState.Default;
        }
    }

    protected override async ValueTask LoadSettingsAsync(CancellationToken cancellationToken)
    {
        HubId = await Context.Settings.GetAsync(HubKey, cancellationToken).ConfigureAwait(false);
        RemoteName = await Context.Settings.GetAsync(NameKey, cancellationToken).ConfigureAwait(false);
        _local = await Context.Settings.GetJsonAsync<AcState?>(LastKey, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A pessoa escolheu o controle do ar.</summary>
    public async Task SetRemoteAsync(IrRemote? remote)
    {
        HubId = remote?.HubId;
        RemoteName = remote?.Name;
        await SaveAsync(HubKey, HubId).ConfigureAwait(false);
        await SaveAsync(NameKey, RemoteName).ConfigureAwait(false);
        await SetDeviceAsync(remote?.RemoteId).ConfigureAwait(false);
    }

    protected override void OnDeviceChanged()
    {
        _local = null;
        Rewatch();
    }

    protected override void OnAwakeChanged(bool awake)
    {
        base.OnAwakeChanged(awake);
        _awake = awake;
        Rewatch();
    }

    private bool _awake;

    private void Rewatch()
    {
        _watch?.Dispose();
        _watch = _awake && HubId is { } hub && DeviceId is { } remote ? Hub.WatchAc(hub, remote) : null;
        // Já lê o que o controle aceita, para o modo trocar só entre os que ele tem.
        if (_watch is not null)
            _ = Hub.LoadAcRangeAsync(HubId!, DeviceId!);
    }

    protected override (string Text, Color Dot, string? Caption)? NotReady()
    {
        switch (Hub.State)
        {
            case TuyaHubState.NotConfigured:
                return ("Configure a Tuya", TilePalette.Warn, null);
            case TuyaHubState.Error when Hub.Devices.Count == 0:
                return (TuyaErrors.Short(Hub.ErrorCode), TilePalette.Error, null);
        }
        if (DeviceId is null || HubId is null)
            return ("Escolha o ar", TilePalette.Warn, null);
        // O ar é infravermelho: quem fica offline é o hub.
        if (Hub.Find(HubId) is { Online: false })
            return ("Hub offline", TilePalette.Faint, Name);
        return null;
    }

    private string Name => Device?.Name ?? RemoteName ?? "Ar";

    protected override TileVisual GetVisual() => Visual(Name, State, HasRoomForSteps);

    internal static Color ModeColor(int mode) => mode switch
    {
        0 => TilePalette.Cool,
        1 => TilePalette.Heat,
        3 => TilePalette.On,
        4 => TilePalette.Warn,
        _ => TilePalette.Brand,
    };

    internal static SlIcon ModeIcon(int mode) => mode switch
    {
        0 => SlIcon.Snowflake,
        1 => SlIcon.Sun,
        3 => SlIcon.Fan,
        4 => SlIcon.Drop,
        _ => SlIcon.AirConditioner,
    };

    internal static TileVisual Visual(string name, AcState state, bool steps)
    {
        var temperature = $"{state.Temperature} °C";
        if (!state.Power)
        {
            return new TileVisual(SlIcon.AirConditioner)
            {
                Caption = name, Big = "Desligado", BigDim = true, MiniText = name, Steps = steps,
                Detail = $"Liga em {temperature}, {state.ModeName.ToLowerInvariant()}",
            };
        }
        return new TileVisual(ModeIcon(state.Mode))
        {
            Caption = name, Big = temperature, MiniText = $"{state.Temperature}°", Accent = ModeColor(state.Mode), Steps = steps,
            Detail = $"{state.ModeName} · vento {state.WindName.ToLowerInvariant()}",
        };
    }

    protected override async Task OnReadyTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        var state = State;
        AcState? next = touch.Kind switch
        {
            TouchKind.Tap when StepAt(touch) is var step and not 0 => WithTemperature(state, step),
            TouchKind.Tap => state with { Power = !state.Power },
            TouchKind.SwipeUp => WithTemperature(state, 1),
            TouchKind.SwipeDown => WithTemperature(state, -1),
            TouchKind.SwipeRight => state with { Mode = NextMode(state.Mode, 1) },
            TouchKind.SwipeLeft => state with { Mode = NextMode(state.Mode, -1) },
            TouchKind.LongPress => state with { Wind = (state.Wind + 1) % AcState.WindNames.Count },
            _ => null,
        };
        if (next is null || next == state)
            return;
        if (!next.Power && state.Power == next.Power)
        {
            // Desligado: só guarda a escolha (temperatura, modo) para quando ligar; mandar o comando ligaria o ar.
            await KeepAsync(next).ConfigureAwait(false);
            Flash(touch.Kind == TouchKind.LongPress ? $"Vento {next.WindName.ToLowerInvariant()}" : next.Mode != state.Mode ? next.ModeName : $"Liga em {next.Temperature} °C");
            return;
        }
        next = await Hub.SendAcAsync(HubId!, DeviceId!, next, cancellationToken).ConfigureAwait(false);
        await KeepAsync(next).ConfigureAwait(false);
        if (touch.Kind == TouchKind.LongPress)
            Flash($"Vento {next.WindName.ToLowerInvariant()}");
    }

    /// <summary>O próximo modo que o controle deste ar tem (sem a lista dele, os cinco da Tuya).</summary>
    private int NextMode(int mode, int direction)
    {
        var modes = (DeviceId is { } id ? Hub.AcRangeOf(id)?.ModeList : null) is { Count: > 0 } known
            ? known
            : [.. Enumerable.Range(0, AcState.ModeNames.Count)];
        var index = modes.ToList().IndexOf(mode);
        return modes[((index < 0 ? 0 : index + direction) % modes.Count + modes.Count) % modes.Count];
    }

    private static AcState WithTemperature(AcState state, int step) =>
        state with { Temperature = Math.Clamp(state.Temperature + step, AcState.MinTemperature, AcState.MaxTemperature) };

    /// <summary>Guarda o último estado na instância: se a nuvem não lembrar, o tile continua certo.</summary>
    private async Task KeepAsync(AcState state)
    {
        _local = state;
        await Context.Settings.SetJsonAsync(LastKey, state).ConfigureAwait(false);
        NotifyChanged();
    }

    public override ValueTask DisposeAsync()
    {
        _watch?.Dispose();
        _watch = null;
        return base.DisposeAsync();
    }
}
