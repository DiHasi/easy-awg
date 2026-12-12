using System.Net.Http.Json;
using AwgEasy.Contracts;
using AwgEasy.Control;

namespace AwgEasy.Tests;

public sealed class ProbeHealthTests : FleetScenario, IAsyncLifetime
{
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public ProbeHealthTests() : base(new ControlPlaneFixture { Clock = new ManualClock() }) { }

    public Task InitializeAsync() => Fixture.InitializeAsync();
    public Task DisposeAsync() => ((IAsyncLifetime)Fixture).DisposeAsync();

    [Fact]
    public async Task Manual_mode_announces_silence_and_recovery_once_even_without_targets()
    {
        var clock = (ManualClock)Fixture.Clock;
        using var admin = await AdminAsync();
        await SetModeAsync(admin, FailoverModes.Manual);
        var (client, probe) = await ProbeAsync(admin, "quiet-probe");
        async Task<ProbeResponse> ReadAsync() =>
            Assert.Single((await admin.GetFromJsonAsync<ProbeResponse[]>("/api/probes"))!);

        var pending = await ReadAsync();
        Assert.Equal("pending", pending.Health);
        clock.Now = pending.EnrolledAt.AddMinutes(6);
        await EvaluateAsync(admin);
        await EvaluateAsync(admin);
        Assert.Equal("offline", (await ReadAsync()).Health);
        var first = Assert.Single(Fixture.Notifications.Sent, n => n.Kind == "probe.offline");
        Assert.Contains("quiet-probe", first.Message);
        Assert.Contains("No report", first.Message);

        (await ReportProbeAsync(client, probe)).EnsureSuccessStatusCode();
        await EvaluateAsync(admin);
        await EvaluateAsync(admin);
        var online = await ReadAsync();
        Assert.Equal("online", online.Health);
        Assert.Empty(online.Results);
        Assert.Single(Fixture.Notifications.Sent, n => n.Kind == "probe.recovered");

        clock.Now = online.LastSeenAt!.Value.AddMinutes(5);
        Assert.Equal("online", (await ReadAsync()).Health);
        clock.Now = clock.Now.AddSeconds(1);
        await EvaluateAsync(admin);
        Assert.Equal(2, Fixture.Notifications.Sent.Count(n => n.Kind == "probe.offline"));
        (await admin.PostAsync($"/api/probes/{probe.NodeId}/revoke", null)).EnsureSuccessStatusCode();
        await EvaluateAsync(admin);
        Assert.Equal("revoked", (await ReadAsync()).Health);
        Assert.Single(Fixture.Notifications.Sent, n => n.Kind == "probe.recovered");
    }

    [Fact]
    public async Task Losing_the_probe_does_not_close_a_blocked_node_incident()
    {
        var clock = (ManualClock)Fixture.Clock;
        using var admin = await AdminAsync();
        var node = await NodeAsync(admin, "nl-test", "203.0.113.43");
        var (client, probe) = await ProbeAsync(admin, "home");
        await EvaluateAsync(admin);
        clock.Now = DateTimeOffset.UtcNow.AddMinutes(-1);
        (await ReportProbeAsync(client, probe, Result(node, ProbeOutcomes.Unreachable))).EnsureSuccessStatusCode();
        await EvaluateAsync(admin);
        Assert.Single(Fixture.Notifications.Sent, n => n.Kind == "node.blocked");

        clock.Now = clock.Now.AddMinutes(6).AddSeconds(1);
        await EvaluateAsync(admin);
        Assert.Single(Fixture.Notifications.Sent, n => n.Kind == "probe.offline");
        Assert.DoesNotContain(Fixture.Notifications.Sent, n => n.Kind == "node.recovered");

        (await ReportProbeAsync(client, probe, Result(node, ProbeOutcomes.Error))).EnsureSuccessStatusCode();
        await EvaluateAsync(admin);
        Assert.DoesNotContain(Fixture.Notifications.Sent, n => n.Kind == "node.recovered");
        (await ReportProbeAsync(client, probe, Result(node, ProbeOutcomes.Reachable))).EnsureSuccessStatusCode();
        await EvaluateAsync(admin);
        await EvaluateAsync(admin);
        Assert.Single(Fixture.Notifications.Sent, n => n.Kind == "node.recovered");
    }

    [Fact]
    public async Task Failed_checks_still_prove_the_probe_is_reporting()
    {
        using var admin = await AdminAsync();
        var node = await NodeAsync(admin, "target", "203.0.113.42");
        var (client, probe) = await ProbeAsync(admin, "reporting");
        (await ReportProbeAsync(client, probe, Result(node, ProbeOutcomes.Error))).EnsureSuccessStatusCode();
        await EvaluateAsync(admin);
        Assert.Equal("online", Assert.Single((await admin.GetFromJsonAsync<ProbeResponse[]>("/api/probes"))!).Health);
        Assert.DoesNotContain(Fixture.Notifications.Sent, n => n.Kind == "probe.offline");
    }
}
