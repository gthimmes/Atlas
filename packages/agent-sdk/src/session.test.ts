import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { AtlasSdkError, parseToolError } from './errors.js';
import { openSession, type EvidenceInput } from './session.js';
import type { WorkspaceClient } from './transport.js';

interface Call {
  name: string;
  args: Record<string, unknown>;
}

/** In-memory stand-in for the MCP endpoint: records calls, lets a test script failures. */
function fakeWorkspace(overrides: Record<string, (args: Record<string, unknown>) => unknown> = {}) {
  const calls: Call[] = [];
  const reads: string[] = [];
  const handlers: Record<string, (args: Record<string, unknown>) => unknown> = {
    'session.start': () => ({ id: 'sess_1', status: 'pending' }),
    'task.claim': () => ({ id: 'task_1', status: 'in_flight', delegated_to: 'sess_1' }),
    'session.heartbeat': () => ({ ok: true }),
    'task.submit_evidence': () => ({ id: 'ev_1', session: 'sess_1', task: 'task_1' }),
    'session.complete': () => ({ id: 'sess_1', status: 'complete' }),
    'spec.propose_edit': () => ({ id: 'spec_1', version: 2 }),
    ...overrides,
  };
  const client: WorkspaceClient = {
    async callTool<T>(name: string, args: Record<string, unknown>) {
      calls.push({ name, args });
      const handler = handlers[name];
      if (!handler) throw new AtlasSdkError('E_NOT_FOUND', `no tool ${name}`);
      return handler(args) as T;
    },
    async readResource<T>(uri: string) {
      reads.push(uri);
      if (uri.startsWith('workspace://tasks/')) return { id: 'task_1', parent_spec: 'spec_1' } as T;
      if (uri.startsWith('workspace://specs/')) return { id: 'spec_1', acceptance: [] } as T;
      return { id: 'sess_1', status: 'active' } as T;
    },
    close: vi.fn(async () => {}),
  };
  return { client, calls, reads, names: () => calls.map((c) => c.name) };
}

const evidence: EvidenceInput = {
  tests_added: [{ repo: 'acme/app@main', path: 'tests/a.test.ts', symbol: null, generated: true }],
  diff_clusters: [],
  self_assessment: [],
};

beforeEach(() => vi.useFakeTimers());
afterEach(() => vi.useRealTimers());

describe('openSession', () => {
  it('starts the session then claims the task with it', async () => {
    const ws = fakeWorkspace();

    const session = await openSession(ws.client, {
      taskId: 'task_1',
      budget: { acuCeiling: 500, wallClockCeilingSec: 3600 },
      skills: ['@skill/test-first'],
    });

    expect(session.id).toBe('sess_1');
    expect(ws.calls).toEqual([
      {
        name: 'session.start',
        args: {
          task: 'task_1',
          budget: { acu_ceiling: 500, wall_clock_ceiling_sec: 3600 },
          skills: ['@skill/test-first'],
        },
      },
      { name: 'task.claim', args: { task: 'task_1', as: 'sess_1' } },
    ]);
  });

  it('surfaces a refused claim as AtlasSdkError and never heartbeats', async () => {
    const ws = fakeWorkspace({
      'task.claim': () => {
        throw new AtlasSdkError(
          'E_POLICY_DENIED',
          'agent trust tier L0 cannot claim a red-risk task',
        );
      },
    });

    await expect(openSession(ws.client, { taskId: 'task_1' })).rejects.toMatchObject({
      code: 'E_POLICY_DENIED',
    });
    await vi.advanceTimersByTimeAsync(120_000);
    expect(ws.names()).not.toContain('session.heartbeat');
  });

  it('heartbeats every 30s by default', async () => {
    const ws = fakeWorkspace();
    await openSession(ws.client, { taskId: 'task_1' });

    await vi.advanceTimersByTimeAsync(29_000);
    expect(ws.names()).not.toContain('session.heartbeat');
    await vi.advanceTimersByTimeAsync(61_000);
    expect(ws.names().filter((n) => n === 'session.heartbeat')).toHaveLength(3);
  });

  it('reads the parent spec through the task', async () => {
    const ws = fakeWorkspace();
    const session = await openSession(ws.client, { taskId: 'task_1' });

    expect((await session.spec()).id).toBe('spec_1');
    expect(ws.reads).toEqual(['workspace://tasks/task_1', 'workspace://specs/spec_1']);
  });

  it('completes with the latest submitted evidence and stops heartbeating', async () => {
    const ws = fakeWorkspace();
    const session = await openSession(ws.client, { taskId: 'task_1', heartbeatIntervalMs: 1000 });

    const stored = await session.submitEvidence(evidence);
    expect(stored.id).toBe('ev_1');
    const done = await session.complete();

    expect(done.status).toBe('complete');
    expect(ws.calls.at(-1)).toEqual({
      name: 'session.complete',
      args: { session: 'sess_1', evidence_id: 'ev_1' },
    });
    await vi.advanceTimersByTimeAsync(10_000);
    expect(ws.names()).not.toContain('session.heartbeat');
  });

  it('refuses to complete before any evidence exists', async () => {
    const ws = fakeWorkspace();
    const session = await openSession(ws.client, { taskId: 'task_1' });

    await expect(session.complete()).rejects.toMatchObject({ code: 'E_SCHEMA_MISMATCH' });
    expect(ws.names()).not.toContain('session.complete');
  });

  it('reports a stale session once, stops heartbeating, and fails later calls fast', async () => {
    let stale = false;
    const ws = fakeWorkspace({
      'session.heartbeat': () => {
        if (stale) throw new AtlasSdkError('E_SESSION_STALE', 'session sess_1 is stale');
        return { ok: true };
      },
    });
    const session = await openSession(ws.client, { taskId: 'task_1', heartbeatIntervalMs: 1000 });
    const lost = vi.fn();
    session.onSessionLost(lost);

    await vi.advanceTimersByTimeAsync(1000);
    expect(lost).not.toHaveBeenCalled();

    stale = true;
    await vi.advanceTimersByTimeAsync(5000);

    expect(lost).toHaveBeenCalledTimes(1);
    expect(lost.mock.calls[0]![0]).toMatchObject({ code: 'E_SESSION_STALE' });
    expect(ws.names().filter((n) => n === 'session.heartbeat')).toHaveLength(2);

    const before = ws.calls.length;
    await expect(session.submitEvidence(evidence)).rejects.toMatchObject({
      code: 'E_SESSION_STALE',
    });
    expect(ws.calls).toHaveLength(before);
  });

  it('keeps heartbeating through transient failures', async () => {
    let failures = 2;
    const ws = fakeWorkspace({
      'session.heartbeat': () => {
        if (failures-- > 0) throw new AtlasSdkError('E_MCP_TIMEOUT', 'network blip', true);
        return { ok: true };
      },
    });
    const session = await openSession(ws.client, { taskId: 'task_1', heartbeatIntervalMs: 1000 });
    const lost = vi.fn();
    session.onSessionLost(lost);

    await vi.advanceTimersByTimeAsync(4000);

    expect(lost).not.toHaveBeenCalled();
    expect(ws.names().filter((n) => n === 'session.heartbeat')).toHaveLength(4);
  });

  it('close stops heartbeats and disconnects without completing', async () => {
    const ws = fakeWorkspace();
    const session = await openSession(ws.client, { taskId: 'task_1', heartbeatIntervalMs: 1000 });

    await session.close();
    await vi.advanceTimersByTimeAsync(5000);

    expect(ws.client.close).toHaveBeenCalledTimes(1);
    expect(ws.names()).toEqual(['session.start', 'task.claim']);
  });
});

describe('parseToolError', () => {
  it('prefers the JSON envelope', () => {
    const err = parseToolError(
      'E_POLICY_DENIED: nope\n{"error":{"code":"E_POLICY_DENIED","message":"nope","retryable":false}}',
    );
    expect(err).toMatchObject({ code: 'E_POLICY_DENIED', message: 'nope', retryable: false });
  });

  it('falls back to the E_* prefix', () => {
    expect(parseToolError('MCP error -32603: E_NOT_FOUND: session sess_x not found')).toMatchObject(
      {
        code: 'E_NOT_FOUND',
        message: 'session sess_x not found',
      },
    );
  });

  it('treats anything else as a retryable transport failure', () => {
    expect(parseToolError('socket hang up')).toMatchObject({
      code: 'E_MCP_TIMEOUT',
      retryable: true,
    });
  });
});
