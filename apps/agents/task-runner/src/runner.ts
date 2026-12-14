import { connectSession, type AtlasSession } from '@atlas/agent-sdk';
import type { AgentSession } from '@atlas/schema';
import { simulatedEvidence } from './evidence.js';

export interface RunOptions {
  apiBase: string;
  token: string;
  taskId: string;
  /** Pause between steps so a human watching the UI can follow along. */
  pauseMs?: number;
  /** Criterion ids to self-assess as failing (exercises awaiting_input). */
  failing?: ReadonlySet<string>;
  log?: (line: string) => void;
}

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

/**
 * One task, one session, start to finish: connect (start + claim), read
 * the spec, submit evidence covering every acceptance criterion, and
 * complete. Returns the final session; it is `complete` when every
 * criterion passed and `awaiting_input` when the evidence did not.
 */
export async function runTask(options: RunOptions): Promise<AgentSession> {
  const log = options.log ?? (() => {});
  const pauseMs = options.pauseMs ?? 400;

  const session: AtlasSession = await connectSession({
    apiBase: options.apiBase,
    token: options.token,
    taskId: options.taskId,
    clientName: 'task-runner',
  });
  session.onSessionLost((err) => log(`session lost: ${err.code} ${err.message}`));

  try {
    const task = await session.task();
    const spec = await session.spec();
    log(`session ${session.id} active on ${task.id} "${task.title}"`);
    log(`spec ${spec.id} has ${spec.acceptance.length} acceptance criteria to satisfy`);
    await sleep(pauseMs);

    // A real agent does the work here. This demo only simulates it.
    const evidence = await session.submitEvidence(simulatedEvidence(spec, task, options.failing));
    const passing = evidence.self_assessment.filter((a) => a.status === 'passing').length;
    log(`submitted ${evidence.id}: ${passing}/${evidence.self_assessment.length} criteria passing`);
    await sleep(pauseMs);

    if (passing < evidence.self_assessment.length) {
      log('not every criterion passes — leaving the session awaiting human input');
      return await session.info();
    }

    const done = await session.complete();
    log(`session ${done.status}; task handed to ${done.accountable_human} for review`);
    return done;
  } finally {
    await session.close();
  }
}
