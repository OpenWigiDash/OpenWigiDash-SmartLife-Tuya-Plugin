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
    public async Task Lock_never_appears_to_choose()
    {
        var command = await Create<CommandInstance>(new CommandWidget(), WidgetSize.Small);
        Assert.DoesNotContain(command.Candidates, d => d.Category == "ms");
        Assert.Contains(command.Candidates, d => d.Id == "l1");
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
        SlWidgetBase[] widgets = [new LightWidget(), new SwitchWidget(), new SensorWidget(), new AcWidget(), new CommandWidget()];
        foreach (var widget in widgets)
            widget.Manifest.Validate();
        Assert.Equal(widgets.Length, widgets.Select(w => w.Manifest.Id).Distinct().Count());
        var registered = typeof(SlWidgetBase).Assembly.GetCustomAttributes(typeof(OpenWigiWidgetAttribute), false).Length;
        Assert.Equal(widgets.Length, registered);
    }
}
