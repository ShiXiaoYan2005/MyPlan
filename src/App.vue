<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, shallowRef } from 'vue'
import PlanRow from './PlanRow.vue'
import GitSettings from './GitSettings.vue'
import { desktop } from './desktop'
import { git, initializeGit, trackSave } from './sync'
import { afterSave } from './after-save'
import {
  directoryPermission, loadPublic, loadPublicHistory, localAddress, monthFile, pickDataDirectory, PlannerFolder,
  rememberDirectory, rememberedDirectory, requestDirectoryPermission,
  type DataDirectory, type LogChange, type Operation, type PendingSave,
} from './persistence'
import {
  completionDate, dateKey, emptyData, fromDateKey, mondayOf, shiftDay, splitCarryover, statusOn,
  type DayEntry, type Memo, type PlanStatus, type PlanTask, type Priority, type ProjectTask,
} from './model'

type View = 'daily' | 'tasks' | 'calendar' | 'logs' | 'settings'
const tabs: { key: View; label: string }[] = [
  { key: 'daily', label: '每日计划' },
  { key: 'tasks', label: '全部任务' },
  { key: 'calendar', label: '备忘日历' },
  { key: 'logs', label: '操作日志' },
]
if (desktop) tabs.push({ key: 'settings', label: '设置' })
const weekNames = ['一', '二', '三', '四', '五', '六', '日']
const priorities: Priority[] = ['高', '普通', '低']
const planStatuses: PlanStatus[] = ['未完成', '部分完成', '已完成']
const projectStatuses: ProjectTask['status'][] = ['未开始', '进行中', '已完成']
const dateFormatter = new Intl.DateTimeFormat('zh-CN', { month: 'long', day: 'numeric' })
const weekdayFormatter = new Intl.DateTimeFormat('zh-CN', { weekday: 'long' })
const stampFormatter = new Intl.DateTimeFormat('zh-CN', { year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' })

const data = ref(emptyData())
const view = ref<View>('daily')
const selectedDate = ref(dateKey())
const logs = ref<Operation[]>([])
const historyLoading = ref(false)
const historyError = ref('')
const pending = ref<PendingSave[]>([])
const drafts = ref<Record<string, string>>({})
const logLimit = ref(40)
let storage: PlannerFolder | null = null
const savedDirectory = shallowRef<DataDirectory | null>(null)
const directoryNotice = ref('')
const saving = ref(false)
const loading = ref(true)
const editable = ref(false)
const choosing = ref(false)
const problem = ref('')
const lastSaved = ref('')
const planEdit = ref<{ day: string; task: PlanTask } | null>(null)
const projectDraft = ref<ProjectTask | null>(null)
const memoDraft = ref<Memo | null>(null)
const local = !!desktop || localAddress() || import.meta.env.DEV
const delayed = new Map<string, { timer: number; apply: () => void }>()

const canEdit = computed(() => local && !loading.value && !choosing.value)
const selectedDay = computed(() => data.value.months[selectedDate.value.slice(0, 7)]?.[selectedDate.value])
const dailyTasks = computed(() => selectedDay.value?.tasks ?? [])
const done = computed(() => dailyTasks.value.filter(task => statusOn(task, selectedDate.value) === '已完成').length)
const ratio = computed(() => dailyTasks.value.length ? Math.round(done.value * 100 / dailyTasks.value.length) : 0)
const carryover = computed(() => splitCarryover(data.value, selectedDate.value))
const week = computed(() => Array.from({ length: 7 }, (_, index) => shiftDay(mondayOf(selectedDate.value), index)))
const activeProjects = computed(() => data.value.tasks.filter(task => task.status !== '已完成'))
const reminders = computed(() => data.value.memos
  .filter(memo => memo.date >= dateKey())
  .sort(byAppointment)
  .slice(0, 4))
const selectedMemos = computed(() => data.value.memos.filter(memo => memo.date === selectedDate.value).sort(byAppointment))
const latestLogs = computed(() => logs.value.slice(-logLimit.value).reverse())
const newPlan = computed(() => !!planEdit.value && !findPlan(planEdit.value.day, planEdit.value.task.id))
const newProject = computed(() => !!projectDraft.value && !data.value.tasks.some(task => task.id === projectDraft.value?.id))
const newMemo = computed(() => !!memoDraft.value && !data.value.memos.some(memo => memo.id === memoDraft.value?.id))
const monthTitle = computed(() => {
  const date = fromDateKey(selectedDate.value)
  return date.getFullYear() + ' 年 ' + (date.getMonth() + 1) + ' 月'
})
const calendar = computed(() => {
  const month = selectedDate.value.slice(0, 7)
  const first = month + '-01'
  const start = mondayOf(first)
  const date = fromDateKey(first)
  const finalDay = new Date(date.getFullYear(), date.getMonth() + 1, 0).getDate()
  const offset = (date.getDay() + 6) % 7
  const length = Math.ceil((offset + finalDay) / 7) * 7
  return Array.from({ length }, (_, index) => {
    const day = shiftDay(start, index)
    const dayPlans = data.value.months[day.slice(0, 7)]?.[day]?.tasks ?? []
    return {
      day,
      outside: !day.startsWith(month),
      memos: data.value.memos.filter(memo => memo.date === day).sort(byAppointment),
      total: dayPlans.length,
      done: dayPlans.filter(task => statusOn(task, day) === '已完成').length,
    }
  })
})

function byAppointment(a: Memo, b: Memo) {
  return (a.date + 'T' + (a.time || '23:59')).localeCompare(b.date + 'T' + (b.time || '23:59'))
}

function friendlyDate(key: string) { return dateFormatter.format(fromDateKey(key)) }
function stamp(value: string | null | undefined) {
  if (!value) return ''
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '' : stampFormatter.format(date)
}

function compare(fields: [string, unknown, unknown][]): LogChange[] {
  return fields.map(([field, before, after]) => ({
    field, before: before == null ? '' : String(before), after: after == null ? '' : String(after),
  })).filter(change => change.before !== change.after)
}

function recordOperation(path: string, value: unknown, category: Operation['category'], action: Operation['action'],
    title: string, date: string | null, changes: LogChange[]) {
  pending.value.push({
    path, data: JSON.parse(JSON.stringify(value)),
    operation: { id: crypto.randomUUID(), at: new Date().toISOString(), category, action, title, date, changes },
  })
  void flushPending()
}

async function flushPending() {
  if (!editable.value || !storage || saving.value || !pending.value.length) return
  saving.value = true
  problem.value = ''
  try {
    while (pending.value.length) {
      const change = pending.value[0]
      const entry = await storage.save(change)
      pending.value.shift()
      if (entry) {
        if (!logs.value.some(row => row.id === entry.id)) logs.value.push(entry)
        lastSaved.value = entry.at
        afterSave({ paths: [change.path], savedAt: entry.at, operationId: entry.id })
        await trackSave(entry.category + ' · ' + entry.action)
      }
    }
  } catch (error) {
    if (error instanceof DOMException && (error.name === 'NotAllowedError' || error.name === 'SecurityError')) {
      editable.value = false
    }
    problem.value = error instanceof Error ? error.message : '自动保存失败，请重试。'
  } finally {
    saving.value = false
  }
}

function defer(key: string, apply: () => void) {
  const previous = delayed.get(key)
  if (previous) window.clearTimeout(previous.timer)
  const timer = window.setTimeout(() => {
    delayed.delete(key)
    apply()
  }, 360)
  delayed.set(key, { timer, apply })
}

function flushEdits() {
  for (const [key, entry] of delayed) {
    window.clearTimeout(entry.timer)
    delayed.delete(key)
    entry.apply()
  }
}

function recordDay(date: string, category: Operation['category'], action: Operation['action'], title: string, changes: LogChange[]) {
  const month = data.value.months[date.slice(0, 7)]
  recordOperation(monthFile(date), month, category, action, title, date, changes)
}

function findPlan(date: string, id: string) {
  return data.value.months[date.slice(0, 7)]?.[date]?.tasks.find(task => task.id === id)
}

function ensureDay(date: string): DayEntry {
  const month = date.slice(0, 7)
  if (!data.value.months[month]) data.value.months[month] = {}
  const days = data.value.months[month]
  if (!days[date]) {
    const now = new Date().toISOString()
    days[date] = { date, tasks: [], actual: '', reflection: '', createdAt: now, updatedAt: now }
  }
  return days[date]
}

function selectDate(day: string) {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(day)) return
  flushEdits()
  selectedDate.value = day
  planEdit.value = null
  memoDraft.value = null
}

function changeMonth(amount: number) {
  const date = fromDateKey(selectedDate.value)
  date.setDate(1)
  date.setMonth(date.getMonth() + amount)
  selectDate(dateKey(date))
}

function openMemos(day: string) {
  selectDate(day)
  view.value = 'calendar'
}

function navigate(target: View) {
  flushEdits()
  view.value = target
  if (target === 'logs' && !local && !historyLoading.value) void readHistory()
}

async function readHistory() {
  historyLoading.value = true
  historyError.value = ''
  try {
    logs.value = await loadPublicHistory()
  } catch (error) {
    historyError.value = error instanceof Error ? error.message : '无法读取操作日志。'
  } finally {
    historyLoading.value = false
  }
}

async function initialize() {
  try {
    if (desktop) {
      await initializeGit()
      await connect(desktop.disk)
    } else if (local) {
      savedDirectory.value = await rememberedDirectory().catch(() => {
        directoryNotice.value = '浏览器未能读取上次的目录记录。刷新页面可重试。'
        return null
      })
      if (savedDirectory.value && await directoryPermission(savedDirectory.value).catch(() => 'prompt') === 'granted') {
        await connect(savedDirectory.value)
      }
    } else {
      data.value = await loadPublic()
    }
  } catch (error) {
    problem.value = error instanceof Error ? error.message : '无法读取数据。'
  } finally {
    loading.value = false
  }
}

async function connect(directory: ConstructorParameters<typeof PlannerFolder>[0]) {
  if (storage?.directory === directory) {
    editable.value = true
    return
  }
  if (pending.value.length) {
    throw new Error('有编辑还未写入。请先备份当前编辑，再切换到其他文件夹。')
  }
  const next = new PlannerFolder(directory)
  const result = await next.read()
  storage = next
  data.value = result.data
  logs.value = result.operations
  lastSaved.value = logs.value.at(-1)?.at ?? ''
  editable.value = true
}

async function ensureEditable(): Promise<boolean> {
  if (!canEdit.value) return false
  if (editable.value) return true
  choosing.value = true
  problem.value = ''
  try {
    if (desktop) {
      await connect(desktop.disk)
      return true
    }
    let directory = savedDirectory.value
    if (directory) {
      const status = await requestDirectoryPermission(directory)
      if (status !== 'granted') {
        problem.value = status === 'denied'
          ? '浏览器未允许写入，已保留原目录。请在浏览器中允许访问后再试。'
          : '已保留原目录，下次编辑时可再次确认授权。'
        return false
      }
    } else {
      directory = await pickDataDirectory()
    }
    await connect(directory)
    if (directory !== savedDirectory.value) {
      savedDirectory.value = directory
      directoryNotice.value = ''
      try {
        await rememberDirectory(directory)
      } catch {
        directoryNotice.value = '本次可正常保存，但浏览器未能记住目录。下次打开可能需要重新选择。'
      }
    }
    return true
  } catch (error) {
    if (!(error instanceof DOMException && error.name === 'AbortError')) {
      problem.value = error instanceof Error ? error.message : '无法打开 data 文件夹。'
    }
    return false
  } finally {
    choosing.value = false
  }
}

async function retryPending() {
  if (await ensureEditable()) await flushPending()
}

function tryJournalEdit() {
  if (!editable.value && canEdit.value) void ensureEditable()
}

function downloadDraft() {
  const content = JSON.stringify(data.value, null, 2)
  const url = URL.createObjectURL(new Blob([content], { type: 'application/json' }))
  const link = document.createElement('a')
  link.href = url
  link.download = 'myBlogs-未保存副本-' + dateKey() + '.json'
  link.click()
  window.setTimeout(() => URL.revokeObjectURL(url), 1000)
}

function confirmLeave(event: BeforeUnloadEvent) {
  flushEdits()
  if (pending.value.length) {
    event.preventDefault()
    event.returnValue = ''
  }
}

onMounted(() => {
  desktop?.onClose(async () => {
    flushEdits()
    while (saving.value || git.committing || git.configuring) await new Promise(resolve => window.setTimeout(resolve, 50))
    const limit = Date.now() + 1800
    while (git.pushing && Date.now() < limit) await new Promise(resolve => window.setTimeout(resolve, 50))
    return !pending.value.length
  })
  void initialize()
  window.addEventListener('beforeunload', confirmLeave)
})
onUnmounted(() => {
  window.removeEventListener('beforeunload', confirmLeave)
})

async function startPlan() {
  if (!await ensureEditable()) return
  flushEdits()
  const now = new Date().toISOString()
  planEdit.value = { day: selectedDate.value, task: {
    id: crypto.randomUUID(), title: '', parentTaskId: null, plan: '', actual: '', status: '未完成',
    createdAt: now, updatedAt: now, completedAt: null, completedOn: null,
  } }
}

function setPlanStatus(task: PlanTask, status: PlanStatus) {
  if (task.status === status && (status !== '已完成' || completionDate(task))) return
  task.status = status
  task.completedAt = status === '已完成' ? new Date().toISOString() : null
  task.completedOn = status === '已完成' ? selectedDate.value : null
}

async function togglePlan(task: PlanTask, day: string) {
  if (!await ensureEditable()) return
  flushEdits()
  if (task.status === '已完成' && statusOn(task, selectedDate.value) !== '已完成') {
    problem.value = '这项任务已记录为 ' + friendlyDate(completionDate(task) ?? selectedDate.value) + ' 完成。可在编辑中调整。'
    return
  }
  const before = task.status
  setPlanStatus(task, statusOn(task, selectedDate.value) === '已完成' ? '未完成' : '已完成')
  task.updatedAt = new Date().toISOString()
  ensureDay(day).updatedAt = task.updatedAt
  if (planEdit.value?.task.id === task.id) planEdit.value.task.status = task.status
  recordDay(day, '每日计划', task.status === '已完成' ? '完成' : '恢复', task.title,
    compare([['状态', before, task.status], ['完成日期', '', task.completedOn]]))
}

async function editPlan(task: PlanTask, day: string) {
  if (!await ensureEditable()) return
  flushEdits()
  planEdit.value = { day, task: { ...task } }
}

function applyPlan(close = true) {
  const edit = planEdit.value
  if (!editable.value || !edit || !edit.task.title.trim()) return
  const title = edit.task.title.trim()
  const original = findPlan(edit.day, edit.task.id)
  if (!original && !close) return
  if (close) flushEdits()
  const entry = ensureDay(edit.day)
  const changes = compare([
    ['任务名称', original?.title, title], ['所属总任务', projectName(original?.parentTaskId), projectName(edit.task.parentTaskId)],
    ['计划内容', original?.plan, edit.task.plan], ['实际情况', original?.actual, edit.task.actual],
    ['状态', original?.status, edit.task.status],
  ])
  if (original && !changes.length && original.parentTaskId === edit.task.parentTaskId) {
    if (close) planEdit.value = null
    return
  }
  const now = new Date().toISOString()
  const task = original ?? { ...edit.task, createdAt: now, status: '未完成' as const }
  setPlanStatus(task, edit.task.status)
  Object.assign(task, {
    title, plan: edit.task.plan, actual: edit.task.actual,
    parentTaskId: edit.task.parentTaskId, updatedAt: now,
  })
  if (!original) entry.tasks.push(task)
  entry.updatedAt = now
  recordDay(edit.day, '每日计划', original ? '修改' : '新增', title, changes)
  if (close) planEdit.value = null
}

function updatePlanDraft() {
  if (!newPlan.value) defer('edit-plan', () => applyPlan(false))
}

function closePlan() {
  flushEdits()
  planEdit.value = null
}

function removePlan() {
  const edit = planEdit.value
  if (!edit || !window.confirm('移除这条每日计划？')) return
  flushEdits()
  const entry = ensureDay(edit.day)
  entry.tasks = entry.tasks.filter(task => task.id !== edit.task.id)
  entry.updatedAt = new Date().toISOString()
  planEdit.value = null
  recordDay(edit.day, '每日计划', '移除', edit.task.title, compare([['状态', edit.task.status, '']]))
}

function updateJournal(field: 'actual' | 'reflection', event: Event) {
  if (!editable.value) return
  const value = (event.target as HTMLTextAreaElement).value
  const date = selectedDate.value
  const key = date + ':' + field
  drafts.value[key] = value
  defer(key, () => {
    const previous = data.value.months[date.slice(0, 7)]?.[date]?.[field] ?? ''
    delete drafts.value[key]
    if (previous === value) return
    const entry = ensureDay(date)
    entry[field] = value
    entry.updatedAt = new Date().toISOString()
    const label = field === 'actual' ? '实际完成情况' : '感悟'
    recordDay(date, '每日复盘', '修改', label, compare([[label, previous, value]]))
  })
}

function journalValue(field: 'actual' | 'reflection') {
  return drafts.value[selectedDate.value + ':' + field] ?? selectedDay.value?.[field] ?? ''
}

function projectName(id: string | null | undefined): string {
  return data.value.tasks.find(task => task.id === id)?.title ?? ''
}

async function editProject(project?: ProjectTask) {
  if (!await ensureEditable()) return
  flushEdits()
  const now = new Date().toISOString()
  projectDraft.value = project ? { ...project } : {
    id: crypto.randomUUID(), title: '', priority: '普通', status: '未开始', progress: null,
    description: '', createdAt: now, updatedAt: now, completedAt: null,
  }
}

function applyProject(close = true) {
  const draft = projectDraft.value
  if (!editable.value || !draft || !draft.title.trim()) return
  if (close) flushEdits()
  const index = data.value.tasks.findIndex(task => task.id === draft.id)
  if (index < 0 && !close) return
  const original = data.value.tasks[index]
  const changes = compare([
    ['任务名称', original?.title, draft.title.trim()], ['重要级别', original?.priority, draft.priority],
    ['状态', original?.status, draft.status], ['百分比', original?.progress, draft.progress],
    ['当前进展', original?.description, draft.description],
  ])
  if (original && !changes.length) {
    if (close) projectDraft.value = null
    return
  }
  const now = new Date().toISOString()
  const task: ProjectTask = {
    ...draft, title: draft.title.trim(), createdAt: original?.createdAt ?? now, updatedAt: now,
    completedAt: draft.status === '已完成' ? original?.completedAt ?? now : null,
  }
  if (index < 0) data.value.tasks.push(task)
  else data.value.tasks[index] = task
  recordOperation('tasks.json', data.value.tasks, '全部任务', original ? '修改' : '新增', task.title, null, changes)
  if (close) projectDraft.value = null
}

function updateProjectDraft() {
  if (!newProject.value) defer('edit-project', () => applyProject(false))
}

function closeProject() {
  flushEdits()
  projectDraft.value = null
}

async function editMemo(memo?: Memo) {
  if (!await ensureEditable()) return
  flushEdits()
  const now = new Date().toISOString()
  memoDraft.value = memo ? { ...memo } : {
    id: crypto.randomUUID(), title: '', date: selectedDate.value, time: '', description: '',
    priority: '普通', createdAt: now, updatedAt: now,
  }
}

function applyMemo(close = true) {
  const draft = memoDraft.value
  if (!editable.value || !draft || !draft.title.trim() || !draft.date) return
  if (close) flushEdits()
  const index = data.value.memos.findIndex(memo => memo.id === draft.id)
  if (index < 0 && !close) return
  const original = data.value.memos[index]
  const changes = compare([
    ['名称', original?.title, draft.title.trim()], ['日期', original?.date, draft.date],
    ['时间', original?.time, draft.time], ['重要级别', original?.priority, draft.priority],
    ['说明', original?.description, draft.description],
  ])
  if (original && !changes.length) {
    if (close) memoDraft.value = null
    return
  }
  const now = new Date().toISOString()
  const memo = { ...draft, title: draft.title.trim(), createdAt: original?.createdAt ?? now, updatedAt: now }
  if (index < 0) data.value.memos.push(memo)
  else data.value.memos[index] = memo
  recordOperation('memos.json', data.value.memos, '备忘日历', original ? '修改' : '新增', memo.title, memo.date, changes)
  if (close) selectDate(memo.date)
}

function updateMemoDraft() {
  if (!newMemo.value) defer('edit-memo', () => applyMemo(false))
}

function closeMemo() {
  flushEdits()
  memoDraft.value = null
}

function removeMemo() {
  const draft = memoDraft.value
  if (!draft || !window.confirm('移除这条备忘？')) return
  flushEdits()
  data.value.memos = data.value.memos.filter(memo => memo.id !== draft.id)
  memoDraft.value = null
  recordOperation('memos.json', data.value.memos, '备忘日历', '移除', draft.title, draft.date, [])
}
</script>

<template>
  <header class="app-header">
    <div class="head-inner">
      <a class="identity" href="#" aria-label="日序首页" @click.prevent="navigate('daily')">
        <span class="mark" aria-hidden="true"><i></i><i></i><i></i></span>
        <span>日序</span>
      </a>
      <nav aria-label="工作台">
        <button v-for="tab in tabs" :key="tab.key" type="button" :disabled="tab.key === 'settings' && loading" :aria-current="view === tab.key ? 'page' : undefined" @click="navigate(tab.key)">{{ tab.label }}</button>
      </nav>
    </div>
  </header>

  <main class="workspace">
    <div class="storage-bar" role="status">
      <span class="folder-state" :class="{ connected: editable }"><i aria-hidden="true"></i>{{ loading ? '正在读取' : editable ? '本地自动保存' : !local ? '只读预览' : savedDirectory ? '待确认授权' : '首次编辑时授权' }}</span>
      <span v-if="saving">正在保存…</span>
      <span v-else-if="pending.length" class="dirty">{{ pending.length }} 条修改待写入</span>
      <span v-else-if="lastSaved">上次写入 {{ stamp(lastSaved) }}</span>
      <button v-if="desktop" :disabled="loading" class="quiet-button sync-status" :class="{ danger: git.error }" @click="navigate('settings')">{{ git.status }}</button>
    </div>
    <p v-if="problem" class="alert" role="alert">
      {{ problem }}
      <button v-if="pending.length" type="button" class="quiet-button" @click="retryPending">重试</button>
      <button v-if="pending.length" type="button" class="quiet-button" @click="downloadDraft">备份当前编辑</button>
      <button type="button" class="quiet-button" @click="problem = ''">关闭</button>
    </p>
    <p v-if="directoryNotice" class="folder-tip" role="status">{{ directoryNotice }}</p>
    <p v-else-if="local && !desktop && !editable && !loading" class="folder-tip">
      <template v-if="savedDirectory">已记住 <code>{{ savedDirectory.name }}</code>，编辑时请允许浏览器访问。</template>
      <template v-else>首次编辑时，请选择 <code>myBlogs/data</code> 并允许编辑。</template>
    </p>

    <div v-if="view === 'daily'" class="panes">
      <section class="main-pane" aria-label="每日计划">
        <div class="date-heading">
          <div><p class="muted">{{ fromDateKey(selectedDate).getFullYear() }} · {{ weekdayFormatter.format(fromDateKey(selectedDate)) }}</p><h1>{{ friendlyDate(selectedDate) }}</h1></div>
          <div class="controls">
            <button type="button" class="secondary-button icon-button" aria-label="前一天" @click="selectDate(shiftDay(selectedDate, -1))">‹</button>
            <button type="button" class="secondary-button" @click="selectDate(dateKey())">今天</button>
            <button type="button" class="secondary-button icon-button" aria-label="后一天" @click="selectDate(shiftDay(selectedDate, 1))">›</button>
            <input :value="selectedDate" type="date" class="date-input" aria-label="跳转日期" @change="selectDate(($event.target as HTMLInputElement).value)">
          </div>
        </div>
        <div class="week" aria-label="本周日期">
          <button v-for="(day, index) in week" :key="day" type="button" :aria-pressed="selectedDate === day" @click="selectDate(day)">
            <small>{{ weekNames[index] }}</small><span>{{ fromDateKey(day).getDate() }}</span>
          </button>
        </div>
        <div class="section-row">
          <h2>{{ selectedDate === dateKey() ? '今日计划' : '当日计划' }}</h2>
          <div class="controls">
            <div class="completion"><progress :value="ratio" max="100" aria-label="当日完成比例"></progress><span>{{ done }} / {{ dailyTasks.length }}</span></div>
            <button type="button" class="primary-button" :disabled="!canEdit" @click="startPlan">添加计划</button>
          </div>
        </div>
        <ul class="plan-list">
          <PlanRow v-for="task in dailyTasks" :key="task.id" :task="task" :day="selectedDate" :context="projectName(task.parentTaskId)" :editable="canEdit" @toggle="togglePlan(task, selectedDate)" @edit="editPlan(task, selectedDate)" />
        </ul>
        <p v-if="!dailyTasks.length" class="empty-note">当天还没有计划。</p>

        <div class="carry-section">
          <div class="section-row"><h2>往日待补</h2><small class="muted">{{ carryover.open.length }} 项</small></div>
          <ul v-if="carryover.open.length" class="plan-list">
            <PlanRow v-for="{ day, task } in carryover.open" :key="day + task.id" :task="task" :day="selectedDate" :context="friendlyDate(day)" :editable="canEdit" @toggle="togglePlan(task, day)" @edit="editPlan(task, day)" />
          </ul>
          <p v-else class="empty-note">没有积压的计划。</p>
          <div v-if="carryover.finished.length" class="carry-complete">
            <h3>当天补完</h3>
            <ul class="plan-list">
              <PlanRow v-for="{ day, task } in carryover.finished" :key="day + task.id" :task="task" :day="selectedDate" :context="friendlyDate(day)" :editable="canEdit" @toggle="togglePlan(task, day)" @edit="editPlan(task, day)" />
            </ul>
          </div>
        </div>
      </section>

      <aside class="side-pane">
        <template v-if="planEdit">
          <div class="section-row"><h2>{{ newPlan ? '添加计划' : '编辑计划' }}</h2><button class="quiet-button" type="button" @click="closePlan">{{ newPlan ? '取消' : '完成编辑' }}</button></div>
          <form class="editor" @submit.prevent="applyPlan()" @input="updatePlanDraft" @change="updatePlanDraft">
            <label>任务名称<input v-model="planEdit.task.title" required maxlength="120"></label>
            <label>所属总任务<select v-model="planEdit.task.parentTaskId"><option :value="null">独立任务</option><option v-for="task in data.tasks" :key="task.id" :value="task.id">{{ task.title }}</option></select></label>
            <label>进度<select v-model="planEdit.task.status"><option v-for="status in planStatuses" :key="status">{{ status }}</option></select></label>
            <label>计划内容<textarea v-model="planEdit.task.plan" rows="2"></textarea></label>
            <label>实际情况<textarea v-model="planEdit.task.actual" rows="2"></textarea></label>
            <small v-if="!newPlan" class="muted">新增 {{ stamp(planEdit.task.createdAt) }}</small>
            <div class="editor-actions"><button v-if="newPlan" class="primary-button" type="submit">添加并自动保存</button><button v-else class="quiet-button danger" type="button" @click="removePlan">移除</button></div>
          </form>
        </template>
        <template v-else>
          <h2>当日复盘</h2>
          <label class="journal">实际完成情况<textarea :value="journalValue('actual')" :readonly="!editable" rows="3" placeholder="今天实际做了什么？" @focus="tryJournalEdit" @click="tryJournalEdit" @input="updateJournal('actual', $event)"></textarea></label>
          <label class="journal">感悟<textarea :value="journalValue('reflection')" :readonly="!editable" rows="4" placeholder="记下这一天下来的想法" @focus="tryJournalEdit" @click="tryJournalEdit" @input="updateJournal('reflection', $event)"></textarea></label>
          <div class="reminders">
            <div class="section-row"><h2>近期备忘</h2><button class="quiet-button" type="button" @click="navigate('calendar')">打开日历 ›</button></div>
            <button v-for="memo in reminders" :key="memo.id" type="button" class="reminder" @click="openMemos(memo.date)"><span>{{ friendlyDate(memo.date) }}</span>{{ memo.title }}</button>
            <p v-if="!reminders.length" class="empty-note">近期没有备忘。</p>
          </div>
        </template>
      </aside>
    </div>

    <div v-else-if="view === 'tasks'" class="panes">
      <section class="main-pane" aria-label="全部任务">
        <div class="section-row page-heading">
          <div><p class="muted">{{ activeProjects.length }} 项未完成</p><h1>全部任务</h1></div>
          <button type="button" class="primary-button" :disabled="!canEdit" @click="editProject()">新增总任务</button>
        </div>
        <p v-if="!data.tasks.length" class="empty-note spacious">新增一个持续推进的任务，就能在每日计划里关联它。</p>
        <ul class="project-list">
          <li v-for="task in data.tasks" :key="task.id" class="project">
            <div class="section-row"><h2>{{ task.title }}</h2><button type="button" class="quiet-button" :disabled="!canEdit" :aria-label="'编辑 ' + task.title" @click="editProject(task)">编辑</button></div>
            <div class="project-meta"><span class="chip" :class="{ amber: task.priority === '高' }">{{ task.priority }}优先级</span><span class="chip">{{ task.status }}</span><small class="muted">{{ stamp(task.createdAt) }} 新增</small></div>
            <p v-if="task.description">{{ task.description }}</p>
            <div v-if="typeof task.progress === 'number'" class="completion project-progress"><progress :value="task.progress" max="100" :aria-label="task.title + '进度'"></progress><span>{{ task.progress }}%</span></div>
          </li>
        </ul>
      </section>
      <aside class="side-pane">
        <template v-if="projectDraft">
          <h2>总任务详情</h2>
          <form class="editor" @submit.prevent="applyProject()" @input="updateProjectDraft" @change="updateProjectDraft">
            <label>任务名称<input v-model="projectDraft.title" maxlength="120" required></label>
            <div class="field-pair">
              <label>重要级别<select v-model="projectDraft.priority"><option v-for="priority in priorities" :key="priority">{{ priority }}</option></select></label>
              <label>状态<select v-model="projectDraft.status"><option v-for="status in projectStatuses" :key="status">{{ status }}</option></select></label>
            </div>
            <label>进度百分比<input :value="projectDraft.progress ?? ''" type="number" min="0" max="100" placeholder="可不填" @input="projectDraft.progress = ($event.target as HTMLInputElement).value === '' ? null : ($event.target as HTMLInputElement).valueAsNumber"></label>
            <label>当前进展<textarea v-model="projectDraft.description" rows="4" placeholder="现在做到哪一步了？"></textarea></label>
            <div class="editor-actions"><button v-if="newProject" class="primary-button" type="submit">添加并自动保存</button><button class="quiet-button" type="button" @click="closeProject">{{ newProject ? '取消' : '完成编辑' }}</button></div>
          </form>
        </template>
        <template v-else>
          <h2>任务概况</h2>
          <dl class="counts"><div><dt>未开始</dt><dd>{{ data.tasks.filter(task => task.status === '未开始').length }}</dd></div><div><dt>进行中</dt><dd>{{ data.tasks.filter(task => task.status === '进行中').length }}</dd></div><div><dt>已完成</dt><dd>{{ data.tasks.filter(task => task.status === '已完成').length }}</dd></div></dl>
        </template>
      </aside>
    </div>

    <div v-else-if="view === 'calendar'" class="panes calendar-panes">
      <section class="main-pane" aria-label="备忘日历">
        <div class="section-row page-heading">
          <h1>{{ monthTitle }}</h1>
          <div class="controls"><button type="button" class="secondary-button icon-button" aria-label="上个月" @click="changeMonth(-1)">‹</button><button type="button" class="secondary-button" @click="selectDate(dateKey())">本月</button><button type="button" class="secondary-button icon-button" aria-label="下个月" @click="changeMonth(1)">›</button></div>
        </div>
        <div class="month-week"><span v-for="name in weekNames" :key="name">{{ name }}</span></div>
        <div class="month-grid">
          <button v-for="cell in calendar" :key="cell.day" type="button" class="day-cell" :class="{ outside: cell.outside }" :aria-pressed="selectedDate === cell.day" :aria-label="cell.day" @click="selectDate(cell.day)">
            <span class="cell-date">{{ fromDateKey(cell.day).getDate() }}</span>
            <span v-for="memo in cell.memos.slice(0, 2)" :key="memo.id" class="cell-memo">{{ memo.title }}</span>
            <small v-if="cell.memos.length > 2">+{{ cell.memos.length - 2 }} 项</small>
            <small v-else-if="cell.total">{{ cell.done }}/{{ cell.total }}</small>
          </button>
        </div>
      </section>
      <aside class="side-pane">
        <div class="section-row"><h2>{{ friendlyDate(selectedDate) }}</h2><button type="button" class="quiet-button" :disabled="!canEdit" @click="editMemo()">新增备忘</button></div>
        <form v-if="memoDraft" class="editor" @submit.prevent="applyMemo()" @input="updateMemoDraft" @change="updateMemoDraft">
          <label>事项<input v-model="memoDraft.title" maxlength="120" required></label>
          <div class="field-pair"><label>日期<input v-model="memoDraft.date" type="date" required></label><label>时间<input v-model="memoDraft.time" type="time"></label></div>
          <label>重要级别<select v-model="memoDraft.priority"><option v-for="priority in priorities" :key="priority">{{ priority }}</option></select></label>
          <label>说明<textarea v-model="memoDraft.description" rows="3"></textarea></label>
          <div class="editor-actions">
            <button v-if="newMemo" class="primary-button" type="submit">添加并自动保存</button><button class="quiet-button" type="button" @click="closeMemo">{{ newMemo ? '取消' : '完成编辑' }}</button>
            <button v-if="data.memos.some(memo => memo.id === memoDraft?.id)" type="button" class="quiet-button danger" @click="removeMemo">移除</button>
          </div>
        </form>
        <template v-else>
          <ul class="memo-list">
            <li v-for="memo in selectedMemos" :key="memo.id">
              <div class="section-row"><h3>{{ memo.title }}</h3><button type="button" class="quiet-button" :disabled="!canEdit" :aria-label="'编辑 ' + memo.title" @click="editMemo(memo)">编辑</button></div>
              <small class="muted">{{ [memo.time, memo.priority + '优先级'].filter(Boolean).join(' · ') }}</small>
              <p v-if="memo.description">{{ memo.description }}</p>
            </li>
          </ul>
          <p v-if="!selectedMemos.length" class="empty-note">当天没有备忘。</p>
          <button type="button" class="quiet-button jump" @click="navigate('daily')">查看当天计划 ›</button>
        </template>
      </aside>
    </div>

    <GitSettings v-else-if="desktop && view === 'settings'" :busy="loading || saving || !!pending.length || !editable" />

    <section v-else class="logs-pane" aria-label="操作日志">
      <div class="section-row page-heading">
        <div><p class="muted">共 {{ logs.length }} 条</p><h1>操作日志</h1></div>
      </div>
      <p v-if="historyLoading" class="empty-note" role="status">正在读取操作日志…</p>
      <p v-else-if="historyError" class="alert" role="alert">{{ historyError }} <button type="button" class="quiet-button" @click="readHistory">重试</button></p>
      <p v-else-if="!logs.length" class="empty-note">暂无操作记录。</p>
      <ol class="logs-list">
        <li v-for="entry in latestLogs" :key="entry.id">
          <details>
            <summary>
              <time :datetime="entry.at">{{ stamp(entry.at) }}</time>
              <span class="chip">{{ entry.action }}</span>
              <span>{{ entry.title }}</span>
              <small class="muted">{{ entry.category }}{{ entry.date ? ' · ' + entry.date : '' }}</small>
            </summary>
            <dl v-if="entry.changes.length" class="log-diff">
              <div v-for="change in entry.changes" :key="change.field">
                <dt>{{ change.field }}</dt><dd><span>{{ change.before || '—' }}</span><span aria-hidden="true">→</span><span>{{ change.after || '—' }}</span></dd>
              </div>
            </dl>
            <p v-else class="empty-note">已记录这次操作。</p>
          </details>
        </li>
      </ol>
      <button v-if="logs.length > logLimit" type="button" class="secondary-button" @click="logLimit += 40">显示更早的操作</button>
    </section>
  </main>
</template>
