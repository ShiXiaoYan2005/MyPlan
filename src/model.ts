export type Priority = '高' | '普通' | '低'
export type PlanStatus = '未完成' | '部分完成' | '已完成'

export interface ProjectTask {
  id: string
  title: string
  priority: Priority
  status: '未开始' | '进行中' | '已完成'
  progress: number | null
  description: string
  createdAt: string
  updatedAt: string
  completedAt: string | null
}

export interface PlanTask {
  id: string
  title: string
  parentTaskId: string | null
  plan: string
  actual: string
  status: PlanStatus
  createdAt: string
  updatedAt: string
  completedAt: string | null
  completedOn?: string | null
}

export interface DayEntry {
  date: string
  tasks: PlanTask[]
  actual?: string
  reflection: string
  createdAt: string
  updatedAt: string
}

export interface Memo {
  id: string
  title: string
  date: string
  time: string
  description: string
  priority: Priority
  createdAt: string
  updatedAt: string
}

export interface PlannerData {
  tasks: ProjectTask[]
  memos: Memo[]
  months: Record<string, Record<string, DayEntry>>
}

export function emptyData(): PlannerData {
  return { tasks: [], memos: [], months: {} }
}

export function dateKey(date = new Date()): string {
  const year = date.getFullYear()
  const month = String(date.getMonth() + 1).padStart(2, '0')
  const day = String(date.getDate()).padStart(2, '0')
  return year + '-' + month + '-' + day
}

export function fromDateKey(value: string): Date {
  const [year, month, day] = value.split('-').map(Number)
  return new Date(year, month - 1, day, 12)
}

export function shiftDay(value: string, amount: number): string {
  const date = fromDateKey(value)
  date.setDate(date.getDate() + amount)
  return dateKey(date)
}

export function mondayOf(value: string): string {
  return shiftDay(value, -((fromDateKey(value).getDay() + 6) % 7))
}

export function completionDate(task: PlanTask): string | null {
  if (task.status !== '已完成') return null
  if (task.completedOn) return task.completedOn
  if (!task.completedAt) return null
  const timestamp = new Date(task.completedAt)
  return Number.isNaN(timestamp.getTime()) ? null : dateKey(timestamp)
}

export function statusOn(task: PlanTask, day: string): PlanStatus {
  if (task.status !== '已完成') return task.status
  const completed = completionDate(task)
  return !completed || completed <= day ? '已完成' : '未完成'
}

export function splitCarryover(data: PlannerData, day: string) {
  const previous = Object.values(data.months)
    .flatMap(month => Object.values(month))
    .filter(entry => entry.date < day)
    .flatMap(entry => entry.tasks.map(task => ({ day: entry.date, task })))
    .sort((a, b) => b.day.localeCompare(a.day))

  return {
    open: previous.filter(({ task }) => statusOn(task, day) !== '已完成'),
    finished: previous.filter(({ task }) => completionDate(task) === day),
  }
}
