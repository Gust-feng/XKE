import { useEffect, useRef, useState, type KeyboardEvent } from 'react'

export function AcademicTermPicker({ options, value, disabled, onChange }: {
  options: { value: string; label: string }[]; value: string; disabled: boolean; onChange(value: string): void
}) {
  const [open, setOpen] = useState(false)
  const ref = useRef<HTMLDivElement>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  const list = useRef<HTMLDivElement>(null)
  const expanded = open && !disabled
  const close = (returnFocus: boolean) => {
    setOpen(false)
    if (returnFocus) trigger.current?.focus()
  }
  useEffect(() => {
    if (!expanded) return
    const onPointer = (e: PointerEvent) => { if (!ref.current?.contains(e.target as Node)) setOpen(false) }
    document.addEventListener('pointerdown', onPointer)
    list.current?.querySelector<HTMLButtonElement>('[aria-selected="true"]')?.focus()
    return () => document.removeEventListener('pointerdown', onPointer)
  }, [expanded])
  const onKeyDown = (e: KeyboardEvent<HTMLDivElement>) => {
    if (e.key === 'Escape' && expanded) {
      e.preventDefault(); e.stopPropagation(); close(true); return
    }
    if (!['ArrowUp', 'ArrowDown', 'Home', 'End'].includes(e.key)) return
    e.preventDefault(); e.stopPropagation()
    if (!expanded) { setOpen(true); return }
    const buttons = [...(list.current?.querySelectorAll<HTMLButtonElement>('button') || [])]
    const index = buttons.indexOf(document.activeElement as HTMLButtonElement)
    const next = e.key === 'Home' ? 0 : e.key === 'End' ? buttons.length - 1
      : (index + (e.key === 'ArrowDown' ? 1 : -1) + buttons.length) % buttons.length
    buttons[next]?.focus()
  }
  return <div className="academic-term-picker" ref={ref} onKeyDown={onKeyDown}
    onBlur={e => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setOpen(false) }}>
    <button ref={trigger} className={'academic-term-trigger' + (expanded ? ' on' : '')} disabled={disabled}
      aria-label={'学期：' + (options.find(o => o.value === value)?.label || '暂无学期')} aria-haspopup="listbox"
      aria-expanded={expanded} aria-controls={expanded ? 'academic-term-options' : undefined} onClick={() => setOpen(v => !v)}>
      <span>{options.find(o => o.value === value)?.label || '暂无学期'}</span>
      <svg viewBox="0 0 16 16" width="16" height="16" fill="none" stroke="currentColor" strokeWidth="1.5" aria-hidden="true"><path d="m4 6 4 4 4-4" /></svg>
    </button>
    {expanded && <div ref={list} id="academic-term-options" className="one-pop academic-term-options" role="listbox" aria-label="学期">
      {options.map(o => <button role="option" aria-selected={o.value === value} key={o.value} tabIndex={-1} className={o.value === value ? 'on' : ''}
        onClick={() => { close(true); if (o.value !== value) onChange(o.value) }}>{o.label}</button>)}
    </div>}
  </div>
}
