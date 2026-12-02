import fixture from './demo-data.json'
import type { NetStatus, Schedule, Settings } from './types'
import type { NetworkConfigDto } from './dto'

interface DemoData {
  schedule: Schedule
  net: NetStatus
  networkConfig: NetworkConfigDto
  settings: Settings
  connectionIp: string
}

/** One synthetic fixture; JSON string literals widen enum fields on import. */
export const demoData = fixture as unknown as DemoData
