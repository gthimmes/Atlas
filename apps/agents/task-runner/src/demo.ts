import { runTask } from './runner.js';

// `make demo-session` — the build-order M3 demo, one command: creates a
// ready task on the first spawnable spec, prints where to watch it, then
// an agent works it through a full session (start → claim → evidence →
// complete) while you watch the task panel. The work is simulated.

const api = process.env['ATLAS_API_URL'] ?? 'http://localhost:5179';
const web = process.env['ATLAS_WEB_URL'] ?? 'http://localhost:5173';
const token = process.env['ATLAS_AGENT_TOKEN'] ?? 'atk_dev_agt_be';

async function call(path: string, body?: unknown): Promise<any> {
  const res = await fetch(`${api}${path}`, {
    ...(body === undefined
      ? {}
      : {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(body),
        }),
  });
  if (!res.ok) {
    throw new Error(
      `${path} → ${res.status} ${await res.text()}; is the API running? (make dev-api)`,
    );
  }
  return res.json();
}

const specs: Array<{
  id: string;
  title: string;
  owner: string;
  readiness_breakdown: { gated: boolean };
}> = (await call('/v1/specs')).items;
const spec = specs.find((s) => !s.readiness_breakdown.gated);
if (!spec) {
  throw new Error(
    'No spec is past the readiness gate. Run `make seed` or `make demo-agent` first.',
  );
}

const { id: taskId } = await call('/v1/tools/task.create', {
  spec: spec.id,
  title: `Demo: agent-run task (${new Date().toISOString().slice(0, 16)})`,
  description: 'Created by make demo-session. The agent simulates the work.',
  assignee: spec.owner,
});
await call('/v1/tools/task.update', { task: taskId, status: 'ready' });

console.log();
console.log(`  Created ready task ${taskId} on "${spec.title}".`);
console.log(`  Watch it live: ${web}  → Work graph → click the task → "Agent sessions"`);
console.log();

// Give the human a moment to get the task open in the browser.
await new Promise((r) => setTimeout(r, 5000));

const session = await runTask({
  apiBase: api,
  token,
  taskId,
  pauseMs: 2500,
  log: (line) => console.log(`  [agent] ${line}`),
});
console.log();
console.log(`  Session ${session.id} finished ${session.status}. The task is now in review.`);
