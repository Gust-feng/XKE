import { useId, useMemo } from 'react'
import { motion, useReducedMotion } from 'motion/react'
import type { AggregationStateDto } from '../../api/dto'
import type { AggregationTab } from '../../lib/store-context'
import { formatBytesCompact, formatMbpsValue, formatUptime } from '../../lib/aggregation'
import { DETENT } from './presentation'

export function AggregationSparkline({
  points,
  peak,
  running,
  slots = 60,
  height = 72,
}: {
  points: number[]
  peak: number
  running: boolean
  slots?: number
  height?: number
}) {
  const gradId = useId()
  const width = 480
  const maxPeak = Math.max(1, peak)
  const visible = useMemo(() => (points.length > slots ? points.slice(points.length - slots) : points), [points, slots])

  const geometry = useMemo(() => {
    if (visible.length === 0) return null
    const padTop = 8
    const padBottom = 6
    const plotH = height - padTop - padBottom
    // Expand the time axis progressively so early samples fill the plot instead of clustering at the right edge.
    const span = Math.min(slots, Math.max(8, visible.length))
    const step = span > 1 ? width / (span - 1) : width
    const offset = span - visible.length
    const coords = visible.map((value, index) => {
      const x = (index + offset) * step
      const y = height - padBottom - Math.min(plotH, Math.max(0, (value / maxPeak) * plotH))
      return { x, y }
    })
    const line = coords
      .map((pt, index) => `${index === 0 ? 'M' : 'L'}${pt.x.toFixed(1)} ${pt.y.toFixed(1)}`)
      .join(' ')
    const first = coords[0]
    const last = coords[coords.length - 1]
    const area =
      coords.length >= 2
        ? `${line} L${last.x.toFixed(1)} ${(height - 1).toFixed(1)} L${first.x.toFixed(1)} ${(height - 1).toFixed(1)} Z`
        : ''
    return { line, area, last }
  }, [visible, maxPeak, slots, height])

  const strokeColor = running ? 'var(--red)' : 'var(--ink)'

  return (
    <svg viewBox={`0 0 ${width} ${height}`} preserveAspectRatio="none" aria-label="聚合下行速率曲线">
      <defs>
        <linearGradient id={gradId} x1="0" y1="0" x2="0" y2="1">
          <stop offset="0%" stopColor={strokeColor} stopOpacity="0.18" />
          <stop offset="100%" stopColor={strokeColor} stopOpacity="0" />
        </linearGradient>
      </defs>
      <line x1="0" y1={height * 0.5} x2={width} y2={height * 0.5} stroke="var(--rule)" strokeWidth="1" strokeDasharray="2 5" />
      <line x1="0" y1={height - 0.5} x2={width} y2={height - 0.5} stroke="var(--ink)" strokeOpacity="0.22" strokeWidth="1" />
      {geometry?.area && <path d={geometry.area} fill={`url(#${gradId})`} />}
      {geometry && visible.length >= 2 && (
        <path
          d={geometry.line}
          fill="none"
          stroke={strokeColor}
          strokeWidth="2.2"
          strokeLinecap="square"
          strokeLinejoin="miter"
        />
      )}
      {geometry && (
        <rect
          x={Math.max(0, Math.min(width - 6, geometry.last.x - 3))}
          y={Math.max(0, Math.min(height - 6, geometry.last.y - 3))}
          width="6"
          height="6"
          fill={strokeColor}
        />
      )}
    </svg>
  )
}

function shortLanLabel(ip: string) {
  const parts = ip.split('.')
  return parts.length === 4 ? `.${parts[2]}.${parts[3]}` : ip
}

export function OneAggStage({
  state,
  history,
  onOpen,
}: {
  state: AggregationStateDto
  history: number[]
  onOpen(tab: AggregationTab): void
}) {
  const reduce = useReducedMotion()
  const samples = history.length > 0 ? history : [state.down_bytes_per_sec]
  const peakHistory = Math.max(1, ...samples)
  const peakLane = Math.max(1, ...state.per_ip.map((item) => item.down_bytes_per_sec))
  const maxLanes = 12
  const shownLanes = state.per_ip.slice(0, maxLanes)
  const hiddenCount = Math.max(0, state.per_ip.length - shownLanes.length)

  return (
    <motion.section
      className="one-agg-stage"
      aria-label="实时带宽聚合监控"
      initial={reduce ? false : { opacity: 0, y: 10 }}
      animate={{ opacity: 1, y: 0 }}
      exit={reduce ? undefined : { opacity: 0, y: -8 }}
      transition={reduce ? { duration: 0 } : DETENT}
    >
      <div className="one-agg-stage-hero">
        <div className="one-agg-stage-primary">
          <div className="one-agg-stage-eyebrow num lat">
            <span>↓ 聚合下行吞吐</span>
            <span>·</span>
            <span>运行 {formatUptime(state.uptime_seconds)}</span>
          </div>

          <div className="one-agg-stage-num">
            <strong className="num lat">{formatMbpsValue(state.down_bytes_per_sec)}</strong>
            <div className="one-agg-stage-unit">
              <span className="lat">Mbps</span>
              <b className="num lat">↑ {formatMbpsValue(state.up_bytes_per_sec)}</b>
            </div>
          </div>

          <div className="one-agg-stage-kpis num lat">
            <span>活跃连接 <b>{state.active_conns} / {state.total_conns}</b></span>
            <span>累计下载 <b>{formatBytesCompact(state.bytes_down)}</b></span>
            <span>网卡 <b>{state.interface_name || '自动'}</b></span>
          </div>
        </div>

        <div className="one-agg-stage-wave">
          <div className="one-agg-stage-wave-head num lat">
            <span>PEAK <b>{formatMbpsValue(peakHistory)} Mbps</b></span>
            <div className="one-agg-stage-links">
              <button type="button" className="one-agg-stage-link" onClick={() => onOpen('monitor')}>
                明细 ↗
              </button>
              <button type="button" className="one-agg-stage-link" onClick={() => onOpen('config')}>
                设置 ↗
              </button>
            </div>
          </div>

          <div className="one-agg-stage-spark">
            <AggregationSparkline points={samples} peak={peakHistory} running={state.running} slots={60} height={116} />
          </div>

          <div className="one-agg-stage-ports num lat">
            <span>SOCKS5 {state.socks5_listen}</span>
            <span>HTTP {state.http_listen}</span>
          </div>
        </div>
      </div>

      {shownLanes.length > 0 && (
        <div className="one-agg-stage-eq">
          <div className="one-agg-eq-bars" role="list" aria-label="源 IP 通道负载">
            {shownLanes.map((lane) => {
              const ok = lane.attached && lane.healthy
              const pct = lane.down_bytes_per_sec > 0 ? Math.max(12, (lane.down_bytes_per_sec / peakLane) * 100) : 0
              return (
                <div key={lane.ip} role="listitem" className={`one-agg-pillar${ok ? '' : ' is-bad'}`}>
                  <div className="one-agg-pillar-meta num lat">
                    <b>{formatMbpsValue(lane.down_bytes_per_sec)}</b>
                    <span>{lane.active}c</span>
                  </div>
                  <div className="one-agg-pillar-track" aria-hidden="true">
                    <i style={{ height: `${pct.toFixed(0)}%` }} />
                  </div>
                  <div className="one-agg-pillar-ip num lat">{shortLanLabel(lane.ip)}</div>
                </div>
              )
            })}
            {hiddenCount > 0 && (
              <button type="button" className="one-agg-pillar-more num lat" onClick={() => onOpen('monitor')}>
                +{hiddenCount}
              </button>
            )}
          </div>
        </div>
      )}
    </motion.section>
  )
}
