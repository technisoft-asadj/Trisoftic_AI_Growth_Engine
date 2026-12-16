import { useEffect, useState, type FormEvent } from 'react'
import { Link } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, ApiError } from '../api.ts'

const err = (e: unknown) => (e instanceof ApiError ? e.message : e ? 'Something went wrong' : null)

interface Product { id: string; name: string; isArchived: boolean }
interface Check { name: string; passed: boolean; detail: string }
interface Decision { id: string; contentItemId?: string; version: number; verdict: string; attempt: number; reasons: string; costUsd: number; createdAt: string; checks: Check[] }
interface State {
  enabled: boolean; channel: string; language?: string | null; goal: string; planDays: number; everyDays: number; postTimeUtc: string; postTimesUtc?: string[]; maxPostsPerDay: number; lookaheadHours: number; alsoInstagram?: boolean; useImages: boolean; useVideos: boolean
  lastRunAt?: string | null; lastRunNote?: string | null
  needsYou: { contentItemId: string; reasons: string; createdAt: string; title: string }[]
  week: { verdict: string; n: number; cost: number }[]
  decisions: Decision[]
}

const verdictClass = (v: string) => (v === 'Approved' ? 'badge ok' : v === 'Rejected' || v === 'Escalated' ? 'badge warn' : 'badge')

/** Runs a product's growth loop with nobody pressing anything. The AI reviewer approves what passes every check; anything it is unsure about comes to the "Needs you" list. */
export function AutopilotPage() {
  const products = useQuery({ queryKey: ['products'], queryFn: () => api.get<Product[]>('/api/v1/products') })
  const [chosen, setChosen] = useState('')
  const pid = chosen || products.data?.find((p) => !p.isArchived)?.id || ''
  return (
    <>
      <h2>Autopilot</h2>
      <p className="muted">Switch it on and the platform plans the next days, writes each post, has an AI reviewer approve it, schedules it, publishes it and learns from the results, with no one pressing anything. Replies to comments are not part of this: they still wait for a person.</p>
      <label>Product
        <select value={pid} onChange={(e) => setChosen(e.target.value)}>{products.data?.filter((p) => !p.isArchived).map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}</select>
      </label>
      {pid && <Panel key={pid} pid={pid} />}
    </>
  )
}

function Panel({ pid }: { pid: string }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['autopilot', pid], queryFn: () => api.get<State>(`/api/v1/products/${pid}/autopilot`), refetchInterval: 30000 })
  const [f, setF] = useState({ goal: '', channel: 'Facebook', language: '', planDays: 7, everyDays: 1, postTimesUtc: ['13:00'], maxPostsPerDay: 2, lookaheadHours: 72, useImages: true, useVideos: true, alsoInstagram: false })
  const [loaded, setLoaded] = useState(false)
  useEffect(() => {
    if (q.data && !loaded) {
      setLoaded(true)
      setF({ goal: q.data.goal, channel: q.data.channel, language: q.data.language ?? '', planDays: q.data.planDays, everyDays: q.data.everyDays, postTimesUtc: q.data.postTimesUtc?.length ? q.data.postTimesUtc : [q.data.postTimeUtc], maxPostsPerDay: q.data.maxPostsPerDay, lookaheadHours: q.data.lookaheadHours, useImages: q.data.useImages, useVideos: q.data.useVideos, alsoInstagram: q.data.alsoInstagram ?? false })
    }
  }, [q.data, loaded])
  const save = useMutation({
    mutationFn: (enabled: boolean) => api.put(`/api/v1/products/${pid}/autopilot`, { enabled, ...f, language: f.language || null }),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['autopilot', pid] }),
  })
  // changing the count keeps the first time and spreads the others: 5 hours apart for three posts, 6 for two
  const setTimes = (count: number) => {
    const first = f.postTimesUtc[0] || '13:00'; const [h, m] = first.split(':').map(Number)
    const at = (plus: number) => `${String((h + plus) % 24).padStart(2, '0')}:${String(m || 0).padStart(2, '0')}`
    setF({ ...f, postTimesUtc: count === 1 ? [first] : count === 2 ? [first, at(6)] : [first, at(5), at(10)], maxPostsPerDay: Math.max(f.maxPostsPerDay, count) })
  }
  const run = useMutation({ mutationFn: () => api.post<{ notes: string[] }>(`/api/v1/products/${pid}/autopilot/run`), onSuccess: () => void qc.invalidateQueries({ queryKey: ['autopilot', pid] }) })
  const [open, setOpen] = useState<string | null>(null)
  const d = q.data
  const problem = err(save.error ?? run.error ?? q.error)
  const n = (v: string) => d?.week.find((w) => w.verdict === v)?.n ?? 0

  return (
    <>
      {problem && <p className="error" role="alert">{problem}</p>}
      {d && (
        <div className="card">
          <div className="row" style={{ justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap', gap: 12 }}>
            <div>
              <h3 style={{ margin: 0 }}>Autopilot is <span className={d.enabled ? 'badge ok' : 'badge'}>{d.enabled ? 'ON' : 'OFF'}</span></h3>
              <p className="muted" style={{ margin: '4px 0 0' }}>
                {d.lastRunAt ? <>Last ran {new Date(d.lastRunAt).toLocaleString()}. {d.lastRunNote}</> : 'It has not run yet.'}
              </p>
            </div>
            <div className="row" style={{ gap: 8 }}>
              {d.enabled && <button className="secondary" disabled={run.isPending} onClick={() => run.mutate()}>{run.isPending ? 'Running…' : 'Run now'}</button>}
              <button disabled={save.isPending || !f.goal.trim()} className={d.enabled ? 'secondary' : ''}
                onClick={() => { if (d.enabled || window.confirm('Switch the autopilot on?\n\nPosts will be written, approved by the AI reviewer and published on this Page without you seeing them first. You can switch it off here at any time, and the Pause switch in Admin stops everything.')) save.mutate(!d.enabled) }}>
                {d.enabled ? 'Switch off' : 'Switch on'}
              </button>
            </div>
          </div>
          {run.data && <p className="muted">{run.data.notes.join(' ') || 'Nothing needed doing.'}</p>}
          <p className="muted">Last 7 days: {n('Approved')} approved by the AI reviewer, {n('Rejected')} rejected and rewritten, {n('Escalated')} handed to you.</p>
        </div>
      )}

      {!!d?.needsYou.length && (
        <div className="card">
          <h3>Needs you ({d.needsYou.length})</h3>
          <p className="muted">The reviewer was not sure about these, so nothing is published until you decide. Approve or reject them in <Link to="/approvals">Approvals</Link>.</p>
          {d.needsYou.map((x) => <p key={x.contentItemId}><b>{x.title}</b><br /><span className="muted">{x.reasons}</span></p>)}
        </div>
      )}

      <form className="card" onSubmit={(e: FormEvent) => { e.preventDefault(); save.mutate(d?.enabled ?? false) }}>
        <h3>What it works from</h3>
        <label>Goal
          <textarea rows={3} value={f.goal} maxLength={2000} onChange={(e) => setF({ ...f, goal: e.target.value })} placeholder="For example: grow followers and downloads of Ludo Fight among Pakistani Ludo players" />
        </label>
        <div className="row" style={{ flexWrap: 'wrap', gap: 12 }}>
          <label>Channel<input value={f.channel} onChange={(e) => setF({ ...f, channel: e.target.value })} /></label>
          <label>Language<input value={f.language} onChange={(e) => setF({ ...f, language: e.target.value })} placeholder="en" /></label>
          <label>Posts per day<select value={f.postTimesUtc.length} onChange={(e) => setTimes(Number(e.target.value))}><option value={1}>1</option><option value={2}>2</option><option value={3}>3</option></select></label>
          {f.postTimesUtc.map((t, i) => (
            <label key={i}>Time {f.postTimesUtc.length > 1 ? i + 1 : ''} (UTC)<input type="time" value={t} onChange={(e) => setF({ ...f, postTimesUtc: f.postTimesUtc.map((x, j) => (j === i ? e.target.value : x)) })} /></label>
          ))}
          <label>Post every (days)<input type="number" min={1} max={7} value={f.everyDays} onChange={(e) => setF({ ...f, everyDays: Number(e.target.value) })} /></label>
          <label>Plan length (days)<input type="number" min={3} max={31} value={f.planDays} onChange={(e) => setF({ ...f, planDays: Number(e.target.value) })} /></label>
          <label title="A ceiling, not a target: the number of posts per day comes from Posts per day">Most posts per day (ceiling)<input type="number" min={1} max={5} value={f.maxPostsPerDay} onChange={(e) => setF({ ...f, maxPostsPerDay: Number(e.target.value) })} /></label>
          <label>Write ahead (hours)<input type="number" min={24} max={168} value={f.lookaheadHours} onChange={(e) => setF({ ...f, lookaheadHours: Number(e.target.value) })} /></label>
        </div>
        <label><input type="checkbox" checked={f.useImages} onChange={(e) => setF({ ...f, useImages: e.target.checked })} /> Add pictures to posts when they help: your own uploaded pictures first, then AI cartoon pictures (about $0.04 each, within the monthly limit)</label>
        <label><input type="checkbox" checked={f.useVideos} onChange={(e) => setF({ ...f, useVideos: e.target.checked })} /> Post Reels from your uploaded vertical videos (9:16, 3 to 90 seconds, usage rights set in Assets)</label>
        <label><input type="checkbox" checked={f.alsoInstagram} onChange={(e) => setF({ ...f, alsoInstagram: e.target.checked })} /> Also post to Instagram: each approved post that has a picture or video is copied to your connected Instagram account an hour later, with its own tracked link. Posts without media are skipped (Instagram has no text-only posts). Connect Instagram under Publishing first.</label>
        <p className="muted">The planner chooses text, picture or video for every post, favouring what the results table shows works and otherwise mixing them so we learn. Each picture or video is used once. It never makes video, and AI pictures never show people, app screens or gameplay. If no picture or video is available, the post goes out as text.</p>
        <button type="submit" className="secondary" disabled={save.isPending || !f.goal.trim()}>Save settings</button>
        <p className="muted">It only works from the verified product profile, never publishes more than the daily limit, stops when AI spending reaches its monthly budget, and handles only plans it created itself.</p>
      </form>

      <OwnerOps pid={pid} />

      <GrowthCard pid={pid} />
      <PlayListingCard pid={pid} />
      <AdviceCard pid={pid} />
      <CampaignCard pid={pid} />
      <BoostCard pid={pid} />
      <NewsFeeds pid={pid} />
      <LinkClicks pid={pid} />

      <Learnings pid={pid} />

      <div className="card">
        <h3>What the AI reviewer decided</h3>
        {d && d.decisions.length === 0 && <p className="muted">No decisions yet.</p>}
        {!!d?.decisions.length && (
          <table>
            <thead><tr><th>When</th><th>Decision</th><th>Why</th><th /></tr></thead>
            <tbody>{d.decisions.map((x) => (
              <tr key={x.id}>
                <td>{new Date(x.createdAt).toLocaleString()}</td>
                <td><span className={verdictClass(x.verdict)}>{x.verdict}</span></td>
                <td>{x.reasons}{open === x.id && <ul>{x.checks.map((c, i) => <li key={i}>{c.passed ? '✓' : '✗'} {c.name}{c.passed ? '' : `: ${c.detail}`}</li>)}</ul>}</td>
                <td>{x.checks.length > 0 && <button className="link" onClick={() => setOpen(open === x.id ? null : x.id)}>{open === x.id ? 'Hide checks' : 'Checks'}</button>}</td>
              </tr>
            ))}</tbody>
          </table>
        )}
      </div>
    </>
  )
}

interface LearningRow { id: string; statement: string; howToTest?: string | null; status: string; confidence: string; evidence?: string | null; timesTested: number; fromReview: boolean }
const learnClass = (s: string) => (s === 'Supported' ? 'badge ok' : s === 'Contradicted' ? 'badge warn' : 'badge')

/** What we think works, what the results later showed, and how sure we are. Every new plan has to test the open ones. */
function Learnings({ pid }: { pid: string }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['learnings', pid], queryFn: () => api.get<LearningRow[]>(`/api/v1/products/${pid}/learnings`) })
  const [text, setText] = useState('')
  const reload = () => void qc.invalidateQueries({ queryKey: ['learnings', pid] })
  const add = useMutation({ mutationFn: () => api.post(`/api/v1/products/${pid}/learnings`, { statement: text }), onSuccess: () => { setText(''); reload() } })
  const retire = useMutation({ mutationFn: (id: string) => api.post(`/api/v1/learnings/${id}/retire`), onSuccess: reload })
  const rows = q.data ?? []
  return (
    <div className="card">
      <h3>What we are learning</h3>
      <p className="muted">After each plan (and every week while a long plan runs) the review adds guesses worth testing and judges the open ones from the results. The next plan must test the open ones. A verdict of "supported" or "contradicted" needs at least 5 posts with figures; otherwise it stays open as inconclusive and is retired after 3 tests.</p>
      {rows.length === 0 && <p className="muted">Nothing yet. The first review adds entries here.</p>}
      {rows.map((l) => (
        <p key={l.id}>
          <span className={learnClass(l.status)}>{l.status}</span> <b>{l.statement}</b>
          {l.status !== 'Open' || l.timesTested > 0 ? <span className="muted"> · confidence {l.confidence} · tested {l.timesTested}x</span> : null}
          {l.howToTest && <><br /><span className="muted">How to test: {l.howToTest}</span></>}
          {l.evidence && <><br /><span className="muted">Result: {l.evidence}</span></>}
          {l.status === 'Open' && <> <button className="link" disabled={retire.isPending} onClick={() => { if (window.confirm('Retire this hypothesis? Plans will stop testing it.')) retire.mutate(l.id) }}>Retire</button></>}
        </p>
      ))}
      <form className="row" onSubmit={(e: FormEvent) => { e.preventDefault(); add.mutate() }}>
        <label style={{ flex: 1 }}>Add your own guess<input value={text} maxLength={300} onChange={(e) => setText(e.target.value)} placeholder="For example: posts in the evening get more comments than posts at lunchtime" /></label>
        <button type="submit" className="secondary" disabled={add.isPending || text.trim().length < 5}>Add</button>
      </form>
      {err(add.error ?? retire.error) && <p className="error" role="alert">{err(add.error ?? retire.error)}</p>}
    </div>
  )
}

interface OpsData { alerts: { id: string; key: string; severity: string; message: string; openedAt: string }[]; digests: { id: string; subject: string; body: string; createdAt: string; emailed: boolean }[] }

/** Problems that need the owner, and the weekly report. Alerts close by themselves when the cause is gone. */
function OwnerOps({ pid }: { pid: string }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['ops', pid], queryFn: () => api.get<OpsData>(`/api/v1/products/${pid}/ops`), refetchInterval: 60000 })
  const reload = () => void qc.invalidateQueries({ queryKey: ['ops', pid] })
  const check = useMutation({ mutationFn: () => api.post(`/api/v1/products/${pid}/ops/check`), onSuccess: reload })
  const digest = useMutation({ mutationFn: () => api.post(`/api/v1/products/${pid}/ops/digest`), onSuccess: reload })
  const alerts = q.data?.alerts ?? []; const digests = q.data?.digests ?? []
  return (
    <div className="card">
      <h3>Problems and weekly report</h3>
      {alerts.length === 0 ? <p className="muted">No open problems.</p> : alerts.map((x) => (
        <p key={x.id}><span className={x.severity === 'critical' ? 'badge warn' : 'badge'}>{x.severity}</span> {x.message} <span className="muted">since {new Date(x.openedAt).toLocaleString()}</span></p>
      ))}
      <div className="row">
        <button className="secondary" disabled={check.isPending} onClick={() => check.mutate()}>Check now</button>
        <button className="secondary" disabled={digest.isPending} onClick={() => digest.mutate()}>Write this week's report now</button>
      </div>
      {digests.length === 0 && <p className="muted">The first weekly report is written a week after the autopilot starts. If an owner email is configured on the server, problems and reports are also emailed.</p>}
      {digests.map((d, i) => (
        <details key={d.id} open={i === 0}>
          <summary><b>{d.subject}</b> <span className="muted">{new Date(d.createdAt).toLocaleDateString()}{d.emailed ? ' · emailed' : ''}</span></summary>
          <pre style={{ whiteSpace: 'pre-wrap', fontFamily: 'inherit' }}>{d.body}</pre>
        </details>
      ))}
      {err(check.error ?? digest.error) && <p className="error" role="alert">{err(check.error ?? digest.error)}</p>}
    </div>
  )
}

interface LinkRowData { id: string; code: string; shortUrl?: string | null; destination: string; label?: string | null; channel: string; contentItemId?: string | null; createdAt: string; clicks: number; unique: number; lastClickAt?: string | null }
interface LinkReport { days: number; totalClicks: number; totalUnique: number; note: string; byPost: { contentItemId: string; clicks: number; unique: number; lastClickAt?: string | null; links: LinkRowData[] }[]; byDay: { day: string; clicks: number }[]; loose: LinkRowData[] }

interface NewsData {
  sources: { id: string; name: string; url: string; enabled: boolean; lastFetchedAt?: string | null; lastError?: string | null }[]
  items: { id: string; title: string; publisher: string; url: string; publishedAt: string }[]
  usedByAi: number; maxAgeDays: number; suggested: { name: string; url: string }[]
}

/** The news feeds this product follows. The AI may write news posts only about the saved articles shown here; it never searches the web or guesses. */
function NewsFeeds({ pid }: { pid: string }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['news', pid], queryFn: () => api.get<NewsData>(`/api/v1/products/${pid}/news`), refetchInterval: 60000 })
  const refresh = () => void qc.invalidateQueries({ queryKey: ['news', pid] })
  const [name, setName] = useState(''); const [url, setUrl] = useState('')
  const add = useMutation({ mutationFn: () => api.post(`/api/v1/products/${pid}/news/sources`, { name, url }), onSuccess: () => { setName(''); setUrl(''); refresh() } })
  const addSuggested = useMutation({ mutationFn: () => api.post(`/api/v1/products/${pid}/news/sources/suggested`), onSuccess: refresh })
  const remove = useMutation({ mutationFn: (id: string) => api.del(`/api/v1/products/${pid}/news/sources/${id}`), onSuccess: refresh })
  const fetchNow = useMutation({ mutationFn: () => api.post<{ added: number }>(`/api/v1/products/${pid}/news/refresh`), onSuccess: refresh })
  const d = q.data
  return (
    <div className="card">
      <h3>News feeds</h3>
      <p className="muted">For news and event posts. The autopilot reads these feeds every few hours and saves each article's headline, publisher, date and link. The AI may write about an article only from what is saved here, names the publisher and links to the original. Articles older than {d?.maxAgeDays ?? 10} days are not used.</p>
      {d && d.sources.length === 0 && <p className="muted">No feeds yet, so there are no news posts.</p>}
      {d && d.sources.length > 0 && (
        <table>
          <thead><tr><th>Source</th><th>Last read</th><th>Status</th><th /></tr></thead>
          <tbody>
            {d.sources.map((s) => (
              <tr key={s.id}>
                <td>{s.name}<div className="muted" style={{ fontSize: '0.8em' }}>{s.url}</div></td>
                <td>{s.lastFetchedAt ? new Date(s.lastFetchedAt).toLocaleString() : 'not yet'}</td>
                <td>{s.lastError ? <span className="muted">{s.lastError}</span> : s.lastFetchedAt ? 'ok' : '-'}</td>
                <td><button type="button" className="link" onClick={() => remove.mutate(s.id)} disabled={remove.isPending}>remove</button></td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      <div className="row">
        {d && d.suggested.length > 0 && <button type="button" className="secondary" onClick={() => addSuggested.mutate()} disabled={addSuggested.isPending}>Add the {d.suggested.length} suggested tech feeds</button>}
        {d && d.sources.length > 0 && <button type="button" className="secondary" onClick={() => fetchNow.mutate()} disabled={fetchNow.isPending}>{fetchNow.isPending ? 'Reading…' : 'Read the feeds now'}</button>}
      </div>
      {fetchNow.data && <p className="muted">{fetchNow.data.added} new article(s) saved.</p>}
      {err(add.error ?? addSuggested.error ?? remove.error ?? fetchNow.error) && <p className="error" role="alert">{err(add.error ?? addSuggested.error ?? remove.error ?? fetchNow.error)}</p>}
      <h4>Add a feed</h4>
      <form className="row" onSubmit={(e: FormEvent) => { e.preventDefault(); add.mutate() }}>
        <label>Name (shown as the publisher)<input required value={name} onChange={(e) => setName(e.target.value)} placeholder="TechCrunch" /></label>
        <label style={{ flex: 2 }}>Feed address (RSS or Atom)<input type="url" required value={url} onChange={(e) => setUrl(e.target.value)} placeholder="https://techcrunch.com/feed/" /></label>
        <button type="submit" className="secondary" disabled={add.isPending || name.length < 1 || url.length < 10}>Add feed</button>
      </form>
      {d && d.items.length > 0 && (
        <>
          <h4>Recent articles the AI can use ({d.usedByAi})</h4>
          <ul>{d.items.slice(0, 12).map((i) => <li key={i.id}><a href={i.url} target="_blank" rel="noreferrer">{i.title}</a> <span className="muted">— {i.publisher}, {new Date(i.publishedAt).toLocaleDateString()}</span></li>)}</ul>
        </>
      )}
    </div>
  )
}

interface GrowthTaskView { id: string; day: string; kind: string; title: string; detail: string; draft: string | null; done: boolean }
interface GrowthData {
  generatedAt: string | null; edited: boolean; tagsPerPost: number
  hashtags: { core: string[]; niche: string[]; local: string[] }
  keywords: string[]
  communities: { kind: string; name: string; searchTerm: string; why: string; howToEngage: string; sampleComment: string | null }[]
  tasks: GrowthTaskView[]
}

/** Hashtags for Instagram, search keywords, community ideas and a daily to-do list. Meta does not let a tool join groups or invite people, so a person does those. */
type PlayData = { configured: boolean; package: string | null; language: string; status: string | null; title: string | null; shortDescription: string | null; fullDescription: string | null; autoApply: boolean; note: string | null; appliedAt: string | null; generatedAt: string | null; canRevert: boolean }

function PlayListingCard({ pid }: { pid: string }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['play', pid], queryFn: () => api.get<PlayData>(`/api/v1/products/${pid}/play-listing`), refetchInterval: 60000 })
  const refresh = () => void qc.invalidateQueries({ queryKey: ['play', pid] })
  const generate = useMutation({ mutationFn: () => api.post(`/api/v1/products/${pid}/play-listing/generate`), onSuccess: refresh })
  const apply = useMutation({ mutationFn: () => api.post(`/api/v1/products/${pid}/play-listing/apply`), onSuccess: refresh })
  const revert = useMutation({ mutationFn: () => api.post(`/api/v1/products/${pid}/play-listing/revert`), onSuccess: refresh })
  const auto = useMutation({ mutationFn: (v: boolean) => api.put(`/api/v1/products/${pid}/play-listing/settings`, { autoApply: v }), onSuccess: refresh })
  const d = q.data
  if (!d || !d.package) return null
  const e = err(generate.error ?? apply.error ?? revert.error ?? auto.error)
  return (
    <div className="card">
      <h3>Google Play listing</h3>
      <p className="muted">The AI writes the store title and descriptions from the verified facts, keeps to Google Play's rules (no ranking words, no emoji, no keyword stuffing) and, once a Google Play account is connected to the server, puts the text live by itself and keeps the old text so it can be put back. App: {d.package}.</p>
      {!d.configured && <p className="muted">No Google Play account is connected to the server yet, so the text is written but not published. Copy it into Play Console, or ask for the connection to be set up.</p>}
      <div className="row">
        <button type="button" className="secondary" onClick={() => generate.mutate()} disabled={generate.isPending}>{generate.isPending ? 'Writing…' : d.title ? 'Write it again' : 'Write the listing'}</button>
        {d.configured && d.title && d.status !== 'Applied' && <button type="button" onClick={() => apply.mutate()} disabled={apply.isPending}>{apply.isPending ? 'Publishing…' : 'Put it live on Google Play'}</button>}
        {d.canRevert && <button type="button" className="secondary" onClick={() => revert.mutate()} disabled={revert.isPending}>Put the earlier text back</button>}
      </div>
      {d.configured && <label className="row" style={{ alignItems: 'center', gap: 8 }}><input type="checkbox" checked={d.autoApply} onChange={(ev) => auto.mutate(ev.target.checked)} /> Let the autopilot change the listing by itself when the profile changes (at most once every 30 days)</label>}
      {e && <p className="error" role="alert">{e}</p>}
      {d.status && <p><b>Status:</b> {d.status}{d.appliedAt ? `, live since ${new Date(d.appliedAt).toLocaleDateString()}` : ''}{d.note ? ` — ${d.note}` : ''}</p>}
      {d.title && (
        <>
          <p><b>Title:</b> {d.title}</p>
          <p><b>Short description:</b> {d.shortDescription}</p>
          <details><summary className="muted">Full description</summary><pre style={{ whiteSpace: 'pre-wrap' }}>{d.fullDescription}</pre></details>
        </>
      )}
    </div>
  )
}

type BoostData = { configured: boolean; ceilingMinor: number | null; enabled: boolean; adAccountId: string; dailyBudget: number; days: number; countries: string; currency: string; lastError: string | null; boosts: { id: string; status: string; startsAt: string; endsAt: string; days: number; dailyBudget: number; spend: number | null; currency: string; reach: number | null; reachBefore: number | null; impressions: number | null; note: string | null }[] }

function BoostCard({ pid }: { pid: string }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['boost', pid], queryFn: () => api.get<BoostData>(`/api/v1/publishing/products/${pid}/boost`), refetchInterval: 60000 })
  const refresh = () => void qc.invalidateQueries({ queryKey: ['boost', pid] })
  const d = q.data
  const [account, setAccount] = useState(''); const [budget, setBudget] = useState('3'); const [days, setDays] = useState('2'); const [countries, setCountries] = useState('US'); const [loaded, setLoaded] = useState(false)
  if (d && !loaded) { setLoaded(true); setAccount(d.adAccountId); setBudget(String(d.dailyBudget || 3)); setDays(String(d.days)); setCountries(d.countries) }
  const save = useMutation({ mutationFn: (enabled: boolean) => api.put(`/api/v1/publishing/products/${pid}/boost`, { enabled, adAccountId: account, dailyBudget: Number(budget), days: Number(days), countries }), onSuccess: refresh })
  const stop = useMutation({ mutationFn: (id: string) => api.post(`/api/v1/publishing/products/${pid}/boost/${id}/stop`), onSuccess: refresh })
  if (!d) return null
  const e = err(save.error ?? stop.error)
  return (
    <div className="card">
      <h3>Paid boost</h3>
      <p className="muted">When on, the tool picks the one Facebook post that clearly reached more people than the page's typical post (at least 1.25 times, at least 3 hours old and not older than 3 days) and puts a small budget behind it through Meta ads. It spends at most the daily budget times the number of days, and Meta itself enforces that ceiling. It starts only one boost at a time per product and never boosts the same post twice. It costs real money, so it stays off until you turn it on.</p>
      {!d.configured && <p className="muted">Meta ad access is not set up on the server yet, so boosting cannot start.</p>}
      <form onSubmit={(ev: FormEvent) => { ev.preventDefault(); save.mutate(true) }}>
        <label>Meta ad account number<input value={account} onChange={(ev) => setAccount(ev.target.value)} placeholder="1234567890" /></label>
        <label>Most to spend per day (in the ad account's currency{d.currency ? `, ${d.currency}` : ''})<input type="number" min="0" step="0.5" value={budget} onChange={(ev) => setBudget(ev.target.value)} /></label>
        <label>Days a boost runs (1 to 7)<input type="number" min="1" max="7" value={days} onChange={(ev) => setDays(ev.target.value)} /></label>
        <label>Countries to show it in (two-letter codes, for example US, PK)<input value={countries} onChange={(ev) => setCountries(ev.target.value)} /></label>
        <div className="row">
          <button type="submit" disabled={save.isPending}>{d.enabled ? 'Save' : 'Turn boosting on'}</button>
          {d.enabled && <button type="button" className="secondary" onClick={() => save.mutate(false)} disabled={save.isPending}>Turn boosting off</button>}
          <span className="muted">{d.enabled ? 'On.' : 'Off.'}{d.ceilingMinor ? ` The server allows at most ${d.ceilingMinor / 100} a day across all boosts.` : ''}</span>
        </div>
      </form>
      {(e || d.lastError) && <p className="error" role="alert">{e ?? d.lastError}</p>}
      {d.boosts.length > 0 && (
        <>
          <h4>Recent boosts</h4>
          <ul style={{ listStyle: 'none', padding: 0 }}>
            {d.boosts.map((b) => (
              <li key={b.id} style={{ marginBottom: 8 }}>
                <b>{b.status}</b> · {new Date(b.startsAt).toLocaleDateString()} for {b.days} day(s) · spent {b.spend ?? 0} of at most {b.dailyBudget * b.days} {b.currency}
                {b.reach != null ? ` · reached ${b.reach} people` : ''}{b.reachBefore != null ? ` (the post had reached ${b.reachBefore} before)` : ''}{b.note ? ` — ${b.note}` : ''}
                {b.status === 'Active' && <> <button type="button" className="secondary" onClick={() => stop.mutate(b.id)} disabled={stop.isPending}>Stop now</button></>}
              </li>
            ))}
          </ul>
        </>
      )}
    </div>
  )
}

interface AdviceData { generatedAt: string | null; advice: null | { verdict: string; headline: string; why: string[]; startDate: string | null; days: number | null; countries: string[]; angle: string | null; factors: { id: string; effect: string; title: string | null; date: string | null; url: string | null }[]; beforeYouStart: string[]; signals: string[] } }
const VERDICTS: Record<string, string> = { Run: 'Good time to run', Prepare: 'Get ready for a better date', Wait: 'Wait for now', NotReady: 'Not ready yet' }

/** Whether and when to run a campaign. Advice only: it never starts one. */
function AdviceCard({ pid }: { pid: string }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['advice', pid], queryFn: () => api.get<AdviceData>(`/api/v1/products/${pid}/campaign-advice`), refetchInterval: 300000 })
  const ask = useMutation({ mutationFn: () => api.post(`/api/v1/products/${pid}/campaign-advice`), onSuccess: () => void qc.invalidateQueries({ queryKey: ['advice', pid] }) })
  const d = q.data
  if (!d) return null
  const a = d.advice
  return (
    <div className="card">
      <h3>Campaign advice</h3>
      <p className="muted">The AI looks at your page results, earlier campaigns, public holidays and recent headlines, and suggests whether and when to run a campaign. It is a suggestion, not a prediction: it cannot see installs, and headlines may be incomplete. It never starts or pays for anything. Refreshed every week.</p>
      <button type="button" className="secondary" onClick={() => ask.mutate()} disabled={ask.isPending}>{ask.isPending ? 'Looking…' : 'Check now'}</button>
      {err(ask.error) && <p className="error" role="alert">{err(ask.error)}</p>}
      {a && (
        <>
          <h4>{VERDICTS[a.verdict] ?? a.verdict}: {a.headline}</h4>
          {a.startDate && <p><b>Suggested:</b> start {a.startDate}, run {a.days} days{a.countries.length > 0 ? `, in ${a.countries.join(', ')}` : ''}{a.angle ? `. Lead with: ${a.angle}` : ''}</p>}
          <ul>{a.why.map((w, i) => <li key={i}>{w}</li>)}</ul>
          {a.factors.length > 0 && <><b>What is happening outside</b><ul>{a.factors.map((f) => <li key={f.id}>{f.url ? <a href={f.url} target="_blank" rel="noreferrer">{f.title}</a> : f.title}{f.date ? ` (${f.date})` : ''} — {f.effect}</li>)}</ul></>}
          {a.beforeYouStart.length > 0 && <><b>Before you start</b><ul>{a.beforeYouStart.map((w, i) => <li key={i}>{w}</li>)}</ul></>}
          <p className="muted">{a.signals.join('. ')}. {d.generatedAt ? `Made ${new Date(d.generatedAt).toLocaleDateString()}.` : ''}</p>
        </>
      )}
    </div>
  )
}

interface CampaignAdView { headlines: string[]; descriptions: string[]; number: number; angle: string; headline: string; primaryText: string; description: string; imageAssetId: string | null; paused: boolean; spend: number; impressions: number; clicks: number }
interface CampaignView { platform: string; conversions: number | null; id: string; status: string; adAccountId: string; currency: string; dailyBudget: number; total: number; days: number; countries: string; strategy: string; spend: number | null; impressions: number | null; clicks: number | null; note: string | null; startsAt: string | null; endsAt: string | null; ads: CampaignAdView[] }

/** An AI-written campaign that sends people to the app's Google Play page. Writing it is free of ad spend; a person starts it. */
function CampaignCard({ pid }: { pid: string }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['campaigns', pid], queryFn: () => api.get<{ configured: boolean; googleConfigured: boolean; campaigns: CampaignView[] }>(`/api/v1/publishing/products/${pid}/campaigns`), refetchInterval: 60000 })
  const refresh = () => void qc.invalidateQueries({ queryKey: ['campaigns', pid] })
  const [account, setAccount] = useState(''); const [budget, setBudget] = useState('300'); const [days, setDays] = useState('7'); const [countries, setCountries] = useState('PK'); const [platform, setPlatform] = useState('Meta'); const [loaded, setLoaded] = useState(false)
  const d = q.data
  const last = d?.campaigns[0]
  const google = platform === 'Google'
  const choosePlatform = (p: string) => { const prev = d?.campaigns.find((c) => c.platform === p); setPlatform(p); setAccount(prev?.adAccountId ?? '') }
  if (d && !loaded) { setLoaded(true); if (last) { setPlatform(last.platform); setAccount(last.adAccountId); setBudget(String(last.dailyBudget)); setDays(String(last.days)); setCountries(last.countries) } }
  const write = useMutation({ mutationFn: () => api.post(`/api/v1/publishing/products/${pid}/campaigns`, { platform, adAccountId: account, dailyBudget: Number(budget), days: Number(days), countries }), onSuccess: refresh })
  const act = useMutation({ mutationFn: (v: { id: string; what: 'start' | 'stop' }) => api.post(`/api/v1/publishing/products/${pid}/campaigns/${v.id}/${v.what}`), onSettled: refresh })
  if (!d) return null
  const e = err(write.error ?? act.error)
  return (
    <div className="card">
      <h3>Download campaign</h3>
      <p className="muted">The AI writes the ads from the verified profile and the past results, aimed at installs on Android phones. Writing them spends nothing on advertising. Starting a campaign does.</p>
      {google
        ? <p className="muted">Google places the ads on Search, Google Play, YouTube and other apps, and reports installs when its Play tracking is set up. Google only takes an average daily budget and may spend more than that on some days. This tool checks spend every 10 minutes and pauses the campaign at the total, but Google reports spend late, so the final amount can end up above it.</p>
        : <p className="muted">Meta shows ads that open the app on Google Play. It counts clicks, not installs: see installs in Play Console. Meta never spends more than the total. After two days, an ad clicked less than half as often as the best one is paused.</p>}
      {!google && !d.configured && <p className="muted">Meta ad access is not set up on the server yet.</p>}
      {google && !d.googleConfigured && <p className="muted">Google Ads access is not set up on the server yet.</p>}
      <form onSubmit={(ev: FormEvent) => { ev.preventDefault(); write.mutate() }}>
        <label>Where to advertise<select value={platform} onChange={(ev) => choosePlatform(ev.target.value)}><option value="Meta">Meta (Facebook and Instagram)</option><option value="Google">Google Ads</option></select></label>
        <label>{google ? 'Google Ads customer ID' : 'Meta ad account number'}<input value={account} onChange={(ev) => setAccount(ev.target.value)} placeholder={google ? '123-456-7890' : '1234567890'} /></label>
        <label>Daily budget (in the ad account's currency)<input type="number" min="0" step="1" value={budget} onChange={(ev) => setBudget(ev.target.value)} /></label>
        <label>Days (1 to 30)<input type="number" min="1" max="30" value={days} onChange={(ev) => setDays(ev.target.value)} /></label>
        <label>Countries (two-letter codes)<input value={countries} onChange={(ev) => setCountries(ev.target.value)} /></label>
        <button type="submit" className="secondary" disabled={write.isPending}>{write.isPending ? 'Writing the ads…' : last?.status === 'Draft' ? 'Write them again' : 'Write a campaign'}</button>
      </form>
      {e && <p className="error" role="alert">{e}</p>}
      {d.campaigns.map((c) => (
        <div key={c.id} style={{ marginTop: 16 }}>
          <h4>{c.platform} · {c.status} · {c.dailyBudget} {c.currency} a day for {c.days} day(s), {c.platform === 'Google' ? 'to be paused at' : 'at most'} {c.total} {c.currency} · {c.countries}</h4>
          <p className="muted">{c.strategy}</p>
          {c.impressions != null && <p>Spent {c.spend ?? 0} {c.currency} · shown {c.impressions} times · {c.clicks} clicks{c.platform === 'Google' ? ` · ${c.conversions ?? 0} installs counted by Google` : ' to Google Play'}</p>}
          {c.note && <p className="error">{c.note}</p>}
          <ul style={{ listStyle: 'none', padding: 0 }}>
            {c.ads.map((a) => a.headlines.length > 0 ? (
              <li key={a.number}><b>Headlines</b><br />{a.headlines.join(' · ')}<br /><b>Descriptions</b>{a.descriptions.map((t) => <span key={t}><br />{t}</span>)}</li>
            ) : (
              <li key={a.number} style={{ display: 'flex', gap: 12, marginBottom: 12 }}>
                {a.imageAssetId && <img src={`/api/v1/assets/${a.imageAssetId}/content`} alt="" width={96} height={96} style={{ objectFit: 'cover' }} />}
                <span><b>{a.headline}</b> <span className="muted">({a.angle}{a.paused ? ', paused' : ''})</span><br />{a.primaryText}<br /><span className="muted">{a.description}{a.impressions > 0 ? ` · shown ${a.impressions}, clicked ${a.clicks}` : ''}</span></span>
              </li>
            ))}
          </ul>
          {c.status === 'Draft' && <button type="button" onClick={() => { if (window.confirm(c.platform === 'Google' ? `Start this campaign? Google will spend about ${c.dailyBudget} ${c.currency} a day, and more on some days. It is paused at ${c.total} ${c.currency}, but late reporting can take it above that.` : `Start this campaign? Meta may spend up to ${c.total} ${c.currency}.`)) act.mutate({ id: c.id, what: 'start' }) }} disabled={act.isPending}>{act.isPending ? 'Starting…' : c.platform === 'Google' ? `Start (budget ${c.total} ${c.currency})` : `Start (spends up to ${c.total} ${c.currency})`}</button>}
          {c.status === 'Active' && <button type="button" className="secondary" onClick={() => act.mutate({ id: c.id, what: 'stop' })} disabled={act.isPending}>Stop now</button>}
        </div>
      ))}
    </div>
  )
}

function GrowthCard({ pid }: { pid: string }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['growth', pid], queryFn: () => api.get<GrowthData>(`/api/v1/products/${pid}/growth`), refetchInterval: 60000 })
  const refresh = () => void qc.invalidateQueries({ queryKey: ['growth', pid] })
  const generate = useMutation({ mutationFn: () => api.post(`/api/v1/products/${pid}/growth/generate`), onSuccess: refresh })
  const tick = useMutation({ mutationFn: (v: { id: string; done: boolean }) => api.post(`/api/v1/products/${pid}/growth/tasks/${v.id}/done`, { done: v.done }), onSuccess: refresh })
  const [editing, setEditing] = useState(false); const [core, setCore] = useState(''); const [niche, setNiche] = useState(''); const [local, setLocal] = useState('')
  const split = (t: string) => t.split(/[s,]+/).filter(Boolean)
  const save = useMutation({ mutationFn: () => api.put(`/api/v1/products/${pid}/growth/hashtags`, { core: split(core), niche: split(niche), local: split(local) }), onSuccess: () => { setEditing(false); refresh() } })
  const d = q.data
  const startEdit = () => { if (!d) return; setCore(d.hashtags.core.join(' ')); setNiche(d.hashtags.niche.join(' ')); setLocal(d.hashtags.local.join(' ')); setEditing(true) }
  const today = d?.tasks[0]?.day
  const open = d?.tasks.filter((t) => !t.done && t.day === today) ?? []
  const rest = d?.tasks.filter((t) => t.done || t.day !== today) ?? []
  return (
    <div className="card">
      <h3>Growth</h3>
      <p className="muted">Ideas for getting more followers. The AI suggests hashtags, search phrases and kinds of communities from the verified profile. It cannot see live trends and cannot check that a community exists, so treat them as starting points. Facebook and Instagram do not let a tool join groups or invite people, so those are tasks for a person, listed below.</p>
      {d && !d.generatedAt && <p className="muted">No growth ideas yet.</p>}
      <div className="row">
        <button type="button" className="secondary" onClick={() => generate.mutate()} disabled={generate.isPending}>{generate.isPending ? 'Thinking…' : d?.generatedAt ? 'Refresh the ideas' : 'Create the growth ideas'}</button>
        {d?.generatedAt && <span className="muted">Made {new Date(d.generatedAt).toLocaleDateString()}{d.edited ? ', hashtags edited by a person' : ''}; refreshed every {14} days.</span>}
      </div>
      {err(generate.error ?? tick.error ?? save.error) && <p className="error" role="alert">{err(generate.error ?? tick.error ?? save.error)}</p>}

      {d?.generatedAt && (
        <>
          <h4>Today's tasks</h4>
          {open.length === 0 && <p className="muted">Nothing left for today.</p>}
          <ul style={{ listStyle: 'none', padding: 0 }}>
            {open.map((t) => <TaskRow key={t.id} t={t} onTick={(done) => tick.mutate({ id: t.id, done })} />)}
          </ul>
          {rest.length > 0 && <details><summary className="muted">Done, and earlier days ({rest.length})</summary>
            <ul style={{ listStyle: 'none', padding: 0 }}>{rest.map((t) => <TaskRow key={t.id} t={t} onTick={(done) => tick.mutate({ id: t.id, done })} />)}</ul></details>}

          <GrowthResults pid={pid} />

          <h4>Instagram hashtags</h4>
          <p className="muted">{d.tagsPerPost} are added to each Instagram post, a few broad, a few specific and a few local, and the mix changes from post to post. Facebook posts get three.</p>
          {!editing ? (
            <>
              <p><b>Broad:</b> {d.hashtags.core.join(' ') || '-'}</p>
              <p><b>Specific:</b> {d.hashtags.niche.join(' ') || '-'}</p>
              <p><b>Local:</b> {d.hashtags.local.join(' ') || '-'}</p>
              <button type="button" className="secondary" onClick={startEdit}>Edit the hashtags</button>
            </>
          ) : (
            <form onSubmit={(e: FormEvent) => { e.preventDefault(); save.mutate() }}>
              <label>Broad<textarea rows={2} value={core} onChange={(e) => setCore(e.target.value)} /></label>
              <label>Specific<textarea rows={3} value={niche} onChange={(e) => setNiche(e.target.value)} /></label>
              <label>Local<textarea rows={2} value={local} onChange={(e) => setLocal(e.target.value)} /></label>
              <div className="row"><button type="submit" disabled={save.isPending}>Save</button><button type="button" className="secondary" onClick={() => setEditing(false)}>Cancel</button></div>
            </form>
          )}

          {d.keywords.length > 0 && <><h4>Search phrases customers may use</h4><p>{d.keywords.join(' · ')}</p></>}
        </>
      )}
    </div>
  )
}

interface TopicRow { angle: string; hookType: string | null; reach: number | null; views: number | null; engagements: number | null; onInstagram: boolean }
interface ResultsData { measured: number; minMeasured: number; steering: boolean; best: TopicRow[]; weakest: TopicRow[]; note: string }

/** Which posts reached the most people. Once enough posts are measured, the planner is told which angles did best and plans more like them. */
function GrowthResults({ pid }: { pid: string }) {
  const q = useQuery({ queryKey: ['growth-results', pid], queryFn: () => api.get<ResultsData>(`/api/v1/products/${pid}/growth/results`), refetchInterval: 120000 })
  const d = q.data
  if (!d) return null
  const row = (t: TopicRow, i: number) => <li key={i}>{t.angle} <span className="muted">— reached {t.reach ?? '-'}, views {t.views ?? '-'}{t.onInstagram ? ', with its Instagram copy' : ''}{t.hookType ? `, opened with: ${t.hookType}` : ''}</span></li>
  return (
    <>
      <h4>What reached the most people</h4>
      {!d.steering
        ? <p className="muted">{d.measured} of the {d.minMeasured} posts needed have figures so far. Once there are enough, the planner is told which angles reached the most people and plans more like them.</p>
        : <><p className="muted">The planner is using this ranking when it plans. {d.note}</p>
          <b>Reached the most</b><ul>{d.best.map(row)}</ul>
          <b>Reached the fewest</b><ul>{d.weakest.map(row)}</ul></>}
    </>
  )
}

function TaskRow({ t, onTick }: { t: GrowthTaskView; onTick: (done: boolean) => void }) {
  return (
    <li style={{ marginBottom: '0.8em' }}>
      <label style={{ display: 'flex', gap: '0.5em', alignItems: 'flex-start' }}>
        <input type="checkbox" checked={t.done} onChange={(e) => onTick(e.target.checked)} />
        <span><b>{t.title}</b> <span className="muted">({t.day})</span><br /><span className="muted">{t.detail}</span>
          {t.draft && <><br /><i>Draft you can paste:</i> “{t.draft}”</>}</span>
      </label>
    </li>
  )
}

/** Clicks on the short links in posts, per post. A click is someone opening the link; this is not an install count. */
function LinkClicks({ pid }: { pid: string }) {
  const qc = useQueryClient()
  const [days, setDays] = useState(30)
  const q = useQuery({ queryKey: ['links', pid, days], queryFn: () => api.get<LinkReport>(`/api/v1/products/${pid}/links/report?days=${days}`), refetchInterval: 60000 })
  const titles = useQuery({ queryKey: ['link-titles', pid], queryFn: () => api.get<{ id: string; title: string; status: string }[]>(`/api/v1/content?productId=${pid}&take=200`) })
  const title = (id: string) => titles.data?.find((c) => c.id === id)?.title ?? 'Post'
  const [url, setUrl] = useState(''); const [label, setLabel] = useState(''); const [channel, setChannel] = useState('facebook')
  const make = useMutation({
    mutationFn: () => api.post<{ shortUrl: string }>(`/api/v1/products/${pid}/links`, { url, label: label || null, channel }),
    onSuccess: () => { setUrl(''); setLabel(''); void qc.invalidateQueries({ queryKey: ['links', pid] }) },
  })
  const d = q.data
  return (
    <div className="card">
      <h3>Link clicks</h3>
      <p className="muted">The autopilot swaps the store link in each post for a short link that counts clicks and sends people on to the store page with tracking tags. {d?.note}</p>
      <label>Period <select value={days} onChange={(e) => setDays(Number(e.target.value))}><option value={7}>Last 7 days</option><option value={30}>Last 30 days</option><option value={90}>Last 90 days</option></select></label>
      {d && <p><b>{d.totalClicks}</b> click(s)<span className="muted"> from about {d.totalUnique} visitor(s) in the last {d.days} days</span></p>}
      {d && d.byPost.length === 0 && <p className="muted">No posts with short links yet. New posts written by the autopilot carry them.</p>}
      {d && d.byPost.length > 0 && (
        <table>
          <thead><tr><th>Post</th><th>Clicks</th><th>Visitors</th><th>Last click</th><th>Link</th></tr></thead>
          <tbody>
            {d.byPost.map((p) => (
              <tr key={p.contentItemId}>
                <td>{title(p.contentItemId)}</td><td>{p.clicks}</td><td>{p.unique}</td>
                <td>{p.lastClickAt ? new Date(p.lastClickAt).toLocaleString() : '-'}</td>
                <td>{p.links[0]?.shortUrl && <a href={p.links[0].shortUrl} target="_blank" rel="noreferrer">{p.links[0].shortUrl.replace('https://', '')}</a>}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      <h4>Make a link for somewhere else</h4>
      <p className="muted">For a bio, a message, a flyer or a post you write yourself. It counts clicks the same way.</p>
      <form className="row" onSubmit={(e: FormEvent) => { e.preventDefault(); make.mutate() }}>
        <label style={{ flex: 2 }}>Address<input type="url" required value={url} onChange={(e) => setUrl(e.target.value)} placeholder="https://play.google.com/store/apps/details?id=..." /></label>
        <label>Where it will be shared<input value={channel} onChange={(e) => setChannel(e.target.value)} /></label>
        <label>Note<input value={label} onChange={(e) => setLabel(e.target.value)} placeholder="Instagram bio" /></label>
        <button type="submit" className="secondary" disabled={make.isPending || url.length < 8}>Make link</button>
      </form>
      {make.data && <p>Your link: <b>{make.data.shortUrl}</b></p>}
      {d && d.loose.length > 0 && (
        <table>
          <thead><tr><th>Note</th><th>Link</th><th>Clicks</th></tr></thead>
          <tbody>{d.loose.map((l) => <tr key={l.id}><td>{l.label || l.channel}</td><td>{l.shortUrl}</td><td>{l.clicks}</td></tr>)}</tbody>
        </table>
      )}
      {err(make.error) && <p className="error" role="alert">{err(make.error)}</p>}
    </div>
  )
}
