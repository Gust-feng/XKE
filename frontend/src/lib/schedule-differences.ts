import type { Course, Schedule } from '../api/types'
import { isAtLeastAsRecent } from './schedule-state'
import { inWeek } from './time'

export interface ScheduleDifference {
  week: number; course: string; kind: '换教室' | '时间变更' | '时间及教室变更' | '仅总表有' | '仅周表有'
  before?: Course; after?: Course
}
const identity = (c: Course) => JSON.stringify([c.name, c.teacher])
const time = (c: Course) => JSON.stringify([c.weekday, c.periods, c.start, c.end])
const exact = (c: Course) => JSON.stringify([identity(c), time(c), c.room])

/** Only compare actual, non-older, same-term week snapshots. Unmatched rows never imply cancellation. */
export function scheduleDifferences(semester: Schedule | null, weeks: Schedule[]) {
  if (!semester || semester.scope !== 'semester') return { compared: [] as number[], changes: [] as ScheduleDifference[] }
  const compared: number[] = [], changes: ScheduleDifference[] = []
  const latest = new Map<number, Schedule>()
  for (const week of weeks) {
    const n = week.viewedWeek
    if (!n || week.scope !== 'week' || week.term.id !== semester.term.id || !week.syncedAt || !semester.syncedAt ||
        !Number.isFinite(Date.parse(week.syncedAt)) || !Number.isFinite(Date.parse(semester.syncedAt)) ||
        !isAtLeastAsRecent(week, semester)) continue
    const previous = latest.get(n)
    if (!previous || isAtLeastAsRecent(week, previous)) latest.set(n, week)
  }
  for (const [week, snapshot] of [...latest].sort(([a], [b]) => a-b)) {
    compared.push(week)
    const before = semester.courses.filter(c => c.timed !== false && inWeek(c, week))
    const after = snapshot.courses.filter(c => c.timed !== false && inWeek(c, week))
    // Remove exact matches with multiplicity; only pair residual rows when the identity is unambiguous.
    const old = before.filter(c => {
      const index = after.findIndex(n => exact(n) === exact(c))
      if (index < 0) return true
      after.splice(index, 1); return false
    })
    for (const key of new Set([...old, ...after].map(identity))) {
      const a = old.filter(c => identity(c) === key), b = after.filter(c => identity(c) === key)
      if (a.length === 1 && b.length === 1) {
        const movedTime = time(a[0]) !== time(b[0])
        const movedRoom = a[0].room !== b[0].room
        changes.push({ week, course: a[0].name,
          kind: movedTime && movedRoom ? '时间及教室变更' : movedTime ? '时间变更' : '换教室', before: a[0], after: b[0] })
      } else {
        for (const c of a) changes.push({ week, course: c.name, kind: '仅总表有', before: c })
        for (const c of b) changes.push({ week, course: c.name, kind: '仅周表有', after: c })
      }
    }
  }
  return { compared, changes }
}
