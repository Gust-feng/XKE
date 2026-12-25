import { dateKey, daysBetween, holidayRange, shortDate, upcomingHolidays } from '../../lib/holidays'
import { useNow } from '../../lib/time'

export function SwissHolidays() {
  const now = useNow(60_000)
  const today = dateKey(now)
  const [next, ...rows] = upcomingHolidays(now)
  if (!next) return <p className="academic-empty">暂无已公布安排</p>
  const year = next.start.slice(0, 4)
  return <div className="academic-holidays">
    <div className="academic-holiday-hero">
      <div><span className="t5">{next.start <= today ? '假期剩余' : '距下个节假日'}</span>
        <h2>{next.name}</h2><span className="num lat">{year} · {holidayRange(next)}</span></div>
      <div className="academic-holiday-count"><span className="num lat">{next.start <= today ? daysBetween(today, next.end) + 1 : daysBetween(today, next.start)}</span><small>天</small></div>
    </div>
    {rows.length > 0 && <ul className="academic-holiday-list">{rows.map(h => <li key={h.start}>
      <div><b>{h.name}</b>{h.workdays.length > 0 && <small>调休 {h.workdays.map(shortDate).join('、')}</small>}</div>
      <span className="num lat">{h.start.startsWith(year) ? '' : h.start.slice(0, 4) + ' · '}{holidayRange(h)}</span>
      <span className="num lat">{daysBetween(h.start, h.end) + 1}<small>天</small></span>
    </li>)}</ul>}
  </div>
}
