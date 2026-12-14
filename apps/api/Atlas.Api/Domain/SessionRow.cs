using System.Text.Json;

namespace Atlas.Api.Domain;

/// <summary>agent_session read-model row; Materialize() yields the schema.ts AgentSession shape.</summary>
internal sealed record SessionRow
{
    public const string SelectColumns = """
        SELECT id, workspace, agent_identity, accountable_human, task, parent_session, model,
               tools_available::text AS tools_available, skills::text AS skills,
               mcp_endpoints::text AS mcp_endpoints, context_budget::text AS context_budget,
               cost_acu, started_at, last_heartbeat, completed_at,
               sub_agents::text AS sub_agents, activity_count, status, error::text AS error,
               emitted_decisions::text AS emitted_decisions, verification_evidence
        FROM agent_session
        """;

    public string id { get; init; } = default!;
    public string workspace { get; init; } = default!;
    public string agent_identity { get; init; } = default!;
    public string accountable_human { get; init; } = default!;
    public string? task { get; init; }
    public string? parent_session { get; init; }
    public string model { get; init; } = default!;
    public string tools_available { get; init; } = "[]";
    public string skills { get; init; } = "[]";
    public string mcp_endpoints { get; init; } = "[]";
    public string context_budget { get; init; } = "{}";
    public double cost_acu { get; init; }
    public DateTimeOffset started_at { get; init; }
    public DateTimeOffset last_heartbeat { get; init; }
    public DateTimeOffset? completed_at { get; init; }
    public string sub_agents { get; init; } = "[]";
    public int activity_count { get; init; }
    public string status { get; init; } = default!;
    public string? error { get; init; }
    public string emitted_decisions { get; init; } = "[]";
    public string? verification_evidence { get; init; }

    public object Materialize() => new
    {
        id,
        workspace,
        agent_identity,
        accountable_human,
        task,
        parent_session,
        model,
        tools_available = Json(tools_available),
        skills = Json(skills),
        mcp_endpoints = Json(mcp_endpoints),
        context_budget = Json(context_budget),
        cost_acu,
        started_at,
        last_heartbeat,
        completed_at,
        sub_agents = Json(sub_agents),
        activity_count,
        status,
        error = error is null ? (object?)null : Json(error),
        emitted_decisions = Json(emitted_decisions),
        verification_evidence,
    };

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();
}

internal sealed record ActivityRow
{
    public string id { get; init; } = default!;
    public string session { get; init; } = default!;
    public DateTimeOffset at { get; init; }
    public string kind { get; init; } = default!;
    public string payload { get; init; } = "{}";

    public object Materialize() => new
    {
        id,
        session,
        at,
        kind,
        payload = JsonDocument.Parse(payload).RootElement.Clone(),
    };
}
