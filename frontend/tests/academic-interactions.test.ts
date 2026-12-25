// @vitest-environment happy-dom
import { act, createElement } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { beforeEach, afterEach, describe, expect, it, vi } from 'vitest'
import { ApiError } from '../src/api/http'
import { adaptWeek } from '../src/api/adapters'
import { auth, week } from './fixtures'
import type { useStore } from '../src/lib/store-context'

const mocks = vi.hoisted(() => {
  vi.stubGlobal('__XKE_PREVIEW__', false)
  return { read: vi.fn(), activity: vi.fn(), store: {} as unknown as ReturnType<typeof useStore> }
})
vi.mock('../src/api', () => ({ api: { getAcademicReport: mocks.read, getActivityLog: mocks.activity } }))
vi.mock('../src/lib/store-context', () => ({ useStore: () => mocks.store }))
import { SwissAcademics } from '../src/editions/one/SwissAcademics'

let root: Root, container: HTMLDivElement
const click = async (label: string) => {
  const b = [...container.querySelectorAll('button')].find(e => e.textContent === label)
  expect(b).toBeDefined()
  await act(async () => b!.click())
}
beforeEach(() => {
  vi.stubGlobal('IS_REACT_ACT_ENVIRONMENT', true)
  mocks.read.mockReset()
  mocks.activity.mockReset().mockResolvedValue([])
  const schedule = adaptWeek(week())
  schedule.term = { ...schedule.term, id: "2026-2027-1" }
  mocks.store = { user: { student: auth().student, schedule }, currentSchedule: schedule, semesterSchedule: null, connect: vi.fn(), preview: false } as unknown as ReturnType<typeof useStore>
  container = document.createElement('div'); document.body.append(container)
  root = createRoot(container)
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
})
const mount = async () => { await act(async () => root.render(createElement(SwissAcademics))) }

describe('on-demand academic view', () => {
  it('does not read academic data on initial holiday view and keeps examination sources independent', async () => {
    mocks.read.mockImplementation((report: string) => report === 'exams'
      ? Promise.reject(new ApiError(502, '常规考试查询失败'))
      : Promise.resolve([{ course: '随堂样例', time: '', room: 'A101', category: '考查', campus: '', seat: '', week: '3', weekday: '2', periods: '1-2' }]))
    await mount()
    expect(mocks.read).not.toHaveBeenCalled()
    expect(container.textContent).toContain('全国节假日')
    expect(container.querySelectorAll('.academic-tabs button')).toHaveLength(5)
    await click('考试')
    expect(container.textContent).toContain('常规考试查询失败')
    expect(container.textContent).toContain('随堂样例')
  })
  it('cancels in-flight grades on leaving the tab and cannot display late grades', async () => {
    let finish!: (rows: unknown[]) => void
    mocks.read.mockReturnValue(new Promise(resolve => { finish = resolve }))
    await mount()
    await click('成绩与学分')
    const signal = mocks.read.mock.calls[0][2] as AbortSignal
    await click('节假日')
    expect(signal.aborted).toBe(true)
    await act(async () => finish([{ course: '不应出现的成绩' }]))
    expect(container.textContent).not.toContain('不应出现的成绩')
  })
  it('shows only navigation, meaningful fields and one refresh control; no routine disclaimers', async () => {
    mocks.read.mockResolvedValue([{ course: '课程A', score: '90', mark: '', credits: '2', points: '4', category: '正常考试' }])
    await mount()
    await click('成绩与学分')
    expect(container.querySelectorAll('.academic-refresh')).toHaveLength(1)
    expect(container.textContent).toContain('课程A')
    expect(container.textContent).not.toContain('ACADEMICS')
    expect(container.textContent).not.toContain('不保留查询内容')
    expect(container.textContent).not.toContain('成绩标识')
    expect(container.textContent).not.toContain('考试性质')
    expect(container.querySelectorAll('th')).toHaveLength(4)
    expect(container.querySelectorAll('.academic-query h2')).toHaveLength(0)
  })
  it('requires an explicit reconnect when the school session expires', async () => {
    mocks.read.mockRejectedValue(new ApiError(428, '教务会话已过期'))
    await mount()
    await click('调停课')
    expect(container.textContent).toContain('教务会话已过期')
    expect(mocks.store.connect).not.toHaveBeenCalled()
    await click('重新连接教务')
    expect(mocks.store.connect).toHaveBeenCalledExactlyOnceWith(true)
  })
  it('keeps the last result visible if a manual refresh fails and never implies zero records', async () => {
    mocks.read.mockResolvedValueOnce([{ course: '课程A', score: '90', mark: '', credits: '2', points: '4', category: '' }])
      .mockRejectedValueOnce(new ApiError(502, '暂时无法连接教务系统'))
    await mount()
    await click('成绩与学分')
    const refresh = container.querySelector<HTMLButtonElement>('.academic-refresh')!
    await act(async () => refresh.click())
    expect(container.textContent).toContain('课程A')
    expect(container.textContent).toContain('上次结果')
    expect(container.textContent).not.toContain('暂无记录')
  })
  it('uses one readable row per adjustment and retains non-approved status', async () => {
    mocks.read.mockResolvedValue([
      { course: '课程A', kind: '调课', status: '通过', weeks: '9', before_time: '405060708', before_room: 'A101', after_weeks: '10', after_time: '20506', after_room: 'B201' },
      { course: '课程B', kind: '停课', status: '待审核', weeks: '10', before_time: '10102', before_room: '', after_weeks: '', after_time: '', after_room: '' },
    ])
    await mount()
    await click('调停课')
    expect(container.querySelectorAll('.academic-adjustment')).toHaveLength(2)
    expect(container.textContent).toContain('周四 5–8节')
    expect(container.textContent).toContain('周二 5–6节')
    expect(container.textContent).toContain('待审核')
    expect(container.textContent).not.toContain('通过')
    expect(container.querySelectorAll('.academic-change svg')).toHaveLength(1)
  })
  it('only draws progress where a positive required credit target actually exists', async () => {
    mocks.read.mockResolvedValue([
      { category: '有目标', earned: 5, required: 10 },
      { category: '无目标已修', earned: 2, required: 0 },
      { category: '无信息', earned: 0, required: 0 },
    ])
    await mount()
    await click('成绩与学分')
    await click('学分')
    expect(container.querySelectorAll('progress')).toHaveLength(1)
    expect(container.textContent).toContain('无目标已修')
    expect(container.textContent).not.toContain('无信息')
    expect(container.textContent).not.toContain('/ 0')
  })
  it('suppresses duplicate refresh requests until both exam sources settle', async () => {
    const resolve: ((rows: unknown[]) => void)[] = []
    mocks.read.mockImplementation(() => new Promise(done => resolve.push(done)))
    await mount()
    await click('考试')
    const refresh = container.querySelector<HTMLButtonElement>('.academic-refresh')!
    expect(refresh.disabled).toBe(true)
    await act(async () => { refresh.click(); resolve[0]([]) })
    expect(refresh.disabled).toBe(true)
    expect(mocks.read).toHaveBeenCalledTimes(2)
    await act(async () => resolve[1]([]))
    expect(refresh.disabled).toBe(false)
    await act(async () => refresh.click())
    expect(mocks.read).toHaveBeenCalledTimes(4)
    expect(refresh.disabled).toBe(true)
  })
  it('selects a grade semester independently of exams and returns to it', async () => {
    mocks.store.currentSchedule!.availableTerms = [
      { value: '2026-2027-1', label: '当前' },
      { value: '2025-2026-2', label: '以前' },
    ]
    mocks.store.user!.student.enrollment_date = '2025-09-01'
    mocks.read.mockResolvedValue([])
    await mount()
    await click('成绩与学分')
    await act(async () => container.querySelector<HTMLButtonElement>('.academic-term-trigger')!.click())
    expect(container.querySelector('[role=listbox]')).not.toBeNull()
    const previous = [...container.querySelectorAll<HTMLButtonElement>('[role=option]')].find(b => b.getAttribute('aria-selected') === 'false')!
    expect(previous).toBeDefined()
    await act(async () => previous.click())
    expect(mocks.read).toHaveBeenLastCalledWith('grades', '2025-2026-2', expect.any(AbortSignal))
    expect(container.querySelector('[role=listbox]')).toBeNull()
    await click('考试')
    expect(mocks.read.mock.calls.slice(-2).map(call => call[1])).toEqual(['2026-2027-1','2026-2027-1'])
    await click('成绩与学分')
    expect(mocks.read).toHaveBeenLastCalledWith('grades', '2025-2026-2', expect.any(AbortSignal))
  })
  it('supports keyboard term selection and returns focus without a duplicate query on Escape', async () => {
    mocks.store.currentSchedule!.availableTerms = [
      { value: '2026-2027-1', label: '当前' }, { value: '2025-2026-2', label: '以前' },
    ]
    mocks.store.user!.student.enrollment_date = '2025-09-01'
    mocks.read.mockResolvedValue([])
    await mount()
    await click('成绩与学分')
    const trigger = container.querySelector<HTMLButtonElement>('.academic-term-trigger')!
    trigger.focus()
    await act(async () => trigger.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true })))
    expect(container.querySelector('[role=listbox]')).not.toBeNull()
    expect(document.activeElement?.getAttribute('aria-selected')).toBe('true')
    await act(async () => document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true })))
    expect(document.activeElement?.getAttribute('aria-selected')).toBe('false')
    await act(async () => document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })))
    expect(document.activeElement).toBe(trigger)
    expect(container.querySelector('[role=listbox]')).toBeNull()
    expect(mocks.read).toHaveBeenCalledTimes(1)
  })
  it('shows upcoming national holidays once, without a year picker or school calendar requests', async () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date(2026, 11, 25, 12))
    try {
      await mount()
      expect(container.querySelectorAll('.academic-tabs button')).toHaveLength(5)
      expect(container.textContent).toContain('全国节假日')
      expect(container.textContent).not.toContain('学校周历')
      expect(container.textContent).not.toContain('校历与假期')
      expect(container.querySelector('.academic-period')).toBeNull()
      expect(container.querySelector('.academic-holiday-hero')?.textContent).toContain('元旦')
      expect(container.querySelectorAll('.academic-holiday-list li')).toHaveLength(6)
      expect(container.querySelector('.academic-holiday-list')?.textContent).not.toContain('元旦')
      expect(mocks.read).not.toHaveBeenCalled()
    } finally { vi.useRealTimers() }
  })
  it('removes timetable comparison and opens a real local activity feed without academic requests', async () => {
    const at = new Date().toISOString()
    mocks.activity.mockResolvedValue([{ at, kind: 'WeekUpdated', origin: 'Background', term: '2026-2027-1', week: 16, count: 1 }])
    await mount()
    expect(container.textContent).not.toContain('课表对照')
    await click('日志')
    expect(mocks.activity).toHaveBeenCalledTimes(1)
    expect(mocks.read).not.toHaveBeenCalled()
    expect(container.querySelector('.activity-note')?.textContent).toBe('在你忙的时候，XKE 已为你更新课表。')
    expect(container.querySelector('.activity-hero')).toBeNull()
    expect(container.querySelectorAll('.activity-day li')).toHaveLength(1)
    expect(container.textContent).toContain('周课表已更新')
    expect(container.textContent).toContain('第 16 周')
    expect(container.textContent).not.toContain('没有打扰')
  })

  it('loads cached adjustments when entering or revisiting and requests a live refresh only on demand', async () => {
    mocks.read.mockResolvedValue([])
    await mount()
    await click('调停课')
    expect(mocks.read).toHaveBeenLastCalledWith('adjustments','2026-2027-1',expect.any(AbortSignal),false)
    await act(async () => container.querySelector<HTMLButtonElement>('.academic-refresh')!.click())
    expect(mocks.read).toHaveBeenLastCalledWith('adjustments','2026-2027-1',expect.any(AbortSignal),true)
    await click('节假日')
    await click('调停课')
    expect(mocks.read).toHaveBeenLastCalledWith('adjustments','2026-2027-1',expect.any(AbortSignal),false)
  })
})
