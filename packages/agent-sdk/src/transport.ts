import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StreamableHTTPClientTransport } from '@modelcontextprotocol/sdk/client/streamableHttp.js';
import { AtlasSdkError, parseToolError } from './errors.js';

/**
 * The two MCP verbs the SDK needs, as JSON in / JSON out. Split from the
 * session logic so that logic is testable without a server.
 */
export interface WorkspaceClient {
  /** tools/call. Rejects with AtlasSdkError on a tool or transport failure. */
  callTool<T>(name: string, args: Record<string, unknown>): Promise<T>;
  /** resources/read of a workspace:// URI. */
  readResource<T>(uri: string): Promise<T>;
  close(): Promise<void>;
}

interface TextBlock {
  type?: string;
  text?: unknown;
}

const textOf = (blocks: unknown): string =>
  ((blocks ?? []) as TextBlock[])
    .filter((b) => typeof b.text === 'string')
    .map((b) => b.text as string)
    .join('');

function asSdkError(err: unknown): AtlasSdkError {
  if (err instanceof AtlasSdkError) return err;
  return parseToolError(err instanceof Error ? err.message : String(err));
}

/**
 * Connect to the Atlas workspace:// MCP endpoint with an agent bearer
 * token (atk_*). Stateless streamable HTTP — every request carries the
 * Authorization header.
 */
export async function connectWorkspace(
  apiBase: string,
  token: string,
  clientName = 'atlas-agent-sdk',
): Promise<WorkspaceClient> {
  const client = new Client({ name: clientName, version: '0.1.0' });
  const transport = new StreamableHTTPClientTransport(new URL('/mcp', apiBase), {
    requestInit: { headers: { Authorization: `Bearer ${token}` } },
  });
  try {
    await client.connect(transport);
  } catch (err) {
    const message = err instanceof Error ? err.message : String(err);
    throw /401|unauthorized/i.test(message)
      ? new AtlasSdkError('E_POLICY_DENIED', 'agent token was rejected by the workspace')
      : new AtlasSdkError('E_MCP_TIMEOUT', `could not reach ${apiBase}/mcp: ${message}`, true);
  }

  return {
    async callTool<T>(name: string, args: Record<string, unknown>): Promise<T> {
      let res;
      try {
        res = await client.callTool({ name, arguments: args });
      } catch (err) {
        throw asSdkError(err);
      }
      const text = textOf(res.content);
      if (res.isError) throw parseToolError(text || `${name} failed`);
      return JSON.parse(text) as T;
    },

    async readResource<T>(uri: string): Promise<T> {
      try {
        const res = await client.readResource({ uri });
        return JSON.parse(textOf(res.contents)) as T;
      } catch (err) {
        throw asSdkError(err);
      }
    },

    async close() {
      await client.close();
    },
  };
}
