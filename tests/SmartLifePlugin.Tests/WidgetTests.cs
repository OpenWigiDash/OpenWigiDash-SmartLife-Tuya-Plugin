using System.Text.Json.Nodes;
using OpenWigi.Sdk;
using OpenWigiDash.SmartLifePlugin.Rendering;
using OpenWigiDash.SmartLifePlugin.Tuya;
using OpenWigiDash.SmartLifePlugin.Widgets;

namespace SmartLifePlugin.Tests;

public sealed class WidgetTests : IDisposable
{
    private readonly TuyaHub _hub;
    private readonly FakeTuya _tuya;

    public WidgetTests()
    {
        (_hub, _tuya) = TestHub.Create();
        SlTileInstance.HubOverride = _hub;
        TuyaHub.ConfirmDelay = TimeSpan.FromHours(1); // os testes leem na mão
        _tuya.Devices.Add(FakeTuya.Device("l1", "Luminária", "dj", true,
            ("switch_led", true), ("work_mode", "white"), ("bright_value_v2", 505), ("colour_data_v2", """{"h":0,"s":1000,"v":1000}""")));
        _tuya.Devices.Add(FakeTuya.Device("l2", "Cama Bella", "dj", true,
            ("switch_led", true), ("work_mode", "colour"), ("bright_value_v2", 1000), ("colour_data_v2", """{"h":228,"s":1000,"v":500}""")));
        _tuya.Devices.Add(FakeTuya.Device("p1", "PC de Casa", "cz", true, ("switch_1", false), ("switch_usb1", true), ("child_lock", false)));
        _tuya.Devices.Add(FakeTuya.Device("p2", "Árvore de Natal", "cz", false, ("switch_1", true)));
        _tuya.Devices.Add(FakeTuya.Device("s1", "Temperatura Quarto", "wsdcg", true, ("va_temperature", 235), ("va_humidity", 61), ("va_battery", 80)));
        _tuya.Devices.Add(FakeTuya.Device("k1", "Porta Principal", "ms", true, ("residual_electricity", 90)));
        _tuya.Devices.Add(FakeTuya.Device("h1", "Gateway IR", "wnykq"));
        _tuya.Devices.Add(FakeTuya.Device("ac1", "Ar da Bella", "infrared_ac"));
        _tuya.Specs["s1"] = JsonNode.Parse("""{"functions":[],"status":[{"code":"va_temperature","type":"Integer","values":"{\"scale\":1}"}]}""")!.AsObject();
        _tuya.Specs["l1"] = JsonNode.Parse("""{"functions":[{"code":"bright_value_v2","type":"Integer","values":"{\"min\":10,\"max\":1000}"},{"code":"switch_led","type":"Boolean","values":"{}"}],"status":[]}""")!.AsObject();
        _hub.PollAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SlTileInstance.HubOverride = null;
        TuyaHub.ConfirmDelay = TimeSpan.FromSeconds(1.5);
    }

    private static async Task<T> Create<T>(SlWidgetBase widget, WidgetSize size, params (string Key, string Value)[] settings) where T : SlTileInstance
    {
        var context = new FakeContext(size);
        foreach (var (key, value) in settings)
            await context.Settings.SetAsync(key, value);
        return (T)await widget.CreateInstanceAsync(context, CancellationToken.None);
    }

    private static TouchEvent Tap(int x = 10, int y = 10) => new(TouchKind.Tap, x, y, TimeSpan.Zero, 0);

    private static TouchEvent Gesture(TouchKind kind) => new(kind, 10, 10, TimeSpan.Zero, 0);

    [Fact]
    public async Task Without_device_asks_to_choose()
    {
        var light = await Create<LightInstance>(new LightWidget(), WidgetSize.Small);
        var visual = light.CurrentVisual();
        Assert.Equal(TileLayout.Offline, visual.Layout);
        Assert.Equal("Escolha luz", visual.Detail);
    }

    [Fact]
    public async Task Without_key_asks_to_configure()
    {
        var (hub, _) = TestHub.Create(configured: false);
        SlTileInstance.HubOverride = hub;
        var light = await Create<LightInstance>(new LightWidget(), WidgetSize.Small, ("device", "l1"));
        Assert.Equal("Configure a Tuya", light.CurrentVisual().Detail);
    }

    [Fact]
    public async Task Lock_appears_only_in_its_own_widget()
    {
        var command = await Create<CommandInstance>(new CommandWidget(), WidgetSize.Small);
        Assert.DoesNotContain(command.Candidates, d => d.Category == "ms");
        Assert.Contains(command.Candidates, d => d.Id == "l1");
        var door = await Create<LockInstance>(new LockWidget(), WidgetSize.Small);
        Assert.Equal(["k1"], door.Candidates.Select(d => d.Id));
    }

    [Fact]
    public async Task Lock_opens_only_after_long_press_and_confirmation()
    {
        var door = await Create<LockInstance>(new LockWidget(), WidgetSize.Small, ("device", "k1"));
        Assert.Equal("Bateria 90%", door.CurrentVisual().Detail);

        await door.OnTouchAsync(Tap(), CancellationToken.None); // toque simples não abre
        await door.Idle;
        Assert.Equal(0, _tuya.Opened);

        await door.OnTouchAsync(Gesture(TouchKind.LongPress), CancellationToken.None);
        await door.Idle;
        Assert.True(door.Armed);
        Assert.Equal("Abrir?", door.CurrentVisual().Big);
        Assert.Equal(0, _tuya.Opened);

        await door.OnTouchAsync(Tap(), CancellationToken.None);
        await door.Idle;
        Assert.Equal(1, _tuya.Opened);
        Assert.False(door.Armed);
        Assert.Equal("Porta aberta", door.CurrentVisual().Detail);
        Assert.Contains(_tuya.Commands, c => c.PathAndQuery.EndsWith("/password-free/door-operate", StringComparison.Ordinal) && c.Body.Contains("\"open\":true"));
    }

    [Fact]
    public async Task Lock_confirmation_expires()
    {
        var door = await Create<LockInstance>(new LockWidget(), WidgetSize.Small, ("device", "k1"));
        var old = LockInstance.ConfirmWindow;
        LockInstance.ConfirmWindow = TimeSpan.Zero;
        try
        {
            await door.OnTouchAsync(Gesture(TouchKind.LongPress), CancellationToken.None);
            await door.Idle;
            await door.OnTouchAsync(Tap(), CancellationToken.None);
            await door.Idle;
            Assert.Equal(0, _tuya.Opened);
        }
        finally
        {
            LockInstance.ConfirmWindow = old;
        }
    }

    [Fact]
    public async Task Lock_with_remote_unlock_off_explains_and_does_not_open()
    {
        _tuya.RemoteUnlock["k1"] = false;
        var door = await Create<LockInstance>(new LockWidget(), WidgetSize.Small, ("device", "k1"));
        await door.OnTouchAsync(Gesture(TouchKind.LongPress), CancellationToken.None);
        await door.Idle;
        await door.OnTouchAsync(Tap(), CancellationToken.None);
        await door.Idle;
        Assert.Equal(0, _tuya.Opened);
        Assert.Equal("Ative no app", door.CurrentVisual().Detail);
    }

    [Fact]
    public async Task Lock_falls_back_to_the_old_endpoint()
    {
        _tuya.DoorOperateUnsupported = true;
        await _hub.UnlockAsync("k1");
        Assert.Equal(1, _tuya.Opened);
        Assert.Contains(_tuya.Commands, c => c.PathAndQuery.EndsWith("/door-lock/password-free/open-door", StringComparison.Ordinal));
        Assert.Equal(2, _tuya.Commands.Count(c => c.PathAndQuery.EndsWith("/password-ticket", StringComparison.Ordinal)));
    }

    [Fact]
    public void Lock_shows_the_last_opening()
    {
        var device = new TuyaDevice("k1", "Porta", "ms", true, new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["unlock_fingerprint"] = System.Text.Json.JsonSerializer.SerializeToElement(1),
            ["unlock_password"] = System.Text.Json.JsonSerializer.SerializeToElement(2),
            ["battery_state"] = System.Text.Json.JsonSerializer.SerializeToElement("high"),
        });
        var zone = TimeZoneInfo.CreateCustomTimeZone("BRT", TimeSpan.FromHours(-3), "BRT", "BRT");
        var now = new DateTimeOffset(2026, 12, 19, 23, 0, 0, TimeSpan.FromHours(-3));
        var times = new Dictionary<string, DateTimeOffset>
        {
            ["unlock_password"] = new DateTimeOffset(2026, 12, 19, 9, 5, 0, TimeSpan.FromHours(-3)),
            ["unlock_fingerprint"] = new DateTimeOffset(2026, 12, 19, 14, 32, 0, TimeSpan.FromHours(-3)),
            ["battery_state"] = now,
        };
        var visual = LockInstance.Visual(device, times, null, now, zone);
        Assert.Equal("14:32", visual.Big);
        Assert.Equal("Abriu: digital", visual.Detail);

        var yesterday = LockInstance.Visual(device, times, null, now.AddDays(1), zone);
        Assert.Equal("ontem", yesterday.Big);
        Assert.Equal("Abriu: digital · 14:32", yesterday.Detail);

        var withMotor = device with { Status = new Dictionary<string, System.Text.Json.JsonElement>(device.Status) { ["lock_motor_state"] = System.Text.Json.JsonSerializer.SerializeToElement(false) } };
        var locked = LockInstance.Visual(withMotor, times, null, now, zone);
        Assert.Equal("Trancada", locked.Big);
        Assert.Equal("Abriu 14:32 · digital", locked.Detail);
        Assert.Equal(SlIcon.Lock, locked.Icon);
    }

    [Fact]
    public async Task Lock_reads_opening_times_while_awake()
    {
        _tuya.Shadow["k1"] = JsonNode.Parse("""[{"code":"unlock_card","value":3,"time":1766160000000}]""")!.AsArray();
        var door = await Create<LockInstance>(new LockWidget(), WidgetSize.Small, ("device", "k1"));
        for (var i = 0; i < 50 && _hub.LockTimes("k1").Count == 0; i++)
            await Task.Delay(20);
        Assert.True(_hub.LockTimes("k1").ContainsKey("unlock_card"));
    }

    [Fact]
    public async Task Light_shows_brightness_and_toggles()
    {
        var light = await Create<LightInstance>(new LightWidget(), WidgetSize.Small, ("device", "l1"));
        var visual = light.CurrentVisual();
        Assert.Equal("Ligada", visual.Big);
        Assert.Equal(TilePalette.Lamp, visual.Accent);
        Assert.Equal(0.5, visual.Level!.Value, 2);

        await light.OnTouchAsync(Tap(), CancellationToken.None);
        await light.Idle;

        Assert.Contains("\"switch_led\",\"value\":false", _tuya.Commands.Last().Body);
        Assert.Equal("Desligada", light.CurrentVisual().Big);
    }

    [Fact]
    public async Task Light_swipe_up_raises_brightness_inside_the_range()
    {
        var light = await Create<LightInstance>(new LightWidget(), WidgetSize.Small, ("device", "l1"));
        await light.OnTouchAsync(Gesture(TouchKind.SwipeUp), CancellationToken.None);
        await light.Idle;
        // 50% + 10% = 60% de 10..1000 = 604
        Assert.Contains("\"bright_value_v2\",\"value\":604", _tuya.Commands.Last().Body);
    }

    [Fact]
    public async Task Light_in_colour_mode_uses_its_colour_and_the_plus_button()
    {
        var light = await Create<LightInstance>(new LightWidget(), WidgetSize.Wide, ("device", "l2"));
        var visual = light.CurrentVisual();
        Assert.True(visual.Steps);
        Assert.Equal(0.5, visual.Level!.Value, 2);
        Assert.True(visual.Accent!.Value.B > visual.Accent.Value.R); // azul

        var size = new FakeContext(WidgetSize.Wide).PixelSize;
        await light.OnTouchAsync(Tap(size.Width - 5, 5), CancellationToken.None);
        await light.Idle;

        var body = JsonNode.Parse(_tuya.Commands.Last().Body)!["commands"]![0]!;
        Assert.Equal("colour_data_v2", body["code"]!.GetValue<string>());
        Assert.Equal(600, body["value"]!["v"]!.GetValue<int>());
        Assert.Equal(228, body["value"]!["h"]!.GetValue<int>());
    }

    [Fact]
    public async Task Light_long_press_goes_to_the_next_colour()
    {
        var light = await Create<LightInstance>(new LightWidget(), WidgetSize.Small, ("device", "l2"));
        await light.OnTouchAsync(Gesture(TouchKind.LongPress), CancellationToken.None);
        await light.Idle;
        // Azul (228) → Roxo (275)
        Assert.Contains("\"h\":275", _tuya.Commands.Last().Body);
        Assert.Equal("Roxo", light.CurrentVisual().Detail);
    }

    [Fact]
    public async Task Plug_toggles_the_chosen_channel()
    {
        var plug = await Create<SwitchInstance>(new SwitchWidget(), WidgetSize.Small, ("device", "p1"));
        Assert.Equal(["switch_1", "switch_usb1"], SwitchInstance.Channels(plug.Device!));
        Assert.Equal("Desligado", plug.CurrentVisual().Big);
        Assert.Equal("PC de Casa · Saída 1", plug.CurrentVisual().Caption);

        await plug.SetChannelAsync("switch_usb1");
        Assert.Equal("Ligado", plug.CurrentVisual().Big);
        await plug.OnTouchAsync(Tap(), CancellationToken.None);
        await plug.Idle;

        Assert.Contains("\"switch_usb1\",\"value\":false", _tuya.Commands.Last().Body);
    }

    [Fact]
    public async Task Offline_device_says_so_and_ignores_touch()
    {
        var plug = await Create<SwitchInstance>(new SwitchWidget(), WidgetSize.Small, ("device", "p2"));
        var visual = plug.CurrentVisual();
        Assert.Equal(TileLayout.Offline, visual.Layout);
        Assert.Equal("Offline", visual.Detail);
        Assert.Equal("Árvore de Natal", visual.Caption);
        await plug.OnTouchAsync(Tap(), CancellationToken.None);
        await plug.Idle;
        Assert.Empty(_tuya.Commands);
    }

    [Fact]
    public async Task Sensor_applies_the_scale()
    {
        var sensor = await Create<SensorInstance>(new SensorWidget(), WidgetSize.Wide, ("device", "s1"));
        var visual = sensor.CurrentVisual();
        Assert.Equal(TileLayout.Sensor, visual.Layout);
        Assert.Equal("23,5", visual.Readings![0].Value);
        Assert.Equal("61", visual.Readings[1].Value);
        Assert.Equal("Bateria 80%", visual.Detail);
    }

    [Fact]
    public void Sensor_without_specification_guesses_tenths()
    {
        var d = new TuyaDevice("x", "x", "wsdcg", true, new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["va_temperature"] = System.Text.Json.JsonSerializer.SerializeToElement(312),
        });
        Assert.Equal(31.2, SensorInstance.Temperature(d, TuyaSpecification.Empty)!.Value, 3);
    }

    [Fact]
    public async Task Air_conditioner_turns_on_with_the_saved_choice()
    {
        var ac = await Create<AcInstance>(new AcWidget(), WidgetSize.Small, ("device", "ac1"), ("hub", "h1"), ("name", "Ar da Bella"));
        Assert.Equal("Desligado", ac.CurrentVisual().Big);

        // Desligado, subir a temperatura só guarda (mandar ligaria o ar).
        await ac.OnTouchAsync(Gesture(TouchKind.SwipeUp), CancellationToken.None);
        await ac.Idle;
        Assert.Empty(_tuya.Commands);
        Assert.Equal("Liga em 24 °C", ac.CurrentVisual().Detail); // o aviso do toque
        Assert.Equal(24, ac.State.Temperature);

        await ac.OnTouchAsync(Tap(), CancellationToken.None);
        await ac.Idle;
        Assert.Equal("""{"power":1,"mode":0,"temp":24,"wind":0}""", _tuya.Commands.Last().Body);
        var visual = ac.CurrentVisual();
        Assert.Equal("24 °C", visual.Big);
        Assert.Equal(SlIcon.Snowflake, visual.Icon);
        Assert.Equal("Frio · vento automático", visual.Detail);

        await ac.OnTouchAsync(Gesture(TouchKind.SwipeRight), CancellationToken.None);
        await ac.Idle;
        Assert.Contains("\"mode\":1", _tuya.Commands.Last().Body);
        Assert.Equal(TilePalette.Heat, ac.CurrentVisual().Accent);
    }

    [Fact]
    public async Task Air_conditioner_without_remote_asks_to_choose()
    {
        var ac = await Create<AcInstance>(new AcWidget(), WidgetSize.Small);
        Assert.Equal("Escolha o ar", ac.CurrentVisual().Detail);
    }

    [Fact]
    public async Task Command_toggles_a_boolean_and_sends_a_fixed_value()
    {
        var toggle = await Create<CommandInstance>(new CommandWidget(), WidgetSize.Small, ("device", "p1"), ("code", "child_lock"), ("label", "Trava"));
        Assert.Equal("Trava", toggle.CurrentVisual().Big);
        await toggle.OnTouchAsync(Tap(), CancellationToken.None);
        await toggle.Idle;
        Assert.Contains("\"child_lock\",\"value\":true", _tuya.Commands.Last().Body);

        var scene = await Create<CommandInstance>(new CommandWidget(), WidgetSize.Small, ("device", "l1"), ("code", "work_mode"), ("value", "\"colour\""));
        Assert.Null(scene.CurrentVisual().Accent);
        await scene.OnTouchAsync(Tap(), CancellationToken.None);
        await scene.Idle;
        Assert.Contains("\"work_mode\",\"value\":\"colour\"", _tuya.Commands.Last().Body);
        Assert.Equal(TilePalette.Brand, scene.CurrentVisual().Accent);
    }

    [Fact]
    public async Task Refused_command_flashes_the_reason()
    {
        var plug = await Create<SwitchInstance>(new SwitchWidget(), WidgetSize.Small, ("device", "p1"));
        _tuya.FailWith = TuyaErrors.TrialExpired;
        await plug.OnTouchAsync(Tap(), CancellationToken.None);
        await plug.Idle;
        var visual = plug.CurrentVisual();
        Assert.Equal("Renove o teste", visual.Detail);
        Assert.Equal(TilePalette.Error, visual.Accent);
        Assert.Equal("Desligado", visual.Big); // voltou ao estado de antes
    }

    [Fact]
    public void Manifests_are_valid_and_unique()
    {
        SlWidgetBase[] widgets = [new LightWidget(), new SwitchWidget(), new SensorWidget(), new AcWidget(), new CommandWidget(), new LockWidget()];
        foreach (var widget in widgets)
            widget.Manifest.Validate();
        Assert.Equal(widgets.Length, widgets.Select(w => w.Manifest.Id).Distinct().Count());
        var registered = typeof(SlWidgetBase).Assembly.GetCustomAttributes(typeof(OpenWigiWidgetAttribute), false).Length;
        Assert.Equal(widgets.Length, registered);
    }

    [Fact]
    public async Task Command_presses_keys_of_infrared_remotes()
    {
        _tuya.Devices.Add(FakeTuya.Device("tv1", "Televisão Bella", "infrared_tv", online: false));
        _tuya.Devices.Add(FakeTuya.Device("diy1", "Ventilador Teto Bella", "qt", online: false));
        _tuya.Remotes["h1"] = new JsonArray(
            new JsonObject { ["remote_id"] = "tv1", ["remote_name"] = "Televisão Bella", ["category_id"] = 2 },
            new JsonObject { ["remote_id"] = "diy1", ["remote_name"] = "Ventilador Teto Bella", ["category_id"] = 999 });
        _tuya.Keys["tv1"] = JsonNode.Parse("""{"category_id":2,"key_list":[{"key":"Power","key_id":1,"key_name":"Liga/desliga","standard_key":true}]}""")!.AsObject();
        _tuya.Learned["diy1"] = JsonNode.Parse("""[{"id":7,"key_name":"Velocidade 1","code":"ABCD"}]""")!.AsArray();
        await _hub.PollAsync(CancellationToken.None);

        // TV: tecla padrão. O controle aparece mesmo "offline" na lista (quem fica offline é o hub).
        var tv = await Create<CommandInstance>(new CommandWidget(), WidgetSize.Small, ("device", "tv1"));
        Assert.True(tv.IsInfrared);
        var remote = await _hub.FindRemoteAsync("tv1");
        var keys = await _hub.ListIrKeysAsync(remote!.HubId, "tv1");
        await tv.SetIrAsync(remote.HubId, keys.CategoryId, keys.Keys[0], null, SlIcon.Power);
        Assert.Equal("Liga/desliga", tv.CurrentVisual().Big);
        await tv.OnTouchAsync(Tap(), CancellationToken.None);
        await tv.Idle;
        var call = _tuya.Commands.Last();
        Assert.Equal("/v2.0/infrareds/h1/remotes/tv1/raw/command", call.PathAndQuery);
        Assert.Equal("""{"category_id":2,"key_id":1,"key":"Power"}""", call.Body);

        // DIY: sem teclas padrão, usa as aprendidas.
        var fan = await Create<CommandInstance>(new CommandWidget(), WidgetSize.Small, ("device", "diy1"));
        var learned = await _hub.ListIrKeysAsync("h1", "diy1");
        Assert.Equal("Velocidade 1", Assert.Single(learned.Keys).Name);
        await fan.SetIrAsync("h1", learned.CategoryId, learned.Keys[0], "Vel. 1", SlIcon.Fan);
        await fan.OnTouchAsync(Tap(), CancellationToken.None);
        await fan.Idle;
        call = _tuya.Commands.Last();
        Assert.Equal("/v2.0/infrareds/h1/remotes/diy1/learning-codes", call.PathAndQuery);
        Assert.Equal("""{"code":"ABCD"}""", call.Body);
    }

    [Fact]
    public async Task Air_conditioner_fits_the_state_to_what_its_remote_has()
    {
        // O "Ar da Sala": a biblioteca dele só tem frio de 18 a 30 e ventilação 1 a 3 (sem automático).
        _tuya.Keys["ac1"] = JsonNode.Parse("""
            {"category_id":5,"key_list":[],"key_range":[
              {"mode":0,"temp_list":[{"temp":18,"fan_list":[{"fan":1},{"fan":2},{"fan":3}]},{"temp":24,"fan_list":[{"fan":1},{"fan":2},{"fan":3}]},{"temp":30,"fan_list":[{"fan":1}]}]},
              {"mode":3,"temp_list":[{"temp":24,"fan_list":[{"fan":2}]}]}]}
            """)!.AsObject();
        var ac = await Create<AcInstance>(new AcWidget(), WidgetSize.Small, ("device", "ac1"), ("hub", "h1"));

        await ac.OnTouchAsync(Tap(), CancellationToken.None);
        await ac.Idle;

        // Pedido: frio, 23 °C, vento automático → mandado: frio, 24 °C, vento 1.
        Assert.Equal("""{"power":1,"mode":0,"temp":24,"wind":1}""", _tuya.Commands.Last().Body);
        Assert.Equal("24 °C", ac.CurrentVisual().Big);

        // Trocar o modo passa só pelos que ele tem (0 → 3), e a combinação se ajusta de novo.
        await ac.OnTouchAsync(Gesture(TouchKind.SwipeRight), CancellationToken.None);
        await ac.Idle;
        Assert.Equal("""{"power":1,"mode":3,"temp":24,"wind":2}""", _tuya.Commands.Last().Body);
    }

    [Fact]
    public async Task Title_replaces_the_device_name()
    {
        var sensor = await Create<SensorInstance>(new SensorWidget(), WidgetSize.Small, ("device", "s1"));
        Assert.Equal("Temperatura Quarto", sensor.CurrentVisual().Caption);

        await sensor.SetTitleAsync("  Quarto  ");
        Assert.Equal("Quarto", sensor.CurrentVisual().Caption);

        // Duplicado ou recriado, o título continua (fica nas configurações da instância).
        var again = await Create<SensorInstance>(new SensorWidget(), WidgetSize.Small, ("device", "s1"), ("title", "Quarto"));
        Assert.Equal("Quarto", again.CurrentVisual().Caption);

        await sensor.SetTitleAsync("");
        Assert.Equal("Temperatura Quarto", sensor.CurrentVisual().Caption);
    }
}
