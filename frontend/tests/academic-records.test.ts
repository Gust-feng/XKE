import { describe, expect, it, vi } from 'vitest'
import { HttpClient } from '../src/api/http'
import { RuntimeApi } from '../src/api/runtime'
import type { Course, Schedule } from '../src/api/types'
import { scheduleDifferences } from '../src/lib/schedule-differences'
import { adjustmentTime, examTime, weekLabel, examDateKey, orderedExams } from '../src/lib/academic-presentation'
import { auth, response } from './fixtures'

vi.hoisted(() => { vi.stubGlobal('__XKE_PREVIEW__', false) })

const course: Course = { id: 'sample', name: '示例课', teacher: '示例教师', room: 'A101', kind: 'major', weekday: 0, start: '08:00', end: '09:40', periods: '1-2', weeks: [[1, 3]] }
const semester: Schedule = { term: { id: '2026-2027-1', name: '示例学期', startDate: '2026-09-01', totalWeeks: 3 }, courses: [course], syncedAt: '2026-09-01T00:00:00Z', scope: 'semester' }
const week = (courses: Course[], patch: Partial<Schedule> = {}): Schedule => ({ ...semester, courses, scope: 'week', viewedWeek: 2, syncedAt: '2026-09-09T00:00:00Z', ...patch })

describe('local academic schedule comparison', () => {
  it('compares actual fresh week files, preserving source labels', () => {
    expect(scheduleDifferences(semester, [week([{ ...course, room: 'B202' }])])).toMatchObject({
      compared: [2], changes: [{ kind: '换教室', before: { room: 'A101' }, after: { room: 'B202' } }],
    })
  })
  it('ignores missing, older, unknown-date and other-semester snapshots', () => {
    expect(scheduleDifferences(semester, [week([], { syncedAt: null }), week([], { syncedAt: '2026-08-01T00:00:00Z' }),
      week([], { term: {...semester.term, id: '2025-2026-1'} })])).toEqual({ compared: [], changes: [] })
  })
  it('does not claim a cancellation for an unmatched course', () => {
    expect(scheduleDifferences(semester, [week([])]).changes).toMatchObject([{ kind: '仅总表有' }])
  })
  it('preserves duplicates and never guesses a pairing for ambiguous changes', () => {
    const second = { ...course, room: 'A102', start: '10:00' }
    const result = scheduleDifferences({ ...semester, courses: [course, second] }, [week([{ ...course, room: 'B202' }])])
    expect(result.changes.map(c => c.kind)).toEqual(['仅总表有', '仅总表有', '仅周表有'])
  })
})

describe('academic API', () => {
  it('only sends authenticated GET requests to the exact on-demand route', async () => {
    const fetcher = vi.fn<typeof fetch>().mockResolvedValueOnce(response(auth())).mockResolvedValueOnce(response([])).mockResolvedValueOnce(response([]))
    const api = new RuntimeApi(new HttpClient('', fetcher))
    await expect(api.getAcademicReport('grades', '2026-2027-1')).rejects.toMatchObject({ status: 401 })
    await api.login('20260001', 'synthetic')
    await expect(api.getAcademicReport('grades','garbage')).rejects.toMatchObject({ status: 400 })
    expect(await api.getAcademicReport('grades', '2026-2027-1')).toEqual([])
    expect(await api.getAcademicReport('credits')).toEqual([])
    expect(fetcher.mock.calls.slice(1).map(([url, init]) => [url, init?.method, init?.body])).toEqual([
      ['/api/academics/grades?academic_term=2026-2027-1', 'GET', undefined], ['/api/academics/credits', 'GET', undefined],
    ])
    expect(fetcher.mock.calls[1][1]?.headers).toHaveProperty('X-XKE-Session')
  })
  it('uses the local-first adjustments route and forces school refresh only when requested', async () => {
    const fetcher = vi.fn<typeof fetch>().mockResolvedValueOnce(response(auth())).mockResolvedValueOnce(response([])).mockResolvedValueOnce(response([]))
    const api = new RuntimeApi(new HttpClient('', fetcher))
    await api.login('20260001', 'synthetic')
    await api.getAcademicReport('adjustments','2026-2027-1')
    await api.getAcademicReport('adjustments','2026-2027-1',undefined,true)
    expect(fetcher.mock.calls.slice(1).map(([url]) => url)).toEqual([
      '/api/academics/adjustments?academic_term=2026-2027-1',
      '/api/academics/adjustments?academic_term=2026-2027-1&refresh=true',
    ])
  })
  it('keeps an expired session distinct from a real empty query', async () => {
    const fetcher = vi.fn<typeof fetch>().mockResolvedValueOnce(response(auth())).mockResolvedValueOnce(response(null, 428))
    const api = new RuntimeApi(new HttpClient('', fetcher))
    await api.login('20260001', 'synthetic')
    await expect(api.getAcademicReport('exams','2026-2027-1')).rejects.toMatchObject({ status: 428 })
  })
})

describe('concise school time display', () => {
  it('translates only unambiguous day and period encodings', () => {
    expect(adjustmentTime('405060708')).toBe('周四 5–8节')
    expect(adjustmentTime('1010304')).toBe('周一 1、3–4节')
    expect(adjustmentTime('40304A')).toBe('40304A')
    expect(weekLabel('1-16')).toBe('第1-16周')
  })
  it('shows exact date once, falling back to week and period when needed', () => {
    const exam = { course: '示例', time: '2026-12-23 16:00-17:40', room: '', category: '', campus: '', seat: '', week: '16', weekday: '3', periods: '07-08' }
    expect(examTime(exam)).toBe(exam.time)
    expect(examTime({ ...exam, time: '' })).toBe('第16周 · 周三 · 7-8节')
  })
  it('ranks actual upcoming dates first, keeps uncertain dates visible, and validates calendar days', () => {
    const exam = (course: string, time: string) => ({ course, time, room: '', category: '', campus: '', seat: '', week: '', weekday: '', periods: '' })
    expect(examDateKey('2027-02-30 12:00')).toBeNull()
    const rows = [exam('旧', '2026-12-01 08:00'), exam('待定', ''), exam('稍后', '2027-01-10 08:00'), exam('今日', '2026-12-25 08:00')]
    const ordered = orderedExams(rows, '2026-12-25')
    expect(ordered.map(r => r.exam.course)).toEqual(['今日', '稍后', '待定', '旧'])
    expect(ordered.map(r => r.past)).toEqual([false, false, false, true])
  })
})
