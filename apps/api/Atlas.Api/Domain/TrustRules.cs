using System.Text.Json;

namespace Atlas.Api.Domain;

/// <summary>
/// task.claim policy (api-contract.md: "agent must match trust tier + task
/// risk"). The contract names the inputs but not the matrix; v1 rule:
/// green tasks are claimable at any tier, amber needs L1+, red needs L2.
/// Tiers are per agent, per project (decisions.md §5/§9); an agent with no
/// history in a project is L0.
/// </summary>
public static class TrustRules
{
    public const string L0 = "L0";

    public static bool CanClaim(string tier, string risk) => risk switch
    {
        "green" => true,
        "amber" => tier is "L1" or "L2",
        "red" => tier is "L2",
        _ => false,
    };

    /// <summary>Latest tier recorded for the project in agent_identity.trust_history; L0 if none.</summary>
    public static string TierFor(string trustHistoryJson, string project)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(trustHistoryJson) ? "[]" : trustHistoryJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return L0;

        string tier = L0;
        DateTimeOffset latest = DateTimeOffset.MinValue;
        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (!entry.TryGetProperty("project", out var p) || p.GetString() != project) continue;
            if (!entry.TryGetProperty("tier", out var t) || t.GetString() is not { } value) continue;
            var at = entry.TryGetProperty("promoted_at", out var pa)
                     && DateTimeOffset.TryParse(pa.GetString(), out var parsed)
                ? parsed
                : DateTimeOffset.MinValue;
            if (at >= latest)
            {
                latest = at;
                tier = value;
            }
        }
        return tier;
    }
}
