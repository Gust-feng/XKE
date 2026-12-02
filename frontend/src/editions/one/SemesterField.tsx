import { memo, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import type { CSSProperties, PointerEvent as ReactPointerEvent } from 'react'
import { createSemesterMotion, type SemesterMotion, type SemesterMotionState } from './semester-motion'
import { useStore } from '../../lib/store-context'
import { WEEKDAY_CN, useNow } from '../../lib/time'
import { semesterCellDetails, semesterProgress, type SemesterCellDetail, type SemesterProgress } from '../../lib/semester-progress'

/**
 * 设置页底部的一条「课时」：一个方点是一节课，按上课先后从左往右排满整个学期。
 * 上过的是墨色，正在上或下一节是红色，还没上的是浅色。
 *
 * 互动设计：
 * 1. 抬头右侧常驻精确的「已上 / 总计 · 百分比」等宽读数；
 * 2. 指针划过点阵时，附近方点轻盈抬升，抬头实时切换为该堂课的「第几周 · 周几 · 课程 · 时间」；
 * 3. 点击点阵，全部方点以向心波次飞散重组为居中的 5×7 点阵数字（已上 · 红点 · 还剩，或满课时 100%）。
 */

const easeOut = (t: number) => 1 - Math.pow(1 - t, 4)

const CELL = 8
const GAP = 3

/** 5×7 点阵字 */
const FONT: Record<string, string[]> = {
  '0': ['01110', '10001', '10011', '10101', '11001', '10001', '01110'],
  '1': ['00100', '01100', '00100', '00100', '00100', '00100', '01110'],
  '2': ['01110', '10001', '00001', '00010', '00100', '01000', '11111'],
  '3': ['11111', '00010', '00100', '00010', '00001', '10001', '01110'],
  '4': ['00010', '00110', '01010', '10010', '11111', '00010', '00010'],
  '5': ['11111', '10000', '11110', '00001', '00001', '10001', '01110'],
  '6': ['00110', '01000', '10000', '11110', '10001', '10001', '01110'],
  '7': ['11111', '00001', '00010', '00100', '01000', '01000', '01000'],
  '8': ['01110', '10001', '10001', '01110', '10001', '10001', '01110'],
  '9': ['01110', '10001', '10001', '01111', '00001', '00010', '01100'],
  '%': ['11001', '11010', '00010', '00100', '01000', '01011', '10011'],
}

/** 一个数的点阵像素（列, 行），从 x0 起排；返回像素和占用的宽度 */
function pixels(txt: string, x0: number, top: number) {
  const out: [number, number][] = []
  let x = x0
  for (const ch of txt) {
    const g = FONT[ch]
    if (!g) continue
    for (let c = 0; c < 5; c++) for (let r = 0; r < 7; r++) if (g[r][c] === '1') out.push([x + c, top + r])
    x += 6
  }
  return { out, end: x - 1 }
}

export function SemesterField() {
  const { currentSchedule } = useStore()
  const now = useNow(60_000)
  const minute = Math.floor(now.getTime() / 60_000)
  const data = useMemo(() => semesterProgress(currentSchedule, new Date(minute * 60_000)), [currentSchedule, minute])
  const details = useMemo(() => semesterCellDetails(currentSchedule, new Date(minute * 60_000)), [currentSchedule, minute])
  if (!data || !data.cells.length) return null
  // A refreshed count/progress starts a new animation lifecycle; old egg timers cannot move new dots.
  return <SemesterDots key={(currentSchedule?.term.id || currentSchedule?.term.name || '') + ':' + data.cells.join(',')} data={data} details={details} />
}

const SemesterDots = memo(function SemesterDots({ data, details }: { data: SemesterProgress; details: SemesterCellDetail[] | null }) {
  // 回放进度：filled = 已经长出来的课时；null 表示静止
  const [filled, setFilled] = useState<number | null>(null)
  const raf = useRef(0)

  const replay = () => {
    if (!data.done) return
    if (matchMedia('(prefers-reduced-motion: reduce)').matches) return
    cancelAnimationFrame(raf.current)
    const n = data.done
    const dur = Math.min(1600, 700 + n * 3)
    const t0 = performance.now()
    let last = -1
    const tick = (t: number) => {
      const p = Math.min(1, (t - t0) / dur)
      const k = Math.round(easeOut(p) * n)
      if (k !== last) { last = k; setFilled(k) }
      if (p < 1) raf.current = requestAnimationFrame(tick)
      else setFilled(null)
    }
    setFilled(0)
    raf.current = requestAnimationFrame(tick)
  }

  // 行数：一条细带铺满设置页宽度，课时多了就多一行
  const box = useRef<HTMLDivElement>(null)
  const motion = useRef<SemesterMotion | null>(null)
  const peeked = useRef<HTMLElement[]>([])
  const lastPeekIndex = useRef<number | null>(null)
  const [hoveredIndex, setHoveredIndex] = useState<number | null>(null)
  const [rows, setRows] = useState(5)
  const total = data.cells.length
  useLayoutEffect(() => {
    const el = box.current
    if (!el || !total) return
    const fit = () => {
      const grid = el.firstElementChild as HTMLElement | null
      const width = grid?.clientWidth || el.clientWidth
      const perRow = Math.max(1, Math.floor((width + GAP) / (CELL + GAP)))
      // 行数至少 7（放得下 5×7 点阵字），在能放下的几种行数里挑最后一列最整齐的
      const min = Math.max(7, Math.ceil(total / perRow))
      let best = min
      for (let r = min; r <= min + 3; r++) if ((r - total % r) % r < (best - total % best) % best) best = r
      setRows(best)
    }
    fit()
    const ro = new ResizeObserver(fit)
    ro.observe(el)
    return () => ro.disconnect()
  }, [total])

  useEffect(() => {
    replay()
    return () => cancelAnimationFrame(raf.current)
    // 只在进入设置页（挂载）和课表就绪时回放
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [total])

  const clearPeek = () => {
    for (const node of peeked.current) node.removeAttribute('data-peek')
    peeked.current = []
    if (lastPeekIndex.current !== null) {
      lastPeekIndex.current = null
      setHoveredIndex(null)
    }
  }

  // 主运动不打断，连点合为一次待切换；所有点接近到位时沿当前位置和速度衔接。
  const [egg, setEgg] = useState<SemesterMotionState>(null)
  const pitch = useRef<[number, number]>([CELL + GAP, CELL + GAP])
  const startEgg = () => {
    if (!targets || matchMedia('(prefers-reduced-motion: reduce)').matches) return
    clearPeek()
    const grid = box.current?.firstElementChild as HTMLElement | null
    const cols = Math.ceil(total / rows)
    if (grid) pitch.current = [cols > 1 ? (grid.clientWidth - CELL) / (cols - 1) : CELL + GAP, CELL + GAP]
    cancelAnimationFrame(raf.current)
    setFilled(null)
    motion.current?.toggle()
  }

  const handlePointerMove = (event: ReactPointerEvent<HTMLButtonElement>) => {
    if (egg === 'in' || filled !== null) return
    const container = box.current
    const grid = container?.firstElementChild as HTMLElement | null
    if (!container || !grid || !rows || !total) return
    const rect = grid.getBoundingClientRect()
    const cols = Math.max(1, Math.ceil(total / rows))
    const stepX = cols > 1 ? (rect.width - CELL) / (cols - 1) : CELL + GAP
    const stepY = CELL + GAP
    const col = Math.round((event.clientX - rect.left - CELL / 2) / Math.max(1, stepX))
    const row = Math.round((event.clientY - rect.top - CELL / 2) / stepY)
    if (col < 0 || col >= cols || row < 0 || row >= rows) { clearPeek(); return }
    const cx = rect.left + col * stepX + CELL / 2
    const cy = rect.top + row * stepY + CELL / 2
    if (Math.abs(event.clientX - cx) > CELL + 2 || Math.abs(event.clientY - cy) > CELL + 2) { clearPeek(); return }
    const idx = col * rows + row
    if (idx < 0 || idx >= total) { clearPeek(); return }
    if (lastPeekIndex.current === idx) return

    const dots = grid.querySelectorAll<HTMLElement>('.one-sf-d')
    for (const node of peeked.current) node.removeAttribute('data-peek')
    const nextPeeked: HTMLElement[] = []
    const mark = (c: number, r: number, level: '1' | '2') => {
      if (c < 0 || c >= cols || r < 0 || r >= rows) return
      const index = c * rows + r
      const el = dots[index]
      if (!el) return
      el.setAttribute('data-peek', level)
      nextPeeked.push(el)
    }
    mark(col, row, '2')
    mark(col - 1, row, '1')
    mark(col + 1, row, '1')
    mark(col, row - 1, '1')
    mark(col, row + 1, '1')
    peeked.current = nextPeeked
    lastPeekIndex.current = idx
    setHoveredIndex(idx)
  }

  // 每个方点的去处：在点阵画布水平居中排开 5×7 点阵数字，以中心对称波次起落
  const targets = useMemo(() => {
    if (rows < 7) return null
    const cols = Math.max(1, Math.ceil(total / rows))
    const top = Math.floor((rows - 7) / 2)
    const nPast = data.done
    const nNow = data.cells.filter((c) => c === 'now').length
    const nFut = total - nPast - nNow
    const centerCol = (cols - 1) / 2
    const waveDelay = (col: number) => Math.round((Math.abs(col - centerCol) / Math.max(1, centerCol || 1)) * 280)

    if (nPast === total && total >= 20) {
      const doneGlyph = pixels('100%', 0, top)
      if (total < doneGlyph.out.length || doneGlyph.end >= cols) return null
      const offsetX = Math.max(0, Math.floor((cols - doneGlyph.end) / 2))
      const shifted = doneGlyph.out.map(([x, y]): [number, number] => [x + offsetX, y])
      return data.cells.map((_, i) => {
        const col = Math.floor(i / rows), row = i % rows
        const t = shifted[Math.floor((i * shifted.length) / total)]
        return { dx: t[0] - col, dy: t[1] - row, dl: waveDelay(col) }
      })
    }

    const leftRaw = pixels(String(data.done), 0, top)
    const midRaw = leftRaw.end + 3
    const rightRaw = pixels(String(total - data.done), midRaw + 3, top)
    // Small/empty halves cannot form readable glyphs without inventing extra course dots.
    if (nPast < leftRaw.out.length || nFut < rightRaw.out.length) return null
    const offsetX = rightRaw.end < cols ? Math.max(0, Math.floor((cols - rightRaw.end) / 2)) : 0
    const leftOut = leftRaw.out.map(([x, y]): [number, number] => [x + offsetX, y])
    const rightOut = rightRaw.out.map(([x, y]): [number, number] => [x + offsetX, y])
    const mid = midRaw + offsetX
    const idx = { past: 0, now: 0, future: 0 }
    return data.cells.map((c, i) => {
      const col = Math.floor(i / rows), row = i % rows
      const k = idx[c]++
      let t: [number, number]
      let dl: number
      if (c === 'past') { t = leftOut[Math.floor(k * leftOut.length / Math.max(1, nPast))]; dl = waveDelay(col) }
      else if (c === 'now') { t = [mid, top + 3 - Math.floor(nNow / 2) + k]; dl = 260 }
      else { t = rightOut[Math.floor(k * rightOut.length / Math.max(1, nFut))]; dl = 60 + waveDelay(col) }
      return { dx: t[0] - col, dy: t[1] - row, dl }
    })
  }, [data, total, rows])

  useLayoutEffect(() => {
    const dots = box.current?.querySelectorAll<HTMLElement>('.one-sf-d')
    setEgg(null)
    if (!targets || !dots) return
    const controller = createSemesterMotion(targets.map((t, i) => ({
      delay: t.dl,
      render: (progress: number) => {
        if (progress === 0) dots[i].style.removeProperty('transform')
        else dots[i].style.transform = `translate3d(${t.dx * pitch.current[0] * progress}px, ${t.dy * pitch.current[1] * progress}px, 0)`
      },
    })), setEgg)
    motion.current = controller
    return () => {
      motion.current = null
      controller.destroy()
    }
  }, [targets])

  useEffect(() => {
    const media = matchMedia('(prefers-reduced-motion: reduce)')
    const keydown = (event: KeyboardEvent) => { if (event.key === 'Escape') motion.current?.restore() }
    const reset = () => { clearPeek(); motion.current?.reset() }
    const reduceMotion = () => {
      if (!media.matches) return
      cancelAnimationFrame(raf.current)
      setFilled(null)
      reset()
    }
    addEventListener('keydown', keydown)
    addEventListener('resize', reset)
    media.addEventListener('change', reduceMotion)
    return () => {
      removeEventListener('keydown', keydown)
      removeEventListener('resize', reset)
      media.removeEventListener('change', reduceMotion)
    }
  }, [])

  const playing = filled !== null
  const hovered = hoveredIndex !== null && details ? details[hoveredIndex] : null
  let pastIndex = 0

  return <section className={`one-sf${playing ? ' is-playing' : ''}${egg ? ` is-egg is-egg-${egg}` : ''}`} aria-label="本学期课时">
    <div className="one-sf-k">
      <span className="one-k"><i className="one-k-mark" aria-hidden="true" />课时</span>
      <span className="sr-only">已结束 {data.done} 节计划课程，共 {total} 节</span>
      <div className="one-sf-stat" aria-hidden="true">
        {egg === 'in'
          ? (data.done === total
            ? <span className="one-sf-egg-read"><b>已结课 {total}</b></span>
            : <span className="one-sf-egg-read"><b>已上 {data.done}</b><span>还剩 {total - data.done}</span></span>)
          : hovered
            ? <span className="one-sf-peek" data-state={hovered.state}><i /><b>第 {hovered.week} 周 · {WEEKDAY_CN[hovered.weekday] ?? ''} · {hovered.name}</b><span className="num lat">{hovered.startText}–{hovered.endText}</span></span>
            : null}
      </div>
    </div>
    <div className="one-sf-box" ref={box}>
      <div className="one-sf-grid" style={{ '--rows': rows, '--cell': `${CELL}px` } as CSSProperties}>
        {data.cells.map((c, i) => {
          const ordinal = c === 'past' ? pastIndex++ : -1
          const s = playing && (c === 'now' || (c === 'past' && ordinal >= filled!)) ? 'future' : c
          return <i key={i} className="one-sf-d" data-s={s} />
        })}
      </div>
      {targets && <button type="button" className="one-sf-trigger" onClick={startEgg} onPointerMove={handlePointerMove} onPointerLeave={clearPeek} aria-label={`已上 ${data.done} 节，共 ${total} 节`} aria-pressed={egg === 'in'} />}
    </div>
  </section>
}, (previous, next) => previous.data.done === next.data.done
  && previous.data.cells.length === next.data.cells.length
  && previous.data.cells.every((cell, i) => cell === next.data.cells[i]))
