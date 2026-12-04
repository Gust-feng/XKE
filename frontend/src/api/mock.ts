import { demoData } from './demo-data'
import { now } from '../lib/time'
import type { Api, NetStatus, Schedule, Settings } from './types'
import type {
  AggregationCheckResultDto,
  AggregationConfigBundleDto,
  AggregationConfigDto,
  AggregationInterfaceDto,
  AggregationIpActionDto,
  AggregationPerIpDto,
  AggregationStateDto,
  NetworkConfigDto,
  NetworkSettingsDto,
  StudentDto,
} from './dto'
import {
  createDefaultAggregationConfig,
  resolveConfiguredIps,
  validateAggregationConfig,
} from '../lib/aggregation'

const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms))
let schedule: Schedule = structuredClone(demoData.schedule)
let net: NetStatus = structuredClone(demoData.net)
let autoUpdate = false
let networkConfig: NetworkConfigDto = structuredClone(demoData.networkConfig)
const SETTINGS_KEY = 'xke.design-v7.settings'
let student: StudentDto = { student_id: demoData.settings.portalAccount, name: '演示学生', nickname: '', use_nickname: false,
  academy_name: '', major_name: '', class_name: '', training_level: '', campus_name: '', program_duration_years: null, enrollment_date: '2024-09-01' }

const createPreviewInterfaces = (): AggregationInterfaceDto[] => [
  {
    name: 'WLAN',
    description: 'Intel(R) Wi-Fi 6 AX201 160MHz',
    index: 12,
    up: true,
    is_virtual: false,
    ipv4: [demoData.connectionIp],
    subnet_mask: '255.255.255.0',
    gateway: '192.0.2.1',
  },
  {
    name: '以太网 2',
    description: 'Realtek PCIe GbE Family Controller',
    index: 8,
    up: false,
    is_virtual: false,
    ipv4: ['198.51.100.10'],
    subnet_mask: '255.255.255.0',
    gateway: '198.51.100.1',
  },
]

let aggConfig: AggregationConfigDto = createDefaultAggregationConfig()
const aggInterfaces: AggregationInterfaceDto[] = createPreviewInterfaces()
const aggManagedByIface: Record<string, string[]> = { WLAN: [], '以太网 2': [] }
const aggProtectedByIface: Record<string, string[]> = { WLAN: [demoData.connectionIp], '以太网 2': ['198.51.100.10'] }
let aggRunning = false
let aggStartedAt = 0
let aggSysProxyOn = false
let aggTick = 0
let aggTotals = new Map<string, { conns: number; down: number; up: number }>()

function resolveAggInterface(name?: string): AggregationInterfaceDto {
  const cleaned = (name ?? aggConfig.interface_name).trim()
  if (cleaned) {
    const exact = aggInterfaces.find((item) => item.name === cleaned)
    if (exact) return exact
  }
  return aggInterfaces.find((item) => item.up && !item.is_virtual && item.ipv4.length > 0) ?? aggInterfaces[0]
}

function buildAggState(): AggregationStateDto {
  const nic = resolveAggInterface()
  const { ips } = resolveConfiguredIps(aggConfig)
  const attachedSet = new Set(nic.ipv4)
  const missing = ips.filter((ip) => !attachedSet.has(ip))
  const fallback = aggConfig.fallback_ip.trim() || nic.ipv4[0] || ''

  if (!net.online && aggRunning) {
    aggRunning = false
    if (aggConfig.restore_proxy_on_exit) aggSysProxyOn = false
  }
  if (aggRunning) aggTick++

  let totalConns = 0
  let totalActive = 0
  let totalBytesDown = 0
  let totalBytesUp = 0
  let totalRateDown = 0
  let totalRateUp = 0
  let healthyCount = 0

  const perIpDraft: Omit<AggregationPerIpDto, 'share'>[] = ips.map((ip, idx) => {
    const attached = attachedSet.has(ip)
    const healthy = attached
    if (healthy) healthyCount++
    const prev = aggTotals.get(ip) ?? { conns: 0, down: 0, up: 0 }
    let rateDown = 0
    let rateUp = 0
    let active = 0
    if (aggRunning && healthy) {
      const wave = 0.94 + 0.12 * Math.sin((aggTick + idx * 1.3) * 0.85)
      rateDown = Math.round(1_600_000 * wave)
      rateUp = Math.round(rateDown * 0.14)
      active = 2 + ((aggTick + idx) % 3)
      prev.conns += idx % 2 === aggTick % 2 ? 1 : 0
      if (prev.conns === 0) prev.conns = 2 + idx
      prev.down += rateDown
      prev.up += rateUp
      aggTotals.set(ip, prev)
    }
    totalConns += prev.conns
    totalActive += active
    totalBytesDown += prev.down
    totalBytesUp += prev.up
    totalRateDown += rateDown
    totalRateUp += rateUp
    return {
      ip,
      conns: prev.conns,
      active,
      bytes_down: prev.down,
      bytes_up: prev.up,
      down_bytes_per_sec: rateDown,
      up_bytes_per_sec: rateUp,
      healthy,
      attached,
      last_error: attached ? '' : '未挂载到网卡',
    }
  })

  const per_ip: AggregationPerIpDto[] = perIpDraft.map((row) => ({
    ...row,
    share: totalBytesDown > 0 ? row.bytes_down / totalBytesDown : ips.length > 0 ? 1 / ips.length : 0,
  }))

  const state: AggregationStateDto['state'] = aggRunning
    ? 'running'
    : ips.length === 0
      ? 'unconfigured'
      : missing.length > 0
        ? 'ips_missing'
        : 'stopped'

  return {
    supported: true,
    state,
    running: aggRunning,
    interface_name: nic.name,
    fallback_ip: fallback,
    socks5_listen: aggConfig.socks5_listen,
    http_listen: aggConfig.http_listen,
    strategy: aggConfig.strategy,
    system_proxy_enabled: aggSysProxyOn,
    elevated: false,
    uptime_seconds: aggRunning ? Math.max(1, Math.floor((Date.now() - aggStartedAt) / 1000)) : 0,
    total_conns: totalConns,
    active_conns: totalActive,
    bytes_down: totalBytesDown,
    bytes_up: totalBytesUp,
    down_bytes_per_sec: totalRateDown,
    up_bytes_per_sec: totalRateUp,
    healthy_ips: healthyCount,
    configured_ips: ips.length,
    missing_ips: missing,
    per_ip,
    message: state === 'unconfigured' ? '请先配置源 IP' : state === 'ips_missing' ? `有 ${missing.length} 个源 IP 待挂载` : '',
  }
}

function buildAggBundle(): AggregationConfigBundleDto {
  const nic = resolveAggInterface()
  return {
    config: structuredClone(aggConfig),
    interfaces: structuredClone(aggInterfaces),
    managed_ips: [...(aggManagedByIface[nic.name] ?? [])],
    protected_ips: [...(aggProtectedByIface[nic.name] ?? [])],
    elevated: false,
    address_management_supported: true,
  }
}

const loadSettings = (): Settings => {
  try {
    return { ...demoData.settings, ...JSON.parse(localStorage.getItem(SETTINGS_KEY) || '{}'), layout: 'one', autoUpdate }
  } catch {
    return { ...demoData.settings, autoUpdate }
  }
}

/** In-memory demo operations only. No HTTP requests or system changes. */
export const mockApi: Api = {
  preview: true,
  cancelAuth() {},
  clearSession() {},
  async bootstrap() {
    return { student: { ...student },
      connected: true, settings: loadSettings(), schedule: { ...schedule, scope: 'semester',
        currentWeek: Math.floor((now().getTime() - new Date(`${schedule.term.startDate}T00:00:00`).getTime()) / (7 * 864e5)) + 1 } }
  },
  async login() { return { kind: 'authenticated', workspace: (await this.bootstrap())! } },
  async connect() { return { kind: 'authenticated', workspace: (await this.bootstrap())! } },
  async session() { return (await this.bootstrap())! },
  async logout() {},
  async updateNickname(nickname: string) {
    await wait(180)
    student = { ...student, nickname: nickname.trim(), use_nickname: !!nickname.trim() }
    return { ...student }
  },
  async submitCaptcha() { throw new Error('预览不运行验证码协议') },
  async getLocalSemester() { return { ...schedule, scope: 'semester', cached: true } },
  async getSemester() { return { ...schedule, scope: 'semester' } },
  async getNetworkConfig() { return structuredClone(networkConfig) },
  async saveNetworkConfig(patch) {
    const settingsPatch = Object.fromEntries(Object.entries(patch).filter(([key]) => key in networkConfig.settings)) as Partial<NetworkSettingsDto>
    const credentials = { ...networkConfig.credentials }
    for (const provider of ['campus', 'telecom', 'unicom', 'mobile']) {
      const stored = credentials[provider] || { account: '', password: '' }
      const account = typeof patch[`${provider}_account`] === 'string' ? String(patch[`${provider}_account`]).trim() : stored.account
      const changedPassword = typeof patch[`${provider}_password`] === 'string' && !!patch[`${provider}_password`]
      credentials[provider] = { account, password: changedPassword ? '********' : account === stored.account ? stored.password : '' }
    }
    networkConfig = {
      ...networkConfig,
      settings: { ...networkConfig.settings, ...settingsPatch },
      credentials,
      campus_account: credentials.campus.account,
      extension_enabled: typeof patch.extension_enabled === 'boolean' ? patch.extension_enabled : networkConfig.extension_enabled,
      extension_profiles: typeof patch.extension_profiles === 'string' ? patch.extension_profiles : networkConfig.extension_profiles,
      gateway: typeof patch.gateway === 'string' ? patch.gateway : networkConfig.gateway,
      mac_override: typeof patch.mac_override === 'string' ? patch.mac_override : networkConfig.mac_override,
    }
    await this.updateSettings({ netAutoLogin: networkConfig.settings.heartbeat_enabled, heartbeatMinutes: networkConfig.settings.heartbeat_interval_minutes })
    return structuredClone(networkConfig)
  },
  async getCaptchaRecognition() { return { supported: true, trusted: true, enabled: loadSettings().autoCaptchaEnabled !== false, state: 'idle', attempt: 0, message: '' } },
  async getJobs() { throw new Error('预览没有后台任务') },
  async getSchedule() { await wait(120); return schedule },
  async syncSchedule() {
    await wait(1100)
    schedule = { ...schedule, syncedAt: now().toISOString() }
    return schedule
  },
  async getNetStatus() { await wait(80); return net },
  async netLogin() {
    await wait(1300)
    net = { ...net, online: true, ip: demoData.connectionIp, since: now().toISOString() }
    return net
  },
  async netLogout() {
    await wait(500)
    net = { ...net, online: false, ip: null, since: null }
    aggRunning = false
    if (aggConfig.restore_proxy_on_exit) aggSysProxyOn = false
    return net
  },
  async kickDevice(id) {
    await wait(400)
    net = { ...net, devices: net.devices.filter((device) => device.id !== id) }
    return net
  },
  async getAppUpdate() {
    return { current_version: '1.0.0-preview', repository_url: 'https://github.com/Gust-feng/XKE',
      release_url: 'https://github.com/Gust-feng/XKE/releases', latest_version: null,
      status: 'unsupported' as const, progress: 0, error: '合成预览不检查、下载或安装更新', checked_at: null }
  },
  async checkAppUpdate() { return this.getAppUpdate() },
  async downloadAppUpdate() { return this.getAppUpdate() },
  async applyAppUpdate() { return this.getAppUpdate() },
  async getSettings() { return loadSettings() },
  async updateSettings(patch) {
    const settings = { ...loadSettings(), ...patch, layout: 'one' as const }
    const { autoUpdate: nextAutoUpdate, ...persisted } = settings
    autoUpdate = nextAutoUpdate
    if (Object.keys(patch).some((key) => key !== 'autoUpdate')) localStorage.setItem(SETTINGS_KEY, JSON.stringify(persisted))
    return settings
  },
  async getAggregationState() {
    await wait(60)
    return buildAggState()
  },
  async getAggregationConfig() {
    await wait(80)
    return buildAggBundle()
  },
  async saveAggregationConfig(config) {
    await wait(120)
    const error = validateAggregationConfig(config)
    if (error) throw new Error(error)
    aggConfig = structuredClone(config)
    return buildAggBundle()
  },
  async startAggregation() {
    await wait(240)
    if (!net.online) throw new Error('校园网未连接，无法开启带宽聚合')
    const { ips, error } = resolveConfiguredIps(aggConfig)
    if (error) throw new Error(error)
    if (!ips.length) throw new Error('请先配置源 IP')
    const nic = resolveAggInterface()
    const attached = new Set(nic.ipv4)
    const missing = ips.filter((ip) => !attached.has(ip))
    if (missing.length) throw new Error(`以下 IP 尚未挂载到网卡 ${nic.name}，请先点击「应用 IP」`)
    aggRunning = true
    aggStartedAt = Date.now()
    aggTick = 0
    aggTotals = new Map()
    if (aggConfig.system_proxy_enabled) aggSysProxyOn = true
    return buildAggState()
  },
  async stopAggregation() {
    await wait(160)
    aggRunning = false
    if (aggConfig.restore_proxy_on_exit) aggSysProxyOn = false
    return buildAggState()
  },
  async applyAggregationIps(interfaceName, ips): Promise<AggregationIpActionDto> {
    await wait(320)
    const nic = resolveAggInterface(interfaceName)
    const protectedSet = new Set(aggProtectedByIface[nic.name] ?? nic.ipv4)
    aggProtectedByIface[nic.name] = Array.from(protectedSet)
    const managed = new Set(aggManagedByIface[nic.name] ?? [])
    const existing = new Set(nic.ipv4)
    const added: string[] = []
    const existed: string[] = []
    for (const ip of ips) {
      if (existing.has(ip)) {
        existed.push(ip)
      } else {
        nic.ipv4.push(ip)
        existing.add(ip)
        managed.add(ip)
        added.push(ip)
      }
    }
    aggManagedByIface[nic.name] = Array.from(managed)
    return {
      ok: true,
      elevating: false,
      interface_name: nic.name,
      added,
      existed,
      removed: [],
      missing: [],
      message: `已挂载 ${added.length} 个地址（已有 ${existed.length} 个）`,
    }
  },
  async cleanAggregationIps(interfaceName): Promise<AggregationIpActionDto> {
    await wait(260)
    const nic = resolveAggInterface(interfaceName)
    const protectedSet = new Set(aggProtectedByIface[nic.name] ?? [])
    const primary = nic.ipv4[0]
    if (primary) protectedSet.add(primary)
    const managed = aggManagedByIface[nic.name] ?? []
    const removed: string[] = []
    const remaining = new Set<string>()
    for (const ip of managed) {
      if (protectedSet.has(ip)) {
        remaining.add(ip)
        continue
      }
      if (nic.ipv4.includes(ip)) {
        nic.ipv4 = nic.ipv4.filter((item) => item !== ip)
        removed.push(ip)
      }
    }
    aggManagedByIface[nic.name] = Array.from(remaining)
    const { ips } = resolveConfiguredIps(aggConfig)
    if (aggRunning && ips.some((ip) => !nic.ipv4.includes(ip))) {
      aggRunning = false
      if (aggConfig.restore_proxy_on_exit) aggSysProxyOn = false
    }
    return {
      ok: true,
      elevating: false,
      interface_name: nic.name,
      added: [],
      existed: [],
      removed,
      missing: [],
      message: removed.length ? `已清理 ${removed.length} 个受管地址（保留主地址）` : '没有可清理的受管地址',
    }
  },
  async checkAggregation(interfaceName, ipsOverride): Promise<AggregationCheckResultDto> {
    await wait(220)
    const nic = resolveAggInterface(interfaceName)
    const { ips } = ipsOverride?.length ? { ips: ipsOverride } : resolveConfiguredIps(aggConfig)
    const attachedSet = new Set(nic.ipv4)
    const items = ips.map((ip, i) => {
      const attached = attachedSet.has(ip)
      return {
        ip,
        attached,
        ok: nic.up && attached,
        rtt_ms: nic.up && attached ? 14 + (i % 7) * 2 : null,
        error: !nic.up ? '网卡未连接' : attached ? '' : '未挂载到网卡',
      }
    })
    const okCount = items.filter((item) => item.ok).length
    return {
      ok: nic.up && items.length > 0 && okCount === items.length,
      interface_name: nic.name,
      gateway: nic.gateway || '—',
      gateway_ok: nic.up && !!nic.gateway,
      gateway_rtt_ms: nic.up && nic.gateway ? 3 : null,
      gateway_error: nic.up ? '' : '网卡未连接',
      target: aggConfig.health_check_url || 'https://connect.rom.miui.com/generate_204',
      items,
      message: !items.length ? '未填写源 IP' : okCount === items.length ? `全部 ${okCount} 个源 IP 拨测通过` : `${okCount}/${items.length} 个源 IP 可用`,
    }
  },
  async setAggregationSysProxy(enabled) {
    await wait(100)
    aggSysProxyOn = enabled
    return buildAggState()
  },
}
