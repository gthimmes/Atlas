using System.Text.Json;
using System.Text.Json.Serialization;

namespace Atlas.Api.EventSourcing;

// Event payload vocabulary for the `session` aggregate. Heartbeats are
// deliberately NOT events: they are liveness signals (last_heartbeat on
// the read model), and logging one every 30s per session would drown the
// log without adding replayable state.

public static class SessionEventKinds
{
    public const string Started = "session.started";
    public const string StatusChanged = "session.status_changed";
    public const string EvidenceSubmitted = "session.evidence_submitted";
}

public sealed record SessionStarted(
    [property: JsonPropertyName("workspace")] string Workspace,
    [property: JsonPropertyName("agent_identity")] string AgentIdentity,
    [property: JsonPropertyName("accountable_human")] string AccountableHuman,
    [property: JsonPropertyName("task")] string Task,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("skills")] IReadOnlyList<string> Skills,
    [property: JsonPropertyName("budget")] JsonElement? Budget);

public sealed record SessionStatusChanged(
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To,
    [property: JsonPropertyName("reason")] string Reason);

public sealed record SessionEvidenceSubmitted(
    [property: JsonPropertyName("evidence")] string Evidence,
    [property: JsonPropertyName("task")] string Task,
    [property: JsonPropertyName("all_passing")] bool AllPassing);
