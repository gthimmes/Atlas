using System.Text.Json;
using System.Text.Json.Nodes;

namespace Atlas.Api.Domain;

public sealed record EvidenceCheck(string? Error, JsonObject? Normalized, bool AllPassing)
{
    public bool IsValid => Error is null;
}

/// <summary>
/// Verification Evidence sufficiency rules (decisions.md §3):
///  - at least one of tests_added / tests_modified
///  - at least one diff cluster
///  - self_assessment covers every acceptance criterion on the parent spec
/// Pure function so the rules are unit-testable. The task-kind-specific
/// requirements (recordings for UI work, benchmarks for performance
/// constraints) need a task kind the schema does not carry yet and are
/// not enforced here.
/// </summary>
public static class EvidenceValidator
{
    public const int SchemaVersion = 1;

    private static readonly HashSet<string> AcceptanceStatuses =
        ["unverified", "generated", "passing", "failing", "flaky"];

    private static readonly HashSet<string> DeviationSections =
        ["intent", "constraints", "acceptance", "decisions"];

    public static EvidenceCheck Validate(JsonElement evidence, IReadOnlyCollection<string> criterionIds)
    {
        if (evidence.ValueKind != JsonValueKind.Object)
            return Fail("evidence must be an object");

        foreach (var name in new[] { "tests_added", "tests_modified", "benchmarks", "recordings", "diff_clusters", "self_assessment", "deviations" })
        {
            if (evidence.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
                return Fail($"{name} must be an array");
        }

        var testsAdded = Items(evidence, "tests_added");
        var testsModified = Items(evidence, "tests_modified");
        if (testsAdded.Count + testsModified.Count == 0)
            return Fail("evidence needs at least one entry in tests_added or tests_modified");
        foreach (var t in testsAdded.Concat(testsModified))
        {
            if (!HasString(t, "path"))
                return Fail("every test ref needs a path");
        }

        var clusters = Items(evidence, "diff_clusters");
        if (clusters.Count == 0)
            return Fail("evidence needs at least one diff_clusters entry");
        foreach (var c in clusters)
        {
            if (!HasString(c, "intent"))
                return Fail("every diff cluster needs an intent");
            if (c.ValueKind != JsonValueKind.Object || !c.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
                return Fail("every diff cluster needs a files array");
        }

        var assessed = new HashSet<string>();
        var allPassing = true;
        foreach (var a in Items(evidence, "self_assessment"))
        {
            if (a.ValueKind != JsonValueKind.Object
                || !a.TryGetProperty("criterion", out var crit) || crit.ValueKind != JsonValueKind.String)
                return Fail("every self_assessment entry needs a criterion");
            var id = crit.GetString()!;
            if (!criterionIds.Contains(id))
                return Fail($"self_assessment references unknown criterion {id}");
            if (!assessed.Add(id))
                return Fail($"self_assessment lists criterion {id} more than once");
            if (!a.TryGetProperty("status", out var st) || st.ValueKind != JsonValueKind.String
                || !AcceptanceStatuses.Contains(st.GetString()!))
                return Fail($"self_assessment for {id} needs a status of {string.Join("|", AcceptanceStatuses)}");
            if (!HasString(a, "rationale"))
                return Fail($"self_assessment for {id} needs a rationale");
            if (st.GetString() != "passing") allPassing = false;
        }

        var missing = criterionIds.Where(id => !assessed.Contains(id)).ToList();
        if (missing.Count > 0)
            return Fail($"self_assessment must cover every acceptance criterion; missing: {string.Join(", ", missing)}");

        foreach (var d in Items(evidence, "deviations"))
        {
            if (d.ValueKind != JsonValueKind.Object
                || !d.TryGetProperty("from_spec_section", out var sec) || sec.ValueKind != JsonValueKind.String
                || !DeviationSections.Contains(sec.GetString()!))
                return Fail($"every deviation needs from_spec_section of {string.Join("|", DeviationSections)}");
            if (!HasString(d, "description") || !HasString(d, "justification"))
                return Fail("every deviation needs a description and a justification");
            if (!d.TryGetProperty("escalate", out var esc) || esc.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Fail("every deviation needs a boolean escalate");
        }

        var normalized = new JsonObject
        {
            ["schema_version"] = SchemaVersion,
            ["tests_added"] = ToArray(testsAdded),
            ["tests_modified"] = ToArray(testsModified),
            ["benchmarks"] = ToArray(Items(evidence, "benchmarks")),
            ["recordings"] = ToArray(Items(evidence, "recordings")),
            ["diff_clusters"] = ToArray(clusters),
            ["self_assessment"] = ToArray(Items(evidence, "self_assessment")),
            ["deviations"] = ToArray(Items(evidence, "deviations")),
        };
        return new EvidenceCheck(null, normalized, allPassing);
    }

    private static EvidenceCheck Fail(string message) => new(message, null, false);

    private static List<JsonElement> Items(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? [.. v.EnumerateArray()]
            : [];

    private static bool HasString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(v.GetString());

    private static JsonArray ToArray(IEnumerable<JsonElement> items) =>
        new([.. items.Select(i => JsonNode.Parse(i.GetRawText()))]);
}
