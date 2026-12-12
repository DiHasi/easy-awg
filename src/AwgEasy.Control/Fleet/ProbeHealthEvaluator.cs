namespace AwgEasy.Control;

/// <summary>Report delivery is independent of whether any target answered.</summary>
public static class ProbeHealthEvaluator
{
    public const string Offline = "offline";
    public const string Online = "online";

    public static string Assess(ProbeRecord probe, DateTimeOffset now, TimeSpan staleAfter)
    {
        if (probe.Revoked) return "revoked";
        if (now - (probe.LastSeenAt ?? probe.EnrolledAt) > staleAfter) return Offline;
        return probe.LastSeenAt is null ? "pending" : Online;
    }
}
