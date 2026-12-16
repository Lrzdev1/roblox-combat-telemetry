import type {
  CommonQuery,
  DemoResponse,
  EventContext,
  EventsQuery,
  EventsResponse,
  InstallPluginResponse,
  OkResponse,
  ProfilesResponse,
  DesyncProfile,
  Overview,
  ServersResponse,
  Settings,
  SettingsUpdate,
  SnapshotDetail,
  SnapshotsResponse,
  Status,
  WeaponNamesResponse,
  WeaponsResponse,
  WeaponVersions,
} from '@/lib/types'

export type ApiErrorKind = 'network' | 'http' | 'parse' | 'rejected'

export class ApiError extends Error {
  readonly kind: ApiErrorKind
  readonly status: number

  constructor(kind: ApiErrorKind, status: number, message: string) {
    super(message)
    this.name = 'ApiError'
    this.kind = kind
    this.status = status
  }
}

export type SdkFile = 'CombatTelemetry.lua' | 'CombatTelemetry.rbxmx' | 'CombatTelemetryBridge.plugin.lua'

interface RequestOptions {
  method?: 'GET' | 'POST' | 'DELETE'
  body?: unknown
  signal?: AbortSignal
}

function readErrorField(text: string): string | undefined {
  try {
    const parsed: unknown = JSON.parse(text)
    if (parsed && typeof parsed === 'object' && 'error' in parsed && typeof parsed.error === 'string') {
      return parsed.error
    }
  } catch {
    return undefined
  }
  return undefined
}

async function requestText(path: string, options: RequestOptions = {}): Promise<string> {
  const headers: Record<string, string> = { 'X-CT': '1' }
  if (options.body !== undefined) headers['Content-Type'] = 'application/json'

  let response: Response
  let text: string
  try {
    response = await fetch(path, {
      method: options.method ?? 'GET',
      headers,
      body: options.body === undefined ? undefined : JSON.stringify(options.body),
      signal: options.signal,
    })
    text = await response.text()
  } catch (error) {
    throw new ApiError('network', 0, error instanceof Error ? error.message : String(error))
  }

  if (!response.ok) {
    throw new ApiError('http', response.status, readErrorField(text) ?? `HTTP ${response.status}`)
  }
  return text
}

async function requestJson<T>(path: string, options: RequestOptions = {}): Promise<T> {
  const text = await requestText(path, options)
  try {
    return JSON.parse(text) as T
  } catch {
    throw new ApiError('parse', 200, `Invalid JSON from ${path}`)
  }
}

/** For `{ ok, error? }` endpoints: turns `ok: false` into a thrown ApiError. */
async function command<T extends OkResponse>(path: string, options: RequestOptions): Promise<T> {
  const result = await requestJson<T>(path, options)
  if (!result.ok) throw new ApiError('rejected', 200, result.error ?? 'ok = false')
  return result
}

function queryString(params: object): string {
  const search = new URLSearchParams()
  for (const [key, value] of Object.entries(params)) {
    if (value !== undefined && value !== null && value !== '') search.set(key, String(value))
  }
  const text = search.toString()
  return text ? `?${text}` : ''
}

export const api = {
  status: (signal?: AbortSignal) => requestJson<Status>('/api/status', { signal }),
  overview: (query: CommonQuery, signal?: AbortSignal) =>
    requestJson<Overview>(`/api/overview${queryString(query)}`, { signal }),
  events: (query: EventsQuery, signal?: AbortSignal) =>
    requestJson<EventsResponse>(`/api/events${queryString(query)}`, { signal }),
  eventContext: (id: string | number, windowMs = 5000, signal?: AbortSignal) =>
    requestJson<EventContext>(`/api/events/${encodeURIComponent(String(id))}/context${queryString({ windowMs })}`, { signal }),
  weaponVersions: (query: CommonQuery, signal?: AbortSignal) =>
    requestJson<WeaponVersions>(`/api/weapons/versions${queryString(query)}`, { signal }),
  weapons: (query: CommonQuery, signal?: AbortSignal) =>
    requestJson<WeaponsResponse>(`/api/weapons${queryString(query)}`, { signal }),
  weaponNames: (query: CommonQuery, signal?: AbortSignal) =>
    requestJson<WeaponNamesResponse>(`/api/weapons/names${queryString(query)}`, { signal }),
  servers: (query: CommonQuery & { limit?: number }, signal?: AbortSignal) =>
    requestJson<ServersResponse>(`/api/servers${queryString(query)}`, { signal }),
  desyncProfile: (query: CommonQuery & { weapon?: string }, signal?: AbortSignal) =>
    requestJson<DesyncProfile>(`/api/desync/profile${queryString(query)}`, { signal }),
  profiles: (signal?: AbortSignal) => requestJson<ProfilesResponse>('/api/profiles', { signal }),
  createProfile: (name: string) => command<OkResponse>('/api/profiles', { method: 'POST', body: { name } }),
  renameProfile: (id: string, name: string) =>
    command<OkResponse>(`/api/profiles/${encodeURIComponent(id)}/rename`, { method: 'POST', body: { name } }),
  activateProfile: (id: string) => command<OkResponse>(`/api/profiles/${encodeURIComponent(id)}/activate`, { method: 'POST' }),
  deleteProfile: (id: string) => command<OkResponse>(`/api/profiles/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  settings: (signal?: AbortSignal) => requestJson<Settings>('/api/settings', { signal }),
  saveSettings: (body: SettingsUpdate) => command<OkResponse>('/api/settings', { method: 'POST', body }),
  drain: () => command<OkResponse>('/api/drain', { method: 'POST' }),
  loadDemo: (hours: number) => command<DemoResponse>('/api/demo', { method: 'POST', body: { hours } }),
  removeDemo: () => command<OkResponse>('/api/demo', { method: 'DELETE' }),
  sdkSource: (file: SdkFile) => requestText(`/api/sdk/${file}`),
  installPlugin: () => command<InstallPluginResponse>('/api/studio/install-plugin', { method: 'POST' }),
  clearStudioData: () => command<OkResponse>('/api/studio/data', { method: 'DELETE' }),
  shutdown: () => command<OkResponse>('/api/shutdown', { method: 'POST' }),
  exportEvents: (query: EventsQuery, format: 'csv' | 'json') =>
    requestText(`/api/events/export${queryString({ ...query, limit: 5000, format })}`),
  exportWeapons: (query: CommonQuery, format: 'csv' | 'json') =>
    requestText(`/api/weapons/export${queryString({ ...query, format })}`),
  snapshots: (signal?: AbortSignal) => requestJson<SnapshotsResponse>('/api/snapshots', { signal }),
  snapshot: (id: number, signal?: AbortSignal) => requestJson<SnapshotDetail>(`/api/snapshots/${id}`, { signal }),
  createSnapshot: (body: { name: string; note?: string; source: string; hours: number }) =>
    requestJson<SnapshotDetail>('/api/snapshots', { method: 'POST', body }),
  exportSnapshot: (id: number) => requestText(`/api/snapshots/${id}/export`),
  importSnapshot: (body: unknown) => requestJson<SnapshotDetail>('/api/snapshots/import', { method: 'POST', body }),
  deleteSnapshot: (id: number) => command<OkResponse>(`/api/snapshots/${id}`, { method: 'DELETE' }),
}

/** Triggers a browser file download from an API text payload (keeps X-CT auth intact). */
export function downloadText(content: string, filename: string, mime = 'text/plain; charset=utf-8'): void {
  const url = URL.createObjectURL(new Blob([content], { type: mime }))
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = filename
  document.body.appendChild(anchor)
  anchor.click()
  anchor.remove()
  window.setTimeout(() => URL.revokeObjectURL(url), 1000)
}
