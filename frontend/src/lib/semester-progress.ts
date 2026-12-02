import type { Course, Schedule } from '../api/types'
import { DAY, at, termStart } from './time'

export type ProgressCell = 'past' | 'now' | 'future'
export interface SemesterProgress { cells: ProgressCell[]; done: number }
export interface SemesterCellDetail {
  week: number
  weekday: number
  name: string
  room: string
  startText: string
  endText: string
  state: ProgressCell
}

interface SessionEntry {
  start: number
  end: number
  count: number
  week: number
  weekday: number
  name: string
  room: string
  startText: string
  endText: string
}

/** Preview courses have display labels; runtime courses already carry normalized section numbers. */
function sectionCount(course: Course) {
  if (course.source) return new Set(course.source.section_numbers).size
  const sections = new Set<number>()
  for (const part of course.periods.replace(/第|节/g, '').split(/[、,，]/)) {
    const match = /^\s*(\d+)(?:\s*[-–—~～至]\s*(\d+))?\s*$/.exec(part)
    if (!match) return 0
    const first = Number(match[1]), last = Number(match[2] || match[1])
    if (first < 1 || last < first) return 0
    for (let n = first; n <= last; n++) sections.add(n)
  }
  return sections.size
}

function buildSessions(schedule: Schedule | null): SessionEntry[] | null {
  if (!schedule || !(schedule.semesterLoaded || schedule.scope === 'semester') || !schedule.term.startDate) return null
  const start = termStart(schedule.term).getTime()
  if (!Number.isFinite(start)) return null
  // The adapter splits a raw row into time spans. Count its sections once, not once per span.
  const groups = new Map<NonNullable<Course['source']> | Course, Course[]>()
  for (const course of schedule.courses) {
    const key = course.source || course
    const parts = groups.get(key) || []
    parts.push(course); groups.set(key, parts)
  }
  const sessions: SessionEntry[] = []
  for (const parts of groups.values()) {
    const course = parts[0], count = sectionCount(course)
    if (!count || !course.weeks.length || parts.some((c) => c.timed === false || c.weekday < 0 || !c.start || !c.end)) return null
    const weeks = new Set(course.weeks.flatMap(([a, b]) => Array.from({ length: b - a + 1 }, (_, i) => a + i)))
    for (const week of weeks) {
      const day = new Date(start + ((week - 1) * 7 + course.weekday) * DAY)
      let startMs = Infinity, endMs = -Infinity
      let startText = course.start, endText = course.end
      for (const part of parts) {
        const s = at(day, part.start).getTime()
        const e = at(day, part.end).getTime()
        if (s < startMs) { startMs = s; startText = part.start }
        if (e > endMs) { endMs = e; endText = part.end }
      }
      sessions.push({
        start: startMs,
        end: endMs,
        count,
        week,
        weekday: course.weekday,
        name: course.name,
        room: course.room,
        startText,
        endText,
      })
    }
  }
  sessions.sort((a, b) => a.start - b.start)
  return sessions
}

/** Complete scheduled periods, not attendance. Never estimate totals from duration or partial week caches. */
export function semesterProgress(schedule: Schedule | null, now: Date): SemesterProgress | null {
  const sessions = buildSessions(schedule)
  if (!sessions) return null
  const cells: ProgressCell[] = []
  let active = false
  for (const session of sessions) {
    const cell = session.end <= now.getTime() ? 'past' : active ? 'future' : 'now'
    if (cell === 'now') active = true
    for (let n = 0; n < session.count; n++) cells.push(cell)
  }
  return { cells, done: cells.filter((c) => c === 'past').length }
}

/** Per-cell lesson metadata matching semesterProgress order for interactive inspection. */
export function semesterCellDetails(schedule: Schedule | null, now: Date): SemesterCellDetail[] | null {
  const sessions = buildSessions(schedule)
  if (!sessions) return null
  const details: SemesterCellDetail[] = []
  let active = false
  for (const session of sessions) {
    const state = session.end <= now.getTime() ? 'past' : active ? 'future' : 'now'
    if (state === 'now') active = true
    const entry: SemesterCellDetail = {
      week: session.week,
      weekday: session.weekday,
      name: session.name,
      room: session.room,
      startText: session.startText,
      endText: session.endText,
      state,
    }
    for (let n = 0; n < session.count; n++) details.push(entry)
  }
  return details
}
