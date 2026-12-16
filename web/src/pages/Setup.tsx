import { Download, ExternalLink, Info, Loader2, Pencil, Play, Plus, Power, RefreshCw, Trash2 } from 'lucide-react'
import { useContext, useState, type ReactNode } from 'react'
import { CopyButton } from '@/components/CopyButton'
import { ErrorState, Notice, PageHeader } from '@/components/Feedback'
import { Button } from '@/components/ui/button'
import { Card, CardContent, CardDescription, CardTitle } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import { Switch } from '@/components/ui/switch'
import { api, type SdkFile } from '@/lib/api'
import { EMPTY, formatDateTime, formatNumber } from '@/lib/format'
import { useI18n } from '@/lib/i18n'
import { StatusContext } from '@/lib/status'
import type { LimitsOrigin, ReportedLimits } from '@/lib/types'
import { useAction } from '@/lib/useAction'
import { usePoll } from '@/lib/usePoll'

const DEFAULT_DATA_STORE = 'CombatTelemetry_v1'
const CREDENTIALS_URL = 'https://create.roblox.com/dashboard/credentials'
const PERMISSIONS = ['list', 'read', 'create', 'update', 'delete']
const SNIPPET = `local CT = require(game.ServerScriptService.CombatTelemetry)
CT.Init({ NormalEventSampleRate = 0.25 })
CT.LogHit(attacker, defender, "Katana", 25, true)                        -- confirmed
CT.LogHit(attacker, defender, "Katana", 25, false, { reason = "range" }) -- rejected
CT.LogParry(defender, attacker, "Katana", true, { timingOffsetMs = -8 }) -- early/late ms`

/** A settings row: what it is on the left, the panel that does it on the right. */
function SetupCard({ title, description, children }: { title: string; description: string; children: ReactNode }) {
  return (
    <section className="grid grid-cols-1 gap-4 border-t border-line pt-8 first:border-t-0 first:pt-0 lg:grid-cols-[minmax(0,320px)_minmax(0,1fr)] lg:gap-10">
      <div className="flex flex-col gap-1.5">
        <CardTitle>{title}</CardTitle>
        <CardDescription className="leading-5">{description}</CardDescription>
      </div>
      <Card>
        <CardContent className="flex flex-col gap-4 pt-5">{children}</CardContent>
      </Card>
    </section>
  )
}

function Details({ items }: { items: Array<[label: string, value: ReactNode]> }) {
  return (
    <dl className="grid grid-cols-[auto_1fr] gap-x-6 gap-y-1 text-[13px]">
      {items.map(([label, value]) => (
        <div key={label} className="contents">
          <dt className="text-muted">{label}</dt>
          <dd className="min-w-0 fig break-words tabular-nums">{value}</dd>
        </div>
      ))}
    </dl>
  )
}

function ProfilesCard() {
  const { t, lang } = useI18n()
  const { data, error: loadError } = usePoll((signal) => api.profiles(signal), 10000, 'profiles:setup')
  const { busy, error, run } = useAction()
  const [name, setName] = useState('')
  const [renaming, setRenaming] = useState<{ id: string; value: string } | null>(null)
  const [deleting, setDeleting] = useState<string | null>(null)

  const view = async (id: string, to = window.location.pathname) => {
    const result = await run(() => api.activateProfile(id))
    if (result) window.location.assign(to)
  }

  const create = async () => {
    const created = await run(async () => {
      await api.createProfile(name)
      return (await api.profiles()).items.find((profile) => profile.name.toLowerCase() === name.trim().toLowerCase())
    })
    if (created) await view(created.id)
  }

  const rename = async () => {
    if (!renaming) return
    const result = await run(() => api.renameProfile(renaming.id, renaming.value))
    if (result) setRenaming(null)
  }

  const remove = async (id: string) => {
    const result = await run(() => api.deleteProfile(id))
    if (result) setDeleting(null)
  }

  return (
    <SetupCard title={t('setup.profiles.title')} description={t('setup.profiles.description')}>
      {loadError && <ErrorState error={loadError} />}
      <ul className="flex flex-col divide-y divide-line">
        {data?.items.map((profile) => (
          <li key={profile.id} className="flex flex-col gap-2 py-3 first:pt-0">
            <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
              <div className="min-w-0">
                {renaming?.id === profile.id ? (
                  <form
                    className="flex items-center gap-2"
                    onSubmit={(event) => {
                      event.preventDefault()
                      void rename()
                    }}
                  >
                    <Input
                      autoFocus
                      value={renaming.value}
                      maxLength={40}
                      aria-label={t('setup.profiles.rename')}
                      onChange={(event) => setRenaming({ id: profile.id, value: event.target.value })}
                    />
                    <Button type="submit" size="sm" disabled={busy}>
                      {t('setup.profiles.save')}
                    </Button>
                    <Button type="button" variant="ghost" size="sm" onClick={() => setRenaming(null)}>
                      {t('app.cancel')}
                    </Button>
                  </form>
                ) : (
                  <p className="flex items-center gap-2 text-sm font-medium text-ink">
                    <span className="truncate">{profile.name}</span>
                    {profile.active && <span className="text-xs font-normal text-accent">{t('setup.profiles.viewing')}</span>}
                    {profile.errorKind === 'auth' && <span className="size-1.5 rounded-full bg-negative" title={t('profile.issue')} />}
                  </p>
                )}
                <p className="fig mt-0.5 text-[13px] text-muted">
                  {profile.universeId !== null ? t('setup.profiles.universe', { id: profile.universeId }) : t('setup.profiles.notConfigured')}
                  {profile.lastSuccessUtc && ` · ${t('setup.profiles.lastSuccess', { when: formatDateTime(profile.lastSuccessUtc, lang) })}`}
                </p>
                {profile.errorKind === 'auth' && profile.lastError && (
                  <p className="mt-1 text-[13px] text-negative">{profile.lastError}</p>
                )}
              </div>
              <div className="flex items-center gap-1.5">
                {!profile.active && (
                  <Button size="sm" disabled={busy} onClick={() => void view(profile.id)}>
                    {t('setup.profiles.switch')}
                  </Button>
                )}
                <Button
                  variant="ghost"
                  size="sm"
                  disabled={busy}
                  onClick={() => setRenaming({ id: profile.id, value: profile.name })}
                >
                  <Pencil />
                  {t('setup.profiles.rename')}
                </Button>
                {!profile.isDefault && !profile.active && (
                  <Button variant="ghost" size="sm" disabled={busy} onClick={() => setDeleting(profile.id)}>
                    <Trash2 />
                    {t('setup.profiles.delete')}
                  </Button>
                )}
              </div>
            </div>
            {deleting === profile.id && (
              <div className="flex flex-wrap items-center gap-2">
                <span className="text-[13px] text-soft">{t('setup.profiles.deleteConfirm', { name: profile.name })}</span>
                <Button variant="danger" size="sm" disabled={busy} onClick={() => void remove(profile.id)}>
                  <Trash2 />
                  {t('setup.profiles.deleteAction')}
                </Button>
                <Button variant="ghost" size="sm" onClick={() => setDeleting(null)}>
                  {t('app.cancel')}
                </Button>
              </div>
            )}
          </li>
        ))}
      </ul>
      <form
        className="flex flex-wrap items-center gap-2 border-t border-line pt-4"
        onSubmit={(event) => {
          event.preventDefault()
          if (name.trim()) void create()
        }}
      >
        <Input
          value={name}
          maxLength={40}
          placeholder={t('setup.profiles.newPlaceholder')}
          aria-label={t('setup.profiles.new')}
          className="max-w-64"
          onChange={(event) => setName(event.target.value)}
        />
        <Button type="submit" disabled={busy || !name.trim()}>
          {busy ? <Loader2 className="animate-spin" /> : <Plus />}
          {t('setup.profiles.create')}
        </Button>
      </form>
      <p className="text-[13px] text-muted">{t('setup.profiles.studioNote')}</p>
      {error && <Notice tone="error">{error}</Notice>}
    </SetupCard>
  )
}

function DemoCard() {
  const { t } = useI18n()
  const status = useContext(StatusContext)
  const { busy, error, run } = useAction()
  const [message, setMessage] = useState<string | null>(null)

  const load = async () => {
    setMessage(null)
    const result = await run(() => api.loadDemo(24))
    if (result) setMessage(t('demo.loaded', { events: result.events, batches: result.batches }))
  }

  const remove = async () => {
    setMessage(null)
    const result = await run(api.removeDemo)
    if (result) setMessage(t('demo.removed'))
  }

  return (
    <SetupCard title={t('setup.demo.title')} description={t('setup.demo.description')}>
      <div className="flex flex-wrap gap-2">
        <Button disabled={busy} onClick={() => void load()}>
          {busy ? <Loader2 className="animate-spin" /> : <Play />}
          {t('demo.load')}
        </Button>
        <Button disabled={busy || status?.hasDemoData === false} onClick={() => void remove()}>
          <Trash2 />
          {t('demo.remove')}
        </Button>
      </div>
      {message && <Notice tone="success">{message}</Notice>}
      {error && <Notice tone="error">{error}</Notice>}
    </SetupCard>
  )
}

/** Fetched through the API wrapper (not a plain link) so the X-CT header is sent. */
async function downloadFile(file: SdkFile): Promise<void> {
  const source = await api.sdkSource(file)
  const url = URL.createObjectURL(new Blob([source], { type: 'text/plain' }))
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = file
  document.body.appendChild(anchor)
  anchor.click()
  anchor.remove()
  window.setTimeout(() => URL.revokeObjectURL(url), 1000)
}

function StudioCard() {
  const { t, lang } = useI18n()
  const status = useContext(StatusContext)
  const install = useAction()
  const download = useAction()
  const clear = useAction()
  const [installed, setInstalled] = useState<string | null>(null)
  const [cleared, setCleared] = useState(false)

  const installPlugin = async () => {
    setInstalled(null)
    const result = await install.run(api.installPlugin)
    if (result) {
      setInstalled(
        result.path ? t('setup.studio.installed', { path: result.path }) : t('setup.studio.installedNoPath'),
      )
    }
  }

  const clearStudio = async () => {
    setCleared(false)
    if (await clear.run(api.clearStudioData)) setCleared(true)
  }

  return (
    <SetupCard title={t('setup.studio.title')} description={t('setup.studio.description')}>
      <div className="flex flex-wrap gap-2">
        <Button variant="primary" disabled={install.busy} onClick={() => void installPlugin()}>
          {install.busy ? <Loader2 className="animate-spin" /> : <Download />}
          {t('setup.studio.install')}
        </Button>
        <CopyButton label={t('setup.studio.copySdk')} getText={() => api.sdkSource('CombatTelemetry.lua')} />
        <Button disabled={clear.busy || !status?.hasStudioData} onClick={() => void clearStudio()}>
          <Trash2 />
          {t('setup.studio.clearData')}
        </Button>
      </div>
      {installed && <Notice tone="success">{installed}</Notice>}
      {cleared && <Notice tone="success">{t('setup.studio.cleared')}</Notice>}
      {install.error && <Notice tone="error">{install.error}</Notice>}
      {clear.error && <Notice tone="error">{clear.error}</Notice>}

      {status && (
        <Details
          items={[
            [
              t('setup.studio.pluginStatus'),
              status.bridge.pluginInstalled ? (
                <span className="text-positive">{t('setup.studio.pluginInstalled')}</span>
              ) : (
                t('setup.studio.pluginMissing')
              ),
            ],
            [t('setup.studio.bridgeBatches'), status.bridge.batches],
            [t('setup.studio.lastBatch'), formatDateTime(status.bridge.lastBatchUtc, lang)],
          ]}
        />
      )}

      <div className="flex flex-col items-start gap-1">
        <Button
          variant="ghost"
          size="sm"
          disabled={download.busy}
          onClick={() => void download.run(() => downloadFile('CombatTelemetry.rbxmx'))}
        >
          <Download />
          {t('setup.studio.downloadRbxmx')}
        </Button>
        <Button
          variant="ghost"
          size="sm"
          disabled={download.busy}
          onClick={() => void download.run(() => downloadFile('CombatTelemetry.lua'))}
        >
          <Download />
          {t('setup.studio.downloadSdk')}
        </Button>
        <Button
          variant="ghost"
          size="sm"
          disabled={download.busy}
          onClick={() => void download.run(() => downloadFile('CombatTelemetryBridge.plugin.lua'))}
        >
          <Download />
          {t('setup.studio.downloadPlugin')}
        </Button>
        {download.error && <Notice tone="error">{download.error}</Notice>}
      </div>

      <div>
        <div className="mb-1.5 flex items-center justify-between gap-2">
          <h3 className="text-[13px] font-medium text-muted">{t('setup.studio.snippet')}</h3>
          <CopyButton size="sm" variant="ghost" getText={() => SNIPPET} />
        </div>
        <pre className="overflow-x-auto rounded-md border bg-background p-3 fig text-[11px] leading-5">
          <code>{SNIPPET}</code>
        </pre>
      </div>

      <div>
        <h3 className="mb-1.5 text-[13px] font-medium text-muted">{t('setup.studio.steps')}</h3>
        <ol className="list-decimal space-y-1 pl-5 text-sm text-soft">
          <li>{t('setup.studio.step1')}</li>
          <li>{t('setup.studio.step2')}</li>
          <li>{t('setup.studio.step3')}</li>
          <li>{t('setup.studio.step4')}</li>
        </ol>
      </div>
    </SetupCard>
  )
}

/** Live tail, raw-event retention and validation limits; saved immediately, no Open Cloud round trip. */
function Preferences({
  liveTail,
  retentionDays,
  anomalyPingMs,
  anomalyDistanceStuds,
  anomalyLimitsOrigin,
  reportedLimits,
}: {
  liveTail: boolean
  retentionDays: number
  anomalyPingMs: number
  anomalyDistanceStuds: number
  anomalyLimitsOrigin: LimitsOrigin
  reportedLimits: ReportedLimits | null
}) {
  const { t, lang } = useI18n()
  const save = useAction()
  const [tail, setTail] = useState<boolean | null>(null)
  const [autoLimits, setAutoLimits] = useState<boolean | null>(null)
  const [retention, setRetention] = useState<string | null>(null)
  const [maxPing, setMaxPing] = useState<string | null>(null)
  const [maxDistance, setMaxDistance] = useState<string | null>(null)
  const [saved, setSaved] = useState(false)
  const isAutoServer = anomalyLimitsOrigin !== 'manual'
  const autoValue = autoLimits ?? isAutoServer
  const tailValue = tail ?? liveTail
  const retentionValue = retention ?? String(retentionDays)
  const maxPingValue = autoValue ? String(anomalyPingMs) : (maxPing ?? String(anomalyPingMs))
  const maxDistanceValue = autoValue ? String(anomalyDistanceStuds) : (maxDistance ?? String(anomalyDistanceStuds))

  const toggleTail = async (next: boolean) => {
    setSaved(false)
    setTail(next)
    if (!(await save.run(() => api.saveSettings({ liveTail: next })))) setTail(!next)
  }

  const toggleAutoLimits = async (next: boolean) => {
    setSaved(false)
    setAutoLimits(next)
    if (next) {
      setMaxPing(null)
      setMaxDistance(null)
      if (await save.run(() => api.saveSettings({ anomalyLimitsAuto: true }))) {
        setAutoLimits(null)
      } else {
        setAutoLimits(false)
      }
    }
  }

  const savePrefs = async () => {
    setSaved(false)
    const days = Math.round(Number(retentionValue))
    if (!Number.isFinite(days) || days < 1 || days > 365) return
    if (autoValue) {
      if (await save.run(() => api.saveSettings({ retentionDays: days }))) {
        setSaved(true)
      }
      return
    }

    const ping = Math.round(Number(maxPingValue))
    const distance = Number(maxDistanceValue)
    if (!Number.isFinite(ping) || ping < 20 || ping > 2000) return
    if (!Number.isFinite(distance) || distance < 1 || distance > 500) return
    if (
      await save.run(() =>
        api.saveSettings({
          retentionDays: days,
          anomalyPingMs: ping,
          anomalyDistanceStuds: Math.round(distance * 10) / 10,
        }),
      )
    ) {
      setAutoLimits(null)
      setMaxPing(null)
      setMaxDistance(null)
      setSaved(true)
    }
  }

  const parsedPing = Math.round(Number(maxPingValue))
  const parsedDist = Math.round(Number(maxDistanceValue) * 10) / 10
  const manualDiffersFromReported =
    !autoValue &&
    reportedLimits !== null &&
    Number.isFinite(parsedPing) &&
    Number.isFinite(parsedDist) &&
    (parsedPing !== reportedLimits.pingMs || Math.abs(parsedDist - reportedLimits.distanceStuds) > 0.05)

  const formatDist = (v: number) => formatNumber(v, lang, v % 1 === 0 ? 0 : 1)

  return (
    <div className="flex flex-col gap-3 border-t pt-3">
      <h3 className="text-[13px] font-medium">{t('setup.prefs.title')}</h3>
      <Switch checked={tailValue} onCheckedChange={(next) => void toggleTail(next)} label={t('setup.live.liveTail')} />
      <p className="text-[13px] text-muted">{t('setup.prefs.liveTailHint')}</p>
      <div className="flex flex-col gap-1.5 pt-1">
        <Switch
          checked={autoValue}
          disabled={save.busy}
          onCheckedChange={(next) => void toggleAutoLimits(next)}
          label={t('setup.prefs.followGame')}
        />
        {reportedLimits && (
          <p className="fig text-[13px] text-soft">
            {t(reportedLimits.source === 'studio' ? 'setup.prefs.reportedStudio' : 'setup.prefs.reported', {
              ping: reportedLimits.pingMs,
              distance: formatDist(reportedLimits.distanceStuds),
            })}
          </p>
        )}
      </div>
      <form
        className="flex flex-wrap items-end gap-3"
        onSubmit={(event) => {
          event.preventDefault()
          void savePrefs()
        }}
      >
        <label className="flex flex-col gap-1 text-[13px] text-muted">
          {t('setup.live.retention')}
          <Input
            type="number"
            min={1}
            max={365}
            className="w-24 fig"
            value={retentionValue}
            onChange={(event) => setRetention(event.target.value)}
          />
        </label>
        <label className="flex flex-col gap-1 text-[13px] text-muted">
          {t('setup.prefs.maxPing')}
          <Input
            type="number"
            min={20}
            max={2000}
            step={10}
            disabled={autoValue}
            className="w-28 fig disabled:opacity-55"
            value={maxPingValue}
            onChange={(event) => setMaxPing(event.target.value)}
          />
        </label>
        <label className="flex flex-col gap-1 text-[13px] text-muted">
          {t('setup.prefs.maxDistance')}
          <Input
            type="number"
            min={1}
            max={500}
            step="any"
            disabled={autoValue}
            className="w-28 fig disabled:opacity-55"
            value={maxDistanceValue}
            onChange={(event) => setMaxDistance(event.target.value)}
          />
        </label>
        <Button type="submit" disabled={save.busy}>
          {t('setup.prefs.save')}
        </Button>
      </form>
      {manualDiffersFromReported && reportedLimits && (
        <p className="flex items-start gap-1.5 text-[13px] text-warning">
          <Info className="mt-0.5 size-3.5 shrink-0" />
          {t('setup.prefs.manualDiffers', {
            ping: reportedLimits.pingMs,
            distance: formatDist(reportedLimits.distanceStuds),
          })}
        </p>
      )}
      <p className="text-[13px] text-muted">{t('setup.prefs.thresholdsHint')}</p>
      {saved && <Notice tone="success">{t('setup.prefs.saved')}</Notice>}
      {save.error && <Notice tone="error">{save.error}</Notice>}
    </div>
  )
}

function LiveCard() {
  const { t, lang } = useI18n()
  const status = useContext(StatusContext)
  const { data: settings, error: settingsError } = usePoll((signal) => api.settings(signal), 30_000, 'settings')
  const save = useAction()
  const drain = useAction()
  const [saved, setSaved] = useState(false)
  const [drainRequested, setDrainRequested] = useState(false)
  const [invalidUniverse, setInvalidUniverse] = useState(false)
  // null = untouched, so the field mirrors the saved setting.
  const [universeInput, setUniverseInput] = useState<string | null>(null)
  const [dataStoreInput, setDataStoreInput] = useState<string | null>(null)
  const [apiKey, setApiKey] = useState('')

  const universeId = universeInput ?? String(settings?.universeId || '')
  const dataStoreName = dataStoreInput ?? (settings?.dataStoreName || DEFAULT_DATA_STORE)

  const submit = async () => {
    setSaved(false)
    const trimmedUniverse = universeId.trim()
    const valid = /^\d+$/.test(trimmedUniverse)
    setInvalidUniverse(!valid)
    if (!valid) return
    const result = await save.run(() =>
      api.saveSettings({
        universeId: trimmedUniverse,
        apiKey: apiKey.trim() || undefined,
        dataStoreName: dataStoreName.trim() || DEFAULT_DATA_STORE,
      }),
    )
    if (result) {
      setSaved(true)
      setApiKey('')
    }
  }

  const drainNow = async () => {
    setDrainRequested(false)
    if (await drain.run(api.drain)) setDrainRequested(true)
  }

  return (
    <SetupCard title={t('setup.live.title')} description={t('setup.live.description')}>
      <div className="rounded-md border p-3 text-sm">
        <a
          href={CREDENTIALS_URL}
          target="_blank"
          rel="noreferrer"
          className="inline-flex items-center gap-1.5 text-ink underline decoration-control underline-offset-4 hover:decoration-ink"
        >
          {t('setup.live.createKey')}
          <ExternalLink className="size-3.5" />
        </a>
        <h3 className="mt-3 text-[13px] font-medium text-muted">{t('setup.live.permissions')}</h3>
        <ul className="mt-1 fig text-[13px]">
          {PERMISSIONS.map((permission) => (
            <li key={permission}>universe-datastores.objects:{permission}</li>
          ))}
        </ul>
        <p className="mt-2 text-[13px] text-muted">{t('setup.live.permissionsRestrict')}</p>
        <p className="mt-2 flex items-start gap-1.5 text-[13px] text-warning">
          <Info className="mt-0.5 size-3.5 shrink-0" />
          {t('setup.live.expiry')}
        </p>
      </div>

      <form
        className="flex flex-col gap-3"
        onSubmit={(event) => {
          event.preventDefault()
          void submit()
        }}
      >
        <label className="flex flex-col gap-1 text-[13px] text-muted">
          {t('setup.live.universeId')}
          <Input
            inputMode="numeric"
            autoComplete="off"
            className="fig"
            value={universeId}
            onChange={(event) => setUniverseInput(event.target.value)}
          />
        </label>
        <label className="flex flex-col gap-1 text-[13px] text-muted">
          {t('setup.live.apiKey')}
          <Input
            type="password"
            autoComplete="new-password"
            className="fig"
            placeholder={settings?.hasApiKey ? t('setup.live.apiKeyKeep') : t('setup.live.apiKeyPaste')}
            value={apiKey}
            onChange={(event) => setApiKey(event.target.value)}
          />
        </label>
        <label className="flex flex-col gap-1 text-[13px] text-muted">
          {t('setup.live.dataStore')}
          <Input
            autoComplete="off"
            className="fig"
            value={dataStoreName}
            onChange={(event) => setDataStoreInput(event.target.value)}
          />
        </label>
        <Button type="submit" variant="primary" disabled={save.busy || !settings} className="self-start">
          {save.busy && <Loader2 className="animate-spin" />}
          {t('setup.live.save')}
        </Button>
        {invalidUniverse && <Notice tone="error">{t('setup.live.universeInvalid')}</Notice>}
        {saved && <Notice tone="success">{t('setup.live.saved')}</Notice>}
        {save.error && <Notice tone="error">{save.error}</Notice>}
      </form>

      {settingsError && <ErrorState error={settingsError} />}
      {settings && (
        <div className="border-t pt-3">
          <h3 className="mb-2 text-[13px] font-medium">{t('setup.live.current')}</h3>
          <Details
            items={[
              [t('setup.live.universeId'), settings.universeId || EMPTY],
              [t('setup.live.dataStore'), settings.dataStoreName || EMPTY],
              [t('setup.live.keyStatus'), settings.hasApiKey ? t('setup.live.keySaved') : t('setup.live.keyMissing')],
              [t('setup.live.retention'), settings.retentionDays],
              [t('setup.live.liveTail'), settings.liveTail ? t('common.yes') : t('common.no')],
              [t('setup.live.port'), settings.port],
            ]}
          />
        </div>
      )}
      {settings && (
        <Preferences
          liveTail={settings.liveTail}
          retentionDays={settings.retentionDays}
          anomalyPingMs={settings.anomalyPingMs}
          anomalyDistanceStuds={settings.anomalyDistanceStuds}
          anomalyLimitsOrigin={settings.anomalyLimitsOrigin}
          reportedLimits={settings.reportedLimits}
        />
      )}

      {status && (
        <div className="flex flex-col gap-2 border-t pt-3">
          <h3 className="text-[13px] font-medium">{t('setup.live.drainer')}</h3>
          <Details
            items={[
              [t('setup.live.state'), t(`status.${status.drainer.state}`)],
              [t('setup.live.lastRun'), formatDateTime(status.drainer.lastRunUtc, lang)],
              [t('setup.live.lastSuccess'), formatDateTime(status.drainer.lastSuccessUtc, lang)],
              [
                t('setup.live.lastError'),
                status.drainer.lastError ? (
                  <span className="text-negative">{status.drainer.lastError}</span>
                ) : (
                  EMPTY
                ),
              ],
              [t('setup.live.pendingKeys'), status.drainer.pendingKeys],
              [t('setup.live.drainedKeys'), status.drainer.drainedKeys],
            ]}
          />
          <Button className="self-start" disabled={drain.busy || !status.configured} onClick={() => void drainNow()}>
            <RefreshCw className={drain.busy ? 'animate-spin' : undefined} />
            {t('setup.live.drainNow')}
          </Button>
          {drainRequested && <Notice tone="success">{t('setup.live.drainStarted')}</Notice>}
          {drain.error && <Notice tone="error">{drain.error}</Notice>}
        </div>
      )}
    </SetupCard>
  )
}

function McpCard() {
  const { t } = useI18n()
  const status = useContext(StatusContext)
  const { data: settings } = usePoll((signal) => api.settings(signal), 30_000, 'settings-mcp')
  const port = settings?.port ?? 7878
  const url = `http://127.0.0.1:${port}/mcp`
  const dataDir = status?.dataDir
  const configSnippet = JSON.stringify(
    {
      mcpServers: {
        Combat_Telemetry: {
          command: 'CombatTelemetry',
          args: dataDir ? ['--mcp', '--data-dir', dataDir] : ['--mcp'],
        },
      },
    },
    null,
    2,
  )

  return (
    <SetupCard title={t('setup.mcp.title')} description={t('setup.mcp.description')}>
      <Details items={[[t('setup.mcp.endpoint'), url]]} />
      <div>
        <div className="mb-1.5 flex items-center justify-between gap-2">
          <h3 className="text-[13px] font-medium text-muted">{t('setup.mcp.config')}</h3>
          <CopyButton size="sm" variant="ghost" getText={() => configSnippet} />
        </div>
        <pre className="overflow-x-auto rounded-md border bg-background p-3 fig text-[11px] leading-5">
          <code>{configSnippet}</code>
        </pre>
      </div>
      <p className="text-[13px] text-muted">{t('setup.mcp.hint')}</p>
    </SetupCard>
  )
}

export function Setup() {
  const { t } = useI18n()
  const status = useContext(StatusContext)
  const [confirmStop, setConfirmStop] = useState(false)
  const [stopping, setStopping] = useState(false)
  const [stopped, setStopped] = useState(false)

  const stopApp = async () => {
    setStopping(true)
    try {
      await api.shutdown()
    } catch {
      // Expected if the server closes the connection while shutting down.
    }
    setStopped(true)
  }

  return (
    <>
      <PageHeader title={t('setup.title')} subtitle={t('setup.subtitle')} />
      <div className="flex flex-col gap-8">
        <ProfilesCard />
        <StudioCard />
        <LiveCard />
        <McpCard />
        <DemoCard />
      </div>
      <div className="flex flex-wrap items-center justify-between gap-4 border-t border-line pt-6">
        {status && (
          <p className="fig text-[13px] break-all text-muted">
            {t('setup.footer', { version: status.version, dataDir: status.dataDir })}
          </p>
        )}
        <div className="flex items-center gap-2">
          {stopped ? (
            <Notice tone="success">{t('app.stoppedDescription')}</Notice>
          ) : confirmStop ? (
            <>
              <span className="text-[13px] text-soft">{t('app.stopConfirm')}</span>
              <Button variant="danger" size="sm" disabled={stopping} onClick={() => void stopApp()}>
                <Power />
                {t('app.stopAction')}
              </Button>
              <Button variant="ghost" size="sm" disabled={stopping} onClick={() => setConfirmStop(false)}>
                {t('app.cancel')}
              </Button>
            </>
          ) : (
            <Button variant="danger" size="sm" onClick={() => setConfirmStop(true)}>
              <Power />
              {t('app.stop')}
            </Button>
          )}
        </div>
      </div>
    </>
  )
}
