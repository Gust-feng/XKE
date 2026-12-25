import { useEffect, useState } from 'react'
import { api } from '../../api'
import type { ActivityLogEntry } from '../../api/types'
import { useStore } from '../../lib/store-context'
import { useNow } from '../../lib/time'
import { termLabel } from '../../lib/schedule-view'
import { activityClock, activityFailure, activityGroups, activityLabel, activityOrigin, activityNote, activityTimeline, dayLabel } from '../../lib/activity-presentation'

export function SwissActivityLog() {
  const { user, preview } = useStore()
  const account = user?.student.student_id || ''
  const now = useNow(60_000)
  const [revision, setRevision] = useState(0)
  const [limit, setLimit] = useState(60)
  const [state, setState] = useState<{ revision: number; entries?: ActivityLogEntry[]; error?: string } | null>(null)
  const busy = state?.revision !== revision
  useEffect(() => {
    const controller = new AbortController()
    void api.getActivityLog(controller.signal).then(entries => {
      if (!controller.signal.aborted) setState({ revision, entries })
    }, () => {
      if (!controller.signal.aborted) setState(previous => ({ revision, entries: previous?.entries, error: '活动记录暂时无法读取' }))
    })
    return () => controller.abort()
  }, [account, revision])
  useEffect(() => {
    if (busy || preview) return
    const refresh = () => { if (!document.hidden) setRevision(v => v + 1) }
    const timer = window.setInterval(refresh, 15_000)
    document.addEventListener('visibilitychange', refresh)
    return () => { window.clearInterval(timer); document.removeEventListener('visibilitychange', refresh) }
  }, [busy, preview])
  const entries = state?.entries || []
  const timeline = activityTimeline(entries)
  const note = state?.error ? '' : activityNote(entries, now)
  return <>
    <header className="academic-toolbar">
      <h1>日志</h1>
      <button className={'academic-refresh' + (busy ? ' is-busy' : '')} aria-label="刷新日志" aria-busy={busy} disabled={busy} onClick={() => setRevision(n => n + 1)}>
        <svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" strokeWidth="1.75" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d="M20 11a8 8 0 1 0-2 6" /><path d="M20 5v6h-6" /></svg>
      </button>
    </header>
    <div className="academic-body activity-page">
      {busy && !state?.entries ? <div className="academic-skeleton" role="status"><span className="sr-only">读取日志中…</span><i/><i/></div> : <>
        {state?.error && <div className="academic-error" role="alert"><p>{state.error}{state.entries?.length ? ' · 上次记录' : ''}</p></div>}
        {!state?.error || state.entries ? <>
          {note && <p className="activity-note">{note}</p>}
          {activityGroups(timeline.slice(0,limit)).map(group => <section className="activity-day" key={group.day} aria-label={dayLabel(group.day, now)}>
            <h2>{dayLabel(group.day, now)}</h2>
            <ul>{group.events.map((event,i) => { const detail = [activityOrigin(event.origin), event.term ? termLabel(event.term, user?.student.enrollment_date || '') : '', event.week ? '第 ' + event.week + ' 周' : '', event.count > 1 ? '共 ' + event.count + ' 次' : ''].filter(Boolean).join(' · '); return <li key={event.at + '/' + event.kind + '/' + i} className={activityFailure(event.kind) ? 'is-failure' : ''}>
              <i className="activity-dot" aria-hidden="true"/>
              <div className="activity-event"><b>{activityLabel(event.kind)}</b>
                {detail && <span>{detail}</span>}
              </div>
              <time className="num lat" dateTime={event.at}>{activityClock(event.at)}</time>
            </li> })}</ul>
          </section>)}
          {!timeline.length && <p className="academic-empty">暂无记录</p>}
          {timeline.length > limit && <button className="activity-more" onClick={() => setLimit(n => n + 60)}>更早的记录</button>}
        </> : null}
      </>}
    </div>
  </>
}
