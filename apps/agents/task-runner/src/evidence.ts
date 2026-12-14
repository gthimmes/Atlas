import type { EvidenceInput } from '@atlas/agent-sdk';
import type { Spec, Task } from '@atlas/schema';

const ZERO_SHA = '0000000000000000000000000000000000000000';

/**
 * Evidence for the demo run. This agent does not change any code, so the
 * evidence is a clearly-labelled simulation: it has the shape a real
 * agent must produce (decisions.md §3) — a test ref, an intent-grouped
 * diff cluster, and a self-assessment for every acceptance criterion on
 * the parent spec — but none of it describes real work.
 *
 * `failing` marks criteria the simulated run could not satisfy, to
 * exercise the awaiting_input path.
 */
export function simulatedEvidence(
  spec: Pick<Spec, 'id' | 'acceptance'>,
  task: Pick<Task, 'id' | 'title' | 'paths'>,
  failing: ReadonlySet<string> = new Set(),
): EvidenceInput {
  const testPath = `tests/acceptance/${task.id}.test.ts`;
  const paths = task.paths.length > 0 ? task.paths : [`src/${task.id}.ts`];

  return {
    tests_added: [{ repo: 'atlas/demo@main', path: testPath, symbol: task.title, generated: true }],
    tests_modified: [],
    benchmarks: [],
    recordings: [],
    diff_clusters: [
      {
        intent: `[simulated] ${task.title}`,
        files: paths.map((path) => ({ path, added: 0, removed: 0 })),
        commit_range: { from: ZERO_SHA, to: ZERO_SHA },
      },
    ],
    self_assessment: spec.acceptance.map((criterion) => ({
      criterion: criterion.id,
      status: failing.has(criterion.id) ? ('failing' as const) : ('passing' as const),
      rationale: failing.has(criterion.id)
        ? `[simulated] could not satisfy: ${criterion.statement}`
        : `[simulated] demo run asserts: ${criterion.statement}`,
      evidence_refs: [testPath],
    })),
    deviations: [],
  };
}
