import { describe, expect, it } from 'vitest'
import { holidayOn, upcomingHolidays, daysBetween, holidayRange, dateKey } from '../src/lib/holidays'

describe('published holiday data', () => {
  it('uses calendar dates and no inferred holidays or make-up class days', () => {
    expect(holidayOn(new Date(2026, 11, 31))).toBeUndefined()
    expect(holidayOn(new Date(2027, 0, 1))).toBe('元旦')
    expect(holidayOn(new Date(2027, 0, 3))).toBe('元旦')
    expect(holidayOn(new Date(2027, 0, 4))).toBeUndefined()
    expect(holidayOn(new Date(2027, 0, 31))).toBeUndefined()
    expect(holidayOn(new Date(2028, 0, 1))).toBeUndefined()
  })
  it('keeps ongoing holidays, preserves chronological order and correctly handles a year boundary', () => {
    const today = new Date(2026, 11, 25, 22)
    const next = upcomingHolidays(today)[0]
    expect(next.name).toBe('元旦')
    expect(daysBetween(dateKey(today), next.start)).toBe(7)
    expect(holidayRange(next)).toBe('1.01 — 1.03')
    expect(upcomingHolidays(new Date(2027, 0, 2))[0]).toBe(next)
    expect(upcomingHolidays(new Date(2027, 0, 4))[0].name).toBe('春节')
    expect(upcomingHolidays(new Date(2028, 0, 1))).toEqual([])
  })
})
