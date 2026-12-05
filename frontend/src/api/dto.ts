/** HTTP contracts owned by Xke.Contracts. View models live in types.ts. */
export interface StudentDto {
  student_id: string; name: string; nickname: string; use_nickname: boolean
  academy_name: string; major_name: string; class_name: string; training_level: string
  campus_name: string; program_duration_years: number | null; enrollment_date: string
}
export interface AccountSettingsDto {
  auth?: { prelogin_mode: string; auto_captcha_enabled: boolean }
  appearance: { theme: string }
  ui: { show_weekend: boolean; inactive_course_mode: 'dim' | 'hide' }
  schedule: {
    lesson_reminder_enabled: boolean; lesson_reminder_minutes: number
    auto_refresh_enabled: boolean; auto_refresh_mode: 'daily' | 'interval'
    auto_refresh_daily_time: string; auto_refresh_interval_hours: number
  }
  network: NetworkSettingsDto
}
export interface NetworkSettingsDto {
  provider: 'campus' | 'telecom' | 'unicom' | 'mobile'
  heartbeat_enabled: boolean; heartbeat_interval_minutes: number
  portal_url: string; connectivity_check_urls: string[]
}
export interface DesktopSettingsDto {
  launch_at_startup: boolean; silent_startup: boolean; close_to_tray: boolean; auto_update_enabled: boolean
}
export interface DesktopPayloadDto { settings: DesktopSettingsDto; startup_registered: boolean | null }
export interface AuthDto {
  session_id: string; student: StudentDto; settings: AccountSettingsDto
  connected: boolean; cached_schedule: WeekDto | null
}
export interface CaptchaDto {
  message?: string; status: 'captcha_required'; challenge_id: string; captcha_image: string; expires_in_seconds: number
}
export interface RowDto {
  weekday: string; course_name: string; teacher: string; room: string; section: string
  section_numbers: number[]; week_numbers: number[]; time_segments: string[]
  weeks: string; time_range: string; block_time: string; credit: string
  hours_text: string; hours_variants?: string[]
  [key: string]: unknown
}
export interface BlockTimeDto { section: string; block_time: string }
export interface WeekDto {
  rows: RowDto[]; term: { academic_term: string; label: string }
  week_label: string; current_week_number: number | null; viewed_week_number: number | null
  current_week_label: string; available_weeks: { value: string; label: string; selected: boolean }[]
  week_dates: Record<string, string>; block_times: BlockTimeDto[]; updated_at: string; cached: boolean
  notes?: string[]; supplementary_courses?: Record<string, string>[]
  data_warnings?: { message: string }[]
}
export interface SemesterDto {
  rows: RowDto[]; term: { academic_term: string; label: string }; block_times: BlockTimeDto[]
  available_terms: { value: string; label: string; selected: boolean }[]
  notes: string[]; supplementary_courses: Record<string, string>[]; updated_at: string; cached?: boolean
}
export interface NetworkStatusDto {
  checked_at: string; campus_connected: boolean; internet_connected: boolean
  provider?: string; provider_label?: string
  interface: { ipv4?: string }; portal: { online_user?: string; login_time?: string }
  settings: NetworkSettingsDto; message: string; operation_error?: string
  extension_available?: boolean; extension_enabled?: boolean; has_extension_profiles?: boolean
  connected_account?: string; mac_display?: string; disconnect_supported?: boolean
}
export interface NetworkConfigDto {
  settings: NetworkSettingsDto; campus_account: string
  credentials: Record<string, { account: string; password: string }>
  extension_available?: boolean; extension_enabled?: boolean
  extension_status?: string; extension_notice?: string
  extension_profiles?: string; gateway?: string; mac_override?: string; last_ok_profile?: string
}
export interface ConfigDto { prelogin_mode: string; development: { host_mode: string } }
export interface JobStateDto {
  enabled: boolean; next_run_at: string | null; last_run_at: string | null
  last_error: string; last_message?: string; requires_login?: boolean
}

/** Local application updates only. Release selection and installation belong to the native host. */
export interface AppUpdateDto {
  current_version: string; repository_url: string; release_url: string; latest_version: string | null
  status: 'unsupported' | 'idle' | 'checking' | 'available' | 'downloading' | 'ready' | 'installing' | 'up_to_date' | 'error'
  progress: number; error: string; checked_at: string | null
}

export interface CaptchaRecognitionDto {
  supported: boolean; trusted: boolean; enabled: boolean
  state: 'idle' | 'disabled' | 'unavailable' | 'recognizing' | 'manual_required'
  attempt: number; message: string
}

export type AggregationStrategy = 'round-robin' | 'least-conn' | 'weighted' | 'random'
export type AggregationDnsMode = 'doh' | 'udp' | 'system'
export type AggregationBindMode = 'auto' | 'off' | (string & {})
export type AggregationStatusKind = 'unsupported' | 'unconfigured' | 'ips_missing' | 'stopped' | 'starting' | 'running' | 'stopping' | 'error'

export interface AggregationPoolDto {
  prefix: string
  start: number
  count: number
}

export interface AggregationConfigDto {
  interface_name: string
  bind_interface: AggregationBindMode
  local_ips: string[]
  pool: AggregationPoolDto
  strategy: AggregationStrategy
  weights: Record<string, number>
  max_conns_per_ip: number
  socks5_listen: string
  http_listen: string
  system_proxy_enabled: boolean
  restore_proxy_on_exit: boolean
  dns_mode: AggregationDnsMode
  dns_servers: string[]
  doh_url: string
  health_check_enabled: boolean
  health_check_interval_seconds: number
  health_check_timeout_seconds: number
  health_check_url: string
  fallback_ip: string
  bypass: string[]
}

export interface AggregationInterfaceDto {
  name: string
  description: string
  index: number
  up: boolean
  is_virtual: boolean
  ipv4: string[]
  subnet_mask: string
  gateway: string
}

export interface AggregationConfigBundleDto {
  config: AggregationConfigDto
  interfaces: AggregationInterfaceDto[]
  managed_ips: string[]
  protected_ips: string[]
  elevated: boolean
  address_management_supported?: boolean
}

export interface AggregationPerIpDto {
  ip: string
  conns: number
  active: number
  bytes_down: number
  bytes_up: number
  down_bytes_per_sec: number
  up_bytes_per_sec: number
  healthy: boolean
  share: number
  attached: boolean
  last_error?: string
}

export interface AggregationStateDto {
  supported: boolean
  state: AggregationStatusKind
  running: boolean
  interface_name: string
  fallback_ip: string
  socks5_listen: string
  http_listen: string
  strategy: AggregationStrategy
  system_proxy_enabled: boolean
  elevated: boolean
  uptime_seconds: number
  total_conns: number
  active_conns: number
  bytes_down: number
  bytes_up: number
  down_bytes_per_sec: number
  up_bytes_per_sec: number
  healthy_ips: number
  configured_ips: number
  missing_ips: string[]
  per_ip: AggregationPerIpDto[]
  message: string
}

export interface AggregationIpActionDto {
  ok: boolean
  elevating: boolean
  interface_name: string
  added: string[]
  existed: string[]
  removed: string[]
  missing: string[]
  message: string
}

export interface AggregationProbeItemDto {
  ip: string
  attached: boolean
  ok: boolean
  rtt_ms: number | null
  error: string
}

export interface AggregationCheckResultDto {
  ok: boolean
  interface_name: string
  gateway: string
  gateway_ok: boolean
  gateway_rtt_ms: number | null
  gateway_error: string
  target: string
  items: AggregationProbeItemDto[]
  message: string
}
