using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Atlas.Api.Endpoints;
using Atlas.Api.EventSourcing;
using Atlas.Api.Infrastructure;
using Dapper;
using Microsoft.Extensions.Options;

namespace Atlas.Api.Domain;

public sealed class AgentSessionOptions
{
    /// <summary>Cadence the SDK heartbeats at (decisions.md §4).</summary>
    public int HeartbeatIntervalSeconds { get; set; } = 30;

    /// <summary>Missed heartbeats before a session flips to stale (decisions.md §4: 3×).</summary>
    public int MissedHeartbeatsBeforeStale { get; set; } = 3;

    public int SweepIntervalSeconds { get; set; } = 15;

    public int DefaultTokensMax { get; set; } = 200_000;

    public int StaleAfterSeconds => HeartbeatIntervalSeconds * MissedHeartbeatsBeforeStale;
}

public sealed record SessionBudget(
    [property: JsonPropertyName("acu_ceiling")] double AcuCeiling,
    [property: JsonPropertyName("wall_clock_ceiling_sec")] int WallClockCeilingSec);

public sealed record SessionStartRequest(
    string Task,
    string? Agent = null,
    SessionBudget? Budget = null,
    IReadOnlyList<string>? Skills = null);

public sealed record TaskClaimRequest(string Task, string As);

public sealed record SessionHeartbeatRequest(string Session);

public sealed record SubmitEvidenceRequest(string Task, string Session, JsonElement Evidence);

public sealed record SessionCompleteRequest(string Session, string EvidenceId);

/// <summary>
/// Agent session lifecycle (schema.ts §4.4, decisions.md §3/§4):
///
///   session.start         → pending   (task must have approved_by)
///   task.claim            → active    (trust tier × task risk; task → in_flight)
///   session.heartbeat     keeps it alive; 3 missed beats → stale
///   task.submit_evidence  stores evidence; any non-passing criterion → awaiting_input
///   session.complete      → complete  (all criteria passing; task → review)
///
/// One code path for the HTTP tool endpoints and the MCP tools. `actor` is
/// the bearer-token agent (agt_*); it is null only on the open /v1 dev
/// surface, where the call acts as the session's own agent.
/// </summary>
public sealed partial class SessionService(
    IAtlasConnectionFactory factory,
    IEventLog eventLog,
    TaskProjection taskProjection,
    IOptions<AgentSessionOptions> options)
{
    public static readonly string[] ToolsAvailable =
    [
        "spec.propose_edit", "task.create", "task.update", "task.claim",
        "task.submit_evidence", "session.start", "session.heartbeat", "session.complete",
    ];

    private const string SystemActor = "system";

    [GeneratedRegex("^task_[A-Za-z0-9_-]+$")]
    private static partial Regex TaskIdPattern();

    [GeneratedRegex("^sess_[A-Za-z0-9_-]+$")]
    private static partial Regex SessionIdPattern();

    [GeneratedRegex("^agt_[A-Za-z0-9_-]+$")]
    private static partial Regex AgentIdPattern();

    // ─── session.start ─────────────────────────────────────────────────

    public async Task<ToolOutcome<object>> StartAsync(SessionStartRequest req, string? actor, CancellationToken ct)
    {
        if (req.Task is null || !TaskIdPattern().IsMatch(req.Task))
            return Mismatch<object>("task must be a task_* id");

        if (actor is not null && req.Agent is not null && req.Agent != actor)
            return Denied<object>("a token can only start sessions for its own agent identity");

        var agent = actor ?? req.Agent;
        if (agent is null || !AgentIdPattern().IsMatch(agent))
            return Mismatch<object>("agent must be an agt_* id (sessions are started by agent identities)");

        if (req.Budget is { } b && (b.AcuCeiling < 0 || b.WallClockCeilingSec <= 0))
            return Mismatch<object>("budget needs acu_ceiling ≥ 0 and wall_clock_ceiling_sec > 0");

        using var conn = factory.Open();
        using var tx = conn.BeginTransaction();

        var task = await conn.QuerySingleOrDefaultAsync<TaskGate>(new CommandDefinition("""
            SELECT t.id, t.workspace, t.status, t.assignee, t.approved_by, t.risk,
                   t.agent_budget::text AS agent_budget, s.project
            FROM task t JOIN spec s ON s.id = t.parent_spec
            WHERE t.id = @id FOR UPDATE OF t;
            """, new { id = req.Task }, transaction: tx, cancellationToken: ct));
        if (task is null)
            return NotFound<object>($"task {req.Task} not found");
        if (task.approved_by is null)
            return Denied<object>("task must have approved_by before an agent session can start");
        if (TaskStateMachine.IsTerminal(task.status))
            return Denied<object>($"task is {task.status}; no further sessions can start on it");

        var identity = await conn.QuerySingleOrDefaultAsync<(string workspace, string model, bool approved)>(
            new CommandDefinition(
                "SELECT workspace, model, approved FROM agent_identity WHERE id = @id;",
                new { id = agent }, transaction: tx, cancellationToken: ct));
        if (identity.workspace is null)
            return NotFound<object>($"agent {agent} not found");
        if (!identity.approved || identity.workspace != task.workspace)
            return Denied<object>($"agent {agent} is not approved in this workspace");

        // One live session per task. A session that stopped heartbeating
        // but has not been swept yet must not block a fresh start.
        var live = await conn.QueryAsync<LiveSession>(new CommandDefinition(
            $"{LiveSession.Select} WHERE task = @task AND status IN ('pending','active','awaiting_input') FOR UPDATE;",
            new { task = req.Task, stale = options.Value.StaleAfterSeconds }, transaction: tx, cancellationToken: ct));
        foreach (var other in live)
        {
            if (other.status != "awaiting_input" && other.heartbeat_expired)
            {
                await CloseDeadAsync(conn, tx, other, "stale", "missed heartbeats", error: null, ct);
                continue;
            }
            return Conflict<object>($"task {req.Task} already has a live session ({other.id}, {other.status})");
        }

        var sessionId = $"sess_{Guid.NewGuid():N}"[..13];
        var budgetJson = req.Budget is not null
            ? JsonSerializer.Serialize(req.Budget)
            : task.agent_budget;
        var skills = req.Skills ?? [];

        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO agent_session (
              id, workspace, agent_identity, accountable_human, task, model,
              tools_available, skills, mcp_endpoints, context_budget, budget, status
            ) VALUES (
              @id, @workspace, @agent, @human, @task, @model,
              @tools::jsonb, @skills::jsonb, '["workspace://"]'::jsonb, @context::jsonb, @budget::jsonb, 'pending'
            );
            """, new
        {
            id = sessionId,
            workspace = task.workspace,
            agent,
            human = task.assignee,
            task = req.Task,
            model = identity.model,
            tools = JsonSerializer.Serialize(ToolsAvailable),
            skills = JsonSerializer.Serialize(skills),
            context = JsonSerializer.Serialize(new { tokens_used = 0, tokens_max = options.Value.DefaultTokensMax, compactions = 0 }),
            budget = budgetJson,
        }, transaction: tx, cancellationToken: ct));

        await eventLog.AppendAsync(conn, tx, "session", sessionId, SessionEventKinds.Started,
            new SessionStarted(task.workspace, agent, task.assignee, req.Task, identity.model, skills,
                budgetJson is null ? null : JsonDocument.Parse(budgetJson).RootElement.Clone()),
            actor: agent, actorKind: "agent", ct: ct);

        var row = await ReadSessionAsync(conn, tx, sessionId, ct);
        tx.Commit();
        return ToolOutcome<object>.Ok(row.Materialize());
    }

    // ─── task.claim ────────────────────────────────────────────────────

    public async Task<ToolOutcome<object>> ClaimAsync(TaskClaimRequest req, string? actor, CancellationToken ct)
    {
        if (req.Task is null || !TaskIdPattern().IsMatch(req.Task))
            return Mismatch<object>("task must be a task_* id");
        if (req.As is null || !SessionIdPattern().IsMatch(req.As))
            return Mismatch<object>("as must be a sess_* id");

        using var conn = factory.Open();
        using var tx = conn.BeginTransaction();

        var (session, error, dirty) = await LoadLiveAsync(conn, tx, req.As, actor, ct);
        if (session is null)
        {
            if (dirty) tx.Commit();
            return ToolOutcome<object>.Fail(error!.Code, error.Message, error.Retryable);
        }
        if (session.task != req.Task)
            return Denied<object>($"session {req.As} was started for {session.task}, not {req.Task}");
        if (session.status == "awaiting_input")
            return Denied<object>("session is awaiting human input");

        var task = await conn.QuerySingleOrDefaultAsync<TaskGate>(new CommandDefinition("""
            SELECT t.id, t.workspace, t.status, t.assignee, t.approved_by, t.risk,
                   t.agent_budget::text AS agent_budget, t.delegated_to, s.project
            FROM task t JOIN spec s ON s.id = t.parent_spec
            WHERE t.id = @id FOR UPDATE OF t;
            """, new { id = req.Task }, transaction: tx, cancellationToken: ct));
        if (task is null)
            return NotFound<object>($"task {req.Task} not found");

        // Idempotent: re-claiming a task this session already holds is a no-op.
        if (session.status == "active" && task.delegated_to == session.id)
        {
            var current = await ReadTaskAsync(conn, tx, req.Task, ct);
            return ToolOutcome<object>.Ok(current.Materialize());
        }

        if (task.delegated_to is not null && task.delegated_to != session.id)
            return Conflict<object>($"task {req.Task} is already delegated to {task.delegated_to}");
        if (task.status is not (TaskStateMachine.Ready or TaskStateMachine.InFlight or TaskStateMachine.Review))
            return Denied<object>($"task is {task.status}; only ready, in_flight or review tasks can be claimed");

        var trustHistory = await conn.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT trust_history::text FROM agent_identity WHERE id = @id;",
            new { id = session.agent_identity }, transaction: tx, cancellationToken: ct));
        var tier = TrustRules.TierFor(trustHistory ?? "[]", task.project);
        if (!TrustRules.CanClaim(tier, task.risk))
            return Denied<object>($"agent trust tier {tier} cannot claim a {task.risk}-risk task");

        var agent = session.agent_identity;
        var delegated = new TaskDelegated(session.id);
        await eventLog.AppendAsync(conn, tx, "task", req.Task, TaskEventKinds.Delegated, delegated, agent, "agent", ct: ct);
        await taskProjection.ApplyAsync(conn, tx, req.Task, TaskEventKinds.Delegated, delegated, ct);

        if (task.status != TaskStateMachine.InFlight)
        {
            var moved = new TaskStatusChanged(task.status, TaskStateMachine.InFlight);
            await eventLog.AppendAsync(conn, tx, "task", req.Task, TaskEventKinds.StatusChanged, moved, agent, "agent", ct: ct);
            await taskProjection.ApplyAsync(conn, tx, req.Task, TaskEventKinds.StatusChanged, moved, ct);
        }

        await TransitionAsync(conn, tx, session.id, session.status, "active", "task claimed", agent, "agent", error: null, ct);
        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE agent_session SET last_heartbeat = now() WHERE id = @id;",
            new { id = session.id }, transaction: tx, cancellationToken: ct));
        await AppendActivityAsync(conn, tx, session.id, "tool_call",
            new { tool = "task.claim", summary = $"claimed {req.Task} at trust tier {tier}" }, ct);

        var row = await ReadTaskAsync(conn, tx, req.Task, ct);
        tx.Commit();
        return ToolOutcome<object>.Ok(row.Materialize());
    }

    // ─── session.heartbeat ─────────────────────────────────────────────

    public async Task<ToolOutcome<object>> HeartbeatAsync(SessionHeartbeatRequest req, string? actor, CancellationToken ct)
    {
        if (req.Session is null || !SessionIdPattern().IsMatch(req.Session))
            return Mismatch<object>("session must be a sess_* id");

        using var conn = factory.Open();
        using var tx = conn.BeginTransaction();

        var (session, error, dirty) = await LoadLiveAsync(conn, tx, req.Session, actor, ct);
        if (session is null)
        {
            if (dirty) tx.Commit();
            return ToolOutcome<object>.Fail(error!.Code, error.Message, error.Retryable);
        }

        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE agent_session SET last_heartbeat = now() WHERE id = @id;",
            new { id = session.id }, transaction: tx, cancellationToken: ct));
        tx.Commit();
        return ToolOutcome<object>.Ok(new { ok = true, status = session.status });
    }

    // ─── task.submit_evidence ──────────────────────────────────────────

    public async Task<ToolOutcome<object>> SubmitEvidenceAsync(SubmitEvidenceRequest req, string? actor, CancellationToken ct)
    {
        if (req.Task is null || !TaskIdPattern().IsMatch(req.Task))
            return Mismatch<object>("task must be a task_* id");
        if (req.Session is null || !SessionIdPattern().IsMatch(req.Session))
            return Mismatch<object>("session must be a sess_* id");

        using var conn = factory.Open();
        using var tx = conn.BeginTransaction();

        var (session, error, dirty) = await LoadLiveAsync(conn, tx, req.Session, actor, ct);
        if (session is null)
        {
            if (dirty) tx.Commit();
            return ToolOutcome<object>.Fail(error!.Code, error.Message, error.Retryable);
        }
        if (session.task != req.Task)
            return Denied<object>($"session {req.Session} was started for {session.task}, not {req.Task}");
        if (session.status == "pending")
            return Denied<object>("claim the task (task.claim) before submitting evidence");

        var acceptance = await conn.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT s.acceptance::text FROM spec s JOIN task t ON t.parent_spec = s.id WHERE t.id = @task;
            """, new { task = req.Task }, transaction: tx, cancellationToken: ct));
        var criterionIds = CriterionIds(acceptance ?? "[]");

        var check = EvidenceValidator.Validate(req.Evidence, criterionIds);
        if (!check.IsValid)
            return Mismatch<object>(check.Error!);

        var evidenceId = $"ev_{Guid.NewGuid():N}"[..11];
        var submittedAt = DateTimeOffset.UtcNow;
        var body = new JsonObject
        {
            ["id"] = evidenceId,
            ["session"] = session.id,
            ["task"] = req.Task,
            ["submitted_at"] = submittedAt.ToString("O"),
        };
        var normalized = check.Normalized!;
        foreach (var (key, value) in normalized.ToList())
        {
            normalized.Remove(key);
            body[key] = value;
        }
        var bodyJson = body.ToJsonString();

        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO verification_evidence (id, session, task, submitted_at, all_passing, body)
            VALUES (@id, @session, @task, @at, @allPassing, @body::jsonb);
            UPDATE agent_session SET verification_evidence = @id, last_heartbeat = now() WHERE id = @session;
            """, new
        {
            id = evidenceId,
            session = session.id,
            task = req.Task,
            at = submittedAt,
            allPassing = check.AllPassing,
            body = bodyJson,
        }, transaction: tx, cancellationToken: ct));

        var agent = session.agent_identity;
        await eventLog.AppendAsync(conn, tx, "session", session.id, SessionEventKinds.EvidenceSubmitted,
            new SessionEvidenceSubmitted(evidenceId, req.Task, check.AllPassing), agent, "agent", ct: ct);
        await AppendActivityAsync(conn, tx, session.id, "tool_call", new
        {
            tool = "task.submit_evidence",
            summary = check.AllPassing
                ? $"submitted {evidenceId}: all {criterionIds.Count} criteria passing"
                : $"submitted {evidenceId}: not all criteria passing — needs a human",
        }, ct);

        // decisions.md §3: a non-passing self-assessment cannot close as
        // complete; the session waits for a human. Fresh all-passing
        // evidence puts it back to work.
        if (!check.AllPassing && session.status == "active")
            await TransitionAsync(conn, tx, session.id, "active", "awaiting_input",
                "evidence has non-passing criteria", agent, "agent", error: null, ct);
        else if (check.AllPassing && session.status == "awaiting_input")
            await TransitionAsync(conn, tx, session.id, "awaiting_input", "active",
                "evidence now passes every criterion", agent, "agent", error: null, ct);

        tx.Commit();
        return ToolOutcome<object>.Ok(JsonDocument.Parse(bodyJson).RootElement.Clone());
    }

    // ─── session.complete ──────────────────────────────────────────────

    public async Task<ToolOutcome<object>> CompleteAsync(SessionCompleteRequest req, string? actor, CancellationToken ct)
    {
        if (req.Session is null || !SessionIdPattern().IsMatch(req.Session))
            return Mismatch<object>("session must be a sess_* id");
        if (string.IsNullOrWhiteSpace(req.EvidenceId))
            return Mismatch<object>("evidence_id is required (submit evidence first)");

        using var conn = factory.Open();
        using var tx = conn.BeginTransaction();

        var (session, error, dirty) = await LoadLiveAsync(conn, tx, req.Session, actor, ct);
        if (session is null)
        {
            if (dirty) tx.Commit();
            return ToolOutcome<object>.Fail(error!.Code, error.Message, error.Retryable);
        }
        if (session.status == "pending")
            return Denied<object>("session never claimed its task");

        var evidence = await conn.QuerySingleOrDefaultAsync<(string id, bool all_passing)>(new CommandDefinition(
            "SELECT id, all_passing FROM verification_evidence WHERE id = @id AND session = @session;",
            new { id = req.EvidenceId, session = session.id }, transaction: tx, cancellationToken: ct));
        if (evidence.id is null)
            return NotFound<object>($"evidence {req.EvidenceId} not found on session {session.id}");
        if (session.verification_evidence != req.EvidenceId)
            return Conflict<object>($"evidence {req.EvidenceId} was superseded by {session.verification_evidence}");
        if (!evidence.all_passing || session.status == "awaiting_input")
            return Denied<object>("every acceptance criterion must be passing to complete; session is awaiting human input");

        var agent = session.agent_identity;
        await TransitionAsync(conn, tx, session.id, session.status, "complete", "evidence accepted", agent, "agent", error: null, ct);
        await AppendActivityAsync(conn, tx, session.id, "tool_call",
            new { tool = "session.complete", summary = $"completed with {req.EvidenceId}" }, ct);

        if (session.task is not null)
        {
            var taskStatus = await conn.ExecuteScalarAsync<string>(new CommandDefinition(
                "SELECT status FROM task WHERE id = @id FOR UPDATE;",
                new { id = session.task }, transaction: tx, cancellationToken: ct));
            // The work is done; a human reviews it (digest + auto-merge land in M4).
            if (taskStatus == TaskStateMachine.InFlight)
            {
                var moved = new TaskStatusChanged(TaskStateMachine.InFlight, TaskStateMachine.Review);
                await eventLog.AppendAsync(conn, tx, "task", session.task, TaskEventKinds.StatusChanged, moved, agent, "agent", ct: ct);
                await taskProjection.ApplyAsync(conn, tx, session.task, TaskEventKinds.StatusChanged, moved, ct);
            }
            await EndDelegationAsync(conn, tx, session.task, session.id, "session complete", agent, "agent", ct);
        }

        var row = await ReadSessionAsync(conn, tx, session.id, ct);
        tx.Commit();
        return ToolOutcome<object>.Ok(row.Materialize());
    }

    // ─── stale sweep ───────────────────────────────────────────────────

    /// <summary>Flip every pending/active session that missed its heartbeats to stale. Returns how many.</summary>
    public async Task<int> SweepStaleAsync(CancellationToken ct)
    {
        using var conn = factory.Open();
        using var tx = conn.BeginTransaction();

        var expired = (await conn.QueryAsync<LiveSession>(new CommandDefinition($"""
            {LiveSession.Select}
            WHERE status IN ('pending','active')
              AND (now() - last_heartbeat) > make_interval(secs => @stale)
            FOR UPDATE SKIP LOCKED;
            """, new { stale = options.Value.StaleAfterSeconds }, transaction: tx, cancellationToken: ct))).ToList();

        foreach (var session in expired)
            await CloseDeadAsync(conn, tx, session, "stale", "missed heartbeats", error: null, ct);

        tx.Commit();
        return expired.Count;
    }

    // ─── internals ─────────────────────────────────────────────────────

    /// <summary>
    /// Locks the session and checks the caller may act on it right now.
    /// When the check itself closes the session (lazy stale detection,
    /// wall-clock budget), <c>dirty</c> is true and the caller must commit
    /// so the closure survives the failed call.
    /// </summary>
    private async Task<(LiveSession? session, ToolError? error, bool dirty)> LoadLiveAsync(
        IDbConnection conn, IDbTransaction tx, string sessionId, string? actor, CancellationToken ct)
    {
        var s = await conn.QuerySingleOrDefaultAsync<LiveSession>(new CommandDefinition(
            $"{LiveSession.Select} WHERE id = @id FOR UPDATE;",
            new { id = sessionId, stale = options.Value.StaleAfterSeconds }, transaction: tx, cancellationToken: ct));

        if (s is null)
            return (null, new ToolError("E_NOT_FOUND", $"session {sessionId} not found"), false);
        if (actor is not null && actor != s.agent_identity)
            return (null, new ToolError("E_POLICY_DENIED", $"session {sessionId} belongs to another agent"), false);

        switch (s.status)
        {
            case "stale":
                return (null, new ToolError("E_SESSION_STALE", $"session {sessionId} is stale (missed heartbeats); start a new session"), false);
            case "complete" or "error":
                return (null, new ToolError("E_POLICY_DENIED", $"session {sessionId} is closed ({s.status})"), false);
        }

        if (s.status is "pending" or "active" && s.heartbeat_expired)
        {
            await CloseDeadAsync(conn, tx, s, "stale", "missed heartbeats", error: null, ct);
            return (null, new ToolError("E_SESSION_STALE", $"session {sessionId} is stale (missed heartbeats); start a new session"), true);
        }

        if (s.budget is not null)
        {
            using var budget = JsonDocument.Parse(s.budget);
            if (budget.RootElement.TryGetProperty("wall_clock_ceiling_sec", out var ceiling)
                && ceiling.TryGetDouble(out var seconds) && seconds > 0 && s.age_sec > seconds)
            {
                var message = $"session exceeded its wall-clock budget of {seconds:0}s";
                await CloseDeadAsync(conn, tx, s, "error", "wall-clock budget exceeded",
                    JsonSerializer.Serialize(new { code = "E_BUDGET_EXCEEDED", message }), ct);
                return (null, new ToolError("E_BUDGET_EXCEEDED", message), true);
            }
        }

        return (s, null, false);
    }

    private async Task CloseDeadAsync(
        IDbConnection conn, IDbTransaction tx, LiveSession s, string to, string reason, string? error, CancellationToken ct)
    {
        await TransitionAsync(conn, tx, s.id, s.status, to, reason, SystemActor, SystemActor, error, ct);
        await AppendActivityAsync(conn, tx, s.id, "error", new { summary = $"session {to}: {reason}" }, ct);
        if (s.task is not null)
            await EndDelegationAsync(conn, tx, s.task, s.id, $"session {to}", SystemActor, SystemActor, ct);
    }

    private async Task TransitionAsync(
        IDbConnection conn, IDbTransaction tx, string sessionId, string from, string to, string reason,
        string actor, string actorKind, string? error, CancellationToken ct)
    {
        await eventLog.AppendAsync(conn, tx, "session", sessionId, SessionEventKinds.StatusChanged,
            new SessionStatusChanged(from, to, reason), actor, actorKind, ct: ct);
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE agent_session
            SET status = @to,
                completed_at = CASE WHEN @to = 'complete' THEN now() ELSE completed_at END,
                error = COALESCE(@error::jsonb, error)
            WHERE id = @id;
            """, new { id = sessionId, to, error }, transaction: tx, cancellationToken: ct));
    }

    private async Task EndDelegationAsync(
        IDbConnection conn, IDbTransaction tx, string taskId, string sessionId, string reason,
        string actor, string actorKind, CancellationToken ct)
    {
        var delegatedTo = await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT delegated_to FROM task WHERE id = @id FOR UPDATE;",
            new { id = taskId }, transaction: tx, cancellationToken: ct));
        if (delegatedTo != sessionId) return;

        var ended = new TaskDelegationEnded(sessionId, reason);
        await eventLog.AppendAsync(conn, tx, "task", taskId, TaskEventKinds.DelegationEnded, ended, actor, actorKind, ct: ct);
        await taskProjection.ApplyAsync(conn, tx, taskId, TaskEventKinds.DelegationEnded, ended, ct);
    }

    private static async Task AppendActivityAsync(
        IDbConnection conn, IDbTransaction tx, string sessionId, string kind, object payload, CancellationToken ct)
    {
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO session_activity (id, session, kind, payload) VALUES (@id, @session, @kind, @payload::jsonb);
            UPDATE agent_session SET activity_count = activity_count + 1 WHERE id = @session;
            """, new
        {
            id = $"act_{Guid.NewGuid():N}"[..16],
            session = sessionId,
            kind,
            payload = JsonSerializer.Serialize(payload),
        }, transaction: tx, cancellationToken: ct));
    }

    private static Task<SessionRow> ReadSessionAsync(IDbConnection conn, IDbTransaction tx, string id, CancellationToken ct) =>
        conn.QuerySingleAsync<SessionRow>(new CommandDefinition(
            $"{SessionRow.SelectColumns} WHERE id = @id;", new { id }, transaction: tx, cancellationToken: ct));

    private static Task<TaskRow> ReadTaskAsync(IDbConnection conn, IDbTransaction tx, string id, CancellationToken ct) =>
        conn.QuerySingleAsync<TaskRow>(new CommandDefinition(
            $"{TaskRow.SelectColumns} WHERE id = @id;", new { id }, transaction: tx, cancellationToken: ct));

    private static List<string> CriterionIds(string acceptanceJson)
    {
        using var doc = JsonDocument.Parse(acceptanceJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        return [.. doc.RootElement.EnumerateArray()
            .Where(c => c.ValueKind == JsonValueKind.Object && c.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            .Select(c => c.GetProperty("id").GetString()!)];
    }

    private static ToolOutcome<T> Mismatch<T>(string message) => ToolOutcome<T>.Fail("E_SCHEMA_MISMATCH", message);
    private static ToolOutcome<T> Denied<T>(string message) => ToolOutcome<T>.Fail("E_POLICY_DENIED", message);
    private static ToolOutcome<T> NotFound<T>(string message) => ToolOutcome<T>.Fail("E_NOT_FOUND", message);
    private static ToolOutcome<T> Conflict<T>(string message) => ToolOutcome<T>.Fail("E_CONFLICT", message);

    private sealed record TaskGate
    {
        public string id { get; init; } = default!;
        public string workspace { get; init; } = default!;
        public string status { get; init; } = default!;
        public string assignee { get; init; } = default!;
        public string? approved_by { get; init; }
        public string risk { get; init; } = "green";
        public string? agent_budget { get; init; }
        public string? delegated_to { get; init; }
        public string project { get; init; } = default!;
    }

    private sealed record LiveSession
    {
        public const string Select = """
            SELECT id, agent_identity, task, status, verification_evidence, budget::text AS budget,
                   (now() - last_heartbeat) > make_interval(secs => @stale) AS heartbeat_expired,
                   EXTRACT(EPOCH FROM now() - started_at)::float8 AS age_sec
            FROM agent_session
            """;

        public string id { get; init; } = default!;
        public string agent_identity { get; init; } = default!;
        public string? task { get; init; }
        public string status { get; init; } = default!;
        public string? verification_evidence { get; init; }
        public string? budget { get; init; }
        public bool heartbeat_expired { get; init; }
        public double age_sec { get; init; }
    }
}
