// @vitest-environment happy-dom
import { act, createElement } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { renderToStaticMarkup } from 'react-dom/server'
import { MotionConfig } from 'motion/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

vi.hoisted(() => {
  Object.assign(globalThis, { __XKE_PREVIEW__: false })
})

import { api } from '../src/api'
import { HttpClient } from '../src/api/http'
import { RuntimeApi } from '../src/api/runtime'
import { mockApi } from '../src/api/mock'
import {
  aggregationStatusLabel,
  createDefaultAggregationConfig,
  formatBytesCompact,
  formatMbpsValue,
  formatUptime,
  humanizeAggregationMessage,
  isPoolCompatibleWithInterface,
  oneClickStartAggregation,
  pickActivePhysicalInterface,
  resolveConfiguredIps,
  suggestPoolForInterface,
  summarizeCheckMessage,
  validateAggregationConfig,
} from '../src/lib/aggregation'
import { StoreContext, type Store } from '../src/lib/store-context'
import { SwissNet } from '../src/editions/one/SwissNet'
import { AggregationDialogContent } from '../src/editions/one/AggregationDialog'
import { auth, response } from './fixtures'
import { adaptSettings } from '../src/api/adapters'

function makeStore(patch: Partial<Store> = {}): Store {
  const settings = adaptSettings(auth().settings, auth().student.student_id)
  return {
    preview: false,
    phase: 'ready',
    user: { student: auth().student, connected: true, settings, schedule: null },
    authOpen: false,
    authBusy: false,
    authError: '',
    captcha: null,
    schedule: null,
    semesterSchedule: null,
    currentSchedule: null,
    browsing: false,
    settings,
    net: {
      online: true,
      account: '20260001',
      ip: '192.0.2.10',
      since: null,
      usedGB: null,
      devices: [],
      campusConnected: true,
      internet: true,
      intranet: true,
      devicesSupported: false,
      disconnectSupported: false,
    },
    netBusy: false,
    netError: '',
    syncing: false,
    refreshing: false,
    scheduleError: '',
    selectedWeek: 1,
    weekLoaded: false,
    jobs: null,
    jobsError: '',
    networkConfig: null,
    aggregation: null,
    aggHistory: [],
    aggBusy: false,
    aggError: '',
    aggDialogTab: null,
    view: 'net',
    sheet: null,
    toast: null,
    setView: vi.fn(),
    openSheet: vi.fn(),
    notify: vi.fn(),
    login: vi.fn(),
    connect: vi.fn(),
    submitCaptcha: vi.fn(),
    openAuth: vi.fn(),
    cancelAuth: vi.fn(),
    logout: vi.fn(),
    sync: vi.fn(),
    selectWeek: vi.fn(),
    selectTerm: vi.fn(),
    refreshNet: vi.fn(),
    toggleNet: vi.fn(),
    kick: vi.fn(),
    loadAggregation: vi.fn(),
    toggleAggregation: vi.fn(),
    openAggregation: vi.fn(),
    closeAggregation: vi.fn(),
    setAggregationState: vi.fn(),
    updateSettings: vi.fn(),
    updateNickname: vi.fn(),
    loadNetworkConfig: vi.fn(),
    saveNetworkConfig: vi.fn(),
    refreshJobs: vi.fn(),
    ...patch,
  }
}

describe('bandwidth aggregation helpers', () => {
  it('expands IP pool or prefers explicit list and rejects invalid IPv4/ranges', () => {
    const empty = createDefaultAggregationConfig()
    expect(resolveConfiguredIps(empty)).toEqual({ ips: [], error: '' })

    const pooled = { ...empty, pool: { prefix: '192.0.2.', start: 241, count: 4 } }
    expect(resolveConfiguredIps(pooled)).toEqual({
      ips: ['192.0.2.241', '192.0.2.242', '192.0.2.243', '192.0.2.244'],
      error: '',
    })

    const explicit = { ...pooled, local_ips: ['192.0.2.100', '192.0.2.100', '192.0.2.101'] }
    expect(resolveConfiguredIps(explicit)).toEqual({
      ips: ['192.0.2.100', '192.0.2.101'],
      error: '',
    })

    expect(resolveConfiguredIps({ ...empty, pool: { prefix: '192.0.2.', start: 250, count: 8 } }).error).toContain('254')
    expect(resolveConfiguredIps({ ...empty, local_ips: ['999.0.0.1'] }).error).toContain('IPv4')
  })

  it('validates conflicting listening ports, fallback IP and health/DoH URLs', () => {
    const base = createDefaultAggregationConfig()
    expect(validateAggregationConfig(base)).toBe('')
    expect(validateAggregationConfig({ ...base, socks5_listen: '127.0.0.1:17890', http_listen: '127.0.0.1:17890' })).toContain('不能相同')
    expect(validateAggregationConfig({ ...base, fallback_ip: 'not-ip' })).toContain('兜底')
    expect(validateAggregationConfig({ ...base, dns_mode: 'doh', doh_url: 'ftp://bad' })).toContain('DoH')
  })

  it('formats bandwidth, bytes, uptime and status labels cleanly', () => {
    expect(formatMbpsValue(12_800_000)).toBe('102.4')
    expect(formatMbpsValue(1_600_000)).toBe('12.80')
    expect(formatBytesCompact(1536)).toBe('1.5 KB')
    expect(formatUptime(3661)).toBe('01:01:01')
    expect(aggregationStatusLabel(null)).toBe('读取中')
    expect(aggregationStatusLabel({
      supported: true, state: 'ips_missing', running: false, interface_name: 'WLAN',
      fallback_ip: '192.0.2.10', socks5_listen: '127.0.0.1:17890', http_listen: '127.0.0.1:17891',
      strategy: 'round-robin', system_proxy_enabled: false, elevated: false, uptime_seconds: 0,
      total_conns: 0, active_conns: 0, bytes_down: 0, bytes_up: 0, down_bytes_per_sec: 0, up_bytes_per_sec: 0,
      healthy_ips: 2, configured_ips: 4, missing_ips: ['192.0.2.21', '192.0.2.22'], per_ip: [], message: '',
    })).toBe('待挂载 2 个 IP')
  })

  it('normalizes developer-style backend errors and probe summaries into natural Chinese copy', () => {
    expect(humanizeAggregationMessage('请明确选择一张可用网卡；不会猜测校园网或修改路由')).toBe('所选网卡未连接，请先在参数中切换')
    expect(humanizeAggregationMessage('校园网尚未连通外网')).toBe('请先连接校园网')
    expect(humanizeAggregationMessage('请先停止聚合再修改配置')).toBe('请先停止聚合再保存配置')
    expect(humanizeAggregationMessage('', 'fallback')).toBe('fallback')
    expect(summarizeCheckMessage({
      message: '仅验证这些源地址到配置HTTPS目标的可达性，不证明整个互联网可达或免认证',
      items: [
        { ip: '192.0.2.10', attached: true, ok: true, rtt_ms: 12, error: '' },
        { ip: '192.0.2.11', attached: true, ok: true, rtt_ms: 15, error: '' },
      ],
    })).toBe('全部 2 个源 IP 可用')
    expect(summarizeCheckMessage({
      message: '仅验证这些源地址到配置HTTPS目标的可达性，不证明整个互联网可达或免认证',
      items: [
        { ip: '192.0.2.10', attached: true, ok: true, rtt_ms: 12, error: '' },
        { ip: '192.0.2.11', attached: true, ok: false, rtt_ms: null, error: 'timeout' },
      ],
    })).toBe('1/2 个源 IP 可用')
  })
})

describe('RuntimeApi aggregation contract', () => {
  it('maps 403/404/501 status reads to an explicit unsupported state without faking availability', async () => {
    const fetcher = vi.fn<typeof fetch>()
      .mockResolvedValueOnce(response(auth()))
      .mockResolvedValueOnce(new Response(JSON.stringify({ detail: 'Forbidden' }), { status: 403 }))
      .mockResolvedValueOnce(new Response(JSON.stringify({ detail: 'Not found' }), { status: 404 }))
      .mockResolvedValueOnce(new Response(JSON.stringify({ ok: false, msg: 'not implemented' }), { status: 501 }))
    const runtimeApi = new RuntimeApi(new HttpClient('', fetcher))
    await runtimeApi.login('20260001', 'test-password')

    const forbidden = await runtimeApi.getAggregationState()
    expect(forbidden.supported).toBe(false)
    expect(forbidden.state).toBe('unsupported')

    const notFound = await runtimeApi.getAggregationState()
    expect(notFound.supported).toBe(false)
    expect(notFound.state).toBe('unsupported')

    await expect(runtimeApi.startAggregation()).rejects.toMatchObject({ status: 501, message: '未启用带宽聚合组件' })
  })

  it('forwards authenticated aggregation config, IP actions, check and start/stop endpoints', async () => {
    const statePayload = {
      supported: true, state: 'running', running: true, interface_name: 'WLAN', fallback_ip: '192.0.2.10',
      socks5_listen: '127.0.0.1:17890', http_listen: '127.0.0.1:17891', strategy: 'round-robin',
      system_proxy_enabled: true, elevated: false, uptime_seconds: 12, total_conns: 8, active_conns: 4,
      bytes_down: 1024, bytes_up: 256, down_bytes_per_sec: 3_200_000, up_bytes_per_sec: 128_000,
      healthy_ips: 2, configured_ips: 2, missing_ips: [], per_ip: [], message: '',
    }
    const fetcher = vi.fn<typeof fetch>()
      .mockResolvedValueOnce(response(auth()))
      .mockResolvedValueOnce(response({ ok: true, elevating: false, interface_name: 'WLAN', added: ['192.0.2.20'], existed: [], removed: [], missing: [], message: 'ok' }))
      .mockResolvedValueOnce(response(statePayload))
      .mockResolvedValueOnce(response({ ...statePayload, running: false, state: 'stopped' }))
    const runtimeApi = new RuntimeApi(new HttpClient('', fetcher))
    await runtimeApi.login('20260001', 'test-password')

    await runtimeApi.applyAggregationIps('WLAN', ['192.0.2.20'])
    const started = await runtimeApi.startAggregation()
    const stopped = await runtimeApi.stopAggregation()

    expect(started.running).toBe(true)
    expect(stopped.running).toBe(false)
    expect(fetcher.mock.calls[1][0]).toBe('/api/network/aggregation/ips/apply')
    expect(fetcher.mock.calls[1][1]?.headers).toMatchObject({ 'X-XKE-Session': auth().session_id })
    expect(fetcher.mock.calls[2][0]).toBe('/api/network/aggregation/start')
    expect(fetcher.mock.calls[3][0]).toBe('/api/network/aggregation/stop')
  })

  it('normalizes verbose backend start/check error copy before rejecting or resolving', async () => {
    const fetcher = vi.fn<typeof fetch>()
      .mockResolvedValueOnce(response(auth()))
      .mockResolvedValueOnce(new Response(JSON.stringify({ ok: false, msg: '请明确选择一张可用网卡；不会猜测校园网或修改路由' }), { status: 400 }))
      .mockResolvedValueOnce(response({
        ok: true,
        interface_name: '以太网 2',
        gateway: '192.168.15.1',
        gateway_ok: false,
        gateway_rtt_ms: null,
        gateway_error: '未独立测试网关；不把ICMP响应当外网可达',
        target_url: 'https://dns.alidns.com/resolve',
        items: [
          { ip: '192.168.15.178', ok: true, rtt_ms: 14, status: 200, error: '' },
          { ip: '192.168.15.179', ok: true, rtt_ms: 19, status: 200, error: '' },
        ],
        message: '仅验证这些源地址到配置HTTPS目标的可达性，不证明整个互联网可达或免认证',
      }))
    const runtimeApi = new RuntimeApi(new HttpClient('', fetcher))
    await runtimeApi.login('20260001', 'test-password')

    await expect(runtimeApi.startAggregation()).rejects.toMatchObject({
      status: 400,
      message: '所选网卡未连接，请先在参数中切换',
    })

    const checked = await runtimeApi.checkAggregation('以太网 2', ['192.168.15.178', '192.168.15.179'])
    expect(checked.message).toBe('全部 2 个源 IP 可用')
  })
})

describe('preview mockApi aggregation simulation', () => {
  it('requires campus connection, protects primary NIC IP on clean, and auto-stops on disconnect', async () => {
    await mockApi.netLogout()
    await expect(mockApi.startAggregation!()).rejects.toThrow('校园网未连接')

    await mockApi.netLogin()
    const bundle = await mockApi.getAggregationConfig!()
    const nextConfig = { ...bundle.config, interface_name: 'WLAN', pool: { prefix: '192.0.2.', start: 30, count: 4 } }
    await mockApi.saveAggregationConfig!(nextConfig)

    await expect(mockApi.startAggregation!()).rejects.toThrow('尚未挂载')

    const applied = await mockApi.applyAggregationIps!('WLAN', ['192.0.2.30', '192.0.2.31', '192.0.2.32', '192.0.2.33'])
    expect(applied.added).toHaveLength(4)

    const check = await mockApi.checkAggregation!('WLAN', ['192.0.2.30', '192.0.2.31', '192.0.2.32', '192.0.2.33'])
    expect(check.ok).toBe(true)
    expect(check.gateway_ok).toBe(true)

    const running = await mockApi.startAggregation!()
    expect(running.running).toBe(true)
    expect(running.system_proxy_enabled).toBe(true)
    expect(running.per_ip).toHaveLength(4)
    expect(running.down_bytes_per_sec).toBeGreaterThan(0)

    await mockApi.netLogout()
    const afterLogout = await mockApi.getAggregationState!()
    expect(afterLogout.running).toBe(false)
    expect(afterLogout.system_proxy_enabled).toBe(false)

    await mockApi.netLogin()
    const cleaned = await mockApi.cleanAggregationIps!('WLAN')
    expect(cleaned.removed).toHaveLength(4)
    const afterCleanBundle = await mockApi.getAggregationConfig!()
    const wlan = afterCleanBundle.interfaces.find((item) => item.name === 'WLAN')!
    expect(wlan.ipv4).toContain('192.0.2.10')
    expect(wlan.ipv4).not.toContain('192.0.2.30')
    const cleanState = await mockApi.getAggregationState!()
    expect(cleanState.configured_ips).toBe(4)
  }, 15_000)
})

describe('SwissNet aggregation entrance and dialog', () => {
  let container: HTMLDivElement
  let root: Root

  beforeEach(() => {
    vi.stubGlobal('IS_REACT_ACT_ENVIRONMENT', true)
    container = document.createElement('div')
    document.body.append(container)
    root = createRoot(container)
  })

  afterEach(async () => {
    await act(async () => root.unmount())
    container.remove()
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('hides bandwidth aggregation offline, keeps clock idle, and replaces Row 2 stage when running', () => {
    const offline = makeStore({
      net: { online: false, account: '', ip: null, since: null, usedGB: null, devices: [], campusConnected: true, internet: false },
    })
    const offlineHtml = renderToStaticMarkup(
      createElement(StoreContext.Provider, { value: offline }, createElement(SwissNet)),
    )
    expect(offlineHtml).not.toContain('one-agg-bar')
    expect(offlineHtml).not.toContain('one-agg-stage')
    expect(offlineHtml).not.toContain('带宽聚合')

    const standby = makeStore({
      aggregation: {
        supported: true, state: 'stopped', running: false, interface_name: 'WLAN', fallback_ip: '192.0.2.10',
        socks5_listen: '127.0.0.1:17890', http_listen: '127.0.0.1:17891', strategy: 'round-robin',
        system_proxy_enabled: false, elevated: false, uptime_seconds: 0, total_conns: 0, active_conns: 0,
        bytes_down: 0, bytes_up: 0, down_bytes_per_sec: 0, up_bytes_per_sec: 0,
        healthy_ips: 8, configured_ips: 8, missing_ips: [], per_ip: [], message: '',
      },
    })
    const standbyHtml = renderToStaticMarkup(
      createElement(StoreContext.Provider, { value: standby }, createElement(SwissNet)),
    )
    expect(standbyHtml).toContain('one-agg-bar')
    expect(standbyHtml).not.toContain('one-agg-stage')
    expect(standbyHtml).toContain('开启')

    const online = makeStore({
      aggregation: {
        supported: true, state: 'running', running: true, interface_name: 'WLAN', fallback_ip: '192.0.2.10',
        socks5_listen: '127.0.0.1:17890', http_listen: '127.0.0.1:17891', strategy: 'round-robin',
        system_proxy_enabled: true, elevated: false, uptime_seconds: 15, total_conns: 12, active_conns: 4,
        bytes_down: 8_000_000, bytes_up: 500_000, down_bytes_per_sec: 12_800_000, up_bytes_per_sec: 200_000,
        healthy_ips: 8, configured_ips: 8, missing_ips: [],
        per_ip: [
          { ip: '192.0.2.20', conns: 6, active: 2, bytes_down: 4_000_000, bytes_up: 250_000, down_bytes_per_sec: 6_400_000, up_bytes_per_sec: 100_000, healthy: true, share: 0.5, attached: true },
          { ip: '192.0.2.21', conns: 6, active: 2, bytes_down: 4_000_000, bytes_up: 250_000, down_bytes_per_sec: 6_400_000, up_bytes_per_sec: 100_000, healthy: true, share: 0.5, attached: true },
        ],
        message: '',
      },
      aggHistory: [10_000_000, 12_800_000],
    })
    const onlineHtml = renderToStaticMarkup(
      createElement(StoreContext.Provider, { value: online }, createElement(SwissNet)),
    )
    expect(onlineHtml).toContain('one-agg-bar')
    expect(onlineHtml).toContain('is-agg-stage')
    expect(onlineHtml).toContain('one-agg-stage')
    expect(onlineHtml).toContain('one-agg-pillar')
    expect(onlineHtml).toContain('102.4')
    expect(onlineHtml).toContain('.2.20')
    expect(onlineHtml).toContain('8/8 IP')
    expect(onlineHtml).not.toContain(' title=')
    expect(onlineHtml).not.toContain('>配置</button>')
  })

  it('renders monitor telemetry and validates dirty config edits inside AggregationDialogContent', async () => {
    const state = {
      supported: true, state: 'running' as const, running: true, interface_name: 'WLAN', fallback_ip: '192.0.2.10',
      socks5_listen: '127.0.0.1:17890', http_listen: '127.0.0.1:17891', strategy: 'round-robin' as const,
      system_proxy_enabled: true, elevated: false, uptime_seconds: 65, total_conns: 16, active_conns: 4,
      bytes_down: 4_000_000, bytes_up: 200_000, down_bytes_per_sec: 3_200_000, up_bytes_per_sec: 120_000,
      healthy_ips: 2, configured_ips: 2, missing_ips: [],
      per_ip: [
        { ip: '192.0.2.20', conns: 8, active: 2, bytes_down: 2_000_000, bytes_up: 100_000, down_bytes_per_sec: 1_600_000, up_bytes_per_sec: 60_000, healthy: true, share: 0.5, attached: true },
        { ip: '192.0.2.21', conns: 8, active: 2, bytes_down: 2_000_000, bytes_up: 100_000, down_bytes_per_sec: 1_600_000, up_bytes_per_sec: 60_000, healthy: true, share: 0.5, attached: true },
      ],
      message: '',
    }
    const store = makeStore({ aggregation: state })
    vi.spyOn(api, 'getAggregationState').mockResolvedValue(state)
    const saveSpy = vi.spyOn(api, 'saveAggregationConfig').mockImplementation(async (nextConfig) => ({
      config: nextConfig,
      interfaces: [
        { name: 'WLAN', description: 'Wi-Fi', index: 12, up: true, is_virtual: false, ipv4: ['192.0.2.10', '192.0.2.20', '192.0.2.21'], subnet_mask: '255.255.255.0', gateway: '192.0.2.1' },
      ],
      managed_ips: ['192.0.2.20', '192.0.2.21'],
      protected_ips: ['192.0.2.10'],
      elevated: false,
    }))
    vi.spyOn(api, 'getAggregationConfig').mockResolvedValue({
      config: {
        ...createDefaultAggregationConfig(),
        interface_name: 'WLAN',
        fallback_ip: '192.0.2.10',
        pool: { prefix: '192.0.2.', start: 20, count: 2 },
      },
      interfaces: [
        { name: 'WLAN', description: 'Wi-Fi', index: 12, up: true, is_virtual: false, ipv4: ['192.0.2.10', '192.0.2.20', '192.0.2.21'], subnet_mask: '255.255.255.0', gateway: '192.0.2.1' },
      ],
      managed_ips: ['192.0.2.20', '192.0.2.21'],
      protected_ips: ['192.0.2.10'],
      elevated: false,
    })

    await act(async () => {
      root.render(
        createElement(
          MotionConfig,
          { skipAnimations: true },
          createElement(
            StoreContext.Provider,
            { value: store },
            createElement(AggregationDialogContent, { initialTab: 'monitor', onClose: vi.fn() }),
          ),
        ),
      )
    })

    expect(container.textContent).toContain('25.60')
    expect(container.textContent).toContain('192.0.2.20')
    expect(container.textContent).toContain('192.0.2.21')

    const configTab = Array.from(container.querySelectorAll('[role="tab"]')).find((el) => el.textContent === '配置') as HTMLButtonElement
    await act(async () => configTab.click())
    expect(container.textContent).toContain('应用 IP（UAC）')
    expect(container.textContent).toContain('清理 IP（UAC）')
    expect(container.textContent).toContain('拨测自检')
    expect(container.textContent).toContain('已解析 2 个源 IP')
    expect(container.textContent).toContain('含 2 个临时聚合 IP')
    expect(container.textContent).not.toContain('填入预览段')

    const leastConnBtn = Array.from(container.querySelectorAll('button')).find((el) => el.textContent === '最少连接') as HTMLButtonElement
    await act(async () => leastConnBtn.click())
    const saveBtn = Array.from(container.querySelectorAll('button')).find((el) => el.textContent === '保存配置') as HTMLButtonElement
    expect(saveBtn).toBeTruthy()
    await act(async () => saveBtn.click())
    expect(saveSpy).toHaveBeenCalledWith(expect.objectContaining({ strategy: 'least-conn' }))
  })

  it('filters kernel NDIS filter interfaces and hides misleading gateway fallback warnings on probes', async () => {
    const state = {
      supported: true, state: 'stopped' as const, running: false, interface_name: '以太网 2', fallback_ip: '192.0.2.10',
      socks5_listen: '127.0.0.1:17890', http_listen: '127.0.0.1:17891', strategy: 'round-robin' as const,
      system_proxy_enabled: false, elevated: false, uptime_seconds: 0, total_conns: 0, active_conns: 0,
      bytes_down: 0, bytes_up: 0, down_bytes_per_sec: 0, up_bytes_per_sec: 0,
      healthy_ips: 0, configured_ips: 1, missing_ips: [], per_ip: [], message: '',
    }
    const store = makeStore({ aggregation: state })
    vi.spyOn(api, 'getAggregationState').mockResolvedValue(state)
    vi.spyOn(api, 'getAggregationConfig').mockResolvedValue({
      config: {
        ...createDefaultAggregationConfig(),
        interface_name: '以太网 2',
        fallback_ip: '192.0.2.10',
        local_ips: ['192.0.2.10'],
      },
      interfaces: [
        { name: 'WLAN 2-WFP Native MAC Layer LightWeight Filter-0000', description: 'WFP', index: 0, up: false, is_virtual: true, ipv4: [], subnet_mask: '', gateway: '' },
        { name: '以太网 2', description: 'Realtek PCIe', index: 14, up: true, is_virtual: false, ipv4: ['192.0.2.10'], subnet_mask: '255.255.255.0', gateway: '192.0.2.1' },
      ],
      managed_ips: [],
      protected_ips: ['192.0.2.10'],
      elevated: false,
      address_management_supported: false,
    })
    vi.spyOn(api, 'checkAggregation').mockResolvedValue({
      ok: true,
      interface_name: '以太网 2',
      gateway: '192.0.2.1',
      gateway_ok: false,
      gateway_rtt_ms: null,
      gateway_error: '未独立测试网关；不把ICMP响应当外网可达',
      target: 'https://dns.alidns.com/resolve',
      items: [{ ip: '192.0.2.10', attached: true, ok: true, rtt_ms: 14, error: '' }],
      message: '全部 1 个源 IP 可用',
    })

    await act(async () => {
      root.render(
        createElement(
          MotionConfig,
          { skipAnimations: true },
          createElement(
            StoreContext.Provider,
            { value: store },
            createElement(AggregationDialogContent, { initialTab: 'config', onClose: vi.fn() }),
          ),
        ),
      )
    })

    const optionTexts = Array.from(container.querySelectorAll('option')).map((el) => el.textContent ?? '')
    expect(optionTexts.some((text) => text.includes('LightWeight Filter'))).toBe(false)
    expect(optionTexts.some((text) => text.includes('以太网 2（已连接 · 1 个 IP）'))).toBe(true)
    expect(container.textContent).toContain('需在系统网络设置中预设多源 IP')
    expect(container.textContent).not.toContain('Xke.BandwidthHost CLI')

    const checkBtn = Array.from(container.querySelectorAll('button')).find((el) => el.textContent === '拨测自检') as HTMLButtonElement
    await act(async () => checkBtn.click())
    expect(container.textContent).toContain('全部 1 个源 IP 可用')
    expect(container.textContent).toContain('192.0.2.10')
    expect(container.textContent).not.toContain('未独立测试网关')
  })

  it('supports one-click startup by selecting active physical NIC, filling subnet pool, applying missing IPs, and starting', async () => {
    const interfaces = [
      { name: 'WLAN 2', description: 'Wi-Fi', index: 7, up: false, is_virtual: false, ipv4: ['169.254.1.2'], subnet_mask: '255.255.0.0', gateway: '' },
      { name: '以太网 2', description: 'Realtek', index: 24, up: true, is_virtual: false, ipv4: ['192.168.15.178'], subnet_mask: '255.255.255.0', gateway: '192.168.15.1' },
    ]
    const active = pickActivePhysicalInterface(interfaces, 'WLAN 2', '192.168.15.178')
    expect(active?.name).toBe('以太网 2')
    const pool = suggestPoolForInterface(active!, 4, '192.168.15.178')
    expect(pool).toEqual({ prefix: '192.168.15.', start: 178, count: 4 })
    expect(isPoolCompatibleWithInterface(['192.168.115.8'], active!)).toBe(false)
    expect(isPoolCompatibleWithInterface(['192.168.15.178', '192.168.15.179'], active!)).toBe(true)

    let currentConfig = {
      ...createDefaultAggregationConfig(),
      interface_name: 'WLAN 2',
      pool: { prefix: '192.168.115.', start: 8, count: 4 },
    }
    const bundleCalls = { saved: false, applied: false, started: false }
    const stubApi = {
      async getAggregationConfig() {
        return {
          config: currentConfig,
          interfaces: bundleCalls.applied
            ? [
                interfaces[0],
                { ...interfaces[1], ipv4: ['192.168.15.178', '192.168.15.179', '192.168.15.180', '192.168.15.181'] },
              ]
            : interfaces,
          managed_ips: bundleCalls.applied ? ['192.168.15.179', '192.168.15.180', '192.168.15.181'] : [],
          protected_ips: ['192.168.15.178'],
          elevated: false,
          address_management_supported: true,
        }
      },
      async saveAggregationConfig(next: typeof currentConfig) {
        bundleCalls.saved = true
        currentConfig = next
        return await stubApi.getAggregationConfig()
      },
      async applyAggregationIps(interfaceName: string, ips: string[]) {
        expect(interfaceName).toBe('以太网 2')
        expect(ips).toEqual(['192.168.15.178', '192.168.15.179', '192.168.15.180', '192.168.15.181'])
        bundleCalls.applied = true
        return { ok: true, elevating: false, interface_name: interfaceName, added: ips.slice(1), existed: [ips[0]], removed: [], missing: [], message: '源 IP 已添加到网卡' }
      },
      async startAggregation() {
        bundleCalls.started = true
        return {
          supported: true, state: 'running' as const, running: true, interface_name: '以太网 2', fallback_ip: '192.168.15.178',
          socks5_listen: '127.0.0.1:17890', http_listen: '127.0.0.1:17891', strategy: 'round-robin' as const,
          system_proxy_enabled: true, elevated: true, uptime_seconds: 1, total_conns: 0, active_conns: 0,
          bytes_down: 0, bytes_up: 0, down_bytes_per_sec: 0, up_bytes_per_sec: 0,
          healthy_ips: 4, configured_ips: 4, missing_ips: [], per_ip: [], message: '',
        }
      },
    }

    const result = await oneClickStartAggregation({ api: stubApi, preferredIp: '192.168.15.178' })
    expect(bundleCalls).toEqual({ saved: true, applied: true, started: true })
    expect(result.state.running).toBe(true)
    expect(result.state.interface_name).toBe('以太网 2')
  })

  it('keeps advanced settings collapsed behind a button in config view and reveals inline start errors inside the dialog', async () => {
    const state = {
      supported: true, state: 'stopped' as const, running: false, interface_name: 'WLAN', fallback_ip: '192.0.2.10',
      socks5_listen: '127.0.0.1:17890', http_listen: '127.0.0.1:17891', strategy: 'round-robin' as const,
      system_proxy_enabled: true, elevated: false, uptime_seconds: 0, total_conns: 0, active_conns: 0,
      bytes_down: 0, bytes_up: 0, down_bytes_per_sec: 0, up_bytes_per_sec: 0,
      healthy_ips: 0, configured_ips: 1, missing_ips: [], per_ip: [], message: '',
    }
    const store = makeStore({ aggregation: state })
    vi.spyOn(api, 'getAggregationState').mockResolvedValue(state)
    vi.spyOn(api, 'getAggregationConfig').mockResolvedValue({
      config: {
        ...createDefaultAggregationConfig(),
        interface_name: 'WLAN',
        fallback_ip: '192.0.2.10',
        local_ips: ['192.0.2.10'],
      },
      interfaces: [
        { name: 'WLAN', description: 'Wi-Fi', index: 12, up: true, is_virtual: false, ipv4: ['192.0.2.10'], subnet_mask: '255.255.255.0', gateway: '192.0.2.1' },
      ],
      managed_ips: [],
      protected_ips: ['192.0.2.10'],
      elevated: false,
      address_management_supported: true,
    })
    vi.spyOn(api, 'startAggregation').mockRejectedValue(new Error('源 IP 均无法连通，未能开启'))

    await act(async () => {
      root.render(
        createElement(
          MotionConfig,
          { skipAnimations: true },
          createElement(
            StoreContext.Provider,
            { value: store },
            createElement(AggregationDialogContent, { initialTab: 'config', onClose: vi.fn() }),
          ),
        ),
      )
    })

    expect(container.textContent).not.toContain('Bypass 直连规则')
    expect(container.textContent).toContain('已在网卡 1 · 待添加 0')
    const advBtn = Array.from(container.querySelectorAll('button')).find((el) => el.textContent === '高级设置') as HTMLButtonElement
    expect(advBtn).toBeTruthy()
    await act(async () => advBtn.click())
    expect(container.textContent).toContain('Bypass 直连规则')

    const startBtn = Array.from(container.querySelectorAll('button')).find((el) => el.textContent === '开启聚合') as HTMLButtonElement
    await act(async () => startBtn.click())
    expect(container.querySelector('[role="alert"]')?.textContent).toContain('源 IP 均无法连通')
  })

  it('ignores non-routable 169.254 APIPA addresses when suggesting or validating pools', () => {
    const apipaOnly = { id: 'a1', name: 'WLAN', description: 'Wi-Fi', index: 1, up: true, is_virtual: false, ipv4: ['169.254.5.86'], subnet_mask: '255.255.0.0', gateway: '' }
    const mixed = { ...apipaOnly, id: 'a2', ipv4: ['169.254.5.86', '10.150.9.84'], subnet_mask: '255.255.240.0' }
    expect(suggestPoolForInterface(apipaOnly, 4)).toBeNull()
    expect(suggestPoolForInterface(mixed, 4)).toEqual({ prefix: '10.150.9.', start: 84, count: 4 })
    expect(isPoolCompatibleWithInterface(['169.254.5.86'], mixed)).toBe(false)
    expect(pickActivePhysicalInterface([apipaOnly, mixed])).toEqual(mixed)
  })
})
