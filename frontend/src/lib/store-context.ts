import { createContext, useContext } from 'react'
import type { NetworkConfigDto } from '../api/dto'
import type { Api, Captcha, Course, NetStatus, Schedule, Settings, Workspace } from '../api/types'
import type { CourseBlock } from './course-blocks'

export type View = 'week' | 'today' | 'net' | 'settings' | 'academics'
export type Sheet = { type: 'course'; course: Course | CourseBlock } | { type: 'devices' } | { type: 'network' } | null
export interface Store {
  preview: boolean; phase: 'loading' | 'anonymous' | 'ready'
  user: Workspace | null; authOpen: boolean; authBusy: boolean; authError: string; captcha: Captcha | null
  schedule: Schedule | null; semesterSchedule: Schedule | null; currentSchedule: Schedule | null; browsing: boolean; settings: Settings | null; net: NetStatus | null
  netBusy: boolean; netError: string; syncing: boolean; refreshing: boolean; scheduleError: string; selectedWeek: number
  localWeeks?: Schedule[]
  weekLoaded: boolean; jobs: Awaited<ReturnType<Api['getJobs']>> | null
  jobsError: string
  networkConfig: NetworkConfigDto | null
  view: View; sheet: Sheet; toast: { id: number; text: string; action?: { label: string; run(): void } } | null
  setView(v: View): void; openSheet(s: Sheet): void; notify(text: string, action?: { label: string; run(): void }, duration?: number): void
  login(user: string, password: string): Promise<void>; connect(renew?: boolean): Promise<void>
  submitCaptcha(code: string): Promise<void>; openAuth(): void; cancelAuth(): void; logout(): Promise<void>
  sync(): Promise<void>; selectWeek(week: number): Promise<void>; selectTerm(term: string): Promise<void>
  refreshNet(): Promise<void>; toggleNet(): Promise<void>; connectNet?(force?: boolean): Promise<void>; kick(id: string): Promise<void>
  updateSettings(p: Partial<Settings>, presentation?: 'toast' | 'inline'): Promise<void>
  updateNickname(nickname: string): Promise<void>
  loadNetworkConfig(): Promise<void>
  saveNetworkConfig(p: Record<string, string | number | boolean | string[]>): Promise<boolean>
  importNetworkExtension?(fileName: string, contentBase64: string): Promise<boolean>
  refreshJobs(): Promise<void>
}
export const StoreContext = createContext<Store | null>(null)
export function useStore() {
  const store = useContext(StoreContext)
  if (!store) throw new Error('useStore outside provider')
  return store
}
