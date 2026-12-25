import type { ActivityKind, ActivityLogEntry, ActivityOrigin } from '../api/types'
import { dateKey } from './holidays'

const labels: Record<ActivityKind, string> = {
  AppStarted: 'XKE 已启动',
  WeekUpdated: '周课表已更新',
  SemesterUpdated: '学期课表已同步',
  ScheduleSynced: '课表已更新',
  AdjustmentsUpdated: '调停课已更新',
  ScheduleFailed: '课表更新失败',
  ScheduleNeedsLogin: '课表更新需要重新连接教务',
  NetworkRestored: '校园网连接已恢复',
  NetworkOnline: '网络连接正常',
  NetworkDisconnected: '校园网已断开',
  NetworkDisconnectRequested: '已请求断开校园网',
  NetworkFailed: '校园网连接未恢复',
  LessonReminder: '已发送课前提醒',
}
const origins: Record<ActivityOrigin, string> = { Startup: '', OnDemand: '', Background: '自动' }
const successfulBackground = new Set<ActivityKind>(['WeekUpdated', 'SemesterUpdated', 'ScheduleSynced', 'NetworkRestored'])
export const activityLabel = (kind: ActivityKind) => labels[kind] || '软件活动'
export const activityOrigin = (origin: ActivityOrigin) => origins[origin] || ''
export const activityFailure = (kind: ActivityKind) => kind === 'ScheduleFailed' || kind === 'ScheduleNeedsLogin' || kind === 'NetworkFailed'

/** Older releases logged both parts independently. Group adjacent same-second entries visually
 * without modifying the original history or conflating distinct refresh times. */
export function activityTimeline(entries: ActivityLogEntry[]) {
  const ordered = [...entries].filter(e => Number.isFinite(Date.parse(e.at))).sort((a,b) => Date.parse(b.at) - Date.parse(a.at))
  const visible: ActivityLogEntry[] = []
  for (const event of ordered) {
    const prior = visible.at(-1)
    if (prior && !prior.operation_id && !event.operation_id && prior.origin === 'OnDemand' && event.origin === 'OnDemand'
      && prior.term && prior.term === event.term && Math.floor(Date.parse(prior.at) / 1000) === Math.floor(Date.parse(event.at) / 1000)
      && ((prior.kind === 'WeekUpdated' && event.kind === 'SemesterUpdated') || (prior.kind === 'SemesterUpdated' && event.kind === 'WeekUpdated'))) {
      visible[visible.length - 1] = { ...prior, kind: 'ScheduleSynced', week: prior.week ?? event.week }
    } else visible.push(event)
  }
  return visible
}

export function activityGroups(entries: ActivityLogEntry[]) {
  const groups = new Map<string, ActivityLogEntry[]>()
  for (const e of [...entries].sort((a,b) => Date.parse(b.at) - Date.parse(a.at))) {
    if (!Number.isFinite(Date.parse(e.at))) continue
    const key = dateKey(new Date(e.at))
    if (!groups.has(key)) groups.set(key, [])
    groups.get(key)!.push(e)
  }
  return [...groups].map(([day, events]) => ({ day, events }))
}
export function dayLabel(key: string, today: Date) {
  if (key === dateKey(today)) return '今天'
  const yesterday = new Date(today); yesterday.setDate(today.getDate() - 1)
  if (key === dateKey(yesterday)) return '昨天'
  const [year, month, day] = key.split('-').map(Number)
  return (year !== today.getFullYear() ? year + '年' : '') + month + '月' + day + '日'
}
export function activitySummary(entries: ActivityLogEntry[], now: Date) {
  const ordered = activityGroups(entries).flatMap(g => g.events)
  const today = dateKey(now)
  const todays = ordered.filter(e => dateKey(new Date(e.at)) === today)
  return {
    background: todays.filter(e => e.origin === 'Background' && successfulBackground.has(e.kind)).reduce((n,e) => n + e.count, 0),
    recorded: todays.reduce((n,e) => n + e.count, 0),
    latestSchedule: ordered.find(e => e.kind === 'WeekUpdated' || e.kind === 'SemesterUpdated' || e.kind === 'ScheduleSynced'),
    latestReminder: ordered.find(e => e.kind === 'LessonReminder'),
    lastReminderBoundary: ordered.find(e => e.kind === 'LessonReminder' || e.kind === 'AppStarted'),
  }
}
export function activityClock(at: string) {
  const d = new Date(at)
  return [d.getHours(),d.getMinutes(),d.getSeconds()].map(n => String(n).padStart(2,'0')).join(':')
}

/** One optional, factual line. The chronological records remain the page's primary content. */
export function activityNote(entries: ActivityLogEntry[], now: Date): string {
  const today = dateKey(now)
  const todays = entries.filter(e => Number.isFinite(Date.parse(e.at)) && Date.parse(e.at) <= now.getTime() && dateKey(new Date(e.at)) === today && e.origin === 'Background')
  const schedule = todays.some(e => e.kind === 'WeekUpdated' || e.kind === 'SemesterUpdated' || e.kind === 'ScheduleSynced')
  const network = todays.some(e => e.kind === 'NetworkRestored')
  if (schedule && network) return '在你忙的时候，XKE 更新了课表，也恢复了校园网。'
  if (schedule) return '在你忙的时候，XKE 已为你更新课表。'
  if (network) return '在你忙的时候，XKE 已为你恢复校园网连接。'
  const boundary = activitySummary(entries.filter(e => Date.parse(e.at) <= now.getTime()), now).lastReminderBoundary
  if (!boundary) return ''
  const hours = Math.floor((now.getTime() - Date.parse(boundary.at)) / 3600000)
  // A restart or a delivered reminder bounds the observation; never imply all notifications were silent.
  return hours >= 1 && hours <= 24 ? '过去 ' + hours + ' 小时，未发送课前提醒。' : ''
}