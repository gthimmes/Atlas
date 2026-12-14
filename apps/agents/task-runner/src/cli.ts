import { AtlasSdkError } from '@atlas/agent-sdk';
import { runTask } from './runner.js';

// Usage:
//   pnpm --filter @atlas/task-runner start -- --task task_xyz
//     [--api http://localhost:5179] [--token atk_dev_agt_be] [--pause 400]
//     [--fail ac_1,ac_2]
//
// Works the task through a full agent session. The work is simulated —
// see evidence.ts. Exit code: 0 complete, 1 awaiting input, 2 usage,
// 3 refused by the workspace.

function arg(name: string): string | undefined {
  const i = process.argv.indexOf(`--${name}`);
  return i >= 0 ? process.argv[i + 1] : undefined;
}

async function main(): Promise<number> {
  const taskId = arg('task');
  if (!taskId) {
    console.error(
      'usage: task-runner --task <task_id> [--api <url>] [--token <atk_*>] [--fail <ac ids>]',
    );
    return 2;
  }

  try {
    const session = await runTask({
      apiBase: arg('api') ?? process.env['ATLAS_API_URL'] ?? 'http://localhost:5179',
      token: arg('token') ?? process.env['ATLAS_AGENT_TOKEN'] ?? 'atk_dev_agt_be',
      taskId,
      pauseMs: Number(arg('pause') ?? 400),
      failing: new Set((arg('fail') ?? '').split(',').filter(Boolean)),
      log: (line) => console.log(`[task-runner] ${line}`),
    });
    return session.status === 'complete' ? 0 : 1;
  } catch (err) {
    if (err instanceof AtlasSdkError) {
      console.error(`[task-runner] refused: ${err.code} ${err.message}`);
      return 3;
    }
    throw err;
  }
}

main().then(
  (code) => process.exit(code),
  (err) => {
    console.error('[task-runner] fatal:', err instanceof Error ? err.message : err);
    process.exit(1);
  },
);
