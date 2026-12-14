# Atlas

A spec-native workspace where humans and agents collaborate on software
projects as equal first-class actors. Built against the handoff in this
repo.

## Current state

- **Phase 0** (foundations) — monorepo scaffolding, CI, three-tier test
  harness, schema codegen, fixture seed.
- **Phase 1** (spec viewer + editor) — event-sourced spec aggregate,
  `decisions.md §1` readiness formula, section-scoped `spec.propose_edit`,
  SSE on readiness changes, Spec Editor + read-only Work Graph surfaces.
- **Phase 2** (tasks + interactive graph) — task CRUD via tools, legal
  state-machine transitions, readiness-gated spawn, react-flow Work Graph
  with `blocks` edges + 7-day time scrubber, Task detail panel.
- **Phase 3.1** (MCP endpoint + first real agent) — `workspace://` MCP
  server at `/mcp` (resources + `spec.propose_edit` / `task.create` /
  `task.update` tools) behind agent bearer tokens; the `readiness-lifter`
  demo agent connects over MCP and lifts a gated spec past threshold while
  the Spec Editor updates live (`make demo-agent`). This is build-order
  M2's exit criterion.
- **Phase 3.2** (agent sessions + evidence + SDK) — the session
  lifecycle (`session.start` → `task.claim` → `session.heartbeat` →
  `task.submit_evidence` → `session.complete`) over MCP and HTTP, with
  trust-tier × risk claim checks, stale detection after three missed
  heartbeats, wall-clock budgets, and `decisions.md §3` evidence rules;
  `@atlas/agent-sdk` wraps it (`connectSession`); the `task-runner` demo
  agent works a task end to end while the task panel follows along
  (`make demo-session`). This is build-order M3's exit criterion, minus
  the Agent Run Panel surface.
- **Phase 3.3+** — Agent Run Panel (activity SSE, elicitations), OAuth
  2.1 + PKCE (OpenIddict), morning digest. Not built yet.

## Quick start

```sh
make install   # install Node + .NET deps (first time only)
make db-up     # start Postgres in Docker
make seed      # run migrations + load fixtures/ into the db
make dev-api   # terminal 1: run the API with hot reload
make dev-web   # terminal 2: run the web UI
make test      # unit + integration + playback (Playwright)
```

Migrations run as part of `make seed`. After pulling a change that adds
one, re-run it (this resets the dev database to the fixtures).

Then open http://localhost:5173.

## Repository layout

```
.
├── atlas-spec.md          authoritative · product spec
├── api-contract.md        authoritative · MCP + HTTP surface
├── decisions.md           authoritative · binding rulings
├── build-order.md         authoritative · milestone plan
├── schema.ts              authoritative · 11 primitives
├── fixtures/              seed data (Meridian Payments scenario)
├── docs/design/           illustrative · prototype + low-fi + design canvas
├── packages/
│   ├── schema/            Zod validators + inferred TS types
│   ├── agent-sdk/         @atlas/agent-sdk — session lifecycle over MCP
│   └── schema-codegen/    ts-morph → apps/api/Atlas.Api/Generated/Schema.g.cs
├── apps/
│   ├── api/               ASP.NET Core 10 minimal API, Dapper + Postgres
│   │   ├── Atlas.Api/       domain, endpoints, MCP server, event log, projections
│   │   └── Atlas.Api.Tests/ xUnit + FluentAssertions + Testcontainers
│   ├── agents/
│   │   ├── readiness-lifter/  demo MCP agent (mock + Claude drafting)
│   │   └── task-runner/       demo SDK agent (full session, simulated work)
│   ├── web/               Vite + React 18 + TS + @xyflow/react
│   └── e2e/               Playwright (Chromium + WebKit)
├── Atlas.slnx             dotnet solution (slnx format)
├── pnpm-workspace.yaml    TS workspaces
├── docker-compose.yml     Postgres 16
└── Makefile               cross-stack orchestration
```

A shared `packages/ui-tokens` lands with its consumers in a later
phase. Web UI tokens currently live in `apps/web/src/tokens.css`.

## Handoff reading order

The authoritative docs at the repo root are binding. The original
design handoff brief (illustrative) lives in `docs/design/`:

1. `atlas-spec.md` — product spec + §13 open questions (all resolved in decisions.md)
2. `decisions.md` — binding rulings
3. `schema.ts` — canonical types
4. `api-contract.md` — endpoint + tool contract
5. `build-order.md` — milestone plan
6. `docs/design/prototype/Atlas.html` — clickable hi-fi prototype
7. `docs/design/Atlas Handoff.html` — low-fi + states
8. `fixtures/` — seed data

## Stack

- **Backend:** C# / .NET 10, ASP.NET Core minimal APIs, Dapper + Npgsql,
  FluentMigrator, Serilog, native SSE. MCP server via the official
  ModelContextProtocol .NET SDK (stateless streamable HTTP). OpenIddict
  OAuth lands in a later Phase 3 slice.
- **Frontend:** Vite + React 18 + TypeScript strict, `@xyflow/react` for
  the Work Graph, Zustand for local state (adopted as needed), plain CSS
  variables for theming.
- **SDK:** TypeScript, `@atlas/agent-sdk` (workspace package; not
  published to npm/PyPI yet).
- **DB:** Postgres 16, event-sourced `event_log` + projected read-model
  tables. Every mutation appends an event and updates the read model in a
  single transaction.
- **Tests:** xUnit + FluentAssertions + Testcontainers on the backend
  (unit + integration); Vitest + Testing Library on the TS side; Playwright
  Chromium + WebKit for playback. Traces retained on failure.
- **Schema flow:** `schema.ts` is the source of truth; ts-morph regenerates
  C# records into `apps/api/Atlas.Api/Generated/`; CI runs a drift check.

## Live endpoints

- `GET /v1/health`, `GET /v1/health/db`
- `GET /v1/specs`, `GET /v1/specs/{id}`, `GET /v1/specs/{id}/readiness`
  (JSON or `text/event-stream` for live updates)
- `GET /v1/tasks`, `GET /v1/tasks/{id}`
- `POST /v1/tools/spec.propose_edit` — section-scoped patches
- `POST /v1/tools/task.create` — rejects with `E_POLICY_DENIED` on gated spec
- `POST /v1/tools/task.update` — enforces state-machine transitions
- `GET /v1/sessions?task=…&status=…`, `GET /v1/sessions/{id}`,
  `GET /v1/sessions/{id}/activity`, `GET /v1/sessions/{id}/evidence`
- `POST /v1/tools/session.start`, `session.heartbeat`, `session.complete`,
  `task.claim`, `task.submit_evidence` — HTTP twins of the MCP tools

## MCP endpoint (Phase 3.1)

`/mcp` hosts the `workspace://` MCP server (streamable HTTP, stateless).
Agents authenticate with bearer tokens (`Authorization: Bearer atk_*`);
the seeder issues deterministic dev tokens per fixture agent
(`atk_dev_<agent_id>`, e.g. `atk_dev_agt_be`) — local only, replaced by
OAuth 2.1 + PKCE in a later slice. The `/v1` HTTP surface stays open for
the web UI until then.

- **Resources:** `workspace://specs`, `workspace://specs/{id}`,
  `workspace://specs/{id}/readiness`, `workspace://tasks`,
  `workspace://tasks/{id}`, `workspace://sessions/{id}`,
  `workspace://sessions/{id}/activity`
- **Tools:** `spec.propose_edit`, `task.create`, `task.update`,
  `session.start`, `task.claim`, `session.heartbeat`,
  `task.submit_evidence`, `session.complete` — same domain services as
  the HTTP tools; tool failures return `isError: true` with an
  `E_*`-prefixed message (`E_POLICY_DENIED`, `E_NOT_FOUND`,
  `E_SCHEMA_MISMATCH`, `E_CONFLICT`, `E_SESSION_STALE`,
  `E_BUDGET_EXCEEDED`)
- Mutations through MCP are attributed to the token's agent identity in
  the event log and the spec's `actor_summary`.

**Demo:** `make demo-agent` creates a draft spec and the
`readiness-lifter` agent lifts it past threshold 70 over MCP while you
watch the score climb in the Spec Editor (SSE). With `ANTHROPIC_API_KEY`
set the sections are drafted by Claude; without it a deterministic mock
drafter is used (same code path the Playwright playback suite drives).

## Agent sessions + SDK (Phase 3.2)

A session is one agent working one task. `@atlas/agent-sdk` wraps the
lifecycle:

```ts
import { connectSession } from '@atlas/agent-sdk';

const session = await connectSession({ token, taskId }); // start + claim; heartbeats every 30s
const spec = await session.spec(); // acceptance criteria to satisfy
// … do the work …
await session.submitEvidence(evidence); // must self-assess every criterion
await session.complete(); // task → review
await session.close();
```

Every call can throw `AtlasSdkError` with a contract `code`. What the
server enforces:

- **Start:** the task needs `approved_by`, must not be done/cancelled,
  and can hold one live session (`E_CONFLICT` otherwise).
- **Claim:** trust tier × task risk — green: any tier; amber: L1+; red:
  L2. Tiers come from the agent's `trust_history` for the spec's project
  (none ⇒ L0). The contract names these inputs but not the matrix; this
  is the v1 rule (`Domain/TrustRules.cs`).
- **Liveness:** three missed 30s heartbeats flip the session to `stale`
  and free the task; later calls fail with `E_SESSION_STALE`. A
  wall-clock budget overrun ends it as `error` (`E_BUDGET_EXCEEDED`).
- **Evidence** (`decisions.md §3`): at least one test added or modified,
  at least one diff cluster, and a self-assessment for every acceptance
  criterion on the parent spec. Any non-passing criterion parks the
  session in `awaiting_input`; it cannot complete.
- **Complete:** moves the task to `review` for a human.

Not enforced yet: ACU cost accounting (no tool has a cost), and the
evidence rules that depend on task kind (recordings for UI work,
benchmarks for performance constraints). The SDK does not yet expose
`bundle()`, `recordDecision()`, `elicit()`, `spawnSubagent()` or
`subscribe()` — their server side is not built.

**Demo:** `make demo-session` creates a ready task and the `task-runner`
agent works it through a full session while the task's panel in the Work
Graph follows along. The agent's work and evidence are simulated and
labelled as such; the lifecycle and policy checks are real.
