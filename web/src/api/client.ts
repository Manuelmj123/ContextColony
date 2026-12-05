import type { ProblemDetails } from './types'

/** Error thrown for any non-2xx response. Parsed from RFC 7807 problem+json when available. */
export class ApiError extends Error {
  readonly status: number
  readonly problem: ProblemDetails | null

  constructor(status: number, problem: ProblemDetails | null, fallback: string) {
    super(describeProblem(problem) ?? fallback)
    this.name = 'ApiError'
    this.status = status
    this.problem = problem
  }

  get title(): string {
    return this.problem?.title ?? (this.status ? `Request failed (${this.status})` : 'Network error')
  }
}

function describeProblem(p: ProblemDetails | null): string | null {
  if (!p) return null
  const parts: string[] = []
  if (p.detail) parts.push(p.detail)
  else if (p.title) parts.push(p.title)
  if (p.errors) {
    for (const [field, msgs] of Object.entries(p.errors)) {
      for (const m of msgs) parts.push(field ? `${field}: ${m}` : m)
    }
  }
  return parts.length ? parts.join(' — ') : null
}

type UnauthorizedHandler = () => void
let onUnauthorized: UnauthorizedHandler | null = null

/** Registered by the session layer: called on 401 for any request except the session probe. */
export function setUnauthorizedHandler(handler: UnauthorizedHandler | null) {
  onUnauthorized = handler
}

export type Query = Record<string, string | number | boolean | null | undefined | string[]>

export function buildQuery(q?: Query): string {
  if (!q) return ''
  const sp = new URLSearchParams()
  for (const [k, v] of Object.entries(q)) {
    if (v === undefined || v === null || v === '') continue
    if (Array.isArray(v)) {
      if (v.length) sp.set(k, v.join(','))
    } else sp.set(k, String(v))
  }
  const s = sp.toString()
  return s ? `?${s}` : ''
}

interface RequestOptions {
  query?: Query
  body?: unknown
  signal?: AbortSignal
  /** Don't trigger the global 401 handler (used for the session probe). */
  silent401?: boolean
}

export async function request<T>(method: string, path: string, opts: RequestOptions = {}): Promise<T> {
  const url = `/api${path}${buildQuery(opts.query)}`
  const headers: Record<string, string> = { Accept: 'application/json, application/problem+json' }
  let body: BodyInit | undefined
  if (opts.body !== undefined) {
    headers['Content-Type'] = 'application/json'
    body = JSON.stringify(opts.body)
  }

  let res: Response
  try {
    res = await fetch(url, { method, headers, body, credentials: 'include', signal: opts.signal })
  } catch (e) {
    if ((e as Error).name === 'AbortError') throw e
    throw new ApiError(0, { title: 'Network error', detail: 'Could not reach the ContextColony API.' }, 'Network error')
  }

  if (res.status === 401 && !opts.silent401) onUnauthorized?.()

  if (!res.ok) {
    let problem: ProblemDetails | null = null
    const text = await res.text().catch(() => '')
    if (text) {
      try {
        problem = JSON.parse(text) as ProblemDetails
      } catch {
        problem = { title: res.statusText || `HTTP ${res.status}`, detail: text.slice(0, 300) }
      }
    }
    throw new ApiError(res.status, problem, `${method} ${path} failed with ${res.status}`)
  }

  if (res.status === 204) return undefined as T
  const text = await res.text()
  if (!text) return undefined as T
  return JSON.parse(text) as T
}

export const api = {
  get: <T>(path: string, query?: Query, signal?: AbortSignal) => request<T>('GET', path, { query, signal }),
  post: <T>(path: string, body?: unknown, query?: Query) => request<T>('POST', path, { body, query }),
  put: <T>(path: string, body?: unknown) => request<T>('PUT', path, { body }),
  del: <T = void>(path: string) => request<T>('DELETE', path),
}

export function errorMessage(e: unknown): string {
  if (e instanceof ApiError) return e.message
  if (e instanceof Error) return e.message
  return String(e)
}
