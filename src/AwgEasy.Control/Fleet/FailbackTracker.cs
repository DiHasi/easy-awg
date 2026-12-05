namespace AwgEasy.Control;

/// <summary>Tracks how long each preferred node has been eligible in consecutive evaluations.</summary>
internal sealed class FailbackTracker
{
    private static readonly TimeSpan Stabilization = TimeSpan.FromMinutes(5);

    private Dictionary<string, Observation> _eligible = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastEvaluation;

    private sealed record Observation(string Address, string Source, DateTimeOffset Since, DateTimeOffset FirstGoodAt);

    public void Reset()
    {
        _eligible.Clear();
        _lastEvaluation = null;
    }

    public FailoverDecision? Evaluate(
        NodeRecord active,
        DateTimeOffset? activeSince,
        IReadOnlyList<NodeRecord> nodes,
        IReadOnlyDictionary<string, NodeAssessment> health,
        FleetRecord fleet,
        bool probesConfigured,
        DateTimeOffset now,
        FailoverOptions options)
    {
        // A missed round can leave a gap in the evidence even when the most recent report is fresh.
        if (_lastEvaluation is { } last && (now < last || now - last > options.CheckInterval * 2))
        {
            Reset();
        }

        _lastEvaluation = now;
        var current = new Dictionary<string, Observation>(StringComparer.Ordinal);
        NodeRecord? best = null;
        NodeRecord? ready = null;

        foreach (var node in nodes.OrderBy(node => node.FailoverPriority)
            .ThenBy(node => node.EnrolledAt)
            .ThenBy(node => node.Id, StringComparer.Ordinal))
        {
            if (!IsCandidate(node, active, health, fleet, probesConfigured, options))
            {
                continue;
            }

            var state = health[node.Id];
            var observation = _eligible.GetValueOrDefault(node.Id);
            if (observation is null || observation.Address != node.PublicIp || observation.Source != state.Source)
            {
                observation = new Observation(node.PublicIp!, state.Source, now, state.LastGoodAt!.Value);
            }

            current.Add(node.Id, observation);
            best ??= node;
            if (IsReady(observation, node, state, now))
            {
                ready ??= node;
            }
        }

        _eligible = current;
        if (best is null)
        {
            return null;
        }

        if (ready is null)
        {
            var remaining = _eligible[best.Id].Since + Stabilization - now;
            var message = remaining > TimeSpan.Zero
                ? $"Waiting {FailoverPolicy.Describe(remaining)} for {best.Name} to complete five minutes of stable health."
                : $"Waiting for a fresh health confirmation from {best.Name} before returning traffic.";
            return new(FailoverAction.Stabilizing, message, active.Id, best.Id, IsFailback: true);
        }

        if (activeSince is { } since && now - since < options.Cooldown)
        {
            var remaining = options.Cooldown - (now - since);
            return new(FailoverAction.Hold,
                $"{ready.Name} is ready. Holding for {FailoverPolicy.Describe(remaining)} after the last switch.",
                active.Id, ready.Id, IsFailback: true);
        }

        return new(FailoverAction.Switch,
            $"Moved the DNS record from {active.Name} to higher-priority node {ready.Name} after five minutes of stable health.",
            active.Id, ready.Id, IsFailback: true);
    }

    public bool CanActivate(
        NodeRecord node,
        NodeRecord active,
        IReadOnlyDictionary<string, NodeAssessment> health,
        FleetRecord fleet,
        bool probesConfigured,
        DateTimeOffset now,
        FailoverOptions options)
        => _lastEvaluation is { } last && now - last <= options.CheckInterval * 2
            && IsCandidate(node, active, health, fleet, probesConfigured, options)
            && _eligible.TryGetValue(node.Id, out var observation)
            && IsReady(observation, node, health[node.Id], now);

    private static bool IsReady(Observation observation, NodeRecord node, NodeAssessment health, DateTimeOffset now)
        => observation.Address == node.PublicIp
            && observation.Source == health.Source
            && now - observation.Since >= Stabilization
            && health.LastGoodAt > observation.FirstGoodAt;

    private static bool IsCandidate(
        NodeRecord node,
        NodeRecord active,
        IReadOnlyDictionary<string, NodeAssessment> health,
        FleetRecord fleet,
        bool probesConfigured,
        FailoverOptions options)
        => node.FailoverPriority < active.FailoverPriority
            && node.AppliedRevision == fleet.Revision
            && FailoverPolicy.IsEligible(node, health, fleet.Obfuscation?.UsesSchema3Features == true, fleet.IdentityRevision)
            && health[node.Id].LastGoodAt is not null
            && (!probesConfigured || (options.ProbeCheckUrls.Count > 0 && health[node.Id].ProbeVerified));
}
