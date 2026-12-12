namespace AwgEasy.Control;

/// <summary>One evaluation of the fleet: what every node looked like and what was done about it.</summary>
public sealed record FailoverRound(
    DateTimeOffset At,
    string Mode,
    FailoverDecision Decision,
    IReadOnlyDictionary<string, NodeAssessment> Health);

/// <summary>
/// Phase 2: the judgement the operator used to supply. Every check interval it assesses each node,
/// asks <see cref="FailoverPolicy"/> whether the record should move, and - when automatic failover
/// is armed - moves it through the same DNS service the "Make active" button uses.
///
/// In manual mode it still watches: a node that gets blocked, or an active node that a standby
/// could replace, is worth a notification even when nobody has handed the panel the wheel.
/// </summary>
public sealed class FailoverMonitor(
    IServiceScopeFactory scopes,
    FleetRepository fleetRepository,
    NodeRepository nodes,
    ProbeRepository probes,
    AvailabilityRepository availability,
    FleetService fleet,
    PanelContext panel,
    TimeProvider clock,
    ControlOptions options,
    Notifier notifier,
    EventLog events,
    ILogger<FailoverMonitor> logger) : BackgroundService
{
    /// <summary>What the event log and the DNS provider see as the one who switched.</summary>
    public const string Actor = "automatic failover";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly FailbackTracker _failback = new();
    private (string? NodeId, DateTimeOffset? SetAt, long PanelTerm, long IdentityRevision)? _failbackContext;

    // What each node looked like last round, so only changes are reported. Null until the first
    // round, which records the fleet as it finds it: a panel restart is not news.
    private Dictionary<string, string>? _states;
    private readonly HashSet<string> _offlineProbes = new(StringComparer.Ordinal);

    // The last fleet-level alert, so a stuck or refused switch is announced once rather than every
    // round for as long as it lasts.
    private string? _lastAlert;

    public FailoverRound? LastRound { get; private set; }

    public IReadOnlyDictionary<string, NodeAssessment> Assess(IReadOnlyList<NodeRecord> fleetNodes, DateTimeOffset now)
        => NodeHealthEvaluator.AssessAll(fleetNodes, probes.Observations(), now, options.Failover);

    public async Task UpdateSettingsAsync(string? mode, bool? autoFailback, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var before = fleetRepository.FindFailoverSettings();
            fleetRepository.SetFailoverSettings(mode, autoFailback, clock.GetUtcNow());
            if (before != (mode ?? before.Mode, autoFailback ?? before.AutoFailback))
            {
                _failback.Reset();
                if (LastRound?.Decision.IsFailback == true)
                {
                    LastRound = null;
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Failover.CheckInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await EvaluateOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // A round that throws is a round skipped, never a monitor stopped: the next node
                // failure is exactly when this has to still be running.
                logger.LogError(exception, "Failover evaluation failed. Retrying at the next interval.");
            }
        }
    }

    public async Task<FailoverRound> EvaluateOnceAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // A standby must never move the record. It has no probes reporting to it and no
            // status reports arriving, so its evidence is whatever the last stream carried - and
            // acting on that would mean two panels pointing one record at two nodes. It is the
            // same reason address allocation belongs to one panel: a decision the fleet follows
            // has exactly one place it is made.
            var panelState = panel.State;
            if (!panelState.IsActive)
            {
                _offlineProbes.Clear();
                _failback.Reset();
                var standby = new FailoverDecision(
                    FailoverAction.None,
                    "This panel is a standby, so it does not decide where clients go.");

                LastRound = new FailoverRound(clock.GetUtcNow(), fleetRepository.FindFailoverMode(), standby, new Dictionary<string, NodeAssessment>(StringComparer.Ordinal));
                return LastRound;
            }

            var now = clock.GetUtcNow();
            var fleetNodes = nodes.List();
            var health = Assess(fleetNodes, now);
            var current = fleet.Current;

            // What this round saw right after a rotation was the rotation: every probe is still
            // carrying the previous config, so the fleet reads as blocked whatever state it is
            // really in. Nothing is written in its place - a bucket with no samples in it already
            // says "no evidence", which is the panel's honest position for that minute.
            var settling = RotationSettling.IsSettling(current.IdentityRotatedAt, now, options.Failover);

            if (options.Availability.Records && !settling)
            {
                // This round is the sample: the state of every node, as judged here, credited to
                // the hour it was judged in. Written from the monitor rather than from the
                // evaluator so the policy stays a pure function of its evidence.
                availability.Accrue(health.Values, now);
            }

            await ReportTransitionsAsync(fleetNodes, health, settling, now, cancellationToken);

            var (activeNodeId, activeSince) = fleetRepository.FindActiveNode();
            var (mode, autoFailback) = fleetRepository.FindFailoverSettings();

            var decision = FailoverPolicy.Decide(
                activeNodeId,
                activeSince,
                fleetNodes,
                health,
                current.Revision,
                current.IdentityRevision,
                current.Obfuscation?.UsesSchema3Features == true,
                now,
                options.Failover);

            var active = fleetNodes.FirstOrDefault(node => node.Id == activeNodeId);
            var context = (activeNodeId, activeSince, panelState.PromotedTerm, current.IdentityRevision);
            if (_failbackContext != context)
            {
                _failback.Reset();
                _failbackContext = context;
            }

            using var scope = scopes.CreateScope();
            if (autoFailback && mode == FailoverModes.Automatic && !settling
                && active is not null && health[active.Id].State == NodeHealthStates.Healthy
                && scope.ServiceProvider.GetRequiredService<IDnsRecordUpdater>().IsConfigured)
            {
                decision = _failback.Evaluate(active, activeSince, fleetNodes, health, current,
                    probes.HasActiveProbes(), now, options.Failover) ?? decision;
            }
            else
            {
                _failback.Reset();
            }

            decision = await ActAsync(decision, mode, fleetNodes, scope.ServiceProvider, CanActivate, cancellationToken);

            LastRound = new FailoverRound(now, mode, decision, health);
            await ReportProbeTransitionsAsync(clock.GetUtcNow(), cancellationToken);
            return LastRound;

            bool CanActivate(NodeRecord target)
            {
                var latestPanel = panel.State;
                var latestSettings = fleetRepository.FindFailoverSettings();
                if (!latestPanel.IsActive || latestPanel.PromotedTerm != panelState.PromotedTerm
                    || fleetRepository.FindActiveNode() != (activeNodeId, activeSince)
                    || latestSettings.Mode != FailoverModes.Automatic)
                {
                    return false;
                }

                if (!decision.IsFailback)
                {
                    return true;
                }

                var latestActive = activeNodeId is null ? null : nodes.Find(activeNodeId);
                var latestFleet = fleet.Current;
                var checkedAt = clock.GetUtcNow();
                if (!latestSettings.AutoFailback || latestActive is null
                    || latestFleet.IdentityRevision != current.IdentityRevision
                    || RotationSettling.IsSettling(latestFleet.IdentityRotatedAt, checkedAt, options.Failover))
                {
                    return false;
                }

                var latestHealth = Assess([latestActive, target], checkedAt);
                return latestHealth[latestActive.Id].State == NodeHealthStates.Healthy
                    && _failback.CanActivate(target, latestActive, latestHealth, latestFleet,
                        probes.HasActiveProbes(), checkedAt, options.Failover);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<FailoverDecision> ActAsync(
        FailoverDecision decision,
        string mode,
        IReadOnlyList<NodeRecord> fleetNodes,
        IServiceProvider services,
        Func<NodeRecord, bool> canActivate,
        CancellationToken cancellationToken)
    {
        switch (decision.Action)
        {
            case FailoverAction.Switch when mode != FailoverModes.Automatic:
            {
                var target = Name(fleetNodes, decision.TargetNodeId);
                var advice = decision with
                {
                    Action = FailoverAction.Recommend,
                    Message = $"{decision.Message} Automatic failover is off: make {target} active to move clients."
                };
                await AlertOnceAsync("failover.recommended", "Switch recommended", advice, cancellationToken);
                return advice;
            }

            case FailoverAction.Switch:
            {
                var failover = services.GetRequiredService<DnsFailoverService>();
                var (activated, error) = await failover.ActivateAutomaticallyAsync(
                    decision.TargetNodeId!, Actor, canActivate, cancellationToken);

                if (error is not null)
                {
                    // The record did not move, so the active node did not either; the next round
                    // tries again. Announced once, not every round the provider keeps refusing.
                    var refused = decision with
                    {
                        Action = FailoverAction.Failed,
                        Message = $"Tried to move clients to {Name(fleetNodes, decision.TargetNodeId)} and the switch failed: {error.Message}"
                    };
                    logger.LogError("Automatic failover could not switch: {Code} - {Message}", error.Code, error.Message);
                    events.Record("failover.failed", refused.Message, actor: Actor, nodeId: decision.TargetNodeId);
                    await AlertOnceAsync("failover.failed", "Failover could not switch", refused, cancellationToken);
                    return refused;
                }

                if (!activated)
                {
                    return decision with { Action = FailoverAction.None, Message = "Switch conditions changed. The panel will check again." };
                }

                var kind = decision.IsFailback ? "failover.returned" : "failover.switched";
                var title = decision.IsFailback ? "Failback: returned to a higher-priority node" : "Failover: clients moved";
                logger.LogWarning("Automatic DNS switch: {Message}", decision.Message);
                events.Record(kind, decision.Message, actor: Actor, nodeId: decision.TargetNodeId);
                _lastAlert = null;
                await SendAsync(new Notification(kind, title, decision.Message, decision.TargetNodeId, clock.GetUtcNow()), cancellationToken);
                return decision;
            }

            case FailoverAction.Stuck:
                await AlertOnceAsync("failover.stuck", "Active node failing, nowhere to go", decision, cancellationToken);
                return decision;

            case FailoverAction.None:
                // Whatever was wrong is over, so the next time it goes wrong is news again.
                _lastAlert = null;
                return decision;

            default:
                return decision;
        }
    }

    private async Task AlertOnceAsync(string kind, string title, FailoverDecision decision, CancellationToken cancellationToken)
    {
        var key = $"{kind}:{decision.ActiveNodeId}:{decision.TargetNodeId}";
        if (key == _lastAlert)
        {
            return;
        }

        _lastAlert = key;
        if (kind != "failover.failed")
        {
            events.Record(kind, decision.Message, actor: Actor, nodeId: decision.ActiveNodeId);
        }

        await SendAsync(new Notification(kind, title, decision.Message, decision.ActiveNodeId, DateTimeOffset.UtcNow), cancellationToken);
    }

    // An empty set on startup deliberately announces probes already silent at the first check.
    private async Task ReportProbeTransitionsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var active = probes.List().Where(probe => !probe.Revoked).ToDictionary(probe => probe.Id);
        _offlineProbes.RemoveWhere(id => !active.ContainsKey(id));
        foreach (var probe in active.Values)
        {
            var state = ProbeHealthEvaluator.Assess(probe, now, options.Failover.ProbeStaleAfter);
            var offline = state == ProbeHealthEvaluator.Offline;
            if (offline == _offlineProbes.Contains(probe.Id))
            {
                continue;
            }

            var kind = offline ? "probe.offline" : "probe.recovered";
            var title = offline ? "Probe offline" : "Probe recovered";
            var since = probe.LastSeenAt ?? probe.EnrolledAt;
            var last = probe.LastSeenAt is null ? "No report since enrollment" : "Last report";
            var message = offline
                ? $"Probe '{probe.Name}' has been silent for {(long)(now - since).TotalSeconds} seconds. {last}: {since:u}."
                : $"Probe '{probe.Name}' is reporting again.";
            events.Record(kind, message);
            if (offline) _offlineProbes.Add(probe.Id);
            else _offlineProbes.Remove(probe.Id);
            await SendAsync(new Notification(kind, title, message, null, now), cancellationToken);
        }
    }

    /// <summary>
    /// Records and announces nodes that start or stop failing. Every node, not only the active
    /// one: a standby that got blocked is the node failover would have sent everyone to next.
    /// </summary>
    private async Task ReportTransitionsAsync(
        IReadOnlyList<NodeRecord> fleetNodes,
        IReadOnlyDictionary<string, NodeAssessment> health,
        bool settling,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (_states is null)
        {
            _states = health.ToDictionary(entry => entry.Key, entry => entry.Value.State, StringComparer.Ordinal);
            return;
        }

        // Inside the settling window an alert would page an operator about the rotation they are
        // standing over, for nodes that are fine. The failing state is not remembered either, so
        // if it is still there once the probes have caught up it is announced then, as news.
        foreach (var node in fleetNodes)
        {
            var assessment = health[node.Id];
            var previous = _states.GetValueOrDefault(node.Id);

            // Keep the incident open until a check actually resolves it.
            if (assessment.State == NodeHealthStates.Unknown && previous is not null && NodeHealthStates.IsFailing(previous))
            {
                continue;
            }

            if (settling && assessment.IsFailing && previous != assessment.State)
            {
                continue;
            }

            _states[node.Id] = assessment.State;

            if (previous == assessment.State)
            {
                continue;
            }

            if (assessment.IsFailing)
            {
                var message = $"Node '{node.Name}' is {assessment.State}: {assessment.Reason}";
                events.Record($"node.{assessment.State}", message, nodeId: node.Id);
                await SendAsync(new Notification($"node.{assessment.State}", $"{node.Name} is {assessment.State}", message, node.Id, now), cancellationToken);
            }
            else if (previous is not null && NodeHealthStates.IsFailing(previous) && assessment.State == NodeHealthStates.Healthy)
            {
                var message = $"Node '{node.Name}' recovered: {assessment.Reason}";
                events.Record("node.recovered", message, nodeId: node.Id);
                await SendAsync(new Notification("node.recovered", $"{node.Name} recovered", message, node.Id, now), cancellationToken);
            }
        }

        foreach (var gone in _states.Keys.Where(id => !health.ContainsKey(id)).ToArray())
        {
            _states.Remove(gone);
        }
    }

    private Task SendAsync(Notification notification, CancellationToken cancellationToken)
        => notifier.IsConfigured ? notifier.SendAsync(notification, cancellationToken) : Task.CompletedTask;

    private static string Name(IReadOnlyList<NodeRecord> fleetNodes, string? nodeId)
        => fleetNodes.FirstOrDefault(node => node.Id == nodeId)?.Name ?? nodeId ?? "another node";
}
