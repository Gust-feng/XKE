import type {
  AggregationCheckResultDto,
  AggregationConfigBundleDto,
  AggregationConfigDto,
  AggregationInterfaceDto,
  AggregationPoolDto,
  AggregationStateDto,
  AggregationStrategy,
} from '../api/dto'
import type { Api } from '../api/types'

export const DEFAULT_AGGREGATION_BYPASS = [
  '0.0.0.0/8',
  '10.0.0.0/8',
  '100.64.0.0/10',
  '127.0.0.0/8',
  '169.254.0.0/16',
  '172.16.0.0/12',
  '192.168.0.0/16',
  '224.0.0.0/4',
  '240.0.0.0/4',
  '*.local',
  '*.lan',
  '*.internal',
  '*.home.arpa',
  'localhost',
]

export function createDefaultAggregationConfig(): AggregationConfigDto {
  return {
    interface_name: '',
    bind_interface: 'auto',
    local_ips: [],
    pool: { prefix: '', start: 0, count: 0 },
    strategy: 'round-robin',
    weights: {},
    max_conns_per_ip: 0,
    socks5_listen: '127.0.0.1:17890',
    http_listen: '127.0.0.1:17891',
    system_proxy_enabled: true,
    restore_proxy_on_exit: true,
    dns_mode: 'doh',
    dns_servers: ['223.5.5.5', '119.29.29.29'],
    doh_url: 'https://dns.alidns.com/resolve',
    health_check_enabled: true,
    health_check_interval_seconds: 30,
    health_check_timeout_seconds: 3,
    health_check_url: 'https://connect.rom.miui.com/generate_204',
    fallback_ip: '',
    bypass: [...DEFAULT_AGGREGATION_BYPASS],
  }
}

export const AGGREGATION_STRATEGIES: { value: AggregationStrategy; label: string }[] = [
  { value: 'round-robin', label: '轮询' },
  { value: 'least-conn', label: '最少连接' },
  { value: 'weighted', label: '加权' },
  { value: 'random', label: '随机' },
]

export function strategyLabel(strategy: AggregationStrategy): string {
  return AGGREGATION_STRATEGIES.find((item) => item.value === strategy)?.label ?? '轮询'
}

export function isValidIpv4(value: string): boolean {
  const parts = value.trim().split('.')
  if (parts.length !== 4) return false
  return parts.every((part) => /^(?:0|[1-9]\d{0,2})$/.test(part) && Number(part) <= 255)
}

export function isValidHostPort(value: string): boolean {
  const trimmed = value.trim()
  const idx = trimmed.lastIndexOf(':')
  if (idx <= 0 || idx === trimmed.length - 1) return false
  const host = trimmed.slice(0, idx)
  const port = Number(trimmed.slice(idx + 1))
  if (!Number.isInteger(port) || port < 1 || port > 65535) return false
  return host === 'localhost' || isValidIpv4(host)
}

export function resolveConfiguredIps(config: Pick<AggregationConfigDto, 'local_ips' | 'pool'>): {
  ips: string[]
  error: string
} {
  const explicit = config.local_ips.map((item) => item.trim()).filter(Boolean)
  if (explicit.length > 0) {
    const seen = new Set<string>()
    const valid: string[] = []
    for (const ip of explicit) {
      if (!isValidIpv4(ip)) return { ips: [], error: `源 IP「${ip}」不是合法 IPv4` }
      if (!seen.has(ip)) {
        seen.add(ip)
        valid.push(ip)
      }
    }
    return { ips: valid, error: '' }
  }

  const prefix = config.pool.prefix.trim()
  const start = Math.trunc(config.pool.start)
  const count = Math.trunc(config.pool.count)
  if (!prefix && count <= 0) return { ips: [], error: '' }
  if (!prefix) return { ips: [], error: '请填写地址段前缀' }
  if (!Number.isInteger(count) || count < 1 || count > 64) {
    return { ips: [], error: '地址数量须为 1–64 的整数' }
  }
  if (!Number.isInteger(start) || start < 1 || start + count - 1 > 254) {
    return { ips: [], error: '起始主机位须保证末位不超过 254' }
  }
  const generated: string[] = []
  for (let i = 0; i < count; i++) {
    const candidate = `${prefix}${start + i}`
    if (!isValidIpv4(candidate)) {
      return { ips: [], error: `生成的地址「${candidate}」不是合法 IPv4` }
    }
    generated.push(candidate)
  }
  return { ips: generated, error: '' }
}

export function validateAggregationConfig(config: AggregationConfigDto): string {
  const { error } = resolveConfiguredIps(config)
  if (error) return error
  if (!isValidHostPort(config.socks5_listen)) return 'SOCKS5 监听地址格式无效'
  if (!isValidHostPort(config.http_listen)) return 'HTTP 监听地址格式无效'
  if (config.socks5_listen.trim() === config.http_listen.trim()) return 'SOCKS5 与 HTTP 监听端口不能相同'
  if (config.fallback_ip.trim() && !isValidIpv4(config.fallback_ip)) return '兜底地址不是合法 IPv4'
  if (!Number.isInteger(config.max_conns_per_ip) || config.max_conns_per_ip < 0) return '单 IP 并发上限须为非负整数'
  if (config.dns_mode === 'doh') {
    try {
      const url = new URL(config.doh_url.trim())
      if (url.protocol !== 'https:' && url.protocol !== 'http:') return 'DoH 地址须为 HTTP(S) URL'
    } catch {
      return 'DoH 地址格式无效'
    }
  }
  if (config.health_check_enabled) {
    try {
      const url = new URL(config.health_check_url.trim())
      if (url.protocol !== 'https:' && url.protocol !== 'http:') return '健康探测地址须为 HTTP(S) URL'
    } catch {
      return '健康探测地址格式无效'
    }
  }
  return ''
}

export function parseMultilineEntries(text: string): string[] {
  return text.split(/\r?\n/).map((line) => line.trim()).filter(Boolean)
}

function ipv4ToUint32(ip: string): number | null {
  if (!isValidIpv4(ip)) return null
  const [a, b, c, d] = ip.trim().split('.').map(Number)
  return (((a << 24) | (b << 16) | (c << 8) | d) >>> 0)
}

export function isRoutableIpv4(ip: string): boolean {
  if (!isValidIpv4(ip)) return false
  const [a, b] = ip.trim().split('.').map(Number)
  if (a === 0 || a === 127 || (a === 169 && b === 254) || a >= 224) return false
  return true
}

function maskToUint32(mask?: string): number {
  const value = mask ? ipv4ToUint32(mask) : null
  return value && value !== 0 ? value : 0xffffff00
}

export function isPoolCompatibleWithInterface(ips: string[], nic: AggregationInterfaceDto): boolean {
  if (ips.length === 0 || nic.ipv4.length === 0) return false
  if (!ips.every(isRoutableIpv4)) return false
  const mask = maskToUint32(nic.subnet_mask)
  const nicNums = nic.ipv4.filter(isRoutableIpv4).map(ipv4ToUint32).filter((n): n is number => n !== null)
  if (nicNums.length === 0) return false
  return ips.every((ip) => {
    const num = ipv4ToUint32(ip)
    return num !== null && nicNums.some((base) => ((base & mask) >>> 0) === ((num & mask) >>> 0))
  })
}

export function pickActivePhysicalInterface(
  interfaces: AggregationInterfaceDto[],
  preferredName?: string,
  preferredIp?: string | null,
): AggregationInterfaceDto | null {
  const usable = interfaces.filter((nic) => nic.up && nic.index > 0 && nic.ipv4.some(isRoutableIpv4))
  const physical = usable.filter((nic) => !nic.is_virtual)
  const pool = physical.length > 0 ? physical : usable
  if (pool.length === 0) return null

  const cleanIp = preferredIp?.trim()
  if (cleanIp) {
    const byIp = pool.find((nic) => nic.ipv4.includes(cleanIp))
    if (byIp) return byIp
  }

  const cleanName = preferredName?.trim()
  if (cleanName) {
    const byName = pool.find((nic) => nic.name === cleanName)
    if (byName) return byName
  }

  return pool[0]
}

export function suggestPoolForInterface(
  nic: AggregationInterfaceDto,
  count = 4,
  preferredIp?: string | null,
): AggregationPoolDto | null {
  const routable = nic.ipv4.filter(isRoutableIpv4)
  if (routable.length === 0) return null
  const cleanPref = preferredIp?.trim()
  const anchor = (cleanPref && routable.includes(cleanPref) ? cleanPref : routable[0])?.trim()
  if (!anchor || !isValidIpv4(anchor)) return null
  const parts = anchor.split('.').map(Number)
  const safeCount = Math.min(Math.max(1, Math.trunc(count)), 64)
  const start = Math.min(254 - safeCount + 1, Math.max(2, parts[3]))
  return {
    prefix: `${parts[0]}.${parts[1]}.${parts[2]}.`,
    start,
    count: safeCount,
  }
}

export async function oneClickStartAggregation({
  api,
  preferredIp,
}: {
  api: Pick<Api, 'getAggregationConfig' | 'saveAggregationConfig' | 'applyAggregationIps' | 'startAggregation'>
  preferredIp?: string | null
}): Promise<{ state: AggregationStateDto; bundle: AggregationConfigBundleDto | null }> {
  if (!api.startAggregation) throw new Error('带宽聚合组件未就绪')
  let bundle = api.getAggregationConfig ? await api.getAggregationConfig() : null
  if (bundle) {
    let config = bundle.config
    const explicitNic = config.interface_name.trim()
      ? bundle.interfaces.find((item) => item.name === config.interface_name.trim() && item.up && item.index > 0 && !item.is_virtual && item.ipv4.length > 0) ?? null
      : null
    const existingIps = resolveConfiguredIps(config).ips
    const nic = explicitNic && isPoolCompatibleWithInterface(existingIps, explicitNic)
      ? explicitNic
      : pickActivePhysicalInterface(bundle.interfaces, config.interface_name, preferredIp)
    if (!nic) throw new Error('请先连接网络或检查可用网卡')

    let nextConfig = config
    let dirty = false
    if (nextConfig.interface_name !== nic.name) {
      nextConfig = { ...nextConfig, interface_name: nic.name }
      dirty = true
    }

    if (existingIps.length === 0 || !isPoolCompatibleWithInterface(existingIps, nic)) {
      const pool = suggestPoolForInterface(nic, 4, preferredIp)
      if (!pool) throw new Error('当前网卡暂无可用 IPv4 网段')
      const fallback = (preferredIp && nic.ipv4.includes(preferredIp) ? preferredIp : nic.ipv4[0]) ?? ''
      nextConfig = {
        ...nextConfig,
        interface_name: nic.name,
        local_ips: [],
        pool,
        fallback_ip: fallback,
      }
      dirty = true
    } else if (!nextConfig.fallback_ip || !nic.ipv4.includes(nextConfig.fallback_ip)) {
      nextConfig = {
        ...nextConfig,
        fallback_ip: (preferredIp && nic.ipv4.includes(preferredIp) ? preferredIp : nic.ipv4[0]) ?? '',
      }
      dirty = true
    }

    if (dirty && api.saveAggregationConfig) {
      bundle = await api.saveAggregationConfig(nextConfig)
      config = bundle.config
    }

    const ips = resolveConfiguredIps(config).ips
    const liveNic = bundle.interfaces.find((item) => item.name === nic.name) ?? nic
    const missing = ips.filter((ip) => !liveNic.ipv4.includes(ip))
    if (missing.length > 0 && bundle.address_management_supported !== false && api.applyAggregationIps) {
      await api.applyAggregationIps(liveNic.name, ips)
    }
  }

  const state = await api.startAggregation()
  return { state, bundle }
}

export function formatMbpsValue(bytesPerSec: number): string {
  const mbps = (Math.max(0, bytesPerSec) * 8) / 1_000_000
  return mbps >= 100 ? mbps.toFixed(1) : mbps.toFixed(2)
}

export function formatBytesCompact(bytes: number): string {
  const value = Math.max(0, bytes)
  const units = ['B', 'KB', 'MB', 'GB', 'TB']
  let unit = 0
  let current = value
  while (current >= 1024 && unit < units.length - 1) {
    current /= 1024
    unit++
  }
  return `${unit === 0 ? Math.round(current) : current.toFixed(current >= 100 ? 0 : 1)} ${units[unit]}`
}

export function formatUptime(seconds: number): string {
  const total = Math.max(0, Math.floor(seconds))
  const h = Math.floor(total / 3600)
  const m = Math.floor((total % 3600) / 60)
  const s = total % 60
  return `${String(h).padStart(2, '0')}:${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}`
}

export function unsupportedAggregationState(message = '协议服务暂未接入'): AggregationStateDto {
  return {
    supported: false,
    state: 'unsupported',
    running: false,
    interface_name: '',
    fallback_ip: '',
    socks5_listen: '127.0.0.1:17890',
    http_listen: '127.0.0.1:17891',
    strategy: 'round-robin',
    system_proxy_enabled: false,
    elevated: false,
    uptime_seconds: 0,
    total_conns: 0,
    active_conns: 0,
    bytes_down: 0,
    bytes_up: 0,
    down_bytes_per_sec: 0,
    up_bytes_per_sec: 0,
    healthy_ips: 0,
    configured_ips: 0,
    missing_ips: [],
    per_ip: [],
    message,
  }
}

export function aggregationStatusLabel(state: AggregationStateDto | null): string {
  if (!state) return '读取中'
  if (!state.supported || state.state === 'unsupported') return '服务未接入'
  if (state.state === 'starting') return '启动中'
  if (state.state === 'stopping') return '停止中'
  if (state.running) return state.healthy_ips < state.configured_ips ? '降级运行' : '聚合运行中'
  if (state.state === 'unconfigured' || state.configured_ips === 0) return '未配置源 IP'
  if (state.state === 'ips_missing' || state.missing_ips.length > 0) return `待挂载 ${state.missing_ips.length} 个 IP`
  if (state.state === 'error') return '异常'
  return '已就绪'
}

const AGGREGATION_MESSAGE_RULES: [RegExp, string][] = [
  [/请明确选择一张可用网卡|不会猜测校园网或修改路由/, '所选网卡未连接，请先在参数中切换'],
  [/部分源IP未配置到所选网卡|尚未挂载到网卡/, '所选网卡尚未添加这些源 IP'],
  [/尚未配置源地址|请先配置网卡已有源地址/, '请先配置源 IP'],
  [/兜底地址必须属于同一张网卡/, '兜底 IP 须属于当前网卡'],
  [/没有源地址通过\s*HTTPS\s*检查/, '源 IP 均无法连通，未能开启'],
  [/存在上次系统代理恢复记录/, '上次系统代理尚未还原'],
  [/代理监听异常/, '本地代理监听异常，请停止后重试'],
  [/网卡附加\s*IP\s*变更不通过应用内自动提权执行/, '请在系统网络设置中添加或清理源 IP'],
  [/校园网尚未连通外网/, '请先连接校园网'],
  [/当前组件仅支持轮询策略/, '当前仅支持轮询策略'],
  [/轮询模式不接受权重/, '轮询策略暂不支持权重'],
  [/bind_interface必须为auto/, '当前仅支持绑定所选物理网卡'],
  [/当前支持doh或system解析/, '当前仅支持 DoH 或系统解析'],
  [/不允许退出后遗留本组件系统代理/, '当前必须保留退出自动还原系统代理'],
  [/健康检查必须使用无凭据HTTPS地址/, '健康探测地址须使用 HTTPS'],
  [/请先停止聚合再修改配置/, '请先停止聚合再保存配置'],
  [/带宽聚合组件不可用|带宽聚合组件暂未就绪/, '带宽聚合组件未就绪'],
  [/源地址HTTPS检查失败/, '源 IP 探测失败'],
]

export function humanizeAggregationMessage(raw?: string | null, fallback = '操作未完成，请重试'): string {
  const text = (raw ?? '').trim()
  if (!text) return fallback
  for (const [pattern, replacement] of AGGREGATION_MESSAGE_RULES) {
    if (pattern.test(text)) return replacement
  }
  return text
}

export function summarizeCheckMessage(result: Pick<AggregationCheckResultDto, 'items' | 'message'>): string {
  if (result.items.length > 0 && /仅验证这些源地址|拨测完成/.test(result.message)) {
    const ok = result.items.filter((item) => item.ok).length
    return ok === result.items.length ? `全部 ${ok} 个源 IP 可用` : `${ok}/${result.items.length} 个源 IP 可用`
  }
  return humanizeAggregationMessage(result.message, '探测完成')
}

interface AggregationObserverOptions {
  api: Pick<Api, 'getAggregationState'>
  onData(state: AggregationStateDto): void
  onError(message: string): void
}

/** One serial telemetry loop while the monitor surface is open and visible. */
export function observeAggregation({ api, onData, onError }: AggregationObserverOptions) {
  let visible = false
  let stopped = false
  let resume = false
  let timer: ReturnType<typeof setTimeout> | undefined
  let controller: AbortController | null = null
  let pending: Promise<void> | null = null
  let intervalMs = 1_000

  const clearTimer = () => {
    clearTimeout(timer)
    timer = undefined
  }

  const read = (): Promise<void> => {
    if (pending) return pending
    if (stopped || !api.getAggregationState) return Promise.resolve()
    clearTimer()
    const current = new AbortController()
    controller = current
    const valid = () => !stopped && !current.signal.aborted
    pending = (async () => {
      try {
        const next = await api.getAggregationState!(current.signal)
        if (!valid()) return
        intervalMs = next.running ? 1_000 : 5_000
        onData(next)
      } catch (error) {
        if (!valid()) return
        intervalMs = 5_000
        onError(humanizeAggregationMessage(error instanceof Error ? error.message : '', '无法读取聚合状态'))
      }
    })().finally(() => {
      pending = null
      controller = null
      if (stopped || !visible) return
      if (resume) {
        resume = false
        void read()
      } else {
        timer = setTimeout(() => { void read() }, intervalMs)
      }
    })
    return pending
  }

  return {
    refresh: () => read(),
    setVisible(next: boolean) {
      if (stopped || next === visible) return
      visible = next
      clearTimer()
      if (!next) {
        resume = false
        controller?.abort()
      } else if (pending) {
        resume = true
      } else {
        void read()
      }
    },
    stop() {
      stopped = true
      visible = false
      resume = false
      clearTimer()
      controller?.abort()
    },
  }
}
