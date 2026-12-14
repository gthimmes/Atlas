using Atlas.Api.Domain;
using Atlas.Api.Infrastructure;
using Dapper;

namespace Atlas.Api.Endpoints;

/// <summary>
/// Agent sessions over HTTP: the read side the web UI uses, plus the
/// POST /v1/tools/* equivalents of the MCP session tools
/// (api-contract.md: every tool has an HTTP twin with the same payload).
/// </summary>
public static class SessionEndpoints
{
    public static IEndpointRouteBuilder MapSessionEndpoints(this IEndpointRouteBuilder routes)
    {
        var sessions = routes.MapGroup("/v1/sessions").WithTags("sessions");
        sessions.MapGet("/", ListSessions).WithName("ListSessions");
        sessions.MapGet("/{id}", GetSession).WithName("GetSession");
        sessions.MapGet("/{id}/activity", GetActivity).WithName("GetSessionActivity");
        sessions.MapGet("/{id}/evidence", GetEvidence).WithName("GetSessionEvidence");

        var tools = routes.MapGroup("/v1/tools").WithTags("tools");
        tools.MapPost("/session.start", async (SessionStartRequest req, SessionService svc, HttpContext http, CancellationToken ct) =>
            ToResult(await svc.StartAsync(req, Actor(http), ct), created: true)).WithName("SessionStart");
        tools.MapPost("/session.heartbeat", async (SessionHeartbeatRequest req, SessionService svc, HttpContext http, CancellationToken ct) =>
            ToResult(await svc.HeartbeatAsync(req, Actor(http), ct))).WithName("SessionHeartbeat");
        tools.MapPost("/session.complete", async (SessionCompleteRequest req, SessionService svc, HttpContext http, CancellationToken ct) =>
            ToResult(await svc.CompleteAsync(req, Actor(http), ct))).WithName("SessionComplete");
        tools.MapPost("/task.claim", async (TaskClaimRequest req, SessionService svc, HttpContext http, CancellationToken ct) =>
            ToResult(await svc.ClaimAsync(req, Actor(http), ct))).WithName("TaskClaim");
        tools.MapPost("/task.submit_evidence", async (SubmitEvidenceRequest req, SessionService svc, HttpContext http, CancellationToken ct) =>
            ToResult(await svc.SubmitEvidenceAsync(req, Actor(http), ct), created: true)).WithName("TaskSubmitEvidence");

        return routes;
    }

    private static string? Actor(HttpContext http) => http.User.Identity?.Name;

    private static IResult ToResult(ToolOutcome<object> outcome, bool created = false)
    {
        if (outcome.IsOk)
            return created ? Results.Json(outcome.Value, statusCode: 201) : Results.Ok(outcome.Value);
        return Error(outcome.Error!.Code, outcome.Error.Message, outcome.Error.HttpStatus, outcome.Error.Retryable);
    }

    private static IResult Error(string code, string message, int status, bool retryable = false) =>
        Results.Json(new { error = new { code, message, retryable } }, statusCode: status);

    private static async Task<IResult> ListSessions(
        IAtlasConnectionFactory factory, string? task, string? status, CancellationToken ct)
    {
        using var conn = factory.Open();
        var rows = await conn.QueryAsync<SessionRow>(new CommandDefinition($"""
            {SessionRow.SelectColumns}
            WHERE (@task::text IS NULL OR task = @task)
              AND (@status::text IS NULL OR status = @status)
            ORDER BY started_at DESC
            LIMIT 200;
            """, new { task, status }, cancellationToken: ct));
        return Results.Ok(new { items = rows.Select(r => r.Materialize()).ToList(), next_cursor = (string?)null });
    }

    private static async Task<IResult> GetSession(string id, IAtlasConnectionFactory factory, CancellationToken ct)
    {
        using var conn = factory.Open();
        var row = await conn.QuerySingleOrDefaultAsync<SessionRow>(new CommandDefinition(
            $"{SessionRow.SelectColumns} WHERE id = @id;", new { id }, cancellationToken: ct));
        return row is null
            ? Error("E_NOT_FOUND", $"session {id} not found", 404)
            : Results.Ok(row.Materialize());
    }

    private static async Task<IResult> GetActivity(string id, IAtlasConnectionFactory factory, CancellationToken ct)
    {
        using var conn = factory.Open();
        var exists = await conn.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT 1 FROM agent_session WHERE id = @id;", new { id }, cancellationToken: ct));
        if (exists is null) return Error("E_NOT_FOUND", $"session {id} not found", 404);

        var rows = await conn.QueryAsync<ActivityRow>(new CommandDefinition("""
            SELECT id, session, at, kind, payload::text AS payload
            FROM session_activity WHERE session = @id ORDER BY seq LIMIT 200;
            """, new { id }, cancellationToken: ct));
        return Results.Ok(new { items = rows.Select(r => r.Materialize()).ToList(), next_cursor = (string?)null });
    }

    private static async Task<IResult> GetEvidence(string id, IAtlasConnectionFactory factory, CancellationToken ct)
    {
        using var conn = factory.Open();
        var body = await conn.ExecuteScalarAsync<string?>(new CommandDefinition("""
            SELECT e.body::text FROM verification_evidence e
            JOIN agent_session s ON s.verification_evidence = e.id
            WHERE s.id = @id;
            """, new { id }, cancellationToken: ct));
        return body is null
            ? Error("E_NOT_FOUND", $"session {id} has no verification evidence", 404)
            : Results.Content(body, "application/json");
    }
}
