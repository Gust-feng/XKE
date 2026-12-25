import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { api } from '../../api'
import { ApiError } from '../../api/http'
import type { AcademicReport, AcademicReports, ExamEntry, ScheduleAdjustment } from '../../api/types'
import { useStore } from '../../lib/store-context'
import { personalTerms } from '../../lib/schedule-view'
import { adjustmentTime, examTime, weekLabel, orderedExams } from '../../lib/academic-presentation'
import { academicGroup, initialAcademicNavigation, termScoped, type AcademicNavigation, type AcademicTab } from '../../lib/academic-navigation'
import { SwissHolidays } from './SwissHolidays'
import { SwissActivityLog } from './SwissActivityLog'
import { AcademicTermPicker } from './AcademicTermPicker'
import { dateKey } from '../../lib/holidays'
import { useNow } from '../../lib/time'

const tabs = [
  ['holiday', '节假日'], ['adjustments', '调停课'], ['exams', '考试'], ['grades', '成绩与学分'], ['log', '日志'],
] as const
const present = (s: string) => s || '—'
const validTerm = (value: string) => /^\d{4}-\d{4}-[12]$/.test(value)
const reportsFor = (tab: AcademicTab): AcademicReport[] => tab === 'exams' ? ['exams', 'classroom-exams']
  : tab === 'holiday' || tab === 'log' ? [] : [tab]

export function SwissAcademics({ toolbarSlot = null, navigation, onNavigationChange }: {
  toolbarSlot?: HTMLElement | null; navigation?: AcademicNavigation; onNavigationChange?(value: AcademicNavigation): void
}) {
  const { user, currentSchedule, authBusy, authOpen, captcha, connect, preview } = useStore()
  const [localNavigation, setLocalNavigation] = useState(initialAcademicNavigation)
  const current = navigation || localNavigation
  const { tab, terms } = current
  const setNavigation = onNavigationChange || setLocalNavigation
  const [revision, setRevision] = useState(0)
  const [settled, setSettled] = useState<{ key: string; reports: AcademicReport[] }>({ key: '', reports: [] })
  const options = currentSchedule ? personalTerms(currentSchedule, user?.student.enrollment_date || '').filter(o => validTerm(o.value)) : []
  const preferred = termScoped(tab) ? terms[tab] : undefined
  const selectedTerm = options.some(o => o.value === preferred) ? preferred! : options.find(o => o.value === currentSchedule?.term.id)?.value || options[0]?.value || ''
  const account = user?.student.student_id || ''
  const suspended = authBusy || authOpen || !!captcha
  const reconnect = () => { void connect(true) }
  const reports = reportsFor(tab)
  const remote = reports.length > 0
  const available = remote && !preview && !suspended && (!termScoped(tab) || validTerm(selectedTerm))
  const requestKey = [account, tab, termScoped(tab) ? selectedTerm : '', revision].join('/')
  const busy = available && (settled.key !== requestKey || reports.some(report => !settled.reports.includes(report)))
  const markPending = useCallback((report: AcademicReport) => {
    setSettled(previous => previous.key === requestKey ? { key: requestKey, reports: previous.reports.filter(value => value !== report) } : { key: requestKey, reports: [] })
  }, [requestKey])
  const markSettled = useCallback((report: AcademicReport) => {
    setSettled(previous => previous.key === requestKey
      ? { key: requestKey, reports: [...new Set([...previous.reports, report])] }
      : { key: requestKey, reports: [report] })
  }, [requestKey])
  const chooseTab = (next: AcademicTab) => {
    if (next === tab) return
    setRevision(n => n + 1)
    setNavigation({ ...current, tab: next })
  }
  const changeTerm = (value: string) => {
    if (!termScoped(tab) || value === selectedTerm) return
    setRevision(n => n + 1)
    setNavigation({ ...current, terms: { ...terms, [tab]: value } })
  }
  useEffect(() => {
    if (!available || busy) return
    const onKey = (e: globalThis.KeyboardEvent) => {
      if (e.key.toLowerCase() !== 'r' || e.ctrlKey || e.altKey || e.metaKey || e.repeat || (e.target as HTMLElement)?.closest?.('input,select,textarea,[role=listbox]')) return
      e.preventDefault()
      setRevision(n => n + 1)
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [available, busy])
  const group = academicGroup(tab)
  const sectionTabs = [['grades', '成绩'], ['credits', '学分']]
  const nav = <nav className={'academic-tabs' + (toolbarSlot ? ' in-rail' : '')} aria-label="其他功能">
    {tabs.map(([id, label]) => <button key={id} aria-pressed={group === id} onClick={() => chooseTab(group === id ? tab : id)}>
      {group === id && <i className="academic-tab-fill" aria-hidden="true" />}
      <span>{label}</span>
      {toolbarSlot && <svg viewBox="0 0 20 20" width="16" height="16" fill="none" stroke="currentColor" strokeWidth="1.5" aria-hidden="true"><path d="M4 10h12m-5-5 5 5-5 5" /></svg>}
    </button>)}
  </nav>
  return <section className="academic-page" aria-label="其他">
    {toolbarSlot ? createPortal(nav, toolbarSlot) : nav}
    {tab === 'log' ? <SwissActivityLog key={account} /> : <>
    <header className="academic-toolbar">
      {group === 'grades' ? <div className="academic-section-switch" aria-label="学业">
        {sectionTabs.map(([id, label]) =>
          <button key={id} aria-pressed={tab === id} onClick={() => chooseTab(id as AcademicTab)}>{label}
            {tab === id && <i className="academic-sub-bar" aria-hidden="true" />}
          </button>)}
      </div> : <h1>{tab === 'holiday' ? '全国节假日' : tab === 'adjustments' ? '调停课' : '考试'}</h1>}
      {remote && <div className="academic-tools">
        {termScoped(tab) && <AcademicTermPicker key={tab + "/" + suspended} options={options} value={selectedTerm} onChange={changeTerm} disabled={!options.length || suspended} />}
        <button className={'academic-refresh' + (busy ? ' is-busy' : '')} aria-label="刷新教务" aria-busy={busy} title="刷新 (R)" disabled={!available || busy} onClick={() => setRevision(n => n + 1)}>
          <svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" strokeWidth="1.75" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M20 11a8 8 0 1 0-2 6" /><path d="M20 5v6h-6" />
          </svg>
        </button>
      </div>}
    </header>
    <div className="academic-body" key={tab}>
      {tab === 'holiday' ? <SwissHolidays /> : preview ? <p className="academic-empty">预览模式</p> : suspended ? <p className="academic-empty">连接中…</p> :
        !available ? <p className="academic-empty">暂无学期</p> :
        <div className={tab === 'exams' ? 'academic-report-stack' : undefined} key={account + '/' + (termScoped(tab) ? selectedTerm : '') + '/' + tab}>
          {tab === 'exams' && <>
            <QuerySection report="exams" label="常规考试" showTitle revision={revision} term={selectedTerm} reconnect={reconnect} onPending={markPending} onSettled={markSettled} render={rows => <ExamList rows={rows} />} />
            <QuerySection report="classroom-exams" label="随堂考试" showTitle revision={revision} term={selectedTerm} reconnect={reconnect} onPending={markPending} onSettled={markSettled} render={rows => <ExamList rows={rows} />} />
          </>}
          {tab === 'adjustments' && <QuerySection report="adjustments" label="调停课" revision={revision} term={selectedTerm} reconnect={reconnect} onPending={markPending} onSettled={markSettled}
            render={rows => <AdjustmentList rows={rows} />} />}
          {tab === 'grades' && <QuerySection report="grades" label="成绩" revision={revision} term={selectedTerm} reconnect={reconnect} onPending={markPending} onSettled={markSettled}
            render={rows => { const showCategory = rows.some(c => c.category && !/^正常(?:考试)?$/.test(c.category)); return <DataTable numeric={[1, 3, 4]} emphasis={1} headers={['课程', '成绩', '成绩标识', '学分', '绩点', '考试性质']} rows={rows.map(c => [c.course, c.score, c.mark, c.credits, c.points, showCategory ? c.category : ''])} /> }} />}
          {tab === 'credits' && <QuerySection report="credits" label="学分" revision={revision} reconnect={reconnect} onPending={markPending} onSettled={markSettled}
            render={rows => {
              const visible = rows.filter(c => c.earned > 0 || c.required > 0)
              return visible.length ? <div className="academic-credits">{visible.map((c, i) => <div key={i} className="academic-credit">
                <b>{c.category}</b><span className="num lat"><strong>{c.earned}</strong><small>{c.required > 0 ? ' / ' + c.required : ' 学分'}</small></span>
                {c.required > 0 && <progress max={c.required} value={Math.min(c.earned, c.required)} aria-label={c.category} />}
              </div>)}</div> : <p className="academic-empty">暂无学分记录</p>
            }} />}
        </div>}
    </div>
    </>}
  </section>
}

function QuerySection<K extends AcademicReport>({ report, label, showTitle, term, revision, reconnect, onPending, onSettled, render }: {
  report: K; label: string; showTitle?: boolean; term?: string; revision: number; reconnect(): void; onPending(report: AcademicReport): void; onSettled(report: AcademicReport): void; render(rows: AcademicReports[K]): ReactNode
}) {
  const initialRevision = useRef(revision)
  const [state, setState] = useState<{ revision: number; rows?: AcademicReports[K]; error?: string; expired?: boolean } | null>(null)
  useEffect(() => {
    const controller = new AbortController()
    onPending(report)
    const query = report === 'adjustments'
      ? api.getAcademicReport(report, term, controller.signal, revision !== initialRevision.current)
      : api.getAcademicReport(report, term, controller.signal)
    void query.then(
      rows => { if (!controller.signal.aborted) { setState({ revision, rows }); onSettled(report) } },
      (error: unknown) => {
        if (!controller.signal.aborted) { setState(previous => ({ revision, rows: previous?.rows,
          error: error instanceof Error ? error.message : '教务查询失败', expired: error instanceof ApiError && error.status === 428 })); onSettled(report) }
      },
    )
    return () => controller.abort()
  }, [report, term, revision, onPending, onSettled])
  const pending = state?.revision !== revision
  const empty = !pending && state && !state.error && !state.rows?.length
  return <section className={'academic-query' + (showTitle && empty ? ' is-empty' : '')} aria-label={label} aria-busy={pending}>
    {showTitle && <header className="academic-section-head"><h2>{label}</h2>{empty && <span>暂无记录</span>}</header>}
    {pending && state?.rows === undefined ? <div className="academic-skeleton" role="status"><span className="sr-only">查询中…</span><i/><i/></div> : <>
      {!pending && state?.error && <div className="academic-error" role="alert"><p>{state.error}{state.rows !== undefined ? ' · 上次结果' : ''}</p>
        {state.expired && <button className="academic-action" onClick={reconnect}>重新连接教务</button>}
      </div>}
      {state?.rows?.length ? render(state.rows) : !showTitle && (empty || (state?.rows?.length === 0 && !pending && !!state.error)) && <p className="academic-empty">暂无记录</p>}
    </>}
  </section>
}

function AdjustmentList({ rows }: { rows: ScheduleAdjustment[] }) {
  return <ul className="academic-record-list">{rows.map((c, i) => {
    const before = [weekLabel(c.weeks), adjustmentTime(c.before_time)].filter(Boolean).join(' · ')
    const after = [weekLabel(c.after_weeks), adjustmentTime(c.after_time)].filter(Boolean).join(' · ')
    const cancelled = c.kind === '停课'
    return <li key={i} className="academic-adjustment">
      <div className="academic-record-title"><b>{c.course}</b><span className={cancelled ? 'is-cancelled' : ''}>{[c.kind, c.status && !/^(?:已)?通过$/.test(c.status) ? c.status : ''].filter(Boolean).join(' · ')}</span></div>
      <div className="academic-change">
        <div><span>{before || '—'}</span>{c.before_room && <small>{c.before_room}</small>}</div>
        {!cancelled && <><svg viewBox="0 0 20 20" width="20" height="20" fill="none" stroke="currentColor" strokeWidth="1.5" aria-label="调整至"><path d="M4 10h12m-5-5 5 5-5 5" /></svg>
          <div><span>{after || '—'}</span>{c.after_room && <small>{c.after_room}</small>}</div></>}
      </div>
    </li>
  })}</ul>
}
function ExamList({ rows }: { rows: ExamEntry[] }) {
  const today = dateKey(useNow(60_000))
  return <ul className="academic-record-list">{orderedExams(rows, today).map(({ exam: c, past }, i) => <li key={i} className={"academic-exam" + (past ? " is-past" : "")}>
    <div className="academic-record-title"><b>{c.course}</b>{c.category && <span>{c.category}</span>}</div>
    <div className="academic-exam-detail"><strong className="num">{examTime(c) || '时间待定'}</strong>
      <span>{[c.campus, c.room, c.seat && '座位 ' + c.seat].filter(Boolean).join(' · ')}</span></div>
  </li>)}</ul>
}
function DataTable({ headers, rows, numeric = [], emphasis = -1 }: { headers: string[]; rows: string[][]; numeric?: number[]; emphasis?: number }) {
  const visible = headers.map((_, i) => i).filter(i => rows.some(row => row[i]?.trim()))
  const column = (i: number) => [numeric.includes(i) ? 'is-numeric num' : '', i === emphasis ? 'is-emphasis' : ''].filter(Boolean).join(' ')
  return <div className="academic-table-wrap"><table className="academic-table"><thead><tr>{visible.map(i => <th key={i} scope="col" className={column(i)}>{headers[i]}</th>)}</tr></thead>
    <tbody>{rows.map((row, i) => <tr key={i}>{visible.map(j => <td key={j} className={column(j)}>{present(row[j])}</td>)}</tr>)}</tbody></table></div>
}
