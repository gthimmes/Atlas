// @atlas/agent-sdk — procedural by design (decisions.md §4): every call
// crosses a trust boundary and can be denied, so callers handle
// AtlasSdkError at each step instead of trusting a fluent chain.
//
// Built so far: session lifecycle (start, claim, heartbeat, evidence,
// complete) and spec access. Not built yet — the server side lands in
// later slices: bundle()/files(), recordDecision(), elicit(),
// spawnSubagent(), subscribe(), onBudgetWarning(), onStopRequested().
export { AtlasSdkError, parseToolError, type AtlasErrorCode } from './errors.js';
export {
  connectSession,
  openSession,
  type AtlasSession,
  type ConnectSessionOptions,
  type EvidenceInput,
  type SpecSection,
} from './session.js';
export { connectWorkspace, type WorkspaceClient } from './transport.js';
