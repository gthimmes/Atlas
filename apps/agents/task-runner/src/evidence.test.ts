import { describe, expect, it } from 'vitest';
import { simulatedEvidence } from './evidence.js';

const spec = {
  id: 'spec_1' as const,
  acceptance: [
    { id: 'ac_1', statement: 'It works' },
    { id: 'ac_2', statement: 'It keeps working' },
  ],
} as unknown as Parameters<typeof simulatedEvidence>[0];

const task = { id: 'task_1' as const, title: 'Do the thing', paths: ['src/thing.ts'] };

describe('simulatedEvidence', () => {
  it('self-assesses every acceptance criterion on the spec as passing', () => {
    const evidence = simulatedEvidence(spec, task);

    expect(evidence.self_assessment.map((a) => [a.criterion, a.status])).toEqual([
      ['ac_1', 'passing'],
      ['ac_2', 'passing'],
    ]);
  });

  it('meets the sufficiency rules: a test ref and a diff cluster over the task paths', () => {
    const evidence = simulatedEvidence(spec, task);

    expect(evidence.tests_added).toHaveLength(1);
    expect(evidence.diff_clusters).toHaveLength(1);
    expect(evidence.diff_clusters[0]!.files.map((f) => f.path)).toEqual(['src/thing.ts']);
  });

  it('labels everything as simulated so nobody mistakes it for real work', () => {
    const evidence = simulatedEvidence(spec, task);

    expect(evidence.diff_clusters[0]!.intent).toContain('[simulated]');
    for (const a of evidence.self_assessment) expect(a.rationale).toContain('[simulated]');
  });

  it('marks requested criteria as failing', () => {
    const evidence = simulatedEvidence(spec, task, new Set(['ac_2']));

    expect(evidence.self_assessment.map((a) => a.status)).toEqual(['passing', 'failing']);
  });

  it('still produces a diff cluster for a task with no declared paths', () => {
    const evidence = simulatedEvidence(spec, { ...task, paths: [] });

    expect(evidence.diff_clusters[0]!.files).toHaveLength(1);
  });
});
