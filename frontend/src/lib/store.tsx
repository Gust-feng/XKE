import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { api } from '../api'
import { ApiError } from '../api/http'
import type { AggregationStateDto, NetworkConfigDto } from '../api/dto'
import type { AuthResult, Captcha, NetStatus, Schedule, Settings, Workspace } from '../api/types'
import { applyTheme } from './themes'
import { OperationEpoch, saveSemesters, scheduleForTerm, saveWeek } from './schedule-state'
import { cacheMissingSemesters, loadSemester } from './schedule-loading'
import { personalTerms } from './schedule-view'
import { observeScheduleJobs, readScheduleCache } from './schedule-jobs'
import { now, weekOf } from './time'
import { humanizeAggregationMessage, oneClickStartAggregation } from './aggregation'
import { StoreContext, type AggregationTab, type Store, type View, type Sheet } from './store-context'

const message = (error: unknown) => error instanceof Error ? error.message : '操作失败，请重试'
const initialView = (): View => {
  const v = new URLSearchParams(location.search).get('v')
  return v === 'net' || v === 'settings' ? v : 'week'
}
export function StoreProvider({ children }: { children: ReactNode }) {
  const [phase, setPhase] = useState<Store['phase']>('loading')
  const [user, setUser] = useState<Workspace | null>(null)
  const [settings, setSettings] = useState<Settings | null>(null)
  const [semesters, setSemesters] = useState<Schedule[]>([])
  const [currentTerm, setCurrentTerm] = useState('')
  const [viewedTerm, setViewedTerm] = useState<string | null>(null)
  const [weeks, setWeeks] = useState<Schedule[]>([])
  const [selectedWeek, setSelectedWeek] = useState(1)
  const [scheduleError, setScheduleError] = useState('')
  const [authBusy, setAuthBusy] = useState(false)
  const [authOpen, setAuthOpen] = useState(false)
  const [authError, setAuthError] = useState('')
  const [captcha, setCaptcha] = useState<Captcha | null>(null)
  const [net, setNet] = useState<NetStatus | null>(null)
  const [netBusy, setNetBusy] = useState(false)
  const [netError, setNetError] = useState('')
  const [syncing, setSyncing] = useState(false)
  const [refreshing, setRefreshing] = useState(false)
  const [networkConfig, setNetworkConfig] = useState<NetworkConfigDto | null>(null)
  const [aggregation, setAggregation] = useState<AggregationStateDto | null>(null)
  const [aggHistory, setAggHistory] = useState<number[]>([])
  const [aggBusy, setAggBusy] = useState(false)
  const [aggError, setAggError] = useState('')
  const [aggDialogTab, setAggDialogTab] = useState<AggregationTab | null>(null)
  const [jobs, setJobs] = useState<Store['jobs']>(null)
  const [jobsError, setJobsError] = useState('')
  const [jobGeneration, setJobGeneration] = useState(0)
  const jobObserver = useRef<ReturnType<typeof observeScheduleJobs> | null>(null)
  const appliedJobRun = useRef<string | null>(null)
  const [view, setViewState] = useState<View>(initialView)
  const visibleView = useRef(view)
  const knownOnline = useRef<boolean | undefined>(undefined)
  const [sheet, openSheet] = useState<Sheet>(null)
  const [toast, setToast] = useState<Store['toast']>(null)
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined)
  const epoch = useRef(new OperationEpoch())
  const selection = useRef(new OperationEpoch())
  const workspaceAccount = useRef<string | null>(null)
  const boot = useRef<Promise<Workspace | null> | null>(null)
  const settingsQueue = useRef(Promise.resolve())
  const jobReadQueue = useRef(Promise.resolve())
  const pendingWeek = useRef<number | null>(null)
  const networkRequest = useRef<number | null>(null)
  const aggRequest = useRef<number | null>(null)
  const needsAggRefresh = useRef(true)
  const aggregationRef = useRef(aggregation)
  useEffect(() => { aggregationRef.current = aggregation }, [aggregation])
  const notify = useCallback((text: string, action?: { label: string; run(): void }, duration = 1800) => {
    setToast({ id: Date.now(), text, action }); clearTimeout(timer.current)
    timer.current = setTimeout(() => setToast(null), duration)
  }, [])
  useEffect(() => () => clearTimeout(timer.current), [])
  const activeTerm = currentTerm || user?.schedule?.term.id || ''
  const schedule = useMemo(() => scheduleForTerm(semesters, weeks, viewedTerm ?? activeTerm, selectedWeek), [semesters, weeks, viewedTerm, activeTerm, selectedWeek])
  const currentSchedule = useMemo(() => scheduleForTerm(semesters, weeks, activeTerm, user?.schedule?.viewedWeek || 1), [semesters, weeks, activeTerm, user])
  const semesterSchedule = useMemo(() => semesters.find((snapshot) => (snapshot.term.id || '') === (viewedTerm ?? activeTerm)) || null, [semesters, viewedTerm, activeTerm])
  const browsing = viewedTerm !== null && viewedTerm !== activeTerm
  const currentScheduleRef = useRef(currentSchedule)
  useEffect(() => { currentScheduleRef.current = currentSchedule }, [currentSchedule])
  const term = schedule?.term.id
  const connected = user?.connected ?? false
  const authenticated = !!user
  const clearWorkspace = useCallback(() => {
    epoch.current.next(); selection.current.next(); api.clearSession()
    workspaceAccount.current = null; knownOnline.current = undefined
    setUser(null); setSettings(null); setSemesters([]); setCurrentTerm(''); setViewedTerm(null); setWeeks([]); setNet(null)
    setNetworkConfig(null); setJobs(null); setJobsError(''); appliedJobRun.current = null; jobObserver.current?.stop(); setCaptcha(null); setAuthOpen(false); setAuthError(''); openSheet(null)
    setAuthBusy(false); setSyncing(false); setRefreshing(false); setNetBusy(false); setNetError(''); setScheduleError('')
    setAggregation(null); setAggHistory([]); setAggBusy(false); setAggError(''); setAggDialogTab(null)
    aggRequest.current = null; needsAggRefresh.current = true
    pendingWeek.current = null; clearTimeout(timer.current); setToast(null); setPhase('anonymous')
  }, [])
  const handleError = useCallback(async (error: unknown, presentation: 'toast' | 'inline' = 'toast') => {
    if (presentation === 'toast') notify(message(error))
    if (error instanceof ApiError && error.status === 401 && error.authenticated) {
      const ticket = epoch.current.current()
      try {
        const workspace = await api.session()
        if (epoch.current.matches(ticket)) setUser({ ...workspace, connected: false })
      } catch (sessionError) {
        if (epoch.current.matches(ticket) && sessionError instanceof ApiError && sessionError.status === 401) clearWorkspace()
      }
    }
  }, [clearWorkspace, notify])
  const acceptAggregation = useCallback((next: AggregationStateDto) => {
    setAggregation(next)
    setAggHistory((prev) => (!next.running ? [] : [...prev, next.down_bytes_per_sec].slice(-120)))
  }, [])
  const loadAggregation = useCallback(async () => {
    if (!workspaceAccount.current || !api.getAggregationState) return
    const ticket = epoch.current.current()
    if (aggRequest.current === ticket) return
    aggRequest.current = ticket
    setAggError('')
    try {
      const next = await api.getAggregationState()
      if (epoch.current.matches(ticket)) acceptAggregation(next)
    } catch (error) {
      if (epoch.current.matches(ticket)) {
        setAggError(humanizeAggregationMessage(message(error)))
        await handleError(error, 'inline')
      }
    } finally {
      if (aggRequest.current === ticket) aggRequest.current = null
    }
  }, [handleError, acceptAggregation])
  const toggleAggregation = useCallback(async () => {
    if (!authenticated || !net?.online || aggBusy || !api.startAggregation || !api.stopAggregation) return
    const ticket = epoch.current.current()
    setAggBusy(true); setAggError('')
    try {
      const next = aggregationRef.current?.running
        ? await api.stopAggregation()
        : (await oneClickStartAggregation({ api, preferredIp: net.ip })).state
      if (epoch.current.matches(ticket)) {
        acceptAggregation(next)
        notify(next.running ? '带宽聚合已开启' : '带宽聚合已停止')
      }
    } catch (error) {
      if (epoch.current.matches(ticket)) {
        setAggError(humanizeAggregationMessage(message(error)))
        await handleError(error, 'inline')
        void loadAggregation()
      }
    } finally {
      if (epoch.current.matches(ticket)) setAggBusy(false)
    }
  }, [authenticated, net, aggBusy, handleError, notify, acceptAggregation, loadAggregation])
  const openAggregation = useCallback((tab?: AggregationTab) => {
    setAggDialogTab(tab ?? (aggregationRef.current?.running ? 'monitor' : 'config'))
  }, [])
  const closeAggregation = useCallback(() => {
    setAggDialogTab(null)
  }, [])
  const setView = useCallback((next: View) => {
    const changed = visibleView.current !== next
    visibleView.current = next
    setViewState(next)
    if (changed && next === 'net') {
      knownOnline.current = undefined
      needsAggRefresh.current = true
    }
  }, [])
  const acceptNetworkStatus = useCallback((result: NetStatus) => {
    const changed = knownOnline.current !== undefined && knownOnline.current !== result.online
    knownOnline.current = result.online
    setNet(result)
    if (!result.online) {
      setAggDialogTab(null)
      setAggHistory([])
      setAggregation((old) => old && old.running ? { ...old, running: false, state: old.configured_ips ? 'stopped' : 'unconfigured', down_bytes_per_sec: 0, up_bytes_per_sec: 0, active_conns: 0 } : old)
    } else if (visibleView.current === 'net' && (changed || needsAggRefresh.current || aggregationRef.current === null)) {
      needsAggRefresh.current = false
      void loadAggregation()
    }
  }, [loadAggregation])
  const acceptWorkspace = useCallback((workspace: Workspace) => {
    const ticket = epoch.current.next(); selection.current.next()
    setJobGeneration(ticket)
    const sameAccount = workspaceAccount.current === workspace.student.student_id
    workspaceAccount.current = workspace.student.student_id; knownOnline.current = undefined
    setUser(workspace); setSettings(workspace.settings); applyTheme(workspace.settings.theme)
    setCurrentTerm((old) => workspace.schedule?.term.id || (sameAccount ? old : ''))
    setViewedTerm(null)
    setWeeks((old) => {
      const saved = sameAccount ? old : []
      return workspace.schedule && workspace.schedule.scope !== 'semester' ? saveWeek(saved, workspace.schedule) : saved
    })
    setSemesters((old) => {
      const saved = sameAccount ? old : []
      return workspace.schedule?.scope === 'semester' ? saveSemesters(saved, workspace.schedule) : saved
    })
    setSelectedWeek(workspace.schedule?.viewedWeek || workspace.schedule?.currentWeek || 1)
    setScheduleError(''); setCaptcha(null); setAuthOpen(false); setAuthError(''); setAuthBusy(false); setSyncing(false); setRefreshing(false); setNetBusy(false); setPhase('ready'); openSheet(null)
    setNet(null); setNetError(''); setNetworkConfig(null); setJobs(null); setJobsError(''); appliedJobRun.current = null; jobObserver.current?.stop()
    setAggregation((old) => sameAccount ? old : null); setAggHistory((old) => sameAccount ? old : []); setAggBusy(false); setAggError(''); setAggDialogTab(null)
    aggRequest.current = null; needsAggRefresh.current = true
    if (!api.preview) {
      // Account cache restoration survives navigation; only logout/re-authentication invalidates it.
      const valid = () => epoch.current.matches(ticket)
      let restored = workspace.schedule
      void loadSemester(api, {
        context: workspace.schedule, connected: workspace.connected, refresh: true, isCurrent: valid,
        accept: (result) => {
          restored = result
          setSemesters((old) => saveSemesters(old, result))
          setCurrentTerm((old) => old || result.term.id || '')
        },
        acceptWeek: (result) => setWeeks((old) => saveWeek(old, result)),
      }).then(async () => {
        if (!valid() || !workspace.connected || !restored?.semesterLoaded) return
        const terms = personalTerms(restored, workspace.student.enrollment_date || '', restored.term.id)
          .map((item) => item.value).filter((id) => id !== restored!.term.id)
        const accountIsCurrent = () => epoch.current.matches(ticket)
        const failed = await cacheMissingSemesters(api, terms, {
          isCurrent: accountIsCurrent, accept: (result) => setSemesters((old) => saveSemesters(old, result)),
        })
        if (accountIsCurrent() && failed.length) notify('部分历史学期暂未同步，可选择学期重试', undefined, 6000)
      }).catch(async (error) => {
        if (!valid()) return
        notify(message(error), undefined, 6000)
        if (error instanceof ApiError && error.status === 401) await handleError(error, 'inline')
      })
    }
  }, [handleError, notify])
  useEffect(() => {
    let active = true
    const ticket = epoch.current.current()
    boot.current ??= api.bootstrap()
    boot.current.then((workspace) => {
      if (!active || !epoch.current.matches(ticket)) return
      if (workspace) acceptWorkspace(workspace)
      else setPhase('anonymous')
    }).catch((error) => {
      if (!active || !epoch.current.matches(ticket)) return
      setAuthError(message(error)); setPhase('anonymous')
    })
    return () => { active = false }
  }, [acceptWorkspace])
  const authAction = useCallback(async (action: () => Promise<AuthResult>) => {
    const ticket = epoch.current.next()
    setAuthOpen(true); setAuthBusy(true); setAuthError(''); setCaptcha(null)
    try {
      const result = await action()
      if (!epoch.current.matches(ticket)) return
      if (result.kind === 'captcha') setCaptcha(result)
      else acceptWorkspace(result.workspace)
    } catch (error) {
      if (epoch.current.matches(ticket)) { setAuthError(message(error)); await handleError(error, 'inline') }
    } finally { if (epoch.current.matches(ticket)) setAuthBusy(false) }
  }, [acceptWorkspace, handleError])
  const login = useCallback((account: string, password: string) => authAction(() => api.login(account, password)), [authAction])
  const cancelAuth = useCallback(() => {
    setJobGeneration(epoch.current.next()); selection.current.next(); api.cancelAuth()
    setCaptcha(null); setAuthOpen(false); setAuthBusy(false); setSyncing(false); setRefreshing(false); setNetBusy(false); setAuthError('')
    setPhase((old) => old === 'loading' ? 'anonymous' : old)
    pendingWeek.current = null
  }, [])
  const openAuth = useCallback(() => {
    cancelAuth(); openSheet(null); setAuthOpen(true)
  }, [cancelAuth])
  const connect = useCallback(async () => {
    if (!authenticated) { openAuth(); return }
    await authAction(() => api.connect())
  }, [authenticated, openAuth, authAction])
  const logout = useCallback(async () => {
    const pending = api.logout()
    clearWorkspace()
    try { await pending } catch (error) { notify(message(error)) }
  }, [clearWorkspace, notify])
  const reconcileRefreshJobs = useCallback(async (isCurrent: () => boolean) => {
    if (api.preview || !isCurrent()) return
    try {
      const result = await api.getJobs()
      if (isCurrent()) { setJobs(result); setJobsError('') }
    } catch (error) {
      // The timetable was saved successfully. A failed status GET is not another sync failure,
      // and must not leave the old background error looking like the result of this refresh.
      if (isCurrent()) { setJobs(null); setJobsError(message(error)); await handleError(error, 'inline') }
    }
  }, [handleError])
  const submitCaptcha = useCallback(async (code: string) => {
    if (!captcha || authBusy) return
    if (Date.now() >= captcha.expiresAt) { setAuthError('验证码已过期'); return }
    const ticket = epoch.current.current()
    setAuthBusy(true); setAuthError('')
    try {
      const result = await api.submitCaptcha(captcha, code)
      if (!epoch.current.matches(ticket)) return
      if ('kind' in result) {
        if (result.kind === 'authenticated') acceptWorkspace(result.workspace)
        else setCaptcha(result)
      } else {
        if (pendingWeek.current != null && result.viewedWeek !== pendingWeek.current) throw new Error('返回课表与所选周不一致')
        setWeeks((old) => saveWeek(old, result))
        await reconcileRefreshJobs(() => epoch.current.matches(ticket))
        if (!epoch.current.matches(ticket)) return
        setCaptcha(null); setAuthOpen(false); notify('课表已更新')
      }
    } catch (error) {
      if (!epoch.current.matches(ticket)) return
      setAuthError(message(error))
      if (captcha.purpose !== 'schedule' || !(error instanceof ApiError) || error.status !== 400) setCaptcha(null)
      await handleError(error, 'inline')
    } finally { if (epoch.current.matches(ticket)) setAuthBusy(false) }
  }, [captcha, authBusy, acceptWorkspace, handleError, notify, reconcileRefreshJobs])
  const loadWeek = useCallback(async function loadWeek(week: number, force = false) {
    if (!authenticated) return
    if (api.preview) {
      setSelectedWeek(week)
      if (force) {
        setSyncing(true); setRefreshing(true)
        try { const result = await api.getSemester(term, schedule); setSemesters((old) => saveSemesters(old, result)); notify('课表已更新') }
        finally { setSyncing(false); setRefreshing(false) }
      }
      return
    }
    const authTicket = epoch.current.current()
    const ticket = selection.current.next()
    setSelectedWeek(week); setSyncing(true); setRefreshing(force); setScheduleError(''); openSheet(null)
    pendingWeek.current = week
    const accountIsCurrent = () => epoch.current.matches(authTicket)
    const valid = () => accountIsCurrent() && selection.current.matches(ticket)
    try {
      let result: Schedule | Captcha
      if (force) result = await api.syncSchedule(week, term)
      else {
        try { result = await api.getSchedule(week, term) }
        catch (error) {
          if (!(error instanceof ApiError && error.status === 404)) throw error
          if (!valid() || !connected) return
          result = await api.syncSchedule(week, term)
        }
      }
      if (!valid()) return
      if ('kind' in result) { setCaptcha(result); setAuthOpen(true) }
      else {
        if (!api.preview && (result.viewedWeek !== week || term && result.term.id !== term)) throw new Error('教务返回的学期或周次对不上，课表没动')
        setWeeks((old) => saveWeek(old, result))
        if (force) {
          let full = result
          try {
            await loadSemester(api, { term, context: result, connected, fetchMissing: true, refresh: true, isCurrent: accountIsCurrent,
              accept: (semester) => { full = semester; setSemesters((old) => saveSemesters(old, semester)) } })
          } catch (error) {
            await reconcileRefreshJobs(valid)
            if (valid()) {
              notify('单周课表已更新，学期课表暂未更新', { label: '重试', run: () => void loadWeek(week, force) }, 6000)
              await handleError(error, 'inline')
            }
            return
          }
          if (!accountIsCurrent()) return
          const terms = personalTerms(full, user?.student.enrollment_date || '', activeTerm)
            .map((item) => item.value).filter((id) => id !== full.term.id)
          await reconcileRefreshJobs(valid)
          if (valid()) notify('课表已更新')
          void cacheMissingSemesters(api, terms, {
            isCurrent: accountIsCurrent, accept: (semester) => setSemesters((old) => saveSemesters(old, semester)),
          }).then((failed) => {
            if (accountIsCurrent() && failed.length) notify('部分历史学期暂未同步，可选择学期重试', undefined, 6000)
          }).catch(async (error) => {
            if (!accountIsCurrent()) return
            notify(message(error), undefined, 6000)
            await handleError(error, 'inline')
          })
        }
      }
    } catch (error) {
      if (valid()) {
        notify(message(error), { label: '重试', run: () => void loadWeek(week, force) }, 6000)
        await handleError(error, 'inline')
      }
    } finally { if (valid()) { setSyncing(false); setRefreshing(false) } }
  }, [authenticated, term, connected, handleError, notify, schedule, user, activeTerm, reconcileRefreshJobs])
  const selectWeek = useCallback((week: number) => loadWeek(week), [loadWeek])
  const sync = useCallback(async () => {
    if (!authenticated) { setView('settings'); return }
    if (syncing || captcha) return
    if (schedule) await loadWeek(selectedWeek, true)
    else {
      const ticket = epoch.current.current()
      setSyncing(true); setRefreshing(true)
      try {
        const result = await api.syncSchedule()
        if (!epoch.current.matches(ticket)) return
        if ('kind' in result) { setCaptcha(result); setAuthOpen(true) }
        else {
          setWeeks([result]); setSelectedWeek(result.viewedWeek || 1)
          await reconcileRefreshJobs(() => epoch.current.matches(ticket))
        }
      } catch (error) { if (epoch.current.matches(ticket)) { setScheduleError(message(error)); await handleError(error) } }
      finally { if (epoch.current.matches(ticket)) { setSyncing(false); setRefreshing(false) } }
    }
  }, [authenticated, syncing, captcha, schedule, selectedWeek, loadWeek, handleError, setView, reconcileRefreshJobs])
  const selectTerm = useCallback(async function selectTerm(id: string): Promise<void> {
    if (!authenticated || id === term) return
    const authTicket = epoch.current.current(); const ticket = selection.current.next()
    setSyncing(true); setRefreshing(false); setScheduleError(''); openSheet(null); setCaptcha(null)
    const valid = () => epoch.current.matches(authTicket) && selection.current.matches(ticket)
    const isCurrentTerm = id === activeTerm
    const applySelection = (result: Schedule) => {
      setViewedTerm(isCurrentTerm ? null : id)
      const calendarWeek = isCurrentTerm && result.term.startDate ? weekOf(result.term, now()) : result.currentWeek
      setSelectedWeek(isCurrentTerm ? Math.max(1, Math.min(result.term.totalWeeks, calendarWeek || 1)) : 1)
    }
    try {
      const saved = scheduleForTerm(semesters, weeks, id, 1)
      if (saved?.semesterLoaded) { applySelection(saved); return }
      const loaded = await loadSemester(api, {
        term: id, context: schedule, connected, fetchMissing: true, isCurrent: valid,
        accept: (result) => { setSemesters((old) => saveSemesters(old, result)); applySelection(result) },
        acceptWeek: (result) => { setWeeks((old) => saveWeek(old, result)); applySelection(result) },
      })
      if (valid() && !loaded) notify('这个学期尚未获取课表', { label: '重试', run: () => void selectTerm(id) }, 6000)
    } catch (error) {
      if (valid()) { notify(message(error), error instanceof ApiError && error.status === 401 ? { label: '连接教务', run: openAuth } : { label: '重试', run: () => void selectTerm(id) }, 6000); await handleError(error, 'inline') }
    } finally { if (valid()) { setSyncing(false); setRefreshing(false) } }
  }, [authenticated, term, activeTerm, semesters, weeks, schedule, connected, handleError, notify, openAuth])
  const requestNetwork = useCallback(async (action: () => Promise<NetStatus>, announce = true) => {
    if (!authenticated) return
    const ticket = epoch.current.current()
    if (networkRequest.current === ticket) return
    networkRequest.current = ticket; if (announce) { setNetBusy(true); setNetError('') }
    try {
      const result = await action()
      if (epoch.current.matches(ticket)) {
        acceptNetworkStatus(result)
        if (announce) setNetError(result.error || (result.online ? '' : result.message || '未能连接校园网'))
        // A successful read-only probe must not erase a rejected authentication attempt.
      }
    }
    catch (error) { if (epoch.current.matches(ticket)) { setNetError(message(error)); await handleError(error, 'inline') } }
    finally {
      if (networkRequest.current === ticket) networkRequest.current = null
      if (epoch.current.matches(ticket)) setNetBusy(false)
    }
  }, [authenticated, handleError, acceptNetworkStatus])
  const refreshNet = useCallback(() => requestNetwork(() => api.getNetStatus(), false), [requestNetwork])
  const toggleNet = useCallback(() => requestNetwork(() =>
    net?.online && net.disconnectSupported !== false ? api.netLogout() : api.netLogin()), [requestNetwork, net])
  const connectNet = useCallback((force = false) => requestNetwork(() => api.netLogin(force)), [requestNetwork])
  const kick = useCallback(async (id: string) => {
    if (!authenticated) return
    const ticket = epoch.current.current()
    try { const result = await api.kickDevice(id); if (epoch.current.matches(ticket)) { acceptNetworkStatus(result); notify('已让该设备下线') } }
    catch (error) { if (epoch.current.matches(ticket)) await handleError(error) }
  }, [authenticated, handleError, notify, acceptNetworkStatus])
  const updateSettings = useCallback(async (patch: Partial<Settings>, presentation: 'toast' | 'inline' = 'toast') => {
    if (!authenticated) return
    const ticket = epoch.current.current()
    const save = async () => {
      if (!epoch.current.matches(ticket)) return
      try {
        const result = await api.updateSettings(patch)
        if (epoch.current.matches(ticket)) { setSettings(result); applyTheme(result.theme) }
      } catch (error) {
        if (epoch.current.matches(ticket)) {
          await handleError(error, presentation)
          try { const actual = await api.getSettings(); if (epoch.current.matches(ticket)) { setSettings(actual); applyTheme(actual.theme) } } catch { /* retain previous visible values */ }
          if (presentation === 'inline') throw error
        }
      }
    }
    const pending = settingsQueue.current.then(save)
    // Drain a failed save before the next one, while preserving its error for an inline caller.
    settingsQueue.current = pending.catch(() => {})
    await pending
  }, [authenticated, handleError])
  const updateNickname = useCallback(async (nickname: string) => {
    if (!authenticated) throw new ApiError(401, '请先登录')
    const ticket = epoch.current.current()
    try {
      const student = await api.updateNickname(nickname)
      if (!epoch.current.matches(ticket)) throw new ApiError(409, '账号已切换')
      setUser((old) => old ? { ...old, student } : old)
    } catch (error) {
      if (epoch.current.matches(ticket)) await handleError(error, 'inline')
      throw error
    }
  }, [authenticated, handleError])
  const loadNetworkConfig = useCallback(async () => {
    if (!authenticated) return
    const ticket = epoch.current.current()
    try { const result = await api.getNetworkConfig(); if (epoch.current.matches(ticket)) setNetworkConfig(result) }
    catch (error) { if (epoch.current.matches(ticket)) await handleError(error) }
  }, [authenticated, handleError])
  const saveNetworkConfig = useCallback(async (patch: Record<string, string | number | boolean | string[]>) => {
    if (!authenticated) return false
    const ticket = epoch.current.current()
    try {
      const result = await api.saveNetworkConfig(patch)
      if (!epoch.current.matches(ticket)) return false
      setNetworkConfig(result)
      const actual = await api.getSettings()
      if (!epoch.current.matches(ticket)) return false
      setSettings(actual)
      if (
        patch.extension_enabled !== undefined ||
        patch.extension_profiles !== undefined ||
        patch.extension_token !== undefined ||
        patch.gateway !== undefined ||
        patch.mac_override !== undefined
      ) {
        void refreshNet()
      }
      notify('校园网配置已保存'); return true
    } catch (error) { if (epoch.current.matches(ticket)) await handleError(error); return false }
  }, [authenticated, handleError, notify, refreshNet])
  const importNetworkExtension = useCallback(async (fileName: string, contentBase64: string) => {
    if (!authenticated || !api.importNetworkExtension) return false
    const ticket = epoch.current.current()
    try {
      const next = await api.importNetworkExtension(fileName, contentBase64)
      if (!epoch.current.matches(ticket)) return false
      setNetworkConfig(next)
      void refreshNet()
      notify(next.extension_available ? '扩展组件已导入并就绪' : (next.extension_notice || '扩展组件已导入'))
      return true
    } catch (error) { if (epoch.current.matches(ticket)) await handleError(error); return false }
  }, [authenticated, handleError, notify, refreshNet])
  const readInBackground = useCallback(<T,>(signal: AbortSignal, read: () => Promise<T>): Promise<T> => {
    // HttpClient owns its timeout. Drain in-flight reads before a replacement observer starts;
    // cancelled queued work never issues another request or revives a previous workspace.
    const pending = jobReadQueue.current.then(() => { signal.throwIfAborted(); return read() })
    jobReadQueue.current = pending.then(() => {}, () => {})
    return pending
  }, [])
  const refreshJobs = useCallback(async () => { await jobObserver.current?.refresh() }, [])
  useEffect(() => {
    if (api.preview || phase !== 'ready' || !authenticated || authOpen || authBusy || syncing) return
    const ticket = epoch.current.current(), selected = selection.current.current()
    const valid = () => epoch.current.matches(ticket) && selection.current.matches(selected)
    const observer = observeScheduleJobs({
      read: (signal) => readInBackground(signal, () => {
        if (!valid()) throw new DOMException('读取已取消', 'AbortError')
        return api.getJobs(signal)
      }),
      isCurrent: valid,
      appliedRun: () => appliedJobRun.current,
      onAppliedRun: (run) => { appliedJobRun.current = run },
      onJobs: (result) => { setJobs(result); setJobsError('') },
      onError: (error) => { setJobsError(message(error)); void handleError(error, 'inline') },
      reload: (signal) => readInBackground(signal, async () => {
        if (!valid() || !activeTerm) return false
        const result = await readScheduleCache(api, activeTerm, currentScheduleRef.current,
          viewedTerm === null || viewedTerm === activeTerm ? selectedWeek : undefined, signal)
        if (!valid() || signal.aborted) return false
        const semester = result.semester
        if (semester) setSemesters((old) => saveSemesters(old, semester))
        setWeeks((old) => result.weeks.reduce(saveWeek, old))
        return !!result.semester || result.weeks.length > 0
      }),
    })
    jobObserver.current = observer
    const visibilityChanged = () => observer.setVisible(!document.hidden)
    document.addEventListener('visibilitychange', visibilityChanged)
    visibilityChanged()
    return () => {
      observer.stop()
      document.removeEventListener('visibilitychange', visibilityChanged)
      if (jobObserver.current === observer) jobObserver.current = null
    }
  }, [phase, authenticated, jobGeneration, authOpen, authBusy, syncing, activeTerm, viewedTerm, selectedWeek, handleError, readInBackground])
  useEffect(() => {
    if (phase !== 'ready' || view !== 'net') return
    const refreshVisible = () => { if (!document.hidden) void refreshNet() }
    refreshVisible()
    const interval = setInterval(refreshVisible, 30_000)
    document.addEventListener('visibilitychange', refreshVisible)
    return () => { clearInterval(interval); document.removeEventListener('visibilitychange', refreshVisible) }
  }, [phase, view, refreshNet])
  useEffect(() => {
    if (phase !== 'ready' || view !== 'net' || !net?.online || !aggregation?.running || aggDialogTab !== null) return
    const tick = () => { if (!document.hidden) void loadAggregation() }
    const interval = setInterval(tick, 2_000)
    document.addEventListener('visibilitychange', tick)
    return () => { clearInterval(interval); document.removeEventListener('visibilitychange', tick) }
  }, [phase, view, net?.online, aggregation?.running, aggDialogTab, loadAggregation])
  const weekLoaded = api.preview || schedule?.scope === 'week'
  const value: Store = {
    preview: api.preview, phase, user, authOpen, authBusy, authError, captcha, schedule, semesterSchedule, currentSchedule, browsing, settings, net,
    netBusy, netError, syncing, refreshing, scheduleError, selectedWeek, weekLoaded, jobs, jobsError, networkConfig,
    aggregation, aggHistory, aggBusy, aggError, aggDialogTab, loadAggregation, toggleAggregation, openAggregation, closeAggregation, setAggregationState: acceptAggregation,
    view, sheet, toast, setView, openSheet, notify, login, connect, submitCaptcha, openAuth, cancelAuth, logout,
    sync, selectWeek, selectTerm, refreshNet, toggleNet, connectNet, kick, updateSettings, updateNickname, loadNetworkConfig, saveNetworkConfig, importNetworkExtension, refreshJobs,
  }
  return <StoreContext.Provider value={value}>{children}</StoreContext.Provider>
}
