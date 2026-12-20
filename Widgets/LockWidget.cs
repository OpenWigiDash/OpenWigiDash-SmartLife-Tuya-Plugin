using System.Drawing;
using OpenWigi.Sdk;
using OpenWigiDash.SmartLifePlugin.Rendering;
using OpenWigiDash.SmartLifePlugin.Settings;
using OpenWigiDash.SmartLifePlugin.Tuya;
using OpenWigiDash.SmartLifePlugin.Widgets;

[assembly: OpenWigiWidget(typeof(LockWidget))]

namespace OpenWigiDash.SmartLifePlugin.Widgets;

/// <summary>Fechadura: mostra o estado, a bateria e a última abertura; abre com toque longo e confirmação.</summary>
public sealed class LockWidget : SlWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("5b0e7c2a-91d4-4a6f-b8e3-2c7d1f9a4e60"), "Smart Life: Fechadura",
        "Mostra a fechadura (estado, bateria e quando foi aberta). Segure e confirme com um toque para abrir a porta.",
        WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide);

    protected override (SlIcon Icon, string Label) Catalog => (SlIcon.Lock, "Fechadura");

    protected override SlTileInstance CreateInstance(IWidgetContext context) => new LockInstance(context);
}

public sealed class LockInstance(IWidgetContext context) : SlTileInstance(context)
{
    /// <summary>Quanto tempo o "Abrir?" espera o toque de confirmação.</summary>
    internal static TimeSpan ConfirmWindow { get; set; } = TimeSpan.FromSeconds(6);

    internal static readonly string[] BatteryCodes = ["residual_electricity", "battery_percentage", "va_battery"];

    /// <summary>Os data points que a fechadura avisa a cada abertura, com o jeito que abriu.</summary>
    internal static readonly IReadOnlyDictionary<string, string> UnlockMethods = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["unlock_fingerprint"] = "digital",
        ["unlock_password"] = "senha",
        ["unlock_temporary"] = "senha temporária",
        ["unlock_dynamic"] = "senha dinâmica",
        ["unlock_offline_pd"] = "senha offline",
        ["unlock_card"] = "cartão",
        ["unlock_face"] = "rosto",
        ["unlock_hand"] = "palma",
        ["unlock_finger_vein"] = "veia do dedo",
        ["unlock_eye"] = "íris",
        ["unlock_key"] = "chave",
        ["unlock_ble"] = "Bluetooth",
        ["unlock_app"] = "app",
        ["unlock_remote"] = "app",
        ["remote_no_dp_key"] = "app",
        ["unlock_voice_remote"] = "voz",
        ["unlock_double"] = "dupla verificação",
    };

    private IDisposable? _watch;
    private bool _awake;
    private DateTimeOffset? _armedUntil;
    private bool _opening;
    private DateTimeOffset? _openedHere;
    private CancellationTokenSource? _disarm;

    protected override SlIcon Icon => SlIcon.Lock;

    public override string DeviceLabel => "Fechadura";

    public override Type? OptionsComponent => typeof(LockOptions);

    protected override bool ForLocks => true;

    protected override bool HasLongPress => true;

    public override bool Accepts(TuyaDevice device) => TuyaCategory.IsLock(device.Category);

    internal bool Armed => _armedUntil is { } until && Now < until;

    protected override void OnDeviceChanged() => Rewatch();

    protected override void OnAwakeChanged(bool awake)
    {
        base.OnAwakeChanged(awake);
        _awake = awake;
        if (!awake)
            _armedUntil = null; // apagou a tela: o "Abrir?" não fica esperando
        Rewatch();
    }

    private void Rewatch()
    {
        _watch?.Dispose();
        _watch = _awake && DeviceId is { } id ? Hub.WatchLock(id) : null;
    }

    protected override TileVisual GetVisual()
    {
        var device = Device!;
        if (_opening)
            return new TileVisual(SlIcon.LockOpen) { Caption = device.Name, Big = "Abrindo…", MiniText = "Abrindo…", Accent = TilePalette.Brand };
        if (Armed)
        {
            return new TileVisual(SlIcon.LockOpen)
            {
                Caption = device.Name, Big = "Abrir?", MiniText = "Abrir?", Accent = TilePalette.Warn, Detail = "Toque para confirmar",
            };
        }
        return Visual(device, Hub.LockTimes(device.Id), _openedHere, Now, Context.Host.Time.LocalTimeZone);
    }

    /// <summary>O último jeito e hora em que a porta foi aberta (o tile conta como "WigiDash").</summary>
    internal static (string Method, DateTimeOffset At)? LastOpen(TuyaDevice d, IReadOnlyDictionary<string, DateTimeOffset> times, DateTimeOffset? openedHere)
    {
        (string Method, DateTimeOffset At)? last = null;
        foreach (var (code, at) in times)
        {
            if (UnlockMethods.TryGetValue(code, out var method) && (last is null || at > last.Value.At))
                last = (method, at);
        }
        if (openedHere is { } here && (last is null || here > last.Value.At + TimeSpan.FromSeconds(30)))
            last = ("WigiDash", here);
        return last;
    }

    /// <summary>"14:32" hoje, "ontem" e "18/12" antes (no fuso do PC).</summary>
    internal static (string Day, string? Time) When(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var time = local.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        if (local.Date == today)
            return (time, null);
        if (local.Date == today.AddDays(-1))
            return ("ontem", time);
        return (local.ToString("dd/MM", System.Globalization.CultureInfo.InvariantCulture), time);
    }

    internal static TileVisual Visual(TuyaDevice d, IReadOnlyDictionary<string, DateTimeOffset> times, DateTimeOffset? openedHere, DateTimeOffset now, TimeZoneInfo zone)
    {
        // Estado: trava (lock_motor_state: true = destrancada) ou sensor da porta (closed_opened), se a fechadura tiver.
        string? state = null;
        var open = false;
        if (d.Bool("lock_motor_state") is { } unlocked)
            (state, open) = unlocked ? ("Destrancada", true) : ("Trancada", false);
        else if (d.Text("closed_opened") is { } door && door is "open" or "closed")
            (state, open) = door == "open" ? ("Porta aberta", true) : ("Porta fechada", false);

        string? battery = null;
        var lowBattery = false;
        if (BatteryCodes.FirstOrDefault(d.Has) is { } code && d.Number(code) is { } percent)
        {
            battery = $"Bateria {percent:0}%";
            lowBattery = percent < 20;
        }
        else if (d.Text("battery_state") is { } level)
        {
            lowBattery = level is "low" or "poweroff";
            battery = level switch { "low" => "Bateria fraca", "poweroff" => "Sem bateria", "middle" or "medium" => "Bateria média", _ => "Bateria boa" };
        }

        string? opened = null;
        string? big = state;
        if (LastOpen(d, times, openedHere) is { } last)
        {
            var (day, time) = When(last.At, now, zone);
            if (state is null)
            {
                // Sem estado: o valor grande é quando abriu.
                big = day;
                opened = time is null ? $"Abriu: {last.Method}" : $"Abriu: {last.Method} · {time}";
            }
            else
            {
                opened = time is null ? $"Abriu {day} · {last.Method}" : $"Abriu {day} {time}";
            }
        }

        var detail = lowBattery ? battery : opened ?? battery ?? "Segure para abrir";
        Color? accent = lowBattery ? TilePalette.Warn : open ? TilePalette.Warn : null;
        return new TileVisual(open ? SlIcon.LockOpen : SlIcon.Lock)
        {
            Caption = d.Name,
            Big = big ?? "Fechadura",
            BigDim = big is null,
            Detail = detail,
            Accent = accent,
            MiniText = state ?? d.Name,
        };
    }

    protected override async Task OnReadyTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        switch (touch.Kind)
        {
            case TouchKind.LongPress:
                Arm();
                break;
            case TouchKind.Tap when Armed:
                _armedUntil = null;
                _disarm?.Cancel();
                await OpenAsync(cancellationToken).ConfigureAwait(false);
                break;
            case TouchKind.Tap:
                Hub.RefreshNow(); // fora do "Abrir?", tocar só relê
                break;
        }
    }

    private void Arm()
    {
        _armedUntil = Now + ConfirmWindow;
        Context.RequestRender();
        _disarm?.Cancel();
        _disarm = new CancellationTokenSource();
        _ = RedrawWhenExpiredAsync(_disarm.Token);
    }

    private async Task RedrawWhenExpiredAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(ConfirmWindow + TimeSpan.FromMilliseconds(100), Context.Host.Time, token).ConfigureAwait(false);
            Context.RequestRender();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task OpenAsync(CancellationToken cancellationToken)
    {
        _opening = true;
        Context.RequestRender();
        try
        {
            await Hub.UnlockAsync(DeviceId!, cancellationToken).ConfigureAwait(false);
            _openedHere = Now;
        }
        finally
        {
            _opening = false;
            Context.RequestRender();
        }
        Flash("Porta aberta");
    }

    public override ValueTask DisposeAsync()
    {
        _watch?.Dispose();
        _watch = null;
        _disarm?.Cancel();
        return base.DisposeAsync();
    }
}
