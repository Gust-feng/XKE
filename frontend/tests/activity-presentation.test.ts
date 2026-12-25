import { describe, expect, it } from 'vitest'
import { activityGroups, activitySummary, activityNote, activityTimeline, dayLabel } from '../src/lib/activity-presentation'
import type { ActivityLogEntry, ActivityKind, ActivityOrigin } from '../src/api/types'

const make = (date: Date, kind: ActivityKind, origin: ActivityOrigin, count = 1): ActivityLogEntry =>
  ({ at: date.toISOString(), kind, origin, count, term: '', week: null })

describe('activity journal presentation', () => {
  it('counts only actually completed background maintenance and uses a real reminder boundary', () => {
    const today = new Date(2026, 11, 25, 19)
    const events = [
      make(new Date(2026, 11, 25, 8), 'WeekUpdated', 'Background'),
      make(new Date(2026, 11, 25, 9), 'WeekUpdated', 'OnDemand'),
      make(new Date(2026, 11, 25, 10), 'NetworkFailed', 'Background', 3),
      make(new Date(2026, 11, 25, 11), 'LessonReminder', 'Background'),
      make(new Date(2026, 11, 25, 12), 'AppStarted', 'Startup'),
      make(new Date(2026, 11, 24, 20), 'NetworkRestored', 'Background'),
    ]
    const summary = activitySummary(events, today)
    expect(summary.background).toBe(1)
    expect(summary.recorded).toBe(7)
    expect(summary.lastReminderBoundary?.kind).toBe('AppStarted')
    expect(summary.latestSchedule?.origin).toBe('OnDemand')
    expect(activityGroups(events).map(g => dayLabel(g.day, today))).toEqual(['今天','昨天'])
  })
  it('does not invent prior events if the journal is empty', () => {
    const summary = activitySummary([], new Date())
    expect(summary.background).toBe(0)
    expect(summary.recorded).toBe(0)
    expect(summary.latestSchedule).toBeUndefined()
    expect(summary.lastReminderBoundary).toBeUndefined()
  })
})

describe('optional journal note', () => {
  const now = new Date(2026, 11, 25, 19)
  it('shows no slogan or count for a fresh start or empty history', () => {
    expect(activityNote([], now)).toBe('')
    expect(activityNote([make(new Date(2026, 11, 25, 18, 55), 'AppStarted', 'Startup')], now)).toBe('')
  })
  it('only describes completed automatic work today', () => {
    const manual = make(new Date(2026, 11, 25, 17), 'WeekUpdated', 'OnDemand')
    const auto = make(new Date(2026, 11, 25, 18), 'WeekUpdated', 'Background')
    const network = make(new Date(2026, 11, 25, 18, 30), 'NetworkRestored', 'Background')
    expect(activityNote([manual], now)).toBe('')
    expect(activityNote([auto], now)).toBe('在你忙的时候，XKE 已为你更新课表。')
    expect(activityNote([auto, network], now)).toBe('在你忙的时候，XKE 更新了课表，也恢复了校园网。')
    expect(activityNote([make(new Date(2026, 11, 25, 18), 'ScheduleFailed', 'Background')], now)).toBe('')
    expect(activityNote([make(new Date(2026, 11, 24, 18), 'WeekUpdated', 'Background')], now)).toBe('')
  })
  it('mentions quiet time only within a known reminder boundary and whole elapsed hours', () => {
    const start = make(new Date(2026, 11, 25, 16), 'AppStarted', 'Startup')
    const reminder = make(new Date(2026, 11, 25, 17, 30), 'LessonReminder', 'Background')
    expect(activityNote([start], now)).toBe('过去 3 小时，未发送课前提醒。')
    expect(activityNote([start, reminder], now)).toBe('过去 1 小时，未发送课前提醒。')
    expect(activityNote([make(new Date(2026, 11, 23, 18), 'AppStarted', 'Startup')], now)).toBe('')
  })
})
it('groups historical same-second semester/week pairs without merging separate refreshes or explicit operations', () => {
  const at = new Date(2026, 11, 25, 20, 40, 15, 100)
  const a = { ...make(at, 'SemesterUpdated', 'OnDemand'), term: '2026-2027-1' }
  const b = { ...make(new Date(at.getTime()+300), 'WeekUpdated', 'OnDemand'), term: a.term, week: 16 }
  const later = { ...b, at: new Date(at.getTime()+13000).toISOString() }
  expect(activityTimeline([a,b,later]).map(e => e.kind)).toEqual(['WeekUpdated','ScheduleSynced'])
  expect(activityTimeline([{...a,operation_id:'first'},{...b,operation_id:'second'}])).toHaveLength(2)
})