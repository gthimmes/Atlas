import type { AgentSession, Spec, Task, VerificationEvidence } from '@atlas/schema';
import { AtlasSdkError } from './errors.js';
import { connectWorkspace, type WorkspaceClient } from './transport.js';

export interface ConnectSessionOptions {
  /** Agent bearer token (atk_*). */
  token: string;
  /** The task this process will work. One session at a time per process. */
  taskId: string;
  /** Atlas API origin. Defaults to $ATLAS_API_URL, then http://localhost:5179. */
  apiBase?: string;
  /** Budget override; the server falls back to the task's agent_budget. */
  budget?: { acuCeiling: number; wallClockCeilingSec: number };
  /** Skill refs, e.g. "@skill/test-first". */
  skills?: string[];
  /** Heartbeat cadence. The server marks a session stale after 3 missed 30s beats. */
  heartbeatIntervalMs?: number;
  /** Reported to the server as the MCP client name. */
  clientName?: string;
}

/** What the agent supplies; the server stamps id, session, task and submitted_at. */
export type EvidenceInput = Pick<VerificationEvidence, 'diff_clusters' | 'self_assessment'> &
  Partial<
    Pick<
      VerificationEvidence,
      'tests_added' | 'tests_modified' | 'benchmarks' | 'recordings' | 'deviations'
    >
  >;

export type SpecSection =
  | 'intent'
  | 'non_goals'
  | 'constraints'
  | 'acceptance'
  | 'decisions'
  | 'open_questions'
  | 'context_bundle';

export interface AtlasSession {
  readonly id: string;
  readonly taskId: string;

  /** The session as the server sees it right now. */
  info(): Promise<AgentSession>;
  /** The task this session holds. */
  task(): Promise<Task>;
  /** The task's parent spec: intent, constraints and the acceptance criteria to satisfy. */
  spec(): Promise<Spec>;

  /** Propose a section-scoped edit to the parent spec. */
  proposeSpecEdit(section: SpecSection, patch: Record<string, unknown>): Promise<Spec>;

  /**
   * Submit verification evidence. It must self-assess every acceptance
   * criterion on the parent spec. If any criterion is not `passing` the
   * session moves to `awaiting_input` and cannot complete until evidence
   * that passes is submitted.
   */
  submitEvidence(evidence: EvidenceInput): Promise<VerificationEvidence>;

  /** Close the session as complete with the given (default: latest) evidence. Hands the task to a human for review. */
  complete(evidenceId?: string): Promise<AgentSession>;

  /** Send one heartbeat now. The SDK also does this on a timer. */
  heartbeat(): Promise<void>;

  /**
   * Fires once if the server ends the session under the agent: it went
   * stale (E_SESSION_STALE) or ran out of budget (E_BUDGET_EXCEEDED).
   * Stop working when this fires — further calls will fail.
   */
  onSessionLost(callback: (error: AtlasSdkError) => void): void;

  /** Stop heartbeating and disconnect. Does not complete the session. */
  close(): Promise<void>;
}

/** The server ended the session: it is gone for good. */
const LOST_CODES = new Set(['E_SESSION_STALE', 'E_BUDGET_EXCEEDED']);
/** A heartbeat answered with one of these means the session no longer accepts beats. */
const HEARTBEAT_STOP_CODES = new Set([...LOST_CODES, 'E_POLICY_DENIED', 'E_NOT_FOUND']);

/**
 * Start a session on a task and claim it. Resolves once the session is
 * active and heartbeating; rejects with AtlasSdkError if the server
 * refuses (unapproved task, trust tier below the task's risk, another
 * live session, …).
 */
export async function connectSession(options: ConnectSessionOptions): Promise<AtlasSession> {
  const apiBase = options.apiBase ?? process.env['ATLAS_API_URL'] ?? 'http://localhost:5179';
  const client = await connectWorkspace(apiBase, options.token, options.clientName);
  try {
    return await openSession(client, options);
  } catch (err) {
    await client.close().catch(() => {});
    throw err;
  }
}

/** connectSession over an already-connected client. Exported for tests and custom transports. */
export async function openSession(
  client: WorkspaceClient,
  options: Omit<ConnectSessionOptions, 'token' | 'apiBase' | 'clientName'>,
): Promise<AtlasSession> {
  const { taskId } = options;

  const started = await client.callTool<AgentSession>('session.start', {
    task: taskId,
    ...(options.budget
      ? {
          budget: {
            acu_ceiling: options.budget.acuCeiling,
            wall_clock_ceiling_sec: options.budget.wallClockCeilingSec,
          },
        }
      : {}),
    ...(options.skills ? { skills: options.skills } : {}),
  });
  const id = started.id;
  await client.callTool<Task>('task.claim', { task: taskId, as: id });

  let closed = false;
  let timer: ReturnType<typeof setInterval> | null = null;
  let lost: AtlasSdkError | null = null;
  let latestEvidence: string | null = null;
  const lostCallbacks: Array<(error: AtlasSdkError) => void> = [];

  const stopHeartbeat = () => {
    if (timer) clearInterval(timer);
    timer = null;
  };

  const markLost = (error: AtlasSdkError) => {
    if (lost) return;
    lost = error;
    stopHeartbeat();
    for (const cb of lostCallbacks) cb(error);
  };

  /** Run a session-scoped call, noticing when the server has ended the session. */
  const guarded = async <T>(call: () => Promise<T>): Promise<T> => {
    if (lost) throw lost;
    try {
      return await call();
    } catch (err) {
      if (err instanceof AtlasSdkError && LOST_CODES.has(err.code)) markLost(err);
      throw err;
    }
  };

  const beat = async () => {
    if (closed || lost) return;
    try {
      await client.callTool('session.heartbeat', { session: id });
    } catch (err) {
      // Transient failures are retried on the next tick; the server
      // tolerates two missed beats. Only a definitive answer ends it.
      if (err instanceof AtlasSdkError && HEARTBEAT_STOP_CODES.has(err.code)) markLost(err);
    }
  };

  timer = setInterval(() => void beat(), options.heartbeatIntervalMs ?? 30_000);
  // Never keep the agent process alive just to heartbeat.
  timer.unref?.();

  return {
    id,
    taskId,

    info: () => client.readResource<AgentSession>(`workspace://sessions/${id}`),
    task: () => client.readResource<Task>(`workspace://tasks/${taskId}`),

    async spec() {
      const task = await client.readResource<Task>(`workspace://tasks/${taskId}`);
      return client.readResource<Spec>(`workspace://specs/${task.parent_spec}`);
    },

    async proposeSpecEdit(section, patch) {
      const task = await client.readResource<Task>(`workspace://tasks/${taskId}`);
      return client.callTool<Spec>('spec.propose_edit', { spec: task.parent_spec, section, patch });
    },

    async submitEvidence(evidence) {
      const stored = await guarded(() =>
        client.callTool<VerificationEvidence>('task.submit_evidence', {
          task: taskId,
          session: id,
          evidence,
        }),
      );
      latestEvidence = stored.id;
      return stored;
    },

    async complete(evidenceId) {
      const evidence = evidenceId ?? latestEvidence;
      if (!evidence) {
        throw new AtlasSdkError(
          'E_SCHEMA_MISMATCH',
          'submit evidence before completing the session',
        );
      }
      const done = await guarded(() =>
        client.callTool<AgentSession>('session.complete', { session: id, evidence_id: evidence }),
      );
      stopHeartbeat();
      return done;
    },

    async heartbeat() {
      await guarded(() => client.callTool('session.heartbeat', { session: id }));
    },

    onSessionLost(callback) {
      lostCallbacks.push(callback);
      if (lost) callback(lost);
    },

    async close() {
      if (closed) return;
      closed = true;
      stopHeartbeat();
      await client.close();
    },
  };
}
