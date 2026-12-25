export type AcademicTab = 'holiday' | 'adjustments' | 'exams' | 'grades' | 'credits' | 'log'
export type AcademicTermTab = 'adjustments' | 'exams' | 'grades'
export interface AcademicNavigation {
  tab: AcademicTab
  terms: Partial<Record<AcademicTermTab, string>>
}
export const initialAcademicNavigation: AcademicNavigation = { tab: 'holiday', terms: {} }
export function academicGroup(tab: AcademicTab) {
  return tab === 'credits' ? 'grades' : tab
}
export function termScoped(tab: AcademicTab): tab is AcademicTermTab {
  return tab === 'adjustments' || tab === 'exams' || tab === 'grades'
}
