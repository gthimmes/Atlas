using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Auth;
using Atlas.Api.Domain;
using Atlas.Api.Infrastructure;
using Dapper;
using FluentAssertions;
using FluentMigrator.Runner;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Atlas.Api.Tests.Integration;

/// <summary>
/// Agent session lifecycle end-to-end over MCP: start → claim → heartbeat →
/// submit evidence → complete, plus every gate on the way (approval,
/// trust tier × risk, evidence sufficiency, staleness, budget, ownership).
/// This is build-order M3's exit criterion at the API level.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SessionLifecycleIntegrationTests(AtlasApiFactory factory) : IClassFixture<AtlasApiFactory>, IAsyncLifetime
{
    private const string L1Token = "atk_test_session_l1_token";
    private const string L0Token = "atk_test_session_l0_token";

    public async Task InitializeAsync()
    {
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();

        using var conn = scope.ServiceProvider.GetRequiredService<IAtlasConnectionFactory>().Open();
        using var tx = conn.BeginTransaction();

        foreach (var t in new[] { "agent_token", "task", "spec", "agent_identity", "atlas_user", "project", "workspace", "event_log" })
            await conn.ExecuteAsync($"TRUNCATE TABLE {t} RESTART IDENTITY CASCADE;", transaction: tx);

        await conn.ExecuteAsync("""
            INSERT INTO workspace (id, name, slug, plan, acu_per_week, spec_sync, adr_sync)
            VALUES ('ws_test', 'Test', 'test', 'business', 12000,
                    '{"enabled":false,"repo":null,"path_prefix":""}'::jsonb,
                    '{"enabled":false,"repo":null,"path_prefix":""}'::jsonb);
            INSERT INTO project (id, workspace, slug, name) VALUES ('prj_test', 'ws_test', 'core', 'Core');
            INSERT INTO atlas_user (id, workspace, email, name, role)
                VALUES ('usr_test', 'ws_test', 'dev@test.co', 'Dev', 'admin');
            INSERT INTO agent_identity (id, workspace, handle, model, oauth_issuer, owner, approved, trust_history)
                VALUES ('agt_l1', 'ws_test', 'l1-agent', 'claude-fable-5', 'anthropic', 'usr_test', TRUE,
                        '[{"project":"prj_test","tier":"L1","promoted_at":"2026-01-01T00:00:00Z"}]'::jsonb);
            INSERT INTO agent_identity (id, workspace, handle, model, oauth_issuer, owner, approved)
                VALUES ('agt_l0', 'ws_test', 'l0-agent', 'claude-fable-5', 'anthropic', 'usr_test', TRUE);
            """, transaction: tx);

        await conn.ExecuteAsync("""
            INSERT INTO agent_token (id, agent, token_hash, label) VALUES
              ('tok_l1', 'agt_l1', @l1, 'l1'),
              ('tok_l0', 'agt_l0', @l0, 'l0');
            """, new { l1 = AgentTokens.Hash(L1Token), l0 = AgentTokens.Hash(L0Token) }, transaction: tx);

        // A ready (ungated) spec with two acceptance criteria.
        await conn.ExecuteAsync("""
            INSERT INTO spec (id, workspace, project, title, slug, status, version, head_sha,
                              acceptance, readiness_score, readiness_breakdown, owner, created_by)
            VALUES ('spec_run', 'ws_test', 'prj_test', 'Runnable spec', 'runnable', 'ready', 3,
                    '0000000000000000000000000000000000000000',
                    '[{"id":"ac_1","statement":"It works","test_type":"integration","status":"unverified"},
                      {"id":"ac_2","statement":"It keeps working","test_type":"property","status":"unverified"}]'::jsonb,
                    80,
                    '{"threshold":70,"gated":false,"score":80}'::jsonb,
                    'usr_test', 'usr_test');
            """, transaction: tx);

        await conn.ExecuteAsync("""
            INSERT INTO task (id, workspace, parent_spec, title, status, assignee, risk, proposed_by, approved_by) VALUES
              ('task_green',      'ws_test', 'spec_run', 'Green work',      'ready',    'usr_test', 'green', 'usr_test', 'usr_test'),
              ('task_amber',      'ws_test', 'spec_run', 'Amber work',      'ready',    'usr_test', 'amber', 'usr_test', 'usr_test'),
              ('task_red',        'ws_test', 'spec_run', 'Red work',        'ready',    'usr_test', 'red',   'usr_test', 'usr_test'),
              ('task_unapproved', 'ws_test', 'spec_run', 'Agent proposal',  'ready',    'usr_test', 'green', 'agt_l1',   NULL),
              ('task_proposed',   'ws_test', 'spec_run', 'Not ready yet',   'proposed', 'usr_test', 'green', 'usr_test', 'usr_test'),
              ('task_done',       'ws_test', 'spec_run', 'Already shipped', 'done',     'usr_test', 'green', 'usr_test', 'usr_test');
            """, transaction: tx);

        tx.Commit();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ─── helpers ───────────────────────────────────────────────────────

    private async Task<McpClient> ConnectAsync(string token = L1Token)
    {
        var httpClient = factory.CreateDefaultClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(httpClient.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
        }, httpClient);
        return await McpClient.CreateAsync(transport);
    }

    private static string Text(CallToolResult result) =>
        string.Join("", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> args)
    {
        var result = await client.CallToolAsync(tool, args);
        result.IsError.Should().NotBe(true, $"{tool} failed: {Text(result)}");
        return JsonDocument.Parse(Text(result)).RootElement.Clone();
    }

    private static async Task<string> CallExpectingErrorAsync(McpClient client, string tool, Dictionary<string, object?> args)
    {
        try
        {
            var result = await client.CallToolAsync(tool, args);
            result.IsError.Should().BeTrue($"expected {tool} to fail but it returned: {Text(result)}");
            return Text(result);
        }
        catch (McpException ex)
        {
            return ex.Message;
        }
    }

    private static async Task<string> StartAsync(McpClient client, string task) =>
        (await CallAsync(client, "session.start", new() { ["task"] = task })).GetProperty("id").GetString()!;

    private static async Task<string> StartAndClaimAsync(McpClient client, string task)
    {
        var session = await StartAsync(client, task);
        await CallAsync(client, "task.claim", new() { ["task"] = task, ["as"] = session });
        return session;
    }

    private static JsonElement Evidence(string ac2Status = "passing") => JsonSerializer.SerializeToElement(new
    {
        tests_added = new[] { new { repo = "acme/app@main", path = "tests/acceptance/ac_1.test.ts", symbol = "works", generated = true } },
        diff_clusters = new[]
        {
            new
            {
                intent = "Implement the green work",
                files = new[] { new { path = "src/work.ts", added = 42, removed = 3 } },
                commit_range = new { from = "1111111111111111111111111111111111111111", to = "2222222222222222222222222222222222222222" },
            },
        },
        self_assessment = new[]
        {
            new { criterion = "ac_1", status = "passing", rationale = "covered by ac_1.test.ts", evidence_refs = new[] { "tests/acceptance/ac_1.test.ts" } },
            new { criterion = "ac_2", status = ac2Status, rationale = "property test over 1k seeds", evidence_refs = Array.Empty<string>() },
        },
    });

    private async Task<T> DbAsync<T>(string sql, object? args = null)
    {
        using var scope = factory.Services.CreateScope();
        using var conn = scope.ServiceProvider.GetRequiredService<IAtlasConnectionFactory>().Open();
        return (await conn.ExecuteScalarAsync<T>(sql, args))!;
    }

    private async Task ExecAsync(string sql, object? args = null)
    {
        using var scope = factory.Services.CreateScope();
        using var conn = scope.ServiceProvider.GetRequiredService<IAtlasConnectionFactory>().Open();
        await conn.ExecuteAsync(sql, args);
    }

    // ─── discovery ─────────────────────────────────────────────────────

    [Fact]
    public async Task Handshake_advertises_session_tools_and_resources()
    {
        await using var client = await ConnectAsync();

        var tools = await client.ListToolsAsync();
        tools.Select(t => t.Name).Should().Contain(
            ["session.start", "session.heartbeat", "session.complete", "task.claim", "task.submit_evidence"]);

        var templates = await client.ListResourceTemplatesAsync();
        templates.Select(t => t.UriTemplate).Should().Contain(
            ["workspace://sessions/{id}", "workspace://sessions/{id}/activity"]);
    }

    // ─── the M3 exit criterion ─────────────────────────────────────────

    [Fact]
    public async Task Agent_completes_a_task_end_to_end_with_evidence()
    {
        await using var client = await ConnectAsync();

        var started = await CallAsync(client, "session.start", new()
        {
            ["task"] = "task_green",
            ["skills"] = new[] { "@skill/test-first" },
        });
        var session = started.GetProperty("id").GetString()!;
        started.GetProperty("status").GetString().Should().Be("pending");
        started.GetProperty("agent_identity").GetString().Should().Be("agt_l1");
        started.GetProperty("accountable_human").GetString().Should().Be("usr_test");
        started.GetProperty("model").GetString().Should().Be("claude-fable-5");
        started.GetProperty("skills")[0].GetString().Should().Be("@skill/test-first");

        var claimed = await CallAsync(client, "task.claim", new() { ["task"] = "task_green", ["as"] = session });
        claimed.GetProperty("status").GetString().Should().Be("in_flight");
        claimed.GetProperty("delegated_to").GetString().Should().Be(session);

        var beat = await CallAsync(client, "session.heartbeat", new() { ["session"] = session });
        beat.GetProperty("ok").GetBoolean().Should().BeTrue();
        beat.GetProperty("status").GetString().Should().Be("active");

        var evidence = await CallAsync(client, "task.submit_evidence", new()
        {
            ["task"] = "task_green",
            ["session"] = session,
            ["evidence"] = Evidence(),
        });
        var evidenceId = evidence.GetProperty("id").GetString()!;
        evidenceId.Should().StartWith("ev_");
        evidence.GetProperty("schema_version").GetInt32().Should().Be(1);
        evidence.GetProperty("session").GetString().Should().Be(session);
        evidence.GetProperty("benchmarks").GetArrayLength().Should().Be(0);

        var completed = await CallAsync(client, "session.complete", new() { ["session"] = session, ["evidence_id"] = evidenceId });
        completed.GetProperty("status").GetString().Should().Be("complete");
        completed.GetProperty("verification_evidence").GetString().Should().Be(evidenceId);
        completed.TryGetProperty("completed_at", out _).Should().BeTrue();

        // The task is handed to a human for review; delegation is over but remembered.
        var task = JsonDocument.Parse(
            string.Join("", (await client.ReadResourceAsync("workspace://tasks/task_green")).Contents
                .OfType<TextResourceContents>().Select(c => c.Text))).RootElement;
        task.GetProperty("status").GetString().Should().Be("review");
        task.TryGetProperty("delegated_to", out _).Should().BeFalse();
        task.GetProperty("delegation_history")[0].GetString().Should().Be(session);

        // Activity feed over MCP: claim, evidence, complete.
        var activity = JsonDocument.Parse(
            string.Join("", (await client.ReadResourceAsync($"workspace://sessions/{session}/activity")).Contents
                .OfType<TextResourceContents>().Select(c => c.Text))).RootElement;
        activity.GetProperty("items").EnumerateArray().Select(a => a.GetProperty("payload").GetProperty("tool").GetString())
            .Should().Equal("task.claim", "task.submit_evidence", "session.complete");

        // Everything is attributed to the token's agent in the event log.
        using var scope = factory.Services.CreateScope();
        using var conn = scope.ServiceProvider.GetRequiredService<IAtlasConnectionFactory>().Open();
        var events = (await conn.QueryAsync<(string kind, string actor)>(
            "SELECT kind, actor FROM event_log WHERE aggregate_id = @session OR aggregate_id = 'task_green' ORDER BY id;",
            new { session })).ToList();
        events.Select(e => e.kind).Should().Equal(
            "session.started", "task.delegated", "task.status_changed", "session.status_changed",
            "session.evidence_submitted", "session.status_changed", "task.status_changed", "task.delegation_ended");
        events.Should().AllSatisfy(e => e.actor.Should().Be("agt_l1"));

        // A closed session rejects further calls.
        (await CallExpectingErrorAsync(client, "session.heartbeat", new() { ["session"] = session }))
            .Should().Contain("E_POLICY_DENIED");
    }

    // ─── start gates ───────────────────────────────────────────────────

    [Fact]
    public async Task Start_requires_an_approved_open_existing_task()
    {
        await using var client = await ConnectAsync();

        (await CallExpectingErrorAsync(client, "session.start", new() { ["task"] = "task_unapproved" }))
            .Should().Contain("E_POLICY_DENIED").And.Contain("approved_by");
        (await CallExpectingErrorAsync(client, "session.start", new() { ["task"] = "task_done" }))
            .Should().Contain("E_POLICY_DENIED");
        (await CallExpectingErrorAsync(client, "session.start", new() { ["task"] = "task_nope" }))
            .Should().Contain("E_NOT_FOUND");
        (await CallExpectingErrorAsync(client, "session.start", new() { ["task"] = "not-a-task" }))
            .Should().Contain("E_SCHEMA_MISMATCH");
    }

    [Fact]
    public async Task Start_cannot_impersonate_another_agent()
    {
        await using var client = await ConnectAsync();

        (await CallExpectingErrorAsync(client, "session.start", new() { ["task"] = "task_green", ["agent"] = "agt_l0" }))
            .Should().Contain("E_POLICY_DENIED");
    }

    [Fact]
    public async Task Only_one_live_session_per_task()
    {
        await using var client = await ConnectAsync();
        await StartAsync(client, "task_green");

        (await CallExpectingErrorAsync(client, "session.start", new() { ["task"] = "task_green" }))
            .Should().Contain("E_CONFLICT");
    }

    // ─── claim gates ───────────────────────────────────────────────────

    [Fact]
    public async Task Claim_enforces_trust_tier_against_task_risk()
    {
        await using var l1 = await ConnectAsync();
        await using var l0 = await ConnectAsync(L0Token);

        // L1 may take amber but not red.
        var amber = await StartAsync(l1, "task_amber");
        (await CallAsync(l1, "task.claim", new() { ["task"] = "task_amber", ["as"] = amber }))
            .GetProperty("status").GetString().Should().Be("in_flight");

        var red = await StartAsync(l1, "task_red");
        (await CallExpectingErrorAsync(l1, "task.claim", new() { ["task"] = "task_red", ["as"] = red }))
            .Should().Contain("E_POLICY_DENIED").And.Contain("L1");

        // L0 (no trust history in the project) may take green only.
        var green = await StartAsync(l0, "task_green");
        (await CallAsync(l0, "task.claim", new() { ["task"] = "task_green", ["as"] = green }))
            .GetProperty("delegated_to").GetString().Should().Be(green);
    }

    [Fact]
    public async Task Claim_rejects_wrong_task_unready_task_and_foreign_session()
    {
        await using var l1 = await ConnectAsync();
        await using var l0 = await ConnectAsync(L0Token);

        var session = await StartAsync(l1, "task_green");

        (await CallExpectingErrorAsync(l1, "task.claim", new() { ["task"] = "task_amber", ["as"] = session }))
            .Should().Contain("E_POLICY_DENIED");
        (await CallExpectingErrorAsync(l0, "task.claim", new() { ["task"] = "task_green", ["as"] = session }))
            .Should().Contain("E_POLICY_DENIED").And.Contain("another agent");

        var proposed = await StartAsync(l1, "task_proposed");
        (await CallExpectingErrorAsync(l1, "task.claim", new() { ["task"] = "task_proposed", ["as"] = proposed }))
            .Should().Contain("E_POLICY_DENIED").And.Contain("proposed");
    }

    [Fact]
    public async Task Claim_is_idempotent_for_the_holding_session()
    {
        await using var client = await ConnectAsync();
        var session = await StartAndClaimAsync(client, "task_green");

        var again = await CallAsync(client, "task.claim", new() { ["task"] = "task_green", ["as"] = session });
        again.GetProperty("delegated_to").GetString().Should().Be(session);
        (await DbAsync<long>("SELECT count(*) FROM event_log WHERE kind = 'task.delegated';")).Should().Be(1);
    }

    // ─── evidence ──────────────────────────────────────────────────────

    [Fact]
    public async Task Insufficient_evidence_is_rejected_with_schema_mismatch()
    {
        await using var client = await ConnectAsync();
        var session = await StartAndClaimAsync(client, "task_green");

        var missingCriterion = JsonSerializer.SerializeToElement(new
        {
            tests_added = new[] { new { path = "tests/a.test.ts" } },
            diff_clusters = new[] { new { intent = "x", files = Array.Empty<object>() } },
            self_assessment = new[] { new { criterion = "ac_1", status = "passing", rationale = "ok" } },
        });
        (await CallExpectingErrorAsync(client, "task.submit_evidence", new()
        {
            ["task"] = "task_green",
            ["session"] = session,
            ["evidence"] = missingCriterion,
        })).Should().Contain("E_SCHEMA_MISMATCH").And.Contain("ac_2");

        (await DbAsync<long>("SELECT count(*) FROM verification_evidence;")).Should().Be(0);
    }

    [Fact]
    public async Task Evidence_before_claim_is_denied()
    {
        await using var client = await ConnectAsync();
        var session = await StartAsync(client, "task_green");

        (await CallExpectingErrorAsync(client, "task.submit_evidence", new()
        {
            ["task"] = "task_green",
            ["session"] = session,
            ["evidence"] = Evidence(),
        })).Should().Contain("E_POLICY_DENIED");
    }

    [Fact]
    public async Task Non_passing_criterion_parks_the_session_until_evidence_passes()
    {
        await using var client = await ConnectAsync();
        var session = await StartAndClaimAsync(client, "task_green");

        var failing = await CallAsync(client, "task.submit_evidence", new()
        {
            ["task"] = "task_green",
            ["session"] = session,
            ["evidence"] = Evidence(ac2Status: "failing"),
        });
        (await DbAsync<string>("SELECT status FROM agent_session WHERE id = @session;", new { session }))
            .Should().Be("awaiting_input");

        // decisions.md §3: cannot close as complete with a failing criterion.
        (await CallExpectingErrorAsync(client, "session.complete", new()
        {
            ["session"] = session,
            ["evidence_id"] = failing.GetProperty("id").GetString(),
        })).Should().Contain("E_POLICY_DENIED");

        var passing = await CallAsync(client, "task.submit_evidence", new()
        {
            ["task"] = "task_green",
            ["session"] = session,
            ["evidence"] = Evidence(),
        });
        (await DbAsync<string>("SELECT status FROM agent_session WHERE id = @session;", new { session }))
            .Should().Be("active");

        // The superseded evidence can no longer close the session.
        (await CallExpectingErrorAsync(client, "session.complete", new()
        {
            ["session"] = session,
            ["evidence_id"] = failing.GetProperty("id").GetString(),
        })).Should().Contain("E_CONFLICT");

        (await CallAsync(client, "session.complete", new()
        {
            ["session"] = session,
            ["evidence_id"] = passing.GetProperty("id").GetString(),
        })).GetProperty("status").GetString().Should().Be("complete");
    }

    [Fact]
    public async Task Complete_requires_evidence_from_this_session()
    {
        await using var client = await ConnectAsync();
        var session = await StartAndClaimAsync(client, "task_green");

        (await CallExpectingErrorAsync(client, "session.complete", new() { ["session"] = session, ["evidence_id"] = "ev_missing" }))
            .Should().Contain("E_NOT_FOUND");
    }

    // ─── staleness + budget ────────────────────────────────────────────

    [Fact]
    public async Task Missed_heartbeats_make_the_session_stale_and_free_the_task()
    {
        await using var client = await ConnectAsync();
        var session = await StartAndClaimAsync(client, "task_green");

        // 3 × 30s without a heartbeat.
        await ExecAsync("UPDATE agent_session SET last_heartbeat = now() - interval '91 seconds' WHERE id = @session;", new { session });

        (await CallExpectingErrorAsync(client, "session.heartbeat", new() { ["session"] = session }))
            .Should().Contain("E_SESSION_STALE");
        (await DbAsync<string>("SELECT status FROM agent_session WHERE id = @session;", new { session })).Should().Be("stale");
        (await DbAsync<string?>("SELECT delegated_to FROM task WHERE id = 'task_green';")).Should().BeNull();

        // Every further call on the stale session fails the same way.
        (await CallExpectingErrorAsync(client, "task.submit_evidence", new()
        {
            ["task"] = "task_green",
            ["session"] = session,
            ["evidence"] = Evidence(),
        })).Should().Contain("E_SESSION_STALE");

        // The task stays in_flight and a fresh session can pick it up.
        var retry = await StartAndClaimAsync(client, "task_green");
        var history = await DbAsync<string>("SELECT delegation_history::text FROM task WHERE id = 'task_green';");
        JsonDocument.Parse(history).RootElement.EnumerateArray().Select(e => e.GetString()).Should().Equal(session, retry);
    }

    [Fact]
    public async Task Sweeper_marks_silent_sessions_stale_and_attributes_it_to_system()
    {
        await using var client = await ConnectAsync();
        var silent = await StartAndClaimAsync(client, "task_green");
        var healthy = await StartAndClaimAsync(client, "task_amber");
        await ExecAsync("UPDATE agent_session SET last_heartbeat = now() - interval '5 minutes' WHERE id = @silent;", new { silent });

        var swept = await factory.Services.GetRequiredService<SessionService>().SweepStaleAsync(CancellationToken.None);

        swept.Should().Be(1);
        (await DbAsync<string>("SELECT status FROM agent_session WHERE id = @silent;", new { silent })).Should().Be("stale");
        (await DbAsync<string>("SELECT status FROM agent_session WHERE id = @healthy;", new { healthy })).Should().Be("active");
        (await DbAsync<string>(
            "SELECT actor_kind FROM event_log WHERE aggregate_id = @silent AND kind = 'session.status_changed' ORDER BY id DESC LIMIT 1;",
            new { silent })).Should().Be("system");
    }

    [Fact]
    public async Task A_stale_unswept_session_does_not_block_a_new_start()
    {
        await using var client = await ConnectAsync();
        var dead = await StartAsync(client, "task_green");
        await ExecAsync("UPDATE agent_session SET last_heartbeat = now() - interval '5 minutes' WHERE id = @dead;", new { dead });

        var fresh = await StartAsync(client, "task_green");

        fresh.Should().NotBe(dead);
        (await DbAsync<string>("SELECT status FROM agent_session WHERE id = @dead;", new { dead })).Should().Be("stale");
    }

    [Fact]
    public async Task Wall_clock_budget_ends_the_session_with_budget_exceeded()
    {
        await using var client = await ConnectAsync();
        var started = await CallAsync(client, "session.start", new()
        {
            ["task"] = "task_green",
            ["budget"] = new Dictionary<string, object?> { ["acu_ceiling"] = 100, ["wall_clock_ceiling_sec"] = 60 },
        });
        var session = started.GetProperty("id").GetString()!;
        await CallAsync(client, "task.claim", new() { ["task"] = "task_green", ["as"] = session });

        await ExecAsync("UPDATE agent_session SET started_at = now() - interval '2 minutes' WHERE id = @session;", new { session });

        (await CallExpectingErrorAsync(client, "session.heartbeat", new() { ["session"] = session }))
            .Should().Contain("E_BUDGET_EXCEEDED");
        (await DbAsync<string>("SELECT status FROM agent_session WHERE id = @session;", new { session })).Should().Be("error");
        (await DbAsync<string>("SELECT error->>'code' FROM agent_session WHERE id = @session;", new { session }))
            .Should().Be("E_BUDGET_EXCEEDED");
    }

    // ─── HTTP twin ─────────────────────────────────────────────────────

    [Fact]
    public async Task Http_surface_mirrors_the_session_tools_and_reads()
    {
        using var http = factory.CreateDefaultClient();
        http.DefaultRequestHeaders.Add("Authorization", $"Bearer {L1Token}");

        var start = await http.PostAsJsonAsync("/v1/tools/session.start", new { task = "task_green" });
        start.StatusCode.Should().Be(HttpStatusCode.Created);
        var session = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        (await http.PostAsJsonAsync("/v1/tools/session.start", new { task = "task_green" }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);

        var claim = await http.PostAsJsonAsync("/v1/tools/task.claim", new Dictionary<string, string> { ["task"] = "task_green", ["as"] = session });
        claim.StatusCode.Should().Be(HttpStatusCode.OK);

        var submit = await http.PostAsJsonAsync("/v1/tools/task.submit_evidence", new { task = "task_green", session, evidence = Evidence() });
        submit.StatusCode.Should().Be(HttpStatusCode.Created);
        var evidenceId = (await submit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        var complete = await http.PostAsJsonAsync("/v1/tools/session.complete", new { session, evidence_id = evidenceId });
        complete.StatusCode.Should().Be(HttpStatusCode.OK);

        // Reads are open for the web UI (no token).
        using var web = factory.CreateDefaultClient();
        var list = await web.GetFromJsonAsync<JsonElement>("/v1/sessions?task=task_green");
        list.GetProperty("items").GetArrayLength().Should().Be(1);
        list.GetProperty("items")[0].GetProperty("status").GetString().Should().Be("complete");

        (await web.GetFromJsonAsync<JsonElement>($"/v1/sessions/{session}")).GetProperty("activity_count").GetInt32().Should().Be(3);
        (await web.GetFromJsonAsync<JsonElement>($"/v1/sessions/{session}/activity")).GetProperty("items").GetArrayLength().Should().Be(3);
        (await web.GetFromJsonAsync<JsonElement>($"/v1/sessions/{session}/evidence")).GetProperty("id").GetString().Should().Be(evidenceId);

        (await web.GetAsync("/v1/sessions/sess_nope")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await web.GetAsync("/v1/sessions/sess_nope/evidence")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
