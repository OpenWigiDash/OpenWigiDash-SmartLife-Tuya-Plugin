using System.Text.Json.Nodes;
using OpenWigiDash.SmartLifePlugin.Tuya;

// Os widgets usam uma conexão estática (TuyaHub): um teste de cada vez.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace SmartLifePlugin.Tests;

public class ClientTests
{
    [Fact]
    public void Sign_matches_the_tuya_formula()
    {
        // Valores conferidos com hmac/hashlib do Python, seguindo a documentação da Tuya.
        Assert.Equal("6EA8715CFA52435AE1A6F14E05383FB88252B31195125F3EEC66246FC05E95FC",
            TuyaClient.Sign("cid", "sec", "tok", "1700000000000", "n1", "GET", "", "/v1.0/iot-01/associated-users/devices?size=100&last_row_key=abc"));
        Assert.Equal("2EBB7B10F87BAC8A4549886E7233888F157B82C12AA3042D3D3174AC8F74A471",
            TuyaClient.Sign("cid", "sec", "tok", "1700000000000", "n1", "POST", """{"commands":[{"code":"switch_led","value":true}]}""", "/v1.0/iot-03/devices/d1/commands"));
    }

    [Fact]
    public void Canonical_url_sorts_the_query()
    {
        Assert.Equal("/a?b=2&c=1&d=", TuyaClient.CanonicalUrl("/a?d=&c=1&b=2"));
        Assert.Equal("/a", TuyaClient.CanonicalUrl("/a"));
    }

    [Fact]
    public async Task Finds_the_data_center_and_lists_devices()
    {
        var tuya = new FakeTuya { Host = "openapi.tuyaeu.com" };
        tuya.Devices.Add(FakeTuya.Device("d1", "Luminária", "dj", true, ("switch_led", true), ("bright_value_v2", 500)));
        using var client = tuya.Client();

        var devices = await client.ListDevicesAsync(CancellationToken.None);

        Assert.Equal("eu", client.DataCenter?.Id);
        var d = Assert.Single(devices);
        Assert.Equal("Luminária", d.Name);
        Assert.True(d.Bool("switch_led"));
        Assert.Equal(500, d.Number("bright_value_v2"));
        var listCall = tuya.Calls.Last();
        Assert.Equal("tok", listCall.Headers["access_token"]);
        Assert.Equal("HMAC-SHA256", listCall.Headers["sign_method"]);
        Assert.Equal(64, listCall.Headers["sign"].Length);
    }

    [Fact]
    public async Task Error_codes_become_hints()
    {
        var tuya = new FakeTuya { FailWith = TuyaErrors.TrialExpired };
        using var client = tuya.Client(FakeTuya.Account with { DataCenter = "us" });

        var ex = await Assert.ThrowsAsync<TuyaApiException>(() => client.ListDevicesAsync(CancellationToken.None));

        Assert.Equal(TuyaErrors.TrialExpired, ex.Code);
        Assert.Contains("Extend Trial", ex.Hint);
        Assert.Equal("Renove o teste", TuyaErrors.Short(ex.Code));
    }

    [Fact]
    public async Task Commands_go_as_tuya_expects()
    {
        var tuya = new FakeTuya();
        tuya.Devices.Add(FakeTuya.Device("d1", "Luz", "dj", true, ("switch_led", false)));
        using var client = tuya.Client(FakeTuya.Account with { DataCenter = "us" });

        await client.SendCommandsAsync("d1", [TuyaCommand.Of("switch_led", true)], CancellationToken.None);

        var call = Assert.Single(tuya.Commands);
        Assert.Equal("/v1.0/iot-03/devices/d1/commands", call.PathAndQuery);
        Assert.Equal("""{"commands":[{"code":"switch_led","value":true}]}""", call.Body);
    }

    [Fact]
    public async Task Air_conditioner_on_sends_the_whole_scene_and_off_only_power()
    {
        var (hub, tuya) = TestHub.Create();
        await hub.SendAcAsync("hub1", "ac1", new AcState(true, 0, 22, 1));
        await hub.SendAcAsync("hub1", "ac1", new AcState(false, 0, 22, 1));

        var calls = tuya.Commands.ToList();
        Assert.Equal("/v2.0/infrareds/hub1/air-conditioners/ac1/scenes/command", calls[0].PathAndQuery);
        Assert.Equal("""{"power":1,"mode":0,"temp":22,"wind":1}""", calls[0].Body);
        Assert.Equal("/v2.0/infrareds/hub1/air-conditioners/ac1/command", calls[1].PathAndQuery);
        Assert.Equal("""{"code":"power","value":0}""", calls[1].Body);
        Assert.False(hub.Ac("ac1")!.Power);
    }

    [Fact]
    public void Specification_reads_ranges_and_scale()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {"functions":[{"code":"bright_value_v2","type":"Integer","values":"{\"min\":10,\"max\":1000,\"scale\":0,\"step\":1}"},
                          {"code":"work_mode","type":"Enum","values":"{\"range\":[\"white\",\"colour\"]}"}],
             "status":[{"code":"va_temperature","type":"Integer","values":"{\"unit\":\"℃\",\"min\":-200,\"max\":600,\"scale\":1,\"step\":1}"}]}
            """);
        var spec = TuyaSpecification.Parse(doc.RootElement);

        Assert.Equal(1000, spec.Find("bright_value_v2")!.Max);
        Assert.Equal(["white", "colour"], spec.Find("work_mode")!.Range);
        Assert.Equal(1, spec.Find("va_temperature")!.Scale);
    }

    [Fact]
    public void Account_store_keeps_the_secret_protected()
    {
        var path = Path.Combine(Path.GetTempPath(), "owd-sl-" + Guid.NewGuid().ToString("N"), "account.json");
        var store = new TuyaAccountStore(path, new FakeProtector());
        Assert.Null(store.Load());

        store.Save(new TuyaAccount(" cid ", "segredo", "us"));

        Assert.DoesNotContain("\"segredo\"", File.ReadAllText(path));
        Assert.Equal(new TuyaAccount("cid", "segredo", "us"), store.Load());
        store.Delete();
        Assert.Null(store.Load());
    }

    [Fact]
    public void Ac_status_accepts_numbers_as_text()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""{"power":"1","mode":"1","temp":"25","wind":"3"}""");
        Assert.Equal(new AcState(true, 1, 25, 3), AcState.Parse(doc.RootElement));
        Assert.Equal("Quente", AcState.Parse(doc.RootElement)!.ModeName);
    }

    [Fact]
    public async Task Hub_reads_devices_and_shows_the_command_before_the_cloud_confirms()
    {
        var (hub, tuya) = TestHub.Create();
        tuya.Devices.Add(FakeTuya.Device("p1", "PC de Casa", "cz", true, ("switch_1", false)));
        await hub.PollAsync(CancellationToken.None);
        Assert.Equal(TuyaHubState.Ready, hub.State);

        var changed = 0;
        hub.Changed += () => changed++;
        await hub.SendAsync("p1", [TuyaCommand.Of("switch_1", true)]);

        Assert.True(hub.Find("p1")!.Bool("switch_1"));
        Assert.True(changed > 0);
        Assert.Contains(tuya.Commands, c => c.Body.Contains("\"switch_1\""));
    }

    [Fact]
    public async Task Hub_without_key_says_so()
    {
        var (hub, _) = TestHub.Create(configured: false);
        await hub.PollAsync(CancellationToken.None);
        Assert.Equal(TuyaHubState.NotConfigured, hub.State);
    }

    [Fact]
    public async Task Hub_lists_air_conditioners_of_every_ir_hub()
    {
        var (hub, tuya) = TestHub.Create();
        tuya.Devices.Add(FakeTuya.Device("h1", "Infrared/RF Quarto Bella", "wnykq"));
        tuya.Remotes["h1"] = new JsonArray(
            new JsonObject { ["remote_id"] = "ac1", ["remote_name"] = "Ar da Bella", ["category_id"] = 5 },
            new JsonObject { ["remote_id"] = "tv1", ["remote_name"] = "Televisão Bella", ["category_id"] = 2 });
        await hub.PollAsync(CancellationToken.None);

        var remotes = await hub.ListRemotesAsync();

        Assert.Equal(2, remotes.Count);
        Assert.True(remotes.Single(r => r.RemoteId == "ac1").IsAirConditioner);
        Assert.Equal("h1", remotes[0].HubId);
    }

    [Fact]
    public async Task Hub_keeps_the_sent_value_until_the_cloud_catches_up()
    {
        var (hub, tuya) = TestHub.Create();
        TuyaHub.ConfirmDelay = TimeSpan.FromHours(1);
        try
        {
            var plug = FakeTuya.Device("p1", "PC de Casa", "cz", true, ("switch_1", false));
            tuya.Devices.Add(plug);
            await hub.PollAsync(CancellationToken.None);
            await hub.SendAsync("p1", [TuyaCommand.Of("switch_1", true)]);

            // A tomada ainda não avisou a nuvem: a leitura traz o valor antigo, mas o tile não volta atrás.
            plug["status"]![0]!["value"] = false;
            await hub.PollAsync(CancellationToken.None);
            Assert.True(hub.Find("p1")!.Bool("switch_1"));

            // A nuvem confirmou: segue a nuvem de novo (e um desligar pelo app aparece normalmente).
            plug["status"]![0]!["value"] = true;
            await hub.PollAsync(CancellationToken.None);
            plug["status"]![0]!["value"] = false;
            await hub.PollAsync(CancellationToken.None);
            Assert.False(hub.Find("p1")!.Bool("switch_1"));
        }
        finally
        {
            TuyaHub.ConfirmDelay = TimeSpan.FromSeconds(1.5);
        }
    }
}
