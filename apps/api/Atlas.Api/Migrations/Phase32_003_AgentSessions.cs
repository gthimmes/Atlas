using FluentMigrator;

namespace Atlas.Api.Migrations;

// Phase 3.2: agent sessions (schema.ts §4.4), their activity feed, and
// verification evidence (§4.5, decisions.md §3). `agent_session.budget`
// is the effective ceiling for this run (session.start payload, falling
// back to task.agent_budget); it is enforcement state, not part of the
// AgentSession wire shape.
[Migration(202612120001, "Agent sessions, activity, verification evidence")]
public sealed class Phase32_003_AgentSessions : Migration
{
    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE agent_session (
              id                     TEXT PRIMARY KEY,
              workspace              TEXT NOT NULL REFERENCES workspace(id),
              agent_identity         TEXT NOT NULL REFERENCES agent_identity(id),
              accountable_human      TEXT NOT NULL REFERENCES atlas_user(id),
              task                   TEXT REFERENCES task(id) ON DELETE CASCADE,
              parent_session         TEXT REFERENCES agent_session(id),
              model                  TEXT NOT NULL,
              tools_available        JSONB NOT NULL DEFAULT '[]'::jsonb,
              skills                 JSONB NOT NULL DEFAULT '[]'::jsonb,
              mcp_endpoints          JSONB NOT NULL DEFAULT '[]'::jsonb,
              context_budget         JSONB NOT NULL,
              budget                 JSONB,
              cost_acu               DOUBLE PRECISION NOT NULL DEFAULT 0,
              started_at             TIMESTAMPTZ NOT NULL DEFAULT now(),
              last_heartbeat         TIMESTAMPTZ NOT NULL DEFAULT now(),
              completed_at           TIMESTAMPTZ,
              sub_agents             JSONB NOT NULL DEFAULT '[]'::jsonb,
              activity_count         INTEGER NOT NULL DEFAULT 0,
              status                 TEXT NOT NULL
                CHECK (status IN ('pending','active','awaiting_input','error','complete','stale')),
              error                  JSONB,
              emitted_decisions      JSONB NOT NULL DEFAULT '[]'::jsonb,
              verification_evidence  TEXT
            );
        """);
        Execute.Sql("CREATE INDEX agent_session_task_idx ON agent_session(task);");
        Execute.Sql("CREATE INDEX agent_session_status_idx ON agent_session(status);");

        Execute.Sql("""
            CREATE TABLE session_activity (
              seq      BIGSERIAL PRIMARY KEY,
              id       TEXT NOT NULL UNIQUE,
              session  TEXT NOT NULL REFERENCES agent_session(id) ON DELETE CASCADE,
              at       TIMESTAMPTZ NOT NULL DEFAULT now(),
              kind     TEXT NOT NULL,
              payload  JSONB NOT NULL DEFAULT '{}'::jsonb
            );
        """);
        Execute.Sql("CREATE INDEX session_activity_session_idx ON session_activity(session, seq);");

        Execute.Sql("""
            CREATE TABLE verification_evidence (
              id            TEXT PRIMARY KEY,
              session       TEXT NOT NULL REFERENCES agent_session(id) ON DELETE CASCADE,
              task          TEXT NOT NULL REFERENCES task(id) ON DELETE CASCADE,
              submitted_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
              all_passing   BOOLEAN NOT NULL,
              body          JSONB NOT NULL
            );
        """);
        Execute.Sql("CREATE INDEX verification_evidence_session_idx ON verification_evidence(session);");
    }

    public override void Down()
    {
        Execute.Sql("DROP TABLE IF EXISTS verification_evidence CASCADE;");
        Execute.Sql("DROP TABLE IF EXISTS session_activity CASCADE;");
        Execute.Sql("DROP TABLE IF EXISTS agent_session CASCADE;");
    }
}
