/** API payloads. JSON is camelCase, times are ISO-8601 UTC strings. */

export type DataSource = 'live' | 'studio' | 'demo'
export type Source = 'all' | DataSource

export type EventType = 'HIT_ATTEMPT' | 'HIT_CONFIRMED' | 'HIT_REJECTED' | 'PARRY_SUCCESS' | 'PARRY_FAIL'

export const EVENT_TYPES: readonly EventType[] = [
  'HIT_ATTEMPT',
  'HIT_CONFIRMED',
  'HIT_REJECTED',
  'PARRY_SUCCESS',
  'PARRY_FAIL',
]

/** Default anomaly thresholds. */
export const MAX_DISTANCE_STUDS = 15
/** Below this many (estimated) hits a slice's rejection rate is noise, so it is not shown. */
export const MIN_SLICE_HITS = 20
export const MAX_PING_MS = 180

export interface CommonQuery {
  source: Source
  hours: number
}

export type DrainerErrorKind = 'auth' | 'transient' | 'unexpected'
export type DrainerState = 'not_configured' | 'idle' | 'draining' | 'backoff' | 'error' | 'lease_held_elsewhere'
export type LimitsOrigin = 'manual' | 'live' | 'studio' | 'default'

export interface ReportedLimits {
  pingMs: number
  distanceStuds: number
  source: 'live' | 'studio'
}

export interface Status {
  version: string
  dataDir: string
  configured: boolean
  universeId: string | number | null
  dataStoreName: string | null
  /** The profile on screen; `count` is how many profiles exist. */
  profile?: { id: string; name: string; count: number }
  /** Profiles that are not on screen but whose API key Roblox rejected. */
  profileIssues?: Array<{ id: string; name: string; errorKind: DrainerErrorKind; lastError: string | null }>
  drainer: {
    state: DrainerState
    lastRunUtc: string | null
    lastSuccessUtc: string | null
    lastError: string | null
    /** Why the drainer is failing: the key was rejected, Roblox is throttling/unreachable, or something unexpected. */
    errorKind?: DrainerErrorKind | null
    pendingKeys: number
    drainedKeys: number
  }
  bridge: {
    lastBatchUtc: string | null
    batches: number
    pluginInstalled?: boolean
    pluginPath?: string | null
  }
  totals: {
    events: number
    batches: number
  }
  hasDemoData: boolean
  hasStudioData?: boolean
  thresholds?: {
    maxPingMs: number
    maxDistanceStuds: number
    origin?: LimitsOrigin
  }
}

export interface OverviewPoint {
  hourUtc: string
  confirmed: number
  rejected: number
  parrySuccess: number
  parryFail: number
  anomalies: number
  avgPingMs: number | null
}

export interface Overview {
  totalHits: number
  confirmed: number
  rejected: number
  rejectionRate: number | null
  avgPingMs: number | null
  parrySuccess: number
  parryFail: number
  parryRate: number | null
  swings: number
  anomalies: number
  series: OverviewPoint[]
  /** Same totals for the window right before the selected one; null when it had no data. */
  previous: PeriodTotals | null
}

export interface PeriodTotals {
  totalHits: number
  rejectionRate: number | null
  avgPingMs: number | null
  parryRate: number | null
  anomalies: number
}

export interface ServerStats {
  sid: string
  source: DataSource
  jobId: string
  placeVersion: number
  lastMatchId: string | null
  hits: number
  rejected: number
  rejectionRate: number | null
  avgPingMs: number | null
  anomalies: number
  lastSeen: string
  /** Exact hits per UTC hour in the window (hours without hits are absent). */
  hourly: HourCell[]
}

export interface HourCell {
  hourUtc: string
  hits: number
  rejected: number
}

export interface ServersResponse {
  items: ServerStats[]
  total: number
  /** Start of the window (a whole UTC hour). */
  sinceUtc: string
}

/** Rejection rate in one ping step with its 95% interval; null where the step is too thin. */
export interface CurveBin {
  fromMs: number
  toMs: number | null
  hits: number
  rejected: number
  rate: number | null
  low: number | null
  high: number | null
}

export interface GridCell {
  pingMs: number
  distanceStuds: number
  hits: number
  rejected: number
  rate: number | null
}

/** Estimated hits in one slice (raw confirmed hits are sampled and weighted back up). */
export interface Slice {
  key: string
  minMs: number | null
  maxMs: number | null
  hits: number
  rejected: number
  rejectionRate: number | null
}

export type Quadrant = 'within' | 'ping' | 'distance' | 'both'

export interface RejectReason {
  reason: string
  count: number
  share: number
  isOther?: boolean
}

export interface ParryTimingBin {
  fromMs: number
  toMs: number
  success: number
  fail: number
}

export interface ParryTiming {
  total: number
  earlyFail: number
  lateFail: number
  medianOffsetMs: number | null
  medianFailOffsetMs: number | null
  stepMs: number
  bins: ParryTimingBin[]
}

export interface DesyncProfile {
  pingBands: Slice[]
  quadrants: Slice[]
  /** [pingMs, distanceStuds, rejected 0|1] */
  points: Array<[number, number, number]>
  pointsTotal: number
  curve: CurveBin[]
  grid: GridCell[]
  pingStepMs: number
  distanceStepStuds: number
  maxPingMs: number
  maxDistanceStuds: number
  rejectReasons: RejectReason[]
  parryTiming: ParryTiming
  limitsOrigin?: LimitsOrigin
}

export interface CombatEvent {
  id: string | number
  time: string
  source: DataSource
  matchId: string | null
  eventType: EventType
  weaponName: string
  damage: number | null
  attackerPingMs: number | null
  defenderPingMs: number | null
  distanceStuds: number | null
  attacker: string | null
  defender: string | null
  metadata: string | Record<string, unknown> | null
  anomalous: boolean
  rejectReason?: string | null
  parryOffsetMs?: number | null
}

export interface EventContext {
  focusEventId: number
  matchId: string
  attacker: string
  defender: string
  windowMs: number
  events: CombatEvent[]
}

export interface EventsQuery extends CommonQuery {
  type?: EventType
  weapon?: string
  minPing?: number
  minDistance?: number
  anomaliesOnly?: boolean
  reason?: string
  limit?: number
}

export interface EventsResponse {
  items: CombatEvent[]
  total: number
}

export interface WeaponStats {
  weaponName: string
  attempts: number
  swings: number
  confirmed: number
  rejected: number
  parrySuccess: number
  parryFail: number
  hitRate: number | null
  rejectionRate: number | null
  parrySufferedRate: number | null
  avgDamage: number | null
  avgPingMs: number | null
  anomalies: number
}

export interface WeaponsResponse {
  items: WeaponStats[]
}

export interface WeaponNamesResponse {
  items: string[]
}

export interface Settings {
  universeId: string | number | null
  dataStoreName: string | null
  hasApiKey: boolean
  retentionDays: number
  liveTail: boolean
  port: number
  anomalyPingMs: number
  anomalyDistanceStuds: number
  anomalyLimitsOrigin: LimitsOrigin
  reportedLimits: ReportedLimits | null
}

export interface SettingsUpdate {
  universeId?: string
  apiKey?: string
  dataStoreName?: string
  retentionDays?: number
  liveTail?: boolean
  anomalyPingMs?: number
  anomalyDistanceStuds?: number
  anomalyLimitsAuto?: boolean
}

export interface OkResponse {
  ok: boolean
  error?: string | null
}

export interface DemoResponse extends OkResponse {
  batches: number
  events: number
}

export interface InstallPluginResponse extends OkResponse {
  path?: string | null
}

/** One published place version seen in the window (game time) and how much it was played. */
export interface PlaceVersion {
  placeVersion: number
  from: string
  to: string
  servers: number
  attempts: number
}

/** Exact per-weapon counters under one place version. */
export interface VersionWeapon {
  placeVersion: number
  weaponName: string
  attempts: number
  confirmed: number
  rejected: number
  parrySuccess: number
  hitRate: number | null
  parrySufferedRate: number | null
  rejectionRate: number | null
  avgDamage: number | null
}

export interface WeaponVersions {
  versions: PlaceVersion[]
  weapons: VersionWeapon[]
}

export interface SnapshotSummary {
  id: number
  name: string
  note: string | null
  source: Source
  hours: number
  createdUtc: string
  totalHits: number
  rejectionRate: number | null
  avgPingMs: number | null
  parryRate: number | null
  weaponCount: number
}

export interface SnapshotData {
  overview: Overview
  profile: DesyncProfile
  weapons: WeaponStats[]
}

export interface SnapshotDetail {
  id: number
  name: string
  note: string | null
  source: Source
  hours: number
  createdUtc: string
  data: SnapshotData
}

export interface SnapshotsResponse {
  items: SnapshotSummary[]
}

/** One game or environment with its own data and API key. */
export interface ProfileSummary {
  id: string
  name: string
  isDefault: boolean
  active: boolean
  universeId: number | null
  configured: boolean
  drainerState: DrainerState | null
  errorKind: DrainerErrorKind | null
  lastError: string | null
  lastSuccessUtc: string | null
}

export interface ProfilesResponse {
  activeId: string
  items: ProfileSummary[]
}
