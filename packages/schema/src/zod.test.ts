import { describe, expect, it } from 'vitest';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import {
  Activity,
  AgentIdentity,
  AgentSession,
  Spec,
  Task,
  User,
  VerificationEvidence,
  Workspace,
  WorkspaceId,
  SpecId,
  TaskId,
} from './zod.js';

const fixturesDir = resolve(__dirname, '../../../fixtures');
const workspaceFixture = JSON.parse(readFileSync(resolve(fixturesDir, 'workspace.json'), 'utf8'));
const specsFixture = JSON.parse(readFileSync(resolve(fixturesDir, 'specs-and-tasks.json'), 'utf8'));
const sessionsFixture = JSON.parse(readFileSync(resolve(fixturesDir, 'sessions.json'), 'utf8'));

describe('branded id parsers', () => {
  it('accepts well-formed ids', () => {
    expect(WorkspaceId.parse('ws_meridian')).toBe('ws_meridian');
    expect(SpecId.parse('spec_s142')).toBe('spec_s142');
    expect(TaskId.parse('task_t511')).toBe('task_t511');
  });

  it('rejects prefix mismatches', () => {
    expect(() => WorkspaceId.parse('spec_s142')).toThrow();
    expect(() => SpecId.parse('ws_meridian')).toThrow();
  });

  it('rejects empty suffix', () => {
    expect(() => WorkspaceId.parse('ws_')).toThrow();
  });
});

describe('Workspace fixture round-trip', () => {
  it('parses the seeded workspace', () => {
    const result = Workspace.safeParse(workspaceFixture.workspace);
    expect(result.success, JSON.stringify(result)).toBe(true);
  });

  it('parses every seeded user', () => {
    for (const user of workspaceFixture.users) {
      const result = User.safeParse(user);
      expect(result.success, JSON.stringify(result)).toBe(true);
    }
  });

  it('parses every seeded agent identity', () => {
    for (const agent of workspaceFixture.agents) {
      const result = AgentIdentity.safeParse(agent);
      expect(result.success, JSON.stringify(result)).toBe(true);
    }
  });
});

describe('Spec + Task fixtures round-trip', () => {
  it('parses every seeded spec', () => {
    for (const spec of specsFixture.specs) {
      const result = Spec.safeParse(spec);
      expect(result.success, JSON.stringify(result.error?.issues)).toBe(true);
    }
  });

  it('parses every seeded task', () => {
    for (const task of specsFixture.tasks) {
      const result = Task.safeParse(task);
      expect(result.success, JSON.stringify(result.error?.issues)).toBe(true);
    }
  });
});

describe('Spec readiness invariants', () => {
  it('reports the fixture spec as ungated (readiness 92, threshold 70)', () => {
    const spec = Spec.parse(specsFixture.specs[0]);
    expect(spec.readiness_score).toBe(92);
    expect(spec.readiness_breakdown.threshold).toBe(70);
    expect(spec.readiness_breakdown.gated).toBe(false);
  });
});

describe('Session fixtures round-trip', () => {
  it('parses every seeded session, activity and evidence', () => {
    for (const session of sessionsFixture.sessions) {
      const result = AgentSession.safeParse(session);
      expect(result.success, JSON.stringify(result.error?.issues)).toBe(true);
    }
    for (const activity of sessionsFixture.activity) {
      const result = Activity.safeParse(activity);
      expect(result.success, JSON.stringify(result.error?.issues)).toBe(true);
    }
    for (const evidence of sessionsFixture.evidence) {
      const result = VerificationEvidence.safeParse(evidence);
      expect(result.success, JSON.stringify(result.error?.issues)).toBe(true);
    }
  });

  it('keeps every foreign key resolvable', () => {
    const taskIds = new Set(specsFixture.tasks.map((t: { id: string }) => t.id));
    const agentIds = new Set(workspaceFixture.agents.map((a: { id: string }) => a.id));
    const sessionIds = new Set(sessionsFixture.sessions.map((s: { id: string }) => s.id));
    const evidenceIds = new Set(sessionsFixture.evidence.map((e: { id: string }) => e.id));

    for (const session of sessionsFixture.sessions) {
      expect(taskIds.has(session.task), session.id).toBe(true);
      expect(agentIds.has(session.agent_identity), session.id).toBe(true);
      if (session.verification_evidence) {
        expect(evidenceIds.has(session.verification_evidence), session.id).toBe(true);
      }
    }
    for (const task of specsFixture.tasks) {
      for (const id of [task.delegated_to, ...task.delegation_history].filter(Boolean)) {
        expect(sessionIds.has(id), `${task.id} → ${id}`).toBe(true);
      }
    }
    // Evidence self-assessment covers every criterion on the parent spec.
    const criteria = specsFixture.specs[0].acceptance.map((a: { id: string }) => a.id);
    for (const evidence of sessionsFixture.evidence) {
      const assessed = evidence.self_assessment.map((a: { criterion: string }) => a.criterion);
      expect(assessed.sort()).toEqual([...criteria].sort());
    }
  });
});
