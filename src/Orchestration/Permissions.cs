namespace PiAgent.Orchestration;

/// <summary>GitHub permission tiers, lowest first.</summary>
public static class Permissions
{
    private static readonly string[] Order = ["read", "triage", "write", "maintain", "admin"];

    /// <summary>True when <paramref name="tier"/> is one of the GitHub permission tiers.</summary>
    public static bool IsValid(string tier) => Array.IndexOf(Order, tier.ToLowerInvariant()) >= 0;

    /// <summary>True when <paramref name="actual"/> is at least <paramref name="required"/>.</summary>
    public static bool AtLeast(string actual, string required)
    {
        var actualRank = Array.IndexOf(Order, actual.ToLowerInvariant());
        var requiredRank = Array.IndexOf(Order, required.ToLowerInvariant());
        return actualRank >= 0 && requiredRank >= 0 && actualRank >= requiredRank;
    }
}
