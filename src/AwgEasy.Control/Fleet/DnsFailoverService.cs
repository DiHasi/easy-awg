using System.Net;
using AwgEasy.Contracts;

namespace AwgEasy.Control;

public sealed class DnsActivationGate : IDisposable
{
    internal SemaphoreSlim Semaphore { get; } = new(1, 1);

    public void Dispose() => Semaphore.Dispose();
}

/// <summary>
/// Manual failover: moves the one DNS record every client config points at from one node to
/// another.
///
/// This is the whole reason the fleet shares an identity. A client config pins the server public
/// key and names a host, never an address, so repointing that host at a different node changes
/// nothing the client can see - same key, same subnet, same obfuscation profile, new server. No
/// config is reissued and no node re-applies anything, which is why switching deliberately does
/// not touch the fleet revision.
///
/// Manual and automatic switches share the same DNS update and active-node bookkeeping.
/// </summary>
public sealed class DnsFailoverService(
    FleetService fleet,
    FleetRepository fleetRepository,
    NodeRepository nodes,
    IDnsRecordUpdater updater,
    IHostAddressResolver resolver,
    ControlOptions options,
    DnsActivationGate activationGate,
    TimeProvider clock,
    EventLog events,
    ILogger<DnsFailoverService> logger)
{
    /// <summary>
    /// Defaults to the host clients already carry. Overridable because a deployment may want to
    /// move a dedicated record - say a CNAME target - rather than the name in the configs.
    /// </summary>
    public string RecordName => options.Dns.RecordName ?? fleet.Current.EndpointHost;

    public async Task<(DnsStatusResponse? Status, ApiError? Error)> ActivateAsync(
        string nodeId,
        string? actor,
        CancellationToken cancellationToken)
    {
        var (activated, error) = await ActivateSerializedAsync(nodeId, actor, null, cancellationToken);
        return (activated ? await DescribeAsync(cancellationToken) : null, error);
    }

    internal Task<(bool Activated, ApiError? Error)> ActivateAutomaticallyAsync(
        string nodeId,
        string actor,
        Func<NodeRecord, bool> canActivate,
        CancellationToken cancellationToken)
        => ActivateSerializedAsync(nodeId, actor, canActivate, cancellationToken);

    private async Task<(bool Activated, ApiError? Error)> ActivateSerializedAsync(
        string nodeId,
        string? actor,
        Func<NodeRecord, bool>? canActivateAutomatically,
        CancellationToken cancellationToken)
    {
        await activationGate.Semaphore.WaitAsync(cancellationToken);
        try
        {
            return await ActivateCoreAsync(nodeId, actor, canActivateAutomatically, cancellationToken);
        }
        finally
        {
            activationGate.Semaphore.Release();
        }

    }

    private async Task<(bool Activated, ApiError? Error)> ActivateCoreAsync(
        string nodeId,
        string? actor,
        Func<NodeRecord, bool>? canActivateAutomatically,
        CancellationToken cancellationToken)
    {
        var node = nodes.Find(nodeId);
        if (canActivateAutomatically is not null && (node is null || !canActivateAutomatically(node)))
        {
            return (false, null);
        }

        if (node is null)
        {
            return (false, new ApiError("node_not_found", "Node was not found."));
        }

        if (node.Revoked)
        {
            // Pointing clients at a node the panel refuses to configure is a trap: it serves its
            // cached bundle now and drifts further from the fleet with every change made here.
            return (false, new ApiError(
                "node_revoked",
                "This node is revoked, so it no longer receives configuration. Restore it before sending clients to it."));
        }

        // Refused on the manual path too, unlike the rest of what FailoverPolicy weighs. Those are
        // judgements an operator may know better than the panel; this one is arithmetic about which
        // key pair the node is holding. Below the identity revision it has not applied the rotation
        // yet, so it still answers with the old key pair and the old preshared keys, and not one
        // config issued since can complete a handshake with it. Pointing the record there would
        // disconnect the entire fleet, and it resolves itself within one poll interval.
        var current = fleet.Current;
        if (node.AppliedRevision < current.IdentityRevision)
        {
            return (false, new ApiError(
                "node_previous_identity",
                $"This node is still on the previous fleet identity: it has applied revision {node.AppliedRevision} "
                + $"and the identity changed at {current.IdentityRevision}. Every current client config would fail on it. "
                + "It picks the new identity up on its next poll - wait for it to go in sync, then switch."));
        }

        if (string.IsNullOrWhiteSpace(node.PublicIp))
        {
            return (false, new ApiError(
                "node_public_ip_unknown",
                "This node has not reported a public address yet. Its agent reports one with the next status update; "
                + "set AWG_PUBLIC_IP on the node if it cannot discover its own address."));
        }

        if (canActivateAutomatically is not null && !updater.IsConfigured)
        {
            return (false, new ApiError("failover_requires_dns_provider", "Automatic switching requires a configured DNS provider."));
        }

        var target = new DnsRecordTarget(RecordName, node.PublicIp, options.Dns.Ttl);
        var result = await updater.PointAsync(target, cancellationToken);

        if (result.Outcome == DnsUpdateOutcome.Failed
            || (canActivateAutomatically is not null && result.Outcome != DnsUpdateOutcome.Applied))
        {
            // The stored active node means "this is where the record points", so it must not move
            // when the record did not. Leaving it alone keeps the panel's claim true.
            logger.LogWarning("Refusing to mark {NodeName} active: the DNS record was not changed.", node.Name);
            return (false, result.Error ?? new ApiError("dns_update_failed", "The DNS record could not be updated."));
        }

        fleetRepository.SetActiveNode(node.Id, clock.GetUtcNow());

        var applied = result.Outcome == DnsUpdateOutcome.Applied;
        events.Record(
            "node.activated",
            applied
                ? $"Node '{node.Name}' is now active: {RecordName} points at {node.PublicIp} via {updater.ProviderName}."
                : $"Node '{node.Name}' marked active. {result.Detail}",
            actor: actor,
            nodeId: node.Id);

        logger.LogInformation(
            "Active node is now {NodeName} ({Address}); DNS {Outcome}.",
            node.Name,
            node.PublicIp,
            applied ? "updated" : "left to the operator");

        return (true, null);
    }

    /// <summary>Clears the record's target when the node it pointed at leaves the fleet.</summary>
    public async Task ForgetIfActiveAsync(string nodeId)
    {
        await activationGate.Semaphore.WaitAsync();
        try
        {
            if (fleetRepository.FindActiveNode().NodeId == nodeId)
            {
                fleetRepository.SetActiveNode(null, clock.GetUtcNow());
            }
        }
        finally
        {
            activationGate.Semaphore.Release();
        }
    }

    public string? ActiveNodeId => fleetRepository.FindActiveNode().NodeId;

    public async Task<DnsStatusResponse> DescribeAsync(CancellationToken cancellationToken)
    {
        var (activeNodeId, setAt) = fleetRepository.FindActiveNode();
        var active = activeNodeId is null ? null : nodes.Find(activeNodeId);
        var recordName = RecordName;

        // A second opinion, not proof: this host caches like any other, so a just-changed record
        // can still read stale here for the length of the TTL it was last served with.
        var resolved = await resolver.ResolveAsync(recordName, cancellationToken);

        var target = active?.PublicIp;
        return new DnsStatusResponse(
            updater.ProviderName,
            updater.IsConfigured,
            recordName,
            target is null ? "A" : new DnsRecordTarget(recordName, target, options.Dns.Ttl).RecordType,
            options.Dns.Ttl,
            active?.Id,
            active?.Name,
            target,
            resolved,
            target is not null && resolved.Contains(target, StringComparer.OrdinalIgnoreCase),
            setAt,
            Warn(recordName, target, resolved));
    }

    private static string? Warn(string recordName, string? target, string[] resolved)
    {
        if (IPAddress.TryParse(recordName, out _))
        {
            return "AWG_ENDPOINT_HOST is an address, not a name, so there is no record to move and client "
                + "configs are pinned to one node. Point it at a hostname you control and reissue configs.";
        }

        if (target is null)
        {
            return "No node is active yet. Pick the one clients should reach.";
        }

        // A node reports its own address, so this is data from outside the panel: an unparseable or
        // private value means the node is misconfigured, not that the record is wrong.
        if (!IPAddress.TryParse(target, out var address) || !PublicIpAddress.IsPubliclyRoutable(address))
        {
            return $"The active node reports {target}, which is not reachable from the internet. Clients will not connect to it.";
        }

        return resolved.Length == 0
            ? $"{recordName} did not resolve from the panel. If you just changed it, wait for the old TTL to pass."
            : null;
    }
}
