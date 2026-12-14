using System.ComponentModel;
using System.Text.Json;
using Atlas.Api.Domain;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Atlas.Api.Mcp;

/// <summary>
/// MCP `tools/call` surface (api-contract.md §Tools). Thin adapters over
/// the same domain services that back POST /v1/tools/* — policy lives in
/// the services, never here. The acting agent comes from the bearer-token
/// principal, so every event these tools append is attributed agt_*.
/// </summary>
[McpServerToolType]
public sealed class AtlasMcpTools
{
    [McpServerTool(Name = "spec.propose_edit", Idempotent = false)]
    [Description("Propose a section-scoped edit to a spec. The patch object must contain a property named after the section (e.g. {\"non_goals\": [...]} for section \"non_goals\"). Returns the updated spec including its recomputed readiness breakdown.")]
    public static async Task<CallToolResult> ProposeSpecEdit(
        SpecEditService service,
        IHttpContextAccessor http,
        IOptions<JsonOptions> json,
        [Description("Spec id (spec_*)")] string spec,
        [Description("One of: intent, non_goals, constraints, acceptance, decisions, open_questions, context_bundle")] string section,
        [Description("Patch object containing the section property")] JsonElement patch,
        CancellationToken ct)
    {
        var outcome = await service.ProposeEditAsync(new ProposeSpecEditRequest(spec, section, patch), Actor(http), ct);
        return Serialize(outcome, json);
    }

    [McpServerTool(Name = "task.create", Idempotent = false)]
    [Description("Create a task under a spec. Fails with E_POLICY_DENIED while the spec is readiness-gated. Agent-proposed tasks start unapproved and need a human approved_by before they can spawn sessions.")]
    public static async Task<CallToolResult> CreateTask(
        TaskToolService service,
        IHttpContextAccessor http,
        IOptions<JsonOptions> json,
        [Description("Parent spec id (spec_*)")] string spec,
        [Description("Task title (≤200 chars)")] string title,
        [Description("Accountable human assignee (usr_*)")] string assignee,
        [Description("Task description")] string? description = null,
        [Description("Repo paths this task is expected to touch")] IReadOnlyList<string>? paths = null,
        [Description("Risk level: green, amber or red")] string risk = "green",
        CancellationToken ct = default)
    {
        var outcome = await service.CreateAsync(
            new TaskCreateRequest(spec, title, assignee, description, ParentTask: null, paths, risk),
            Actor(http), ct);
        return Serialize(outcome, json, id => new { id });
    }

    [McpServerTool(Name = "task.update", Idempotent = false)]
    [Description("Update a task. Status changes are validated against the legal state machine (proposed → ready → in_flight → review → done, plus blocked/cancelled edges); illegal transitions fail with E_POLICY_DENIED.")]
    public static async Task<CallToolResult> UpdateTask(
        TaskToolService service,
        IHttpContextAccessor http,
        IOptions<JsonOptions> json,
        [Description("Task id (task_*)")] string task,
        [Description("New status")] string? status = null,
        [Description("New title")] string? title = null,
        [Description("New description")] string? description = null,
        [Description("New assignee (usr_*)")] string? assignee = null,
        [Description("New repo paths")] IReadOnlyList<string>? paths = null,
        [Description("New risk level: green, amber or red")] string? risk = null,
        CancellationToken ct = default)
    {
        var outcome = await service.UpdateAsync(
            new TaskUpdateRequest(task, status, title, description, assignee, paths, risk),
            Actor(http), ct);
        return Serialize(outcome, json, id => new { id });
    }

    [McpServerTool(Name = "session.start", Idempotent = false)]
    [Description("Start an agent session on a task. The task must have approved_by. The session starts pending: call task.claim next, then session.heartbeat every 30s (3 missed beats flip it to stale and further calls fail with E_SESSION_STALE).")]
    public static async Task<CallToolResult> StartSession(
        SessionService service,
        IHttpContextAccessor http,
        IOptions<JsonOptions> json,
        [Description("Task id (task_*) this session will work on")] string task,
        [Description("Agent identity (agt_*); defaults to, and must match, the token's agent")] string? agent = null,
        [Description("Budget override: { acu_ceiling, wall_clock_ceiling_sec }. Defaults to the task's agent_budget.")] SessionBudget? budget = null,
        [Description("Skill refs, e.g. @skill/test-first")] IReadOnlyList<string>? skills = null,
        CancellationToken ct = default)
    {
        var outcome = await service.StartAsync(new SessionStartRequest(task, agent, budget, skills), Actor(http), ct);
        return Serialize(outcome, json);
    }

    [McpServerTool(Name = "task.claim", Idempotent = true)]
    [Description("Claim a task for a pending session. Checks the agent's trust tier against the task's risk (green: any tier, amber: L1+, red: L2); activates the session and moves the task to in_flight. Returns the task.")]
    public static async Task<CallToolResult> ClaimTask(
        SessionService service,
        IHttpContextAccessor http,
        IOptions<JsonOptions> json,
        [Description("Task id (task_*)")] string task,
        [Description("Session id (sess_*) claiming the task")] string @as,
        CancellationToken ct = default)
    {
        var outcome = await service.ClaimAsync(new TaskClaimRequest(task, @as), Actor(http), ct);
        return Serialize(outcome, json);
    }

    [McpServerTool(Name = "session.heartbeat", Idempotent = true)]
    [Description("Keep a session alive. Call every 30 seconds while the session is pending or active.")]
    public static async Task<CallToolResult> Heartbeat(
        SessionService service,
        IHttpContextAccessor http,
        IOptions<JsonOptions> json,
        [Description("Session id (sess_*)")] string session,
        CancellationToken ct = default)
    {
        var outcome = await service.HeartbeatAsync(new SessionHeartbeatRequest(session), Actor(http), ct);
        return Serialize(outcome, json);
    }

    [McpServerTool(Name = "task.submit_evidence", Idempotent = false)]
    [Description("Submit verification evidence for a task. Requires at least one of tests_added/tests_modified, at least one diff_clusters entry, and a self_assessment entry { criterion, status, rationale, evidence_refs } for every acceptance criterion on the parent spec. Any non-passing criterion moves the session to awaiting_input. Returns the stored VerificationEvidence (use its id with session.complete).")]
    public static async Task<CallToolResult> SubmitEvidence(
        SessionService service,
        IHttpContextAccessor http,
        IOptions<JsonOptions> json,
        [Description("Task id (task_*)")] string task,
        [Description("Session id (sess_*)")] string session,
        [Description("Evidence object: tests_added, tests_modified, benchmarks, recordings, diff_clusters, self_assessment, deviations")] JsonElement evidence,
        CancellationToken ct = default)
    {
        var outcome = await service.SubmitEvidenceAsync(new SubmitEvidenceRequest(task, session, evidence), Actor(http), ct);
        return Serialize(outcome, json);
    }

    [McpServerTool(Name = "session.complete", Idempotent = false)]
    [Description("Complete a session with its latest evidence. Every acceptance criterion must be self-assessed as passing. Moves the task to review for a human.")]
    public static async Task<CallToolResult> CompleteSession(
        SessionService service,
        IHttpContextAccessor http,
        IOptions<JsonOptions> json,
        [Description("Session id (sess_*)")] string session,
        [Description("Evidence id (ev_*) returned by task.submit_evidence")] string evidence_id,
        CancellationToken ct = default)
    {
        var outcome = await service.CompleteAsync(new SessionCompleteRequest(session, evidence_id), Actor(http), ct);
        return Serialize(outcome, json);
    }

    private static string? Actor(IHttpContextAccessor http) =>
        http.HttpContext?.User.Identity?.Name;

    // Tools return CallToolResult directly so the contract error envelope
    // survives the transport: errors come back IsError=true with the
    // "E_*: message" text agents dispatch on (the SDK genericizes thrown
    // exceptions, which would swallow the code).
    private static CallToolResult Serialize<T>(ToolOutcome<T> outcome, IOptions<JsonOptions> json, Func<T, object>? shape = null)
    {
        if (!outcome.IsOk)
        {
            var error = new
            {
                error = new
                {
                    code = outcome.Error!.Code,
                    message = outcome.Error.Message,
                    retryable = outcome.Error.Retryable,
                },
            };
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock
                {
                    Text = $"{outcome.Error.Code}: {outcome.Error.Message}\n{JsonSerializer.Serialize(error, json.Value.SerializerOptions)}",
                }],
            };
        }

        var value = shape is null ? (object)outcome.Value! : shape(outcome.Value!);
        return new CallToolResult
        {
            IsError = false,
            Content = [new TextContentBlock { Text = JsonSerializer.Serialize(value, json.Value.SerializerOptions) }],
        };
    }
}
