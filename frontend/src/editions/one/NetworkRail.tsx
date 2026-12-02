import { AnimatePresence, motion } from 'motion/react'
import type { CSSProperties } from 'react'
import { useStore } from '../../lib/store-context'

/** 校园网左栏：一张网络状态卡 + 连接设置入口 + 每台在线设备一张卡。 */
export function NetworkRail() {
  const { net, kick, refreshNet, netBusy, sheet, openSheet } = useStore()
  const devices = net && net.devicesSupported !== false ? net.devices : []
  const on = !!net?.online && !netBusy
  const eportalMode = !!net?.eportalEnabled
  return <div className="one-nr">
    <section className="one-nr-account" data-on={on || undefined} aria-busy={netBusy}>
      <h3><span className="one-k"><i className="one-k-mark" aria-hidden="true" />校园网</span><button className={`one-nr-refresh${netBusy ? ' is-loading' : ''}`} aria-label="刷新校园网信息" aria-busy={netBusy} disabled={netBusy} onClick={() => void refreshNet()}>
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" strokeWidth="1.75" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" focusable="false">
          <path d="M20 11a8 8 0 1 0-2 6" /><path d="M20 5v6h-6" />
        </svg>
      </button></h3>
      <dl className="one-nr-facts">
        <div className="is-wide"><dt>IP</dt><dd className="num lat">{net ? net.ip || '未获取' : '读取中'}</dd></div>
        {eportalMode && net?.connectedAccount && <div className="is-wide"><dt>账号</dt><dd className="num lat">{net.connectedAccount}</dd></div>}
      </dl>
    </section>
    <button
      type="button"
      className="one-nr-action sw-in"
      data-network-config-trigger=""
      aria-haspopup="dialog"
      aria-expanded={sheet?.type === 'network'}
      aria-controls="network-config-panel"
      onClick={() => openSheet({ type: 'network' })}
    >
      <span data-course-text="title">连接设置</span>
      <svg className="one-network-open" viewBox="0 0 20 20" width="18" height="18" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="square" aria-hidden="true"><path d="M4 10h12M11 5l5 5-5 5" /></svg>
    </button>
    {devices.length > 0 && <section className="one-nr-dev">
      <h3><span className="one-k">在线设备</span></h3>
      <ul><AnimatePresence initial={false}>{devices.map((device, i) => <motion.li key={device.id} layout exit={{ opacity: 0, x: -24 }} className={device.current ? 'is-me' : undefined} style={{ '--i': i } as CSSProperties}>
        <span className="n">{device.name}</span>
        {device.current ? <span className="me">本机</span> : <button onClick={() => void kick(device.id)}>下线</button>}
      </motion.li>)}</AnimatePresence></ul>
    </section>}
  </div>
}
