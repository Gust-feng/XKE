import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { api } from '../api'
import { ApiError } from '../api/http'
import type { NetworkConfigDto } from '../api/dto'
import type { AuthResult, Captcha, NetStatus, Schedule, Settings, Workspace } from '../api/types'
import { applyTheme } from './themes'
import { OperationEpoch, saveSemesters, scheduleForTerm, saveWeek } from './schedule-state'
import { cacheMissingSemesters, loadSemester } from './schedule-loading'
import { personalTerms } from './schedule-view'
import { observeScheduleJobs, readScheduleCache } from './schedule-jobs'
import { now, weekOf } from './time'
import { StoreContext, type Store, type View, type Sheet } from './store-context'

const message = (error: unknown) => error instanceof Error ? error.message : '操作失败，请重试'
const initialView = (): View => {
  const v = new URLSearchParams(location.search).get('v')
  return v === 'net' || v === 'settings' || v === 'academics' ? v : 'week'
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
  const [jobs, setJobs] = useState<Store['jobs']>(null)
  const [jobsError, setJobsError] = useState('')
  const [jobGeneration, setJobGeneration] = useState(0)
  const jobObserver = useRef<ReturnType<typeof observeScheduleJobs> | null>(null)
  const appliedJobRun = useRef<string | null>(null)
  const [view, setView] = useState<View>(initialView)
  const [sheet, openSheet] = useState<Sheet>(null)
  const [toast, setToast] = useState<Store['toast']>(null)
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined)
  const epoch = useRef(new OperationEpoch())
  const selection = useRef(new OperationEpoch())
  const workspaceAccount = useRef<string | null>(null)
  const boot = useRef<Promise<Workspace | null> | null>(null)
  const settingsQueue = useRef(Promise.resolve())
  const jobReadQueue = useRef(Promise.resolve())
  const pendingWeek = useRef<{ week?: number; term?: string; refresh: boolean; full?: Schedule; operationId?: string } | null>(null)
  const followCalendar = useRef(true)
  const networkRequest = useRef<{ ticket: number; probe: boolean } | null>(null)
  const [probeError, setProbeError] = useState('')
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
    workspaceAccount.current = null
    setUser(null); setSettings(null); setSemesters([]); setCurrentTerm(''); setViewedTerm(null); setWeeks([]); setNet(null)
    setNetworkConfig(null); setJobs(null); setJobsError(''); appliedJobRun.current = null; jobObserver.current?.stop(); setCaptcha(null); setAuthOpen(false); setAuthError(''); openSheet(null)
    setAuthBusy(false); setSyncing(false); setRefreshing(false); setNetBusy(false); setNetError(''); setProbeError(''); setScheduleError('')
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
  const acceptWorkspace = useCallback((workspace: Workspace) => {
    const ticket = epoch.current.next(); selection.current.next()
    setJobGeneration(ticket)
    const sameAccount = workspaceAccount.current === workspace.student.student_id
    workspaceAccount.current = workspace.student.student_id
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
    followCalendar.current = true
    setSelectedWeek(workspace.schedule?.currentWeek || workspace.schedule?.viewedWeek || 1)
    setScheduleError(''); setCaptcha(null); setAuthOpen(false); setAuthError(''); setAuthBusy(false); setSyncing(false); setRefreshing(false); setNetBusy(false); setPhase('ready'); openSheet(null)
    setNet(null); setNetError(''); setProbeError(''); setNetworkConfig(null); setJobs(null); setJobsError(''); appliedJobRun.current = null; jobObserver.current?.stop()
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
  const connect = useCallback(async (renew = false) => {
    if (!authenticated) { openAuth(); return }
    await authAction(() => renew ? api.connect(true) : api.connect())
  }, [authenticated, openAuth, authAction])
  const logout = useCallback(async () => {
    const ticket = epoch.current.current()
    try {
      await api.logout()
      if (epoch.current.matches(ticket)) clearWorkspace()
    } catch (error) {
      if (epoch.current.matches(ticket)) await handleError(error)
    }
  }, [clearWorkspace, handleError])
  const reconcileRefreshJobs = useCallback(async (isCurrent: () => boolean) => {
    if (api.preview || !isCurrent()) return
    try {
      const result = await api.getJobs()
      if (isCurrent()) { setJobs(result); setJobsError(result.schedule ? '' : '暂时无法读取课表更新状态') }
    } catch (error) {
      // The timetable was saved successfully. A failed status GET is not another sync failure,
      // and must not leave the old background error looking like the result of this refresh.
      if (isCurrent()) { setJobs(null); setJobsError(message(error)); await handleError(error, 'inline') }
    }
  }, [handleError])
  const acceptWeek = useCallback((result: Schedule, week?: number, id?: string) => {
    if (week !== undefined && (result.viewedWeek !== week || id && result.term.id !== id))
      throw new Error('教务返回的学期或周次对不上，课表没动')
    if (week === undefined) {
      setCurrentTerm(result.term.id || '')
      setViewedTerm(null)
      followCalendar.current = true
      setSelectedWeek(result.viewedWeek || 1)
    }
    setWeeks((old) => saveWeek(old, result))
  }, [])
  const fillHistory = useCallback((full: Schedule, current: string, isCurrent: () => boolean) => {
    const terms = personalTerms(full, user?.student.enrollment_date || '', current)
      .map((item) => item.value).filter((id) => id !== full.term.id)
    void cacheMissingSemesters(api, terms, {
      isCurrent, accept: (semester) => setSemesters((old) => saveSemesters(old, semester)),
    }).then((failed) => {
      if (isCurrent() && failed.length) notify('部分历史学期暂未同步，可选择学期重试', undefined, 6000)
    }).catch(async (error) => {
      if (!isCurrent()) return
      notify(message(error), undefined, 6000)
      await handleError(error, 'inline')
    })
  }, [user, notify, handleError])
  const submitCaptcha = useCallback(async (code: string) => {
    if (!captcha || authBusy) return
    if (Date.now() >= captcha.expiresAt) { setAuthError('验证码已过期'); return }
    const ticket = epoch.current.current()
    const valid = () => epoch.current.matches(ticket)
    setAuthBusy(true); setAuthError('')
    try {
      const result = await api.submitCaptcha(captcha, code)
      if (!valid()) return
      if ('kind' in result) {
        if (result.kind === 'authenticated') acceptWorkspace(result.workspace)
        else setCaptcha(result)
        return
      }
      const pending = pendingWeek.current
      acceptWeek(result, pending?.week, pending?.term)
      pendingWeek.current = null
      let full = pending?.full
      if (pending?.refresh && full?.term.id !== result.term.id) {
        try {
          const semester = await api.getSemester(result.term.id, result, pending?.operationId)
          if (!valid()) return
          full = semester
          setSemesters((old) => saveSemesters(old, semester))
        } catch (error) {
          if (!valid()) return
          await handleError(error, 'inline')
        }
      }
      await reconcileRefreshJobs(valid)
      if (!valid()) return
      setCaptcha(null); setAuthOpen(false)
      notify(pending?.refresh && !full ? '单周课表已更新，学期课表暂未更新' : '课表已更新')
      if (full) fillHistory(full, pending?.week ? activeTerm : full.term.id || activeTerm, valid)
    } catch (error) {
      if (!valid()) return
      setAuthError(message(error))
      if (captcha.purpose !== 'schedule' || !(error instanceof ApiError) || error.status !== 400) setCaptcha(null)
      await handleError(error, 'inline')
    } finally { if (valid()) setAuthBusy(false) }
  }, [captcha, authBusy, acceptWorkspace, acceptWeek, activeTerm, fillHistory, handleError, notify, reconcileRefreshJobs])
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
    const accountIsCurrent = () => epoch.current.matches(authTicket)
    const valid = () => accountIsCurrent() && selection.current.matches(ticket)
    const current = force && !browsing && followCalendar.current
    const requestedWeek = current ? undefined : week
    const requestedTerm = current ? undefined : term
    const operationId = force ? crypto.randomUUID() : undefined
    let full: Schedule | undefined
    try {
      let result: Schedule | Captcha
      let semesterError: unknown
      if (force) {
        // Capture the general plan first, then the more specific week. Neither read may erase a newer snapshot.
        try {
          full = await api.getSemester(requestedTerm, current ? null : schedule, operationId)
          if (!accountIsCurrent()) return
          const semester = full
          setSemesters((old) => saveSemesters(old, semester))
        } catch (error) {
          semesterError = error
        }
        if (!valid()) return
        result = await api.syncSchedule(requestedWeek, requestedTerm, operationId)
      } else {
        try { result = await api.getSchedule(week, term) }
        catch (error) {
          if (!(error instanceof ApiError && error.status === 404)) throw error
          if (!valid() || !connected) return
          result = await api.syncSchedule(week, term)
        }
      }
      if (!valid()) return
      if ('kind' in result) {
        pendingWeek.current = { week: requestedWeek, term: requestedTerm, refresh: force, full, operationId }
        setCaptcha(result); setAuthOpen(true)
        return
      }
      acceptWeek(result, requestedWeek, requestedTerm)
      if (force) {
        await reconcileRefreshJobs(valid)
        if (!valid()) return
        if (!full || full.term.id !== result.term.id) {
          notify('单周课表已更新，学期课表暂未更新', { label: '重试', run: () => void loadWeek(week, force) }, 6000)
          if (semesterError) await handleError(semesterError, 'inline')
        } else notify('课表已更新')
      }
    } catch (error) {
      if (valid()) {
        if (!schedule) setScheduleError(message(error))
        notify(message(error), { label: '重试', run: () => void loadWeek(week, force) }, 6000)
        await handleError(error, 'inline')
      }
    } finally {
      if (valid()) { setSyncing(false); setRefreshing(false) }
      if (full && accountIsCurrent() && pendingWeek.current === null)
        fillHistory(full, current ? full.term.id || activeTerm : activeTerm, accountIsCurrent)
    }
  }, [authenticated, term, browsing, connected, handleError, notify, schedule, activeTerm, acceptWeek, fillHistory, reconcileRefreshJobs])
  const selectWeek = useCallback((week: number) => {
    const current = currentSchedule?.term.startDate ? weekOf(currentSchedule.term, now()) : currentSchedule?.currentWeek
    followCalendar.current = !browsing && week === current
    return loadWeek(week)
  }, [loadWeek, currentSchedule, browsing])
  const sync = useCallback(async () => {
    if (!authenticated) { setView('settings'); return }
    if (syncing || captcha && (captcha.purpose !== 'schedule' || Date.now() < captcha.expiresAt)) return
    if (captcha) cancelAuth()
    await loadWeek(selectedWeek, true)
  }, [authenticated, syncing, captcha, cancelAuth, selectedWeek, loadWeek, setView])
  const selectTerm = useCallback(async function selectTerm(id: string): Promise<void> {
    if (!authenticated || id === term) return
    const authTicket = epoch.current.current(); const ticket = selection.current.next()
    setSyncing(true); setRefreshing(false); setScheduleError(''); openSheet(null); setCaptcha(null)
    const valid = () => epoch.current.matches(authTicket) && selection.current.matches(ticket)
    const isCurrentTerm = id === activeTerm
    const applySelection = (result: Schedule) => {
      followCalendar.current = isCurrentTerm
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
  useEffect(() => {
    if (api.preview || !authenticated) return
    const controller = new AbortController()
    const ticket = epoch.current.current()
    const valid = () => epoch.current.matches(ticket) && !controller.signal.aborted
    const ids = new Set([activeTerm, viewedTerm])
    for (const id of ids) {
      if (!id) continue
      void api.getLocalWeeks(id, controller.signal).then((snapshots) => {
        if (valid() && snapshots.length) setWeeks((old) => snapshots.reduce(saveWeek, old))
      }).catch((error) => {
        if (valid()) void handleError(error)
      })
    }
    return () => controller.abort()
  }, [authenticated, jobGeneration, activeTerm, viewedTerm, handleError])
  useEffect(() => {
    if (!currentSchedule || phase !== 'ready') return
    const { term: calendar, currentWeek } = currentSchedule
    const follow = () => {
      if (!followCalendar.current || browsing || syncing || captcha || authOpen) return
      const week = calendar.startDate ? weekOf(calendar, now()) : currentWeek
      if (week && week >= 1 && week <= calendar.totalWeeks) setSelectedWeek(week)
    }
    const openLesson = (event: Event) => {
      const date = new Date(`${(event as CustomEvent<string>).detail}T00:00:00`)
      const week = weekOf(calendar, date)
      if (!Number.isFinite(week) || week < 1 || week > calendar.totalWeeks) return
      selection.current.next()
      followCalendar.current = week === weekOf(calendar, now())
      setViewedTerm(null); setSelectedWeek(week); setView('week'); openSheet(null)
      setSyncing(false); setRefreshing(false); setScheduleError('')
    }
    follow()
    const clock = setInterval(follow, 60_000)
    document.addEventListener('visibilitychange', follow)
    window.addEventListener('xke-open-lesson', openLesson)
    return () => {
      clearInterval(clock)
      document.removeEventListener('visibilitychange', follow)
      window.removeEventListener('xke-open-lesson', openLesson)
    }
  }, [currentSchedule, phase, browsing, syncing, captcha, authOpen])
  const requestNetwork = useCallback(async (kind: 'probe' | 'connect' | 'disconnect', force = false) => {
    if (!authenticated) return
    const ticket = epoch.current.current()
    const probe = kind === 'probe'
    const pending = networkRequest.current
    // A user action supersedes a read. A late read must never overwrite the action result.
    if (pending?.ticket === ticket && (probe || !pending.probe)) return
    const request = { ticket, probe }
    networkRequest.current = request
    const valid = () => epoch.current.matches(ticket) && networkRequest.current === request
    if (!probe) { setNetBusy(true); setNetError(''); setProbeError('') }
    try {
      const result = await (probe ? api.getNetStatus() : kind === 'disconnect' ? api.netLogout() : api.netLogin(force))
      if (!valid()) return
      setNet(result)
      setProbeError('')
      if (kind === 'connect') setNetError(result.error || (result.online ? '' : result.message || '未能连接校园网'))
      if (kind === 'disconnect') {
        setNetError(result.error || '')
        if (!result.error && result.message) notify(result.message)
      }
    } catch (error) {
      if (!valid()) return
      if (probe) setProbeError(message(error))
      else setNetError(message(error))
      await handleError(error, 'inline')
    } finally {
      if (valid()) {
        networkRequest.current = null
        if (!probe) setNetBusy(false)
      }
    }
  }, [authenticated, handleError, notify])
  const refreshNet = useCallback(() => requestNetwork('probe'), [requestNetwork])
  const toggleNet = useCallback(() => requestNetwork(
    net?.online && net.disconnectSupported !== false ? 'disconnect' : 'connect'), [requestNetwork, net])
  const connectNet = useCallback((force = false) => requestNetwork('connect', force), [requestNetwork])
  const kick = useCallback(async (id: string) => {
    if (!authenticated) return
    const ticket = epoch.current.current()
    try { const result = await api.kickDevice(id); if (epoch.current.matches(ticket)) { setNet(result); notify('已让该设备下线') } }
    catch (error) { if (epoch.current.matches(ticket)) await handleError(error) }
  }, [authenticated, handleError, notify])
  const updateSettings = useCallback(async (patch: Partial<Settings>, presentation: 'toast' | 'inline' = 'toast') => {
    if (!authenticated) return
    const ticket = epoch.current.current()
    const save = async () => {
      if (!epoch.current.matches(ticket)) return
      try {
        const result = Object.keys(patch).length ? await api.updateSettings(patch) : await api.getSettings()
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
  useEffect(() => {
    if (view !== 'settings' || phase !== 'ready' || api.preview) return
    const ticket = epoch.current.current()
    const refresh = () => {
      settingsQueue.current = settingsQueue.current.then(async () => {
        if (!epoch.current.matches(ticket)) return
        try {
          const actual = await api.getSettings()
          if (epoch.current.matches(ticket)) setSettings(actual)
        } catch (error) {
          if (epoch.current.matches(ticket)) await handleError(error)
        }
      })
    }
    refresh()
    window.addEventListener('focus', refresh)
    return () => window.removeEventListener('focus', refresh)
  }, [view, phase, jobGeneration, handleError])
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
      onJobs: (result) => { setJobs(result); setJobsError(result.schedule ? '' : '暂时无法读取课表更新状态') },
      onError: (error) => { setJobsError(message(error)); void handleError(error, 'inline') },
      reload: (signal) => readInBackground(signal, async () => {
        if (!valid()) return false
        const result = await readScheduleCache(api, activeTerm, currentScheduleRef.current,
          viewedTerm === null || viewedTerm === activeTerm ? selectedWeek : undefined, signal)
        if (!valid() || signal.aborted) return false
        if (result.active && result.active !== activeTerm) {
          setCurrentTerm(result.active)
          if (followCalendar.current) setSelectedWeek(result.weeks[0]?.viewedWeek || 1)
          else if (!viewedTerm && activeTerm) setViewedTerm(activeTerm)
        }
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
  const weekLoaded = api.preview || schedule?.scope === 'week'
  const value: Store = {
    preview: api.preview, phase, user, authOpen, authBusy, authError, captcha, schedule, semesterSchedule, currentSchedule, browsing, settings, net, localWeeks: weeks,
    netBusy, netError: netError || probeError, syncing, refreshing, scheduleError, selectedWeek, weekLoaded, jobs, jobsError, networkConfig,
    view, sheet, toast, setView, openSheet, notify, login, connect, submitCaptcha, openAuth, cancelAuth, logout,
    sync, selectWeek, selectTerm, refreshNet, toggleNet, connectNet, kick, updateSettings, updateNickname, loadNetworkConfig, saveNetworkConfig, importNetworkExtension, refreshJobs,
  }
  return <StoreContext.Provider value={value}>{children}</StoreContext.Provider>
}
