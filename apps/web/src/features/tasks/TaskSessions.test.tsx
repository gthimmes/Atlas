import { render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { TaskSessions } from './TaskSessions.js';

const session = (over: Record<string, unknown>) => ({
  id: 'sess_1',
  agent_identity: 'agt_be',
  status: 'active',
  verification_evidence: null,
  ...over,
});

function stubApi(routes: Record<string, unknown>) {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input);
      const body = routes[path];
      return body === undefined
        ? new Response(JSON.stringify({ error: { code: 'E_NOT_FOUND', message: 'nope' } }), {
            status: 404,
          })
        : new Response(JSON.stringify(body), { status: 200 });
    }),
  );
}

afterEach(() => vi.unstubAllGlobals());

describe('TaskSessions', () => {
  it('says so when no agent has worked the task', async () => {
    stubApi({ '/v1/sessions?task=task_1': { items: [], next_cursor: null } });

    render(<TaskSessions taskId="task_1" />);

    expect(await screen.findByTestId('task-sessions-empty')).toBeInTheDocument();
  });

  it('shows each session with its status', async () => {
    stubApi({
      '/v1/sessions?task=task_1': {
        items: [
          session({ id: 'sess_2', status: 'active' }),
          session({ id: 'sess_1', status: 'stale' }),
        ],
        next_cursor: null,
      },
    });

    render(<TaskSessions taskId="task_1" />);

    const rows = await screen.findAllByTestId('task-session');
    expect(rows.map((r) => r.getAttribute('data-status'))).toEqual(['active', 'stale']);
    expect(screen.queryByTestId('task-session-evidence')).not.toBeInTheDocument();
  });

  it('summarizes evidence: pass rate and escalated deviations', async () => {
    stubApi({
      '/v1/sessions?task=task_1': {
        items: [session({ status: 'awaiting_input', verification_evidence: 'ev_1' })],
        next_cursor: null,
      },
      '/v1/sessions/sess_1/evidence': {
        id: 'ev_1',
        self_assessment: [
          { criterion: 'ac_1', status: 'passing' },
          { criterion: 'ac_2', status: 'passing' },
          { criterion: 'ac_3', status: 'flaky' },
        ],
        deviations: [{ escalate: true }, { escalate: false }],
      },
    });

    render(<TaskSessions taskId="task_1" />);

    await waitFor(() =>
      expect(screen.getByTestId('task-session-evidence')).toHaveTextContent(
        'Evidence: 2/3 criteria passing · 1 escalated deviation',
      ),
    );
    expect(screen.getByTestId('task-session-status')).toHaveTextContent('awaiting input');
  });
});
