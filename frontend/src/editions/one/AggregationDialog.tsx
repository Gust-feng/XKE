import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { api } from '../../api'
import type {
  AggregationCheckResultDto,
  AggregationConfigBundleDto,
  AggregationConfigDto,
  AggregationDnsMode,
  AggregationStateDto,
  AggregationStrategy,
} from '../../api/dto'
import {
  AGGREGATION_STRATEGIES,
  aggregationStatusLabel,
  createDefaultAggregationConfig,
  formatBytesCompact,
  formatMbpsValue,
  formatUptime,
  humanizeAggregationMessage,
  isPoolCompatibleWithInterface,
  observeAggregation,
  oneClickStartAggregation,
  parseMultilineEntries,
  resolveConfiguredIps,
  strategyLabel,
  suggestPoolForInterface,
  summarizeCheckMessage,
  validateAggregationConfig,
} from '../../lib/aggregation'
import { useStore, type AggregationTab } from '../../lib/store-context'
import { useOverlay } from '../../lib/use-overlay'
import { SwToggle } from './SwissSettings'
import { AggregationSparkline } from './OneAggStage'
import './aggregation.css'

const DNS_MODES: { value: AggregationDnsMode; label: string }[] = [
  { value: 'doh', label: 'DoH' },
  { value: 'udp', label: 'UDP' },
  { value: 'system', label: '系统' },
]

export function AggregationDialog() {
  const { aggDialogTab, closeAggregation } = useStore()
  const dialog = useRef<HTMLDialogElement>(null)
  const returnFocus = useRef<HTMLElement | null>(null)
  const handleClose = useCallback(() => {
    closeAggregation?.()
  }, [closeAggregation])

  useOverlay(true, () => dialog.current, handleClose)

  useEffect(() => {
    const node = dialog.current
    if (node && !node.open) {
      returnFocus.current = document.activeElement instanceof HTMLElement ? document.activeElement : null
      node.showModal()
    }
    return () => {
      if (!node?.isConnected && returnFocus.current?.isConnected) returnFocus.current.focus()
    }
  }, [])

  const panel = (
    <dialog
      ref={dialog}
      id="network-aggregation-panel"
      className="one-agg-dialog"
      aria-labelledby="agg-dialog-title"
      onClose={handleClose}
      onCancel={(event) => {
        event.preventDefault()
        handleClose()
      }}
      onClick={(event) => {
        if (event.target === event.currentTarget) handleClose()
      }}
    >
      <AggregationDialogContent initialTab={aggDialogTab ?? 'monitor'} onClose={handleClose} />
    </dialog>
  )

  return typeof document === 'undefined' ? panel : createPortal(panel, document.body)
}

export function AggregationDialogContent({
  initialTab,
  onClose,
}: {
  initialTab: AggregationTab
  onClose(): void
}) {
  const { net = null, aggregation = null, aggHistory = [], setAggregationState, notify, preview } = useStore()
  const [tab, setTab] = useState<AggregationTab>(initialTab)
  const [bundle, setBundle] = useState<AggregationConfigBundleDto | null>(null)
  const [configError, setConfigError] = useState('')
  const [monitorError, setMonitorError] = useState('')
  const [actionError, setActionError] = useState('')
  const [ipFeedback, setIpFeedback] = useState('')
  const [checkResult, setCheckResult] = useState<AggregationCheckResultDto | null>(null)
  const [busyAction, setBusyAction] = useState('')
  const observerRef = useRef<ReturnType<typeof observeAggregation> | null>(null)
  const bodyRef = useRef<HTMLDivElement>(null)

  const selectTab = (next: AggregationTab) => {
    setTab(next)
    setActionError('')
    if (bodyRef.current) bodyRef.current.scrollTop = 0
  }

  const acceptState = useCallback((next: AggregationStateDto) => {
    setAggregationState?.(next)
    setMonitorError('')
    setActionError('')
  }, [setAggregationState])

  useEffect(() => {
    if (!api.getAggregationState) return
    const observer = observeAggregation({
      api,
      onData: acceptState,
      onError: (msg) => setMonitorError(humanizeAggregationMessage(msg)),
    })
    observerRef.current = observer
    const syncVisibility = () => {
      observer.setVisible(document.visibilityState === 'visible')
    }
    document.addEventListener('visibilitychange', syncVisibility)
    syncVisibility()
    return () => {
      document.removeEventListener('visibilitychange', syncVisibility)
      observer.stop()
      if (observerRef.current === observer) observerRef.current = null
    }
  }, [acceptState])

  const fetchConfig = useCallback(async (signal?: AbortSignal) => {
    if (!api.getAggregationConfig) return
    try {
      const loaded = await api.getAggregationConfig(signal)
      if (!signal?.aborted) {
        setConfigError('')
        setBundle(loaded)
      }
    } catch (error) {
      if (!signal?.aborted) setConfigError(humanizeAggregationMessage(error instanceof Error ? error.message : '', '读取聚合配置失败'))
    }
  }, [])

  useEffect(() => {
    if (aggregation?.supported !== true || !api.getAggregationConfig) return
    const controller = new AbortController()
    void api.getAggregationConfig(controller.signal).then(
      (loaded) => {
        if (!controller.signal.aborted) {
          setConfigError('')
          setBundle(loaded)
        }
      },
      (error) => {
        if (!controller.signal.aborted) {
          setConfigError(humanizeAggregationMessage(error instanceof Error ? error.message : '', '读取聚合配置失败'))
        }
      },
    )
    return () => controller.abort()
  }, [aggregation?.supported])

  const supported = aggregation?.supported !== false
  const running = !!aggregation?.running
  const canQuickToggle = supported && !!aggregation

  const toggleRun = async () => {
    if (!aggregation || !supported || busyAction || !api.startAggregation || !api.stopAggregation) return
    setActionError('')
    setBusyAction(running ? 'stopping' : 'starting')
    try {
      if (running) {
        const next = await api.stopAggregation()
        acceptState(next)
        notify('带宽聚合已停止')
      } else {
        const result = await oneClickStartAggregation({ api, preferredIp: net?.ip })
        if (result.bundle) setBundle(result.bundle)
        acceptState(result.state)
        notify('带宽聚合已开启')
      }
    } catch (error) {
      const msg = humanizeAggregationMessage(error instanceof Error ? error.message : '', '操作失败')
      setActionError(msg)
      notify(msg)
      void fetchConfig()
    } finally {
      setBusyAction('')
    }
  }

  return (
    <>
      <header className="one-agg-head">
        <div className="one-agg-head-top">
          <div className="one-agg-title-group">
            <span className="one-agg-eyebrow lat">MULTIPATH NETWORK · SOCKS5 / HTTP</span>
            <div className="one-agg-title-row">
              <h2 id="agg-dialog-title">带宽聚合 <span className="one-agg-beta">Beta</span></h2>
              <span
                className="one-agg-pill"
                data-running={running || undefined}
                data-warn={(!supported || (aggregation?.missing_ips.length ?? 0) > 0) || undefined}
              >
                {aggregationStatusLabel(aggregation)}
              </span>
            </div>
          </div>
          <div className="one-agg-head-actions">
            {supported && (
              <button
                type="button"
                className={running ? 'one-agg-btn is-active' : 'one-agg-btn'}
                disabled={!canQuickToggle || !!busyAction}
                onClick={() => void toggleRun()}
              >
                {busyAction === 'starting'
                  ? '启动中'
                  : busyAction === 'stopping'
                    ? '停止中'
                    : running
                      ? '停止聚合'
                      : '开启聚合'}
              </button>
            )}
            <button type="button" className="one-agg-close" onClick={onClose} aria-label="关闭带宽聚合" autoFocus>
              ✕
            </button>
          </div>
        </div>

        {supported && aggregation && (
          <div className="one-agg-endpoints num lat">
            <span>SOCKS5 <b>{aggregation.socks5_listen}</b></span>
            <span>HTTP <b>{aggregation.http_listen}</b></span>
            <span>网卡 <b>{aggregation.interface_name || '自动'}</b></span>
            <span>策略 <b>{strategyLabel(aggregation.strategy)}</b></span>
            {aggregation.fallback_ip && <span>兜底 <b>{aggregation.fallback_ip}</b></span>}
          </div>
        )}

        <div className="one-agg-tabs" role="tablist" aria-label="带宽聚合视图">
          <button
            type="button"
            role="tab"
            aria-selected={tab === 'monitor'}
            onClick={() => selectTab('monitor')}
          >
            监控
          </button>
          <button
            type="button"
            role="tab"
            aria-selected={tab === 'config'}
            onClick={() => selectTab('config')}
          >
            配置
          </button>
        </div>
      </header>

      <div ref={bodyRef} className="one-agg-body">
        {!supported && (
          <div className="one-agg-notice is-warn" role="status">
            当前暂未接入带宽聚合服务（{humanizeAggregationMessage(aggregation?.message, '服务未就绪')}）。
          </div>
        )}
        {actionError && (
          <div className="one-agg-notice is-warn" role="alert">
            {actionError}
          </div>
        )}

        {tab === 'monitor' ? (
          <AggregationMonitorTab
            state={aggregation}
            history={aggHistory}
            error={monitorError}
            onGoConfig={() => selectTab('config')}
          />
        ) : (
          <AggregationConfigTab
            key={bundle ? JSON.stringify(bundle) : 'empty'}
            supported={supported}
            preview={preview}
            running={running}
            sysProxyActive={!!aggregation?.system_proxy_enabled}
            bundle={bundle}
            loadError={configError}
            ipFeedback={ipFeedback}
            checkResult={checkResult}
            onIpFeedback={setIpFeedback}
            onCheckResult={setCheckResult}
            onReload={async () => {
              setConfigError('')
              await Promise.all([fetchConfig(), observerRef.current?.refresh()])
            }}
            onSaved={(savedBundle) => {
              setBundle(savedBundle)
              void observerRef.current?.refresh()
            }}
            onStateUpdate={acceptState}
          />
        )}
      </div>
    </>
  )
}

function AggregationMonitorTab({
  state,
  history,
  error,
  onGoConfig,
}: {
  state: AggregationStateDto | null
  history: number[]
  error: string
  onGoConfig(): void
}) {
  if (!state) {
    return <p className="one-agg-hint" role="status">{error || '正在读取监控数据…'}</p>
  }
  if (!state.supported) {
    return (
      <div className="one-agg-empty">
        <h3>等待后端协议接入</h3>
        <p>网络已连接后可在此查看各源 IP 的并发连接、实时下行/上行速率与健康探测。</p>
      </div>
    )
  }
  if (state.configured_ips === 0) {
    return (
      <div className="one-agg-empty">
        <h3>尚未配置源 IP</h3>
        <p>填写同网段地址池或源 IP 列表并应用到物理网卡后，即可开启多源地址带宽聚合。</p>
        <button type="button" className="one-agg-btn-primary" onClick={onGoConfig}>
          前往配置
        </button>
      </div>
    )
  }

  const peakRate = Math.max(1, ...state.per_ip.map((item) => item.down_bytes_per_sec))
  const samples = history.length > 0 ? history : [state.running ? state.down_bytes_per_sec : 0]
  const peakHistory = Math.max(1, ...samples)

  return (
    <>
      {error && <div className="one-agg-notice is-warn" role="alert">{humanizeAggregationMessage(error)}</div>}
      {state.missing_ips.length > 0 && (
        <div className="one-agg-notice is-warn" role="status">
          当前有 {state.missing_ips.length} 个源 IP 尚未添加到网卡 {state.interface_name}，请在「配置」页先应用或通过系统网络设置添加。
        </div>
      )}

      <div className="one-agg-hero" data-running={state.running || undefined}>
        <div>
          <div className="one-agg-hero-label">下行聚合</div>
          <div className="one-agg-hero-num">
            <b className="num">{formatMbpsValue(state.down_bytes_per_sec)}</b>
            <span>Mbps</span>
          </div>
        </div>
        <div className="one-agg-kpis">
          <div className="one-agg-kpi">
            <span>上行速率</span>
            <b className="num">{formatMbpsValue(state.up_bytes_per_sec)} Mbps</b>
          </div>
          <div className="one-agg-kpi">
            <span>健康 IP</span>
            <b className="num">{state.healthy_ips}/{state.configured_ips}</b>
          </div>
          <div className="one-agg-kpi">
            <span>活跃 / 累计</span>
            <b className="num">{state.active_conns} / {state.total_conns}</b>
          </div>
          <div className="one-agg-kpi">
            <span>累计下行 / 时长</span>
            <b className="num">{formatBytesCompact(state.bytes_down)} · {formatUptime(state.uptime_seconds)}</b>
          </div>
        </div>
      </div>

      <div className="one-agg-spark">
        <AggregationSparkline points={samples} peak={peakHistory} running={state.running} slots={120} height={74} />
        <div className="one-agg-spark-foot num lat">
          <span>峰值 {formatMbpsValue(peakHistory)} Mbps</span>
          <span>120s 采样窗口</span>
        </div>
      </div>

      <table className="one-agg-table">
        <thead>
          <tr>
            <th>源 IP</th>
            <th>实时下行</th>
            <th className="r">份额</th>
            <th className="r">活跃 / 总连接</th>
            <th className="r">累计下行</th>
            <th className="r">状态</th>
          </tr>
        </thead>
        <tbody>
          {state.per_ip.map((row) => {
            const width = Math.max(2, (row.down_bytes_per_sec / peakRate) * 100)
            const ok = row.attached && row.healthy
            return (
              <tr key={row.ip}>
                <td className="num lat">{row.ip}</td>
                <td>
                  <div className={`one-agg-rate-cell${ok ? '' : ' is-bad'}`}>
                    <div className="one-agg-rate-bar">
                      <i style={{ width: `${row.down_bytes_per_sec > 0 ? width.toFixed(1) : 0}%` }} />
                    </div>
                    <span className="one-agg-rate-num num">{formatMbpsValue(row.down_bytes_per_sec)} Mbps</span>
                  </div>
                </td>
                <td className="r num lat">{(row.share * 100).toFixed(1)}%</td>
                <td className="r num lat">{row.active} / {row.conns}</td>
                <td className="r num lat">{formatBytesCompact(row.bytes_down)}</td>
                <td className="r">
                  <span className={`one-agg-ip-state ${ok ? 'is-ok' : 'is-bad'}`}>
                    {!row.attached ? '未挂载' : row.healthy ? '可用' : row.last_error || '异常'}
                  </span>
                </td>
              </tr>
            )
          })}
        </tbody>
      </table>
    </>
  )
}

function AggregationConfigTab({
  supported,
  preview,
  running,
  sysProxyActive,
  bundle,
  loadError,
  ipFeedback,
  checkResult,
  onIpFeedback: setIpFeedback,
  onCheckResult: setCheckResult,
  onReload,
  onSaved,
  onStateUpdate,
}: {
  supported: boolean
  preview: boolean
  running: boolean
  sysProxyActive: boolean
  bundle: AggregationConfigBundleDto | null
  loadError: string
  ipFeedback: string
  checkResult: AggregationCheckResultDto | null
  onIpFeedback(value: string): void
  onCheckResult(value: AggregationCheckResultDto | null): void
  onReload(): Promise<void> | void
  onSaved(bundle: AggregationConfigBundleDto): void
  onStateUpdate(state: AggregationStateDto): void
}) {
  const { notify } = useStore()
  const saved = bundle?.config ?? createDefaultAggregationConfig()
  const [draft, setDraft] = useState<AggregationConfigDto>(saved)
  const [ipMode, setIpMode] = useState<'pool' | 'list'>(saved.local_ips.length > 0 ? 'list' : 'pool')
  const [localIpsText, setLocalIpsText] = useState(saved.local_ips.join('\n'))
  const [bypassText, setBypassText] = useState(saved.bypass.join('\n'))
  const [dnsServersText, setDnsServersText] = useState(saved.dns_servers.join(', '))
  const [advancedOpen, setAdvancedOpen] = useState(false)
  const [busy, setBusy] = useState(false)

  const currentConfig = useMemo<AggregationConfigDto>(() => ({
    ...draft,
    local_ips: ipMode === 'list' ? parseMultilineEntries(localIpsText) : [],
    pool: ipMode === 'pool' ? draft.pool : { prefix: '', start: 0, count: 0 },
    bypass: parseMultilineEntries(bypassText),
    dns_servers: dnsServersText.split(',').map((item) => item.trim()).filter(Boolean),
  }), [draft, ipMode, localIpsText, bypassText, dnsServersText])

  const resolved = useMemo(() => resolveConfiguredIps(currentConfig), [currentConfig])
  const validationError = useMemo(() => validateAggregationConfig(currentConfig), [currentConfig])
  const dirty = useMemo(
    () => !!bundle && JSON.stringify(currentConfig) !== JSON.stringify(bundle.config),
    [bundle, currentConfig],
  )

  const visibleInterfaces = useMemo(() => {
    if (!bundle?.interfaces.length) return []
    const selectedName = currentConfig.interface_name.trim()
    return bundle.interfaces
      .filter((nic) => nic.index > 0 || (selectedName !== '' && nic.name === selectedName))
      .sort((a, b) => {
        const rank = (nic: typeof a) => (nic.up && !nic.is_virtual ? 0 : nic.up ? 1 : !nic.is_virtual ? 2 : 3)
        return rank(a) - rank(b) || a.name.localeCompare(b.name)
      })
  }, [bundle, currentConfig.interface_name])

  const selectedInterface = useMemo(() => {
    if (!bundle?.interfaces.length) return null
    const explicit = currentConfig.interface_name.trim()
    if (explicit) return bundle.interfaces.find((item) => item.name === explicit) ?? null
    return bundle.interfaces.find((item) => item.up && !item.is_virtual && item.ipv4.length > 0) ?? bundle.interfaces[0]
  }, [bundle, currentConfig.interface_name])

  const saveDraft = async (): Promise<AggregationConfigBundleDto | null> => {
    if (!supported || validationError || !api.saveAggregationConfig) return null
    const savedBundle = await api.saveAggregationConfig(currentConfig)
    onSaved(savedBundle)
    return savedBundle
  }

  const handleSave = async (restartIfRunning = false) => {
    if (!supported || validationError || busy) return
    setBusy(true)
    try {
      const nextBundle = await saveDraft()
      if (!nextBundle) return
      if (restartIfRunning && running && api.stopAggregation && api.startAggregation) {
        await api.stopAggregation()
        const restarted = await api.startAggregation()
        onStateUpdate(restarted)
        notify('聚合配置已保存并重启')
      } else {
        notify('带宽聚合配置已保存')
      }
    } catch (error) {
      notify(humanizeAggregationMessage(error instanceof Error ? error.message : '', '保存失败'))
    } finally {
      setBusy(false)
    }
  }

  const handleIpAction = async (action: 'apply' | 'clean') => {
    if (!supported || busy || !api.applyAggregationIps || !api.cleanAggregationIps) return
    const ifaceName = selectedInterface?.name || currentConfig.interface_name
    if (!ifaceName) {
      setIpFeedback('请先选择物理网卡')
      return
    }
    if (action === 'apply' && (validationError || resolved.ips.length === 0)) {
      setIpFeedback(validationError || '请先填写源 IP 地址段或列表')
      return
    }
    setBusy(true)
    setIpFeedback('')
    try {
      if (dirty && !validationError) await saveDraft()
      const res =
        action === 'apply'
          ? await api.applyAggregationIps(ifaceName, resolved.ips)
          : await api.cleanAggregationIps(ifaceName)
      const feedback = humanizeAggregationMessage(res.message, '操作完成')
      await onReload()
      setIpFeedback(feedback)
      notify(feedback)
    } catch (error) {
      const msg = humanizeAggregationMessage(error instanceof Error ? error.message : '', '操作失败')
      setIpFeedback(msg)
      notify(msg)
    } finally {
      setBusy(false)
    }
  }

  const handleCheck = async () => {
    if (!supported || busy || !api.checkAggregation) return
    const ifaceName = selectedInterface?.name || currentConfig.interface_name
    if (validationError || resolved.ips.length === 0) {
      setIpFeedback(validationError || '请先填写源 IP 后再拨测')
      return
    }
    setBusy(true)
    setIpFeedback('')
    try {
      const result = await api.checkAggregation(ifaceName, resolved.ips)
      setCheckResult(result)
      setIpFeedback(summarizeCheckMessage(result))
    } catch (error) {
      const msg = humanizeAggregationMessage(error instanceof Error ? error.message : '', '拨测失败')
      setIpFeedback(msg)
    } finally {
      setBusy(false)
    }
  }

  const handleSysProxyRestore = async () => {
    if (!supported || busy || !api.setAggregationSysProxy) return
    setBusy(true)
    try {
      const next = await api.setAggregationSysProxy(false)
      onStateUpdate(next)
      notify('已还原 Windows 系统代理')
    } catch (error) {
      notify(humanizeAggregationMessage(error instanceof Error ? error.message : '', '还原系统代理失败'))
    } finally {
      setBusy(false)
    }
  }

  const undo = () => {
    if (!bundle) return
    setDraft(bundle.config)
    setIpMode(bundle.config.local_ips.length > 0 ? 'list' : 'pool')
    setLocalIpsText(bundle.config.local_ips.join('\n'))
    setBypassText(bundle.config.bypass.join('\n'))
    setDnsServersText(bundle.config.dns_servers.join(', '))
    setIpFeedback('')
  }

  const fillPreviewPreset = () => {
    if (!__XKE_PREVIEW__ || !preview) return
    const firstPhysical = bundle?.interfaces.find((item) => item.up && !item.is_virtual)
    setIpMode('pool')
    setLocalIpsText('')
    setDraft((prev) => ({
      ...prev,
      interface_name: firstPhysical?.name || prev.interface_name,
      pool: { prefix: '192.0.2.', start: 20, count: 8 },
    }))
    setIpFeedback('已填入 8 个预览地址，可点击「应用 IP（UAC）」模拟挂载')
  }

  if (loadError) {
    return (
      <div className="one-agg-empty">
        <p className="one-agg-hint is-bad" role="alert">{loadError}</p>
        <button type="button" className="one-agg-btn-outline" onClick={onReload}>重新读取</button>
      </div>
    )
  }

  return (
    <form
      className="one-agg-form"
      onSubmit={(event) => {
        event.preventDefault()
        void handleSave(false)
      }}
    >
      <fieldset disabled={!supported || busy}>
        <section className="one-agg-sec">
          <div className="one-agg-sec-head">
            <h3><span className="one-agg-sec-no num lat">01</span>物理网卡与穿透</h3>
            {bundle && (
              <span className="one-agg-hint">
                {bundle.elevated
                  ? '管理员权限'
                  : bundle.address_management_supported === false
                    ? '需在系统网络设置中预设多源 IP'
                    : '改网卡地址需 UAC 提权'}
              </span>
            )}
          </div>
          <div className="one-agg-grid2">
            <label className="one-agg-field">
              <span>网卡接口</span>
              <select
                value={draft.interface_name}
                onChange={(event) => {
                  const nextName = event.target.value
                  const nextNic = visibleInterfaces.find((item) => item.name === nextName)
                  if (nextNic && nextNic.ipv4.length > 0 && !isPoolCompatibleWithInterface(resolved.ips, nextNic)) {
                    const suggested = suggestPoolForInterface(nextNic, 4)
                    if (suggested) {
                      setIpMode('pool')
                      setDraft({
                        ...draft,
                        interface_name: nextName,
                        local_ips: [],
                        pool: suggested,
                        fallback_ip: nextNic.ipv4[0] ?? draft.fallback_ip,
                      })
                      return
                    }
                  }
                  setDraft({ ...draft, interface_name: nextName })
                }}
              >
                <option value="">请选择物理网卡</option>
                {visibleInterfaces.map((nic) => (
                  <option key={nic.name} value={nic.name}>
                    {nic.name}（{nic.up ? '已连接' : '未连接'} · {nic.ipv4.length} 个 IP{nic.is_virtual ? ' · 虚拟' : ''}）
                  </option>
                ))}
              </select>
            </label>
            <div className="one-agg-field">
              <span>绑定物理网卡（绕过 TUN）</span>
              <div className="one-agg-seg" role="group" aria-label="绑定物理网卡">
                <button
                  type="button"
                  aria-pressed={draft.bind_interface === 'auto'}
                  onClick={() => setDraft({ ...draft, bind_interface: 'auto' })}
                >
                  auto（自动）
                </button>
                <button
                  type="button"
                  aria-pressed={draft.bind_interface === 'off'}
                  onClick={() => setDraft({ ...draft, bind_interface: 'off' })}
                >
                  off（关闭）
                </button>
              </div>
            </div>
          </div>
          {selectedInterface && (
            <p className="one-agg-hint num lat">
              当前网卡地址：{selectedInterface.ipv4.join('  ') || '—'}
              {bundle?.managed_ips.some((ip) => selectedInterface.ipv4.includes(ip))
                ? ` · 含 ${selectedInterface.ipv4.filter((ip) => bundle.managed_ips.includes(ip)).length} 个临时聚合 IP（原主地址保留不删）`
                : ''}
            </p>
          )}
        </section>

        <section className="one-agg-sec">
          <div className="one-agg-sec-head">
            <h3><span className="one-agg-sec-no num lat">02</span>源 IP 池</h3>
            <div className="one-agg-actions">
              {selectedInterface && selectedInterface.ipv4.length > 0 && (
                <button
                  type="button"
                  className="one-agg-btn-outline"
                  onClick={() => {
                    const suggested = suggestPoolForInterface(selectedInterface, 4)
                    if (!suggested) return
                    setIpMode('pool')
                    setDraft({
                      ...draft,
                      interface_name: selectedInterface.name,
                      local_ips: [],
                      pool: suggested,
                      fallback_ip: selectedInterface.ipv4[0] ?? draft.fallback_ip,
                    })
                  }}
                >
                  自动匹配网卡
                </button>
              )}
              {__XKE_PREVIEW__ && preview && (
                <button type="button" className="one-agg-btn-outline" onClick={fillPreviewPreset}>
                  填入预览段
                </button>
              )}
              <div className="one-agg-seg" role="group" aria-label="源 IP 模式">
                <button
                  type="button"
                  aria-pressed={ipMode === 'pool'}
                  onClick={() => setIpMode('pool')}
                >
                  地址段
                </button>
                <button
                  type="button"
                  aria-pressed={ipMode === 'list'}
                  onClick={() => setIpMode('list')}
                >
                  列表
                </button>
              </div>
            </div>
          </div>

          {ipMode === 'pool' ? (
            <div className="one-agg-grid3">
              <label className="one-agg-field">
                <span>网段前缀</span>
                <input
                  className="num lat"
                  placeholder="192.168.1."
                  value={draft.pool.prefix}
                  onChange={(event) => setDraft({ ...draft, pool: { ...draft.pool, prefix: event.target.value } })}
                />
              </label>
              <label className="one-agg-field">
                <span>起始主机位</span>
                <input
                  className="num lat"
                  type="number"
                  min={1}
                  max={254}
                  value={draft.pool.start || ''}
                  placeholder="241"
                  onChange={(event) => setDraft({ ...draft, pool: { ...draft.pool, start: Number(event.target.value) || 0 } })}
                />
              </label>
              <label className="one-agg-field">
                <span>数量</span>
                <input
                  className="num lat"
                  type="number"
                  min={1}
                  max={64}
                  value={draft.pool.count || ''}
                  placeholder="8"
                  onChange={(event) => setDraft({ ...draft, pool: { ...draft.pool, count: Number(event.target.value) || 0 } })}
                />
              </label>
            </div>
          ) : (
            <label className="one-agg-field">
              <span>源 IPv4 列表（每行一个）</span>
              <textarea
                placeholder="192.168.1.241&#10;192.168.1.242"
                value={localIpsText}
                onChange={(event) => setLocalIpsText(event.target.value)}
              />
            </label>
          )}

          {resolved.error ? (
            <p className="one-agg-hint is-bad" role="alert">{resolved.error}</p>
          ) : selectedInterface && selectedInterface.ipv4.length > 0 && resolved.ips.length > 0 && !isPoolCompatibleWithInterface(resolved.ips, selectedInterface) ? (
            <p className="one-agg-hint is-bad" role="alert">
              所选源 IP 与网卡 {selectedInterface.name}（{selectedInterface.ipv4[0]}）不在同一网段，可点右上角「自动匹配网卡」
            </p>
          ) : resolved.ips.length > 0 ? (
            <>
              <p className="one-agg-hint num lat">
                已解析 {resolved.ips.length} 个源 IP：{resolved.ips[0]}
                {resolved.ips.length > 1 ? ` … ${resolved.ips.at(-1)}` : ''}
                {selectedInterface && (() => {
                  const readyCount = resolved.ips.filter((ip) => selectedInterface.ipv4.includes(ip)).length
                  const pendingCount = resolved.ips.length - readyCount
                  return `（已在网卡 ${readyCount} · 待添加 ${pendingCount}）`
                })()}
              </p>
              {selectedInterface && resolved.ips.length <= 8 && (
                <div className="one-agg-ip-chips num lat" aria-label="源 IP 网卡状态">
                  {resolved.ips.map((ip) => {
                    const attached = selectedInterface.ipv4.includes(ip)
                    const label = ip.split('.').slice(-2).join('.')
                    return (
                      <span key={ip} className="one-agg-ip-chip" data-attached={attached}>
                        .{label} {attached ? '已在网卡' : '待添加'}
                      </span>
                    )
                  })}
                </div>
              )}
            </>
          ) : (
            <p className="one-agg-hint">留空时不自动挂载或开启聚合，请按当前物理网卡所在可用网段填写。</p>
          )}

          <div className="one-agg-row">
            <div className="one-agg-actions">
              {bundle?.address_management_supported !== false && (
                <>
                  <button type="button" className="one-agg-btn-primary" onClick={() => void handleIpAction('apply')}>
                    应用 IP（UAC）
                  </button>
                  <button type="button" className="one-agg-btn-outline" onClick={() => void handleIpAction('clean')}>
                    清理 IP（UAC）
                  </button>
                </>
              )}
              <button type="button" className="one-agg-btn-outline" onClick={() => void handleCheck()}>
                拨测自检
              </button>
            </div>
            {ipFeedback && <span className="one-agg-hint" role="status">{ipFeedback}</span>}
          </div>

          {checkResult && (
            <div className="one-agg-probe-list">
              {checkResult.gateway && (checkResult.gateway_ok || (checkResult.gateway_error && !/未独立测试网关/.test(checkResult.gateway_error))) && (
                <div className="one-agg-probe-item" data-ok={checkResult.gateway_ok}>
                  <span className="num lat">网关 {checkResult.gateway}</span>
                  <span>{checkResult.gateway_ok ? `${checkResult.gateway_rtt_ms ?? 0} ms` : humanizeAggregationMessage(checkResult.gateway_error, '不可达')}</span>
                </div>
              )}
              {checkResult.items.map((item) => (
                <div key={item.ip} className="one-agg-probe-item" data-ok={item.ok}>
                  <span className="num lat">{item.ip}</span>
                  <span>{item.ok ? `${item.rtt_ms ?? 0} ms` : humanizeAggregationMessage(item.error, '不可达')}</span>
                </div>
              ))}
            </div>
          )}
        </section>

        <section className="one-agg-sec">
          <div className="one-agg-sec-head">
            <h3><span className="one-agg-sec-no num lat">03</span>分流与系统代理</h3>
            <div className="one-agg-actions">
              <span className="one-agg-hint">开启时接管系统代理</span>
              <SwToggle
                label="开启聚合时接管系统代理"
                on={draft.system_proxy_enabled}
                onChange={(value) => setDraft({ ...draft, system_proxy_enabled: value })}
                disabled={!supported || busy}
              />
              <span className="one-agg-hint">当前：{sysProxyActive ? '已接管' : '未接管'}</span>
              {sysProxyActive && (
                <button type="button" className="one-agg-btn-outline" onClick={() => void handleSysProxyRestore()}>
                  立即还原
                </button>
              )}
            </div>
          </div>
          <div className="one-agg-strategy" role="radiogroup" aria-label="轮转策略">
            {AGGREGATION_STRATEGIES.map((item) => (
              <button
                key={item.value}
                type="button"
                role="radio"
                aria-checked={draft.strategy === item.value}
                aria-pressed={draft.strategy === item.value}
                onClick={() => setDraft({ ...draft, strategy: item.value as AggregationStrategy })}
              >
                {item.label}
              </button>
            ))}
          </div>

          {draft.strategy === 'weighted' && resolved.ips.length > 0 && (
            <div className="one-agg-weights">
              {resolved.ips.map((ip) => (
                <label key={ip}>
                  <span className="num lat">{ip}</span>
                  <input
                    type="number"
                    min={0.1}
                    max={100}
                    step={0.5}
                    value={draft.weights[ip] ?? 1}
                    onChange={(event) =>
                      setDraft({
                        ...draft,
                        weights: { ...draft.weights, [ip]: Number(event.target.value) || 1 },
                      })
                    }
                  />
                </label>
              ))}
            </div>
          )}
        </section>

        {advancedOpen && (
          <section className="one-agg-sec one-agg-advanced">
            <div className="one-agg-sec-head">
              <h3><span className="one-agg-sec-no num lat">04</span>高级设置（端口 · DNS · 健康探测 · Bypass）</h3>
            </div>

            <div className="one-agg-grid3">
              <label className="one-agg-field">
                <span>SOCKS5 监听</span>
                <input
                  className="num lat"
                  value={draft.socks5_listen}
                  onChange={(event) => setDraft({ ...draft, socks5_listen: event.target.value })}
                />
              </label>
              <label className="one-agg-field">
                <span>HTTP 监听</span>
                <input
                  className="num lat"
                  value={draft.http_listen}
                  onChange={(event) => setDraft({ ...draft, http_listen: event.target.value })}
                />
              </label>
              <label className="one-agg-field">
                <span>单 IP 并发上限（0 不限）</span>
                <input
                  className="num lat"
                  type="number"
                  min={0}
                  value={draft.max_conns_per_ip}
                  onChange={(event) => setDraft({ ...draft, max_conns_per_ip: Math.max(0, Number(event.target.value) || 0) })}
                />
              </label>
            </div>

            <div className="one-agg-grid2">
              <div className="one-agg-field">
                <span>域名解析模式（避开 TUN fake-ip）</span>
                <div className="one-agg-seg" role="group" aria-label="域名解析模式">
                  {DNS_MODES.map((item) => (
                    <button
                      key={item.value}
                      type="button"
                      aria-pressed={draft.dns_mode === item.value}
                      onClick={() => setDraft({ ...draft, dns_mode: item.value })}
                    >
                      {item.label}
                    </button>
                  ))}
                </div>
              </div>
              <label className="one-agg-field">
                <span>DoH 地址</span>
                <input
                  className="num lat"
                  value={draft.doh_url}
                  onChange={(event) => setDraft({ ...draft, doh_url: event.target.value })}
                />
              </label>
            </div>

            <div className="one-agg-grid3">
              <label className="one-agg-field">
                <span>UDP DNS（逗号分隔）</span>
                <input
                  className="num lat"
                  value={dnsServersText}
                  onChange={(event) => setDnsServersText(event.target.value)}
                />
              </label>
              <label className="one-agg-field">
                <span>健康探测地址</span>
                <input
                  className="num lat"
                  value={draft.health_check_url}
                  onChange={(event) => setDraft({ ...draft, health_check_url: event.target.value })}
                />
              </label>
              <label className="one-agg-field">
                <span>兜底源 IP（可空）</span>
                <input
                  className="num lat"
                  placeholder="留空自动使用主地址"
                  value={draft.fallback_ip}
                  onChange={(event) => setDraft({ ...draft, fallback_ip: event.target.value })}
                />
              </label>
            </div>

            <div className="one-agg-row">
              <div className="one-agg-actions">
                <span>断开或退出时自动还原系统代理</span>
                <SwToggle
                  label="退出自动还原系统代理"
                  on={draft.restore_proxy_on_exit}
                  onChange={(value) => setDraft({ ...draft, restore_proxy_on_exit: value })}
                  disabled={!supported || busy}
                />
              </div>
              <div className="one-agg-actions">
                <span>源 IP 定期健康拨测</span>
                <SwToggle
                  label="源 IP 定期健康拨测"
                  on={draft.health_check_enabled}
                  onChange={(value) => setDraft({ ...draft, health_check_enabled: value })}
                  disabled={!supported || busy}
                />
              </div>
            </div>

            <label className="one-agg-field">
              <span>Bypass 直连规则（CIDR 或域名，每行一条）</span>
              <textarea value={bypassText} onChange={(event) => setBypassText(event.target.value)} />
            </label>
          </section>
        )}
      </fieldset>

      {validationError && <p className="one-agg-hint is-bad" role="alert">{validationError}</p>}

      <div className="one-agg-foot">
        <button
          type="button"
          className="one-agg-btn-outline"
          aria-expanded={advancedOpen}
          onClick={() => setAdvancedOpen((prev) => !prev)}
        >
          {advancedOpen ? '收起高级设置' : '高级设置'}
        </button>
        <div className="one-agg-actions">
          {dirty && supported ? (
            <>
              <button type="button" className="one-agg-btn-outline" onClick={undo} disabled={busy}>
                撤销
              </button>
              {running && (
                <button
                  type="button"
                  className="one-agg-btn-outline"
                  disabled={!!validationError || busy}
                  onClick={() => void handleSave(true)}
                >
                  保存并重启聚合
                </button>
              )}
              <button type="submit" className="one-agg-btn-primary" disabled={!!validationError || busy}>
                保存配置
              </button>
            </>
          ) : (
            <span className="one-agg-hint">{running ? '运行中不可更改配置' : '配置已保存'}</span>
          )}
        </div>
      </div>
    </form>
  )
}
