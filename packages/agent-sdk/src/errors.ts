/** Contract error codes (api-contract.md § Error envelope). Unknown codes are tolerated. */
export type AtlasErrorCode =
  | 'E_POLICY_DENIED'
  | 'E_BUDGET_EXCEEDED'
  | 'E_CONTEXT_STALE'
  | 'E_ELICIT_TIMEOUT'
  | 'E_SCHEMA_MISMATCH'
  | 'E_SESSION_STALE'
  | 'E_MCP_TIMEOUT'
  | 'E_NOT_FOUND'
  | 'E_CONFLICT'
  | 'E_RATE_LIMITED'
  | (string & {});

/**
 * Every SDK call can be denied by the server, so every call can throw
 * this. Dispatch on `code`; retry only when `retryable`.
 */
export class AtlasSdkError extends Error {
  constructor(
    public readonly code: AtlasErrorCode,
    message: string,
    public readonly retryable = false,
  ) {
    super(message);
    this.name = 'AtlasSdkError';
  }
}

/**
 * Tool failures arrive as text: "E_CODE: message", optionally followed by
 * a line holding the JSON error envelope. Prefer the envelope; fall back
 * to the prefix; anything else is an opaque transport-level failure.
 */
export function parseToolError(
  text: string,
  fallbackCode: AtlasErrorCode = 'E_MCP_TIMEOUT',
): AtlasSdkError {
  for (const line of text.split('\n')) {
    const trimmed = line.trim();
    if (!trimmed.startsWith('{')) continue;
    try {
      const parsed = JSON.parse(trimmed) as {
        error?: { code?: unknown; message?: unknown; retryable?: unknown };
      };
      if (typeof parsed.error?.code === 'string') {
        return new AtlasSdkError(
          parsed.error.code,
          typeof parsed.error.message === 'string' ? parsed.error.message : text,
          parsed.error.retryable === true,
        );
      }
    } catch {
      // Not the envelope line; keep looking.
    }
  }

  const prefixed = /\b(E_[A-Z_]+):\s*(.*)/s.exec(text);
  if (prefixed) return new AtlasSdkError(prefixed[1]!, prefixed[2]!.split('\n')[0]!.trim());

  return new AtlasSdkError(fallbackCode, text || 'unknown MCP error', true);
}
