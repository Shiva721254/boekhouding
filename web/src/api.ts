import { reactive } from 'vue';

export const session = reactive({ csrf: '', workspaceId: '', displayName: '', role: '', loaded: false });

export class ApiError extends Error {
  constructor(public status: number, public code: string, message: string, public detail: any) { super(message); }
}

function key() { return `ui-${crypto.randomUUID()}`; }

export async function api<T = any>(method: string, path: string, body?: unknown, opts: { idempotent?: boolean; headers?: Record<string, string> } = {}): Promise<T> {
  const url = path.startsWith('/api/') ? path : `/api/v1/workspaces/${session.workspaceId}${path}`;
  const headers: Record<string, string> = { ...(opts.headers ?? {}) };
  if (body !== undefined) headers['content-type'] = 'application/json';
  if (method !== 'GET') headers['x-csrf-token'] = session.csrf;
  if (opts.idempotent) headers['idempotency-key'] = key();
  const r = await fetch(url, { method, headers, body: body === undefined ? undefined : JSON.stringify(body), credentials: 'same-origin' });
  const ct = r.headers.get('content-type') ?? '';
  const data = ct.includes('json') ? await r.json() : await r.text();
  if (!r.ok) throw new ApiError(r.status, data?.code ?? 'ERROR', data?.title ?? 'Er ging iets mis.', data?.detail);
  return data as T;
}

/** Dutch money display from canonical decimal strings, without float arithmetic. */
export function euro(v: string | null | undefined): string {
  if (v === null || v === undefined || v === '') return '';
  const neg = v.startsWith('-');
  const [i, f = '00'] = (neg ? v.slice(1) : v).split('.');
  return `${neg ? '−' : ''}€ ${i.replace(/\B(?=(\d{3})+(?!\d))/g, '.')},${(f + '00').slice(0, 2)}`;
}

/** Dutch date dd-mm-jjjj from ISO. */
export function datum(iso: string | null | undefined): string {
  return iso ? iso.slice(0, 10).split('-').reverse().join('-') : '';
}

/** Parse user input "1.210,50" or "1210.50" to canonical "1210.50". */
export function toDecimal(s: string): string {
  const t = s.trim().replace(/\s/g, '');
  if (/,/.test(t)) return t.replace(/\./g, '').replace(',', '.');
  return t;
}

// The Dutch calendar date (yyyy-mm-dd). toISOString() would give the UTC date, which is still "yesterday" between 00:00 and 01:00/02:00 in the Netherlands.
export const today = () => new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Amsterdam', year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date());
