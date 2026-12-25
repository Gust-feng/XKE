import type { ExamEntry } from '../api/types'
const days = ['一', '二', '三', '四', '五', '六', '日']
export function weekLabel(value: string) {
  const raw = value.trim()
  return raw && /^\d+(?:[-–,、]\d+)*$/.test(raw) ? '第' + raw + '周' : raw
}
/** Traditional JW uses a weekday followed by two digits per period; never guess unknown encodings. */
export function adjustmentTime(value: string) {
  const raw = value.trim()
  if (!/^[1-7](?:\d{2})+$/.test(raw)) return raw
  const periods = (raw.slice(1).match(/\d{2}/g) || []).map(Number)
  if (!periods.length || periods.some((n, i) => n < 1 || n > 24 || i > 0 && n <= periods[i-1])) return raw
  const groups: string[] = []
  let lo = periods[0], hi = lo
  for (const n of periods.slice(1)) {
    if (n === hi + 1) { hi = n; continue }
    groups.push(lo === hi ? String(lo) : lo + '–' + hi); lo = hi = n
  }
  groups.push(lo === hi ? String(lo) : lo + '–' + hi)
  return '周' + days[Number(raw[0])-1] + ' ' + groups.join('、') + '节'
}
export function examTime(exam: ExamEntry) {
  const time = exam.time.trim()
  // Exact calendar time already includes the information conveyed by week/day/period.
  if (/\d{4}[-/.年]\d{1,2}[-/.月]\d{1,2}/.test(time) && /\d{1,2}:\d{2}/.test(time)) return time
  const day = exam.weekday.trim()
  const periods = exam.periods.trim()
  return [time, weekLabel(exam.week), /^[1-7]$/.test(day) ? '周' + days[Number(day)-1] : day,
    periods && (/^[0-9,、–-]+$/.test(periods) ? periods.replace(/\b0+(\d+)/g,'$1') + '节' : periods)].filter(Boolean).join(' · ')
}

/** A date is known only when the school supplied a valid calendar date, never from a week number. */
export function examDateKey(value: string): string | null {
  const match = /^(\d{4})[-/.年](\d{1,2})[-/.月](\d{1,2})(?:日)?(?:\s|$)/.exec(value.trim())
  if (!match) return null
  const [, y, m, d] = match
  const date = new Date(Date.UTC(Number(y), Number(m) - 1, Number(d)))
  if (date.getUTCFullYear() !== Number(y) || date.getUTCMonth() + 1 !== Number(m) || date.getUTCDate() !== Number(d)) return null
  return y + '-' + m.padStart(2, '0') + '-' + d.padStart(2, '0')
}
export function orderedExams(rows: ExamEntry[], today: string) {
  return rows.map((exam, i) => {
    const date = examDateKey(exam.time)
    const past = date !== null && date < today
    const time = /\b(\d{1,2}):(\d{2})/.exec(exam.time)
    const clock = time ? Number(time[1]) * 60 + Number(time[2]) : 0
    return { exam, date, past, clock, i, group: date === null ? 1 : past ? 2 : 0 }
  }).sort((a, b) => a.group - b.group || (a.date && b.date
    ? (a.date.localeCompare(b.date) || a.clock - b.clock) * (a.past ? -1 : 1) : 0) || a.i - b.i)
}
