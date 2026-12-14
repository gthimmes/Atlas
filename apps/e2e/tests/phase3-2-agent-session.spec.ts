import { spawn } from 'node:child_process';
import * as path from 'node:path';
import { expect, test } from './_fixtures.js';

// Phase 3.2 playback — the M3 exit criterion at the API level, observed
// from the human side: a human opens a ready task and watches an agent
// (built on @atlas/agent-sdk, connected over MCP) work it through a full
// session — claim, verification evidence, complete — until the task
// lands in review. The human never touches the page after opening it.
//
// The agent's work is simulated (apps/agents/task-runner), so the suite
// is hermetic; what is real is every lifecycle call and policy gate.

const AGENT_DIR = path.resolve(import.meta.dirname, '../../agents/task-runner');
const API = process.env.ATLAS_API_URL ?? 'http://localhost:5179';

function runTaskAgent(taskId: string, extra = ''): Promise<number> {
  return new Promise((resolve, reject) => {
    // Single command string: avoids DEP0190 (shell:true + args array).
    // taskId is server-generated (task_[a-f0-9]+), not user input.
    const child = spawn(
      `pnpm exec tsx src/cli.ts --task ${taskId} --pause 1500 --api ${API} ${extra}`,
      { cwd: AGENT_DIR, shell: true, stdio: 'inherit' },
    );
    child.on('error', reject);
    child.on('exit', (code) => resolve(code ?? -1));
  });
}

test.describe('Phase 3.2 -- agent session works a task end to end', () => {
  test.describe.configure({ mode: 'serial' });

  async function readyTask(
    request: import('@playwright/test').APIRequestContext,
    title: string,
  ): Promise<string> {
    const created = await request.post(`${API}/v1/tools/task.create`, {
      data: { spec: 'spec_s142', title, assignee: 'usr_dani' },
    });
    expect(created.status()).toBe(201);
    const taskId: string = (await created.json()).id;
    const ready = await request.post(`${API}/v1/tools/task.update`, {
      data: { task: taskId, status: 'ready' },
    });
    expect(ready.ok()).toBe(true);
    return taskId;
  }

  async function openTask(page: import('@playwright/test').Page, taskId: string) {
    await page.goto('/');
    await page.evaluate(() => localStorage.setItem('atlas.view', 'graph'));
    await page.reload();
    await expect(page.getByTestId('work-graph')).toBeVisible();
    await page.getByTestId(`graph-task-${taskId}`).click();
    await expect(page.getByTestId('task-detail-panel')).toBeVisible();
  }

  test('human watches the session go active → evidence → complete', async ({ page, request }) => {
    test.setTimeout(120_000);

    const taskId = await readyTask(request, `Session playback ${Date.now()}`);
    await openTask(page, taskId);

    await expect(page.getByTestId('task-status-select')).toHaveValue('ready');
    await expect(page.getByTestId('task-sessions-empty')).toBeVisible();

    // The agent connects and works. No page interaction from here on.
    const agentExit = runTaskAgent(taskId);

    const session = page.getByTestId('task-session');
    await expect(session).toHaveAttribute('data-status', 'active', { timeout: 30_000 });
    await expect(session).toContainText('agt_be');
    await expect(page.getByTestId('task-status-select')).toHaveValue('in_flight');

    await expect(page.getByTestId('task-session-evidence')).toContainText('4/4 criteria passing', {
      timeout: 30_000,
    });

    await expect(session).toHaveAttribute('data-status', 'complete', { timeout: 30_000 });
    await expect(page.getByTestId('task-status-select')).toHaveValue('review');

    expect(await agentExit).toBe(0);

    // The task remembers who worked it, and delegation is over.
    const task = await (await request.get(`${API}/v1/tasks/${taskId}`)).json();
    expect(task.delegation_history).toHaveLength(1);
    expect(task.delegated_to ?? null).toBeNull();
  });

  test('a failing criterion parks the session awaiting human input', async ({ page, request }) => {
    test.setTimeout(120_000);

    const taskId = await readyTask(request, `Session needs a human ${Date.now()}`);
    await openTask(page, taskId);

    const agentExit = runTaskAgent(taskId, '--fail ac_2');

    const session = page.getByTestId('task-session');
    await expect(session).toHaveAttribute('data-status', 'awaiting_input', { timeout: 30_000 });
    await expect(page.getByTestId('task-session-evidence')).toContainText('3/4 criteria passing');
    // Not complete, so the task stays with the agent, not in review.
    await expect(page.getByTestId('task-status-select')).toHaveValue('in_flight');

    expect(await agentExit).toBe(1);
  });
});
