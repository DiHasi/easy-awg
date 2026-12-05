using System.Net.Http.Json;
using System.Text.Json;
using AwgEasy.Contracts;
using AwgEasy.Control;
using Microsoft.Extensions.DependencyInjection;

namespace AwgEasy.Tests;

public sealed class AutomaticFailbackTests : FleetScenario, IAsyncLifetime
{
    private readonly ManualClock _clock;

    public AutomaticFailbackTests() : this(new ManualClock())
    {
    }

    private AutomaticFailbackTests(ManualClock clock)
        : base(new ControlPlaneFixture { Clock = clock, FailoverCooldown = TimeSpan.FromMinutes(8) })
    {
        _clock = clock;
    }

    public Task InitializeAsync() => Fixture.InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)Fixture).DisposeAsync();

    [Fact]
    public async Task Returns_to_the_best_ready_node_after_manual_cooldown_and_retries_a_dns_refusal()
    {
        using var admin = await AdminAsync();
        var active = await NodeAsync(admin, "active", "203.0.113.11");
        var preferred = await NodeAsync(admin, "preferred", "203.0.113.12");
        var second = await NodeAsync(admin, "second", "203.0.113.13");
        var tied = await NodeAsync(admin, "tied with active", "203.0.113.14");
        var outOfSync = await NodeAsync(admin, "out of sync", "203.0.113.15");
        await PriorityAsync(admin, preferred, 10);
        await PriorityAsync(admin, second, 20);
        await PriorityAsync(admin, outOfSync, 0);
        await ActivateAsync(admin, active);
        await SetModeAsync(admin, FailoverModes.Automatic);

        var revision = Revision();
        Report(revision, active, preferred, second, tied);
        var disabled = await EvaluateAsync(admin);
        Assert.False(disabled.AutoFailback);
        Assert.Equal("none", disabled.Action);
        Assert.Equal(active.PublicIp, Fixture.Dns.Last!.Address);

        await SetFailbackAsync(admin, true);
        Assert.Equal("stabilizing", (await EvaluateAsync(admin)).Action);

        _clock.AdvanceMinutes(4);
        Report(revision, active, preferred, second, tied);
        Assert.Equal("stabilizing", (await EvaluateAsync(admin)).Action);

        _clock.AdvanceMinutes(1);
        var holding = await EvaluateAsync(admin);
        Assert.Equal("hold", holding.Action);
        Assert.Equal(preferred.Id, holding.TargetNodeId);
        Assert.Equal(active.PublicIp, Fixture.Dns.Last!.Address);

        _clock.AdvanceMinutes(3);
        Report(revision, active, preferred, second, tied);
        Report(revision - 1, outOfSync);
        Fixture.Dns.Outcome = DnsUpdateOutcome.Failed;
        var refused = await EvaluateAsync(admin);
        Assert.Equal("failed", refused.Action);
        Assert.Equal(preferred.Id, refused.TargetNodeId);
        Assert.True((await NodeStateAsync(admin, active.Id)).IsActive);
        Assert.Equal(active.PublicIp, Fixture.Dns.Last!.Address);

        Fixture.Dns.Outcome = DnsUpdateOutcome.Applied;
        Assert.Equal("switch", (await EvaluateAsync(admin)).Action);
        Assert.Equal(preferred.PublicIp, Fixture.Dns.Last!.Address);
        Assert.True((await NodeStateAsync(admin, preferred.Id)).IsActive);
        Assert.Equal(revision, Revision());
        Assert.Contains(Fixture.Notifications.Sent, notice => notice.Kind == "failover.returned" && notice.NodeId == preferred.Id);
        var events = (await admin.GetFromJsonAsync<EventResponse[]>("/api/events"))!;
        Assert.Contains(events, entry => entry.Kind == "failover.returned" && entry.NodeId == preferred.Id);
    }

    [Fact]
    public async Task Invalid_probe_evidence_and_an_address_change_restart_stabilization()
    {
        using var admin = await AdminAsync();
        var active = await NodeAsync(admin, "active", "203.0.113.21");
        var preferred = await NodeAsync(admin, "preferred", "203.0.113.22");
        var (_, probe) = await ProbeAsync(admin, "probe");
        await PriorityAsync(admin, preferred, 1);
        await ActivateAsync(admin, active);
        await SetModeAsync(admin, FailoverModes.Automatic);
        await SetFailbackAsync(admin, true);
        var revision = Revision();

        Report(revision, active, preferred);
        Assert.Equal("none", (await EvaluateAsync(admin)).Action);
        Observe(probe, preferred, ProbeOutcomes.Reachable);
        Assert.Equal("stabilizing", (await EvaluateAsync(admin)).Action);

        _clock.AdvanceMinutes(4);
        Report(revision, active, preferred);
        Observe(probe, preferred, ProbeOutcomes.Unreachable);
        Assert.Equal("none", (await EvaluateAsync(admin)).Action);

        _clock.AdvanceMinutes(1);
        Observe(probe, preferred, ProbeOutcomes.Reachable);
        Assert.Equal("stabilizing", (await EvaluateAsync(admin)).Action);

        _clock.AdvanceMinutes(4);
        var moved = preferred with { PublicIp = "203.0.113.23" };
        Report(revision, active, moved);
        Assert.Equal("none", (await EvaluateAsync(admin)).Action);
        Observe(probe, moved, ProbeOutcomes.Reachable);
        Assert.Equal("stabilizing", (await EvaluateAsync(admin)).Action);

        _clock.AdvanceMinutes(5);
        Report(revision, active, moved);
        Assert.Equal("stabilizing", (await EvaluateAsync(admin)).Action);
        Observe(probe, moved, ProbeOutcomes.Reachable);
        Assert.Equal("switch", (await EvaluateAsync(admin)).Action);
        Assert.Equal(moved.PublicIp, Fixture.Dns.Last!.Address);
    }

    [Fact]
    public async Task Rotation_blocks_return_during_settling_and_requires_a_new_stability_window()
    {
        using var admin = await AdminAsync();
        var active = await NodeAsync(admin, "active", "203.0.113.41");
        var preferred = await NodeAsync(admin, "preferred", "203.0.113.42");
        await PriorityAsync(admin, preferred, 1);
        await ActivateAsync(admin, active);
        await SetModeAsync(admin, FailoverModes.Automatic);
        await SetFailbackAsync(admin, true);

        Report(Revision(), active, preferred);
        Assert.Equal("stabilizing", (await EvaluateAsync(admin)).Action);

        (await admin.PostAsJsonAsync("/api/fleet/rotate", new RotateFleetRequest())).EnsureSuccessStatusCode();
        var revision = Revision();
        Report(revision, active, preferred);
        Assert.Equal("none", (await EvaluateAsync(admin)).Action);

        _clock.AdvanceMinutes(2);
        Report(revision, active);
        Report(revision - 1, preferred);
        Assert.Equal("none", (await EvaluateAsync(admin)).Action);

        _clock.AdvanceMinutes(5);
        Report(revision, active, preferred);
        Assert.Equal("stabilizing", (await EvaluateAsync(admin)).Action);
        _clock.AdvanceMinutes(1);
        Report(revision, active, preferred);
        Assert.Equal("stabilizing", (await EvaluateAsync(admin)).Action);
        Assert.Equal(active.PublicIp, Fixture.Dns.Last!.Address);

        _clock.AdvanceMinutes(4);
        Report(revision, active, preferred);
        Assert.Equal("switch", (await EvaluateAsync(admin)).Action);
        Assert.Equal(preferred.PublicIp, Fixture.Dns.Last!.Address);
    }

    [Fact]
    public async Task Retains_the_setting_across_legacy_updates_and_replicates_it_to_a_standby()
    {
        using var admin = await AdminAsync();
        var active = await NodeAsync(admin, "active", "203.0.113.31");
        var peer = await NodeAsync(admin, "same priority", "203.0.113.32");
        await ActivateAsync(admin, active);
        await SetFailbackAsync(admin, true);
        await SetModeAsync(admin, FailoverModes.Automatic);
        Report(Revision(), active, peer);
        var round = await EvaluateAsync(admin);
        Assert.True(round.AutoFailback);
        Assert.Equal("none", round.Action);

        var source = Fixture.Services.GetRequiredService<PanelSnapshotRepository>();
        await using var standby = new ControlPlaneFixture(TestPanelOptions.Standby(peerUrl: null));
        using var standbyAdmin = await standby.CreateAdminClientAsync();
        var replica = standby.Services.GetRequiredService<PanelSnapshotRepository>();
        var snapshot = source.BuildSnapshot("standby");
        replica.ApplySnapshot(snapshot);
        Assert.True(replica.BuildSnapshot("standby").Fleet.AutoFailback);
        var standbyRound = await standby.Services.GetRequiredService<FailoverMonitor>().EvaluateOnceAsync(default);
        Assert.Equal(FailoverAction.None, standbyRound.Decision.Action);
        Assert.Contains("standby", standbyRound.Decision.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(standby.Dns.Applied);

        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var legacy = JsonSerializer.SerializeToNode(snapshot, jsonOptions)!;
        Assert.True(legacy["fleet"]!.AsObject().Remove("autoFailback"));
        replica.ApplySnapshot(legacy.Deserialize<PanelSnapshot>(jsonOptions)!);
        Assert.False(replica.BuildSnapshot("standby").Fleet.AutoFailback);

        await SetModeAsync(admin, FailoverModes.Manual);
        await PriorityAsync(admin, peer, 0);
        Assert.True((await EvaluateAsync(admin)).AutoFailback);
        Assert.Equal(active.PublicIp, Fixture.Dns.Last!.Address);
    }

    private long Revision() => Fixture.Services.GetRequiredService<FleetService>().Current.Revision;

    private void Report(long revision, params EnrolledNode[] nodes)
    {
        var repository = Fixture.Services.GetRequiredService<NodeRepository>();
        foreach (var node in nodes)
        {
            repository.RecordStatus(node.Id,
                new NodeStatusReport(revision, true, "test", "test", _clock.GetUtcNow(), [], null, null,
                    BundleSchemaVersion: DesiredStateBundle.CurrentSchemaVersion, PublicIp: node.PublicIp),
                NodeHealthStates.Healthy);
        }
    }

    private void Observe(TestAgent probe, EnrolledNode node, string outcome)
    {
        var now = _clock.GetUtcNow();
        Fixture.Services.GetRequiredService<ProbeRepository>().RecordRound(probe.NodeId!, "test",
            [Result(node, outcome) with { CheckedAt = now }], now);
    }

    private static async Task PriorityAsync(HttpClient admin, EnrolledNode node, int priority)
        => (await admin.PutAsJsonAsync($"/api/nodes/{node.Id}/failover", new UpdateNodeFailoverRequest(priority, true)))
            .EnsureSuccessStatusCode();

    private static async Task ActivateAsync(HttpClient admin, EnrolledNode node)
        => (await admin.PostAsync($"/api/nodes/{node.Id}/activate", null)).EnsureSuccessStatusCode();

    private static async Task SetFailbackAsync(HttpClient admin, bool enabled)
        => (await admin.PutAsJsonAsync("/api/failover", new { autoFailback = enabled })).EnsureSuccessStatusCode();

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _now;

        public void AdvanceMinutes(int minutes) => _now = _now.AddMinutes(minutes);
    }
}
