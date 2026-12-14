import { useEffect, useState } from 'react';
import type { AgentSession, VerificationEvidence } from '@atlas/schema';
import { getSessionEvidence, listSessions } from '../../lib/api.js';

interface Props {
  taskId: string;
  pollMs?: number;
}

type Evidence = Pick<VerificationEvidence, 'id' | 'self_assessment' | 'deviations'>;

const STATUS_COLOR: Record<AgentSession['status'], string> = {
  pending: 'var(--fg-2)',
  active: 'var(--signal-green)',
  awaiting_input: 'var(--signal-amber)',
  complete: 'var(--fg-1)',
  stale: 'var(--signal-red)',
  error: 'var(--signal-red)',
};

const STATUS_LABEL: Record<AgentSession['status'], string> = {
  pending: 'pending',
  active: 'active',
  awaiting_input: 'awaiting input',
  complete: 'complete',
  stale: 'stale',
  error: 'error',
};

/**
 * The agent sessions that have worked a task: who, in what state, and
 * what their verification evidence claims. Read-only; the full Agent Run
 * Panel (activity stream, elicitations) is a later slice.
 */
export function TaskSessions({ taskId, pollMs = 2000 }: Props) {
  const [sessions, setSessions] = useState<AgentSession[] | null>(null);
  const [evidence, setEvidence] = useState<Record<string, Evidence>>({});
  const [err, setErr] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    setSessions(null);
    setEvidence({});

    const load = async () => {
      try {
        const { items } = await listSessions({ task: taskId });
        if (cancelled) return;
        setSessions(items);
        setErr(null);

        const withEvidence = items.filter((s) => s.verification_evidence);
        const fetched = await Promise.all(
          withEvidence.map((s) =>
            getSessionEvidence(s.id).then(
              (e) => [s.id, e] as const,
              () => null,
            ),
          ),
        );
        if (cancelled) return;
        setEvidence(Object.fromEntries(fetched.filter((e) => e !== null)));
      } catch (e) {
        if (!cancelled) setErr((e as Error).message);
      }
    };

    void load();
    const timer = setInterval(() => void load(), pollMs);
    return () => {
      cancelled = true;
      clearInterval(timer);
    };
  }, [taskId, pollMs]);

  if (err && !sessions) return <span style={{ color: 'var(--signal-red)' }}>{err}</span>;
  if (!sessions) return <span style={{ color: 'var(--fg-3)' }}>Loading…</span>;
  if (sessions.length === 0) {
    return (
      <span data-testid="task-sessions-empty" style={{ color: 'var(--fg-3)' }}>
        No agent has worked this task yet.
      </span>
    );
  }

  return (
    <ul data-testid="task-sessions" style={{ listStyle: 'none', margin: 0, padding: 0 }}>
      {sessions.map((s) => {
        const ev = evidence[s.id];
        const passed = ev?.self_assessment.filter((a) => a.status === 'passing').length ?? 0;
        const escalated = ev?.deviations.filter((d) => d.escalate).length ?? 0;
        return (
          <li
            key={s.id}
            data-testid="task-session"
            data-session={s.id}
            data-status={s.status}
            style={{
              padding: 'var(--s-2) 0',
              borderBottom: '1px solid var(--line-1)',
              fontSize: 'var(--fs-13)',
            }}
          >
            <div style={{ display: 'flex', justifyContent: 'space-between', gap: 'var(--s-2)' }}>
              <span className="mono" style={{ fontSize: 11 }}>
                {s.agent_identity} · {s.id}
              </span>
              <span
                data-testid="task-session-status"
                className="mono"
                style={{ fontSize: 11, color: STATUS_COLOR[s.status] }}
              >
                {STATUS_LABEL[s.status]}
              </span>
            </div>
            {ev && (
              <div
                data-testid="task-session-evidence"
                style={{ marginTop: 2, color: 'var(--fg-2)', fontSize: 'var(--fs-11)' }}
              >
                Evidence: {passed}/{ev.self_assessment.length} criteria passing
                {escalated > 0 && (
                  <span style={{ color: 'var(--signal-amber)' }}>
                    {' '}
                    · {escalated} escalated deviation{escalated === 1 ? '' : 's'}
                  </span>
                )}
              </div>
            )}
            {s.error && (
              <div style={{ marginTop: 2, color: 'var(--signal-red)', fontSize: 'var(--fs-11)' }}>
                {s.error.message}
              </div>
            )}
          </li>
        );
      })}
    </ul>
  );
}
