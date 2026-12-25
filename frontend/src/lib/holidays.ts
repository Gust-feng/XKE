/** State Council published holiday schedules. These are national dates, not class cancellations.
 * Sources: https://www.beijing.gov.cn/zhengce/zhengcefagui/202511/t20251104_4258873.html
 * https://gaj.wuhan.gov.cn/jmzx/gwyxx/202611/t20261106_2875651.html
 * Deliberately finite: unknown years are not fabricated.
 */
export interface Holiday {
  name: string
  start: string
  end: string
  workdays: readonly string[]
}
export const holidays: readonly Holiday[] = [
  { name: '元旦', start: '2026-01-01', end: '2026-01-03', workdays: ['2026-01-04'] },
  { name: '春节', start: '2026-02-15', end: '2026-02-23', workdays: ['2026-02-14', '2026-02-28'] },
  { name: '清明节', start: '2026-04-04', end: '2026-04-06', workdays: [] },
  { name: '劳动节', start: '2026-05-01', end: '2026-05-05', workdays: ['2026-05-09'] },
  { name: '端午节', start: '2026-06-19', end: '2026-06-21', workdays: [] },
  { name: '中秋节', start: '2026-09-25', end: '2026-09-27', workdays: [] },
  { name: '国庆节', start: '2026-10-01', end: '2026-10-07', workdays: ['2026-09-20', '2026-10-10'] },
  { name: '元旦', start: '2027-01-01', end: '2027-01-03', workdays: [] },
  { name: '春节', start: '2027-02-05', end: '2027-02-13', workdays: ['2027-01-31', '2027-02-14'] },
  { name: '清明节', start: '2027-04-03', end: '2027-04-05', workdays: [] },
  { name: '劳动节', start: '2027-05-01', end: '2027-05-05', workdays: ['2027-05-08'] },
  { name: '端午节', start: '2027-06-09', end: '2027-06-09', workdays: [] },
  { name: '中秋节', start: '2027-09-15', end: '2027-09-15', workdays: [] },
  { name: '国庆节', start: '2027-10-01', end: '2027-10-07', workdays: ['2027-09-26', '2027-10-09'] },
]
const two = (n: number) => String(n).padStart(2, '0')
export function dateKey(date: Date) {
  return [date.getFullYear(), two(date.getMonth() + 1), two(date.getDate())].join('-')
}
const dayNumber = (value: string) => Date.parse(value + 'T00:00:00Z') / 86400000
export const daysBetween = (from: string, to: string) => dayNumber(to) - dayNumber(from)
export function holidayOn(date: Date) {
  const key = dateKey(date)
  return holidays.find(h => h.start <= key && key <= h.end)?.name
}
export function upcomingHolidays(date: Date) {
  return holidays.filter(h => h.end >= dateKey(date))
}
export function shortDate(value: string) {
  const [, month, day] = value.split('-')
  return Number(month) + '.' + two(Number(day))
}
export function holidayRange(h: Holiday) {
  return shortDate(h.start) + (h.start === h.end ? '' : ' — ' + shortDate(h.end))
}
