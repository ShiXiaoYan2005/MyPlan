import { emptyData, type DayEntry, type PlannerData } from './model'

export interface LogChange {
  field: string
  before: string
  after: string
}

export interface Operation {
  id: string
  at: string
  category: '每日计划' | '全部任务' | '备忘日历' | '每日复盘'
  action: '新增' | '修改' | '完成' | '恢复' | '移除'
  title: string
  date: string | null
  changes: LogChange[]
}

interface LocalState {
  data: PlannerData
  operations: Operation[]
}

export interface PendingSave {
  path: string
  data: unknown
  operation: Operation
}

export function localAddress(): boolean {
  return location.protocol === 'file:'
}

export function monthFile(date: string): string {
  return 'daily/' + date.slice(0, 7).replace('-', '/') + '.json'
}

type PermissionRequest = { mode: 'readwrite' }
export type DataDirectory = FileSystemDirectoryHandle & {
  values(): AsyncIterableIterator<FileSystemHandle>
  queryPermission(options: PermissionRequest): Promise<PermissionState>
  requestPermission(options: PermissionRequest): Promise<PermissionState>
}
type WindowWithPicker = Window & {
  showDirectoryPicker?: (options: PermissionRequest & { id: string }) => Promise<DataDirectory>
}

const permission = { mode: 'readwrite' } as const
const datePattern = /^\d{4}-(0[1-9]|1[0-2])-(0[1-9]|[12]\d|3[01])$/
const monthPath = /^daily\/(\d{4})\/(0[1-9]|1[0-2])\.json$/
const logPath = 'operations.jsonl'
const pendingPath = '.myblogs-pending.json'
const monthIndex = 'index.json'
const asJson = (value: unknown) => JSON.stringify(value, null, 2) + '\n'

export async function pickDataDirectory(): Promise<DataDirectory> {
  const picker = (window as WindowWithPicker).showDirectoryPicker
  if (!picker) throw new Error('请用桌面版 Edge 或 Chrome 打开本地页面，再选择 data 文件夹。')
  return picker.call(window, { ...permission, id: 'myblogs-data' })
}

export function directoryPermission(directory: DataDirectory): Promise<PermissionState> {
  return directory.queryPermission(permission)
}

export function requestDirectoryPermission(directory: DataDirectory): Promise<PermissionState> {
  return directory.requestPermission(permission)
}

function directoryDb(): Promise<IDBDatabase> {
  return new Promise((resolve, reject) => {
    const request = indexedDB.open('myblogs-local-editor', 1)
    request.onupgradeneeded = () => request.result.createObjectStore('folders')
    request.onsuccess = () => resolve(request.result)
    request.onerror = () => reject(request.error)
  })
}

// The handle lives in the browser profile. Task records stay in the chosen folder.
export async function rememberedDirectory(): Promise<DataDirectory | null> {
  const database = await directoryDb()
  try {
    return await new Promise((resolve, reject) => {
      const request = database.transaction('folders').objectStore('folders').get('data')
      request.onsuccess = () => resolve(request.result ?? null)
      request.onerror = () => reject(request.error)
    })
  } finally {
    database.close()
  }
}

export async function rememberDirectory(directory: DataDirectory): Promise<void> {
  const database = await directoryDb()
  try {
    await new Promise<void>((resolve, reject) => {
      const transaction = database.transaction('folders', 'readwrite')
      const store = transaction.objectStore('folders')
      store.put(directory, 'data')
      transaction.oncomplete = () => resolve()
      transaction.onabort = () => reject(transaction.error)
      transaction.onerror = () => reject(transaction.error)
    })
  } finally {
    database.close()
  }
}

function missing(error: unknown): boolean {
  return error instanceof DOMException && error.name === 'NotFoundError'
}

function object(value: unknown): value is Record<string, unknown> {
  return value !== null && typeof value === 'object' && !Array.isArray(value)
}

function validRows(value: unknown): value is { id: string; title: string }[] {
  return Array.isArray(value) && value.every(row => object(row) &&
    typeof row.id === 'string' && typeof row.title === 'string') &&
    new Set(value.map(row => row.id)).size === value.length
}

function validate(path: string, value: unknown) {
  if (path === 'tasks.json' || path === 'memos.json') {
    if (!validRows(value)) throw new Error(path + ' 的列表格式有误，原文件已保留。')
    return
  }
  const match = path.match(monthPath)
  if (!match || !object(value)) throw new Error('无效的数据文件。')
  const prefix = match[1] + '-' + match[2] + '-'
  for (const [date, day] of Object.entries(value)) {
    if (!datePattern.test(date) || !date.startsWith(prefix) || !object(day) || !validRows(day.tasks) ||
        (day.date !== undefined && day.date !== date)) {
      throw new Error(path + ' 的每日计划格式有误，原文件已保留。')
    }
  }
}

function parse(raw: string, path: string): unknown {
  try {
    return JSON.parse(raw.replace(/^\uFEFF/, ''))
  } catch {
    throw new Error(path + ' 不是有效的 JSON，原文件已保留。')
  }
}

async function handle(root: DataDirectory, path: string, create = false) {
  const segments = path.split('/')
  const name = segments.pop()!
  let directory: FileSystemDirectoryHandle = root
  for (const segment of segments) {
    directory = await directory.getDirectoryHandle(segment, { create })
  }
  return directory.getFileHandle(name, { create })
}

async function readText(root: DataDirectory, path: string): Promise<string | null> {
  try {
    return (await (await handle(root, path)).getFile()).text()
  } catch (error) {
    if (missing(error)) return null
    throw error
  }
}

async function writeText(root: DataDirectory, path: string, content: string) {
  const writable = await (await handle(root, path, true)).createWritable()
  try {
    await writable.write(content)
    await writable.close()
  } catch (error) {
    await writable.abort().catch(() => {})
    throw error
  }
}

function isOperation(value: unknown): value is Operation {
  return object(value) && typeof value.id === 'string' && typeof value.at === 'string' &&
    typeof value.title === 'string' && Array.isArray(value.changes)
}

function decodeHistory(text: string | null): Operation[] {
  return (text ?? '').replace(/^\uFEFF/, '').split(/\r?\n/).filter(Boolean).map(line => {
    const entry = parse(line, logPath)
    if (!isOperation(entry)) throw new Error('操作日志有一行格式有误，原文件已保留。')
    return entry
  })
}

async function monthKeys(root: DataDirectory): Promise<string[]> {
  let daily: DataDirectory
  try {
    daily = await root.getDirectoryHandle('daily') as DataDirectory
  } catch (error) {
    if (missing(error)) return []
    throw error
  }
  const keys: string[] = []
  for await (const year of daily.values()) {
    if (year.kind !== 'directory' || !/^\d{4}$/.test(year.name)) continue
    for await (const month of (year as DataDirectory).values()) {
      if (month.kind === 'file' && /^(0[1-9]|1[0-2])\.json$/.test(month.name)) {
        keys.push(year.name + '-' + month.name.slice(0, 2))
      }
    }
  }
  return keys.sort()
}

export interface PlannerDisk {
  read(path: string): Promise<string | null>
  write(path: string, content: string): Promise<void>
  months(): Promise<string[]>
  appendLog(previous: string, line: string): Promise<void>
  clearPending(): Promise<void>
}

function browserDisk(directory: DataDirectory): PlannerDisk {
  return {
    read: path => readText(directory, path),
    write: (path, text) => writeText(directory, path, text),
    months: () => monthKeys(directory),
    clearPending: () => directory.removeEntry(pendingPath),
    async appendLog(previous, line) {
      const file = await handle(directory, logPath, true)
      const snapshot = await file.getFile()
      if (await snapshot.text() !== previous) throw new Error('日志已有其他变更，请重试。')
      const stream = await file.createWritable({ keepExistingData: true })
      try {
        await stream.seek(snapshot.size)
        await stream.write(line)
        await stream.close()
      } catch (error) {
        await stream.abort().catch(() => {})
        throw error
      }
    },
  }
}

export class PlannerFolder {
  private raw = new Map<string, string | null>()
  private disk: PlannerDisk

  constructor(readonly directory: DataDirectory | PlannerDisk) {
    this.disk = 'getFileHandle' in directory ? browserDisk(directory) : directory
  }

  private exclusive<T>(work: () => Promise<T>): Promise<T> {
    return typeof navigator.locks?.request === 'function'
      ? navigator.locks.request('myblogs-data-write', work)
      : work()
  }

  private async rememberDocument(path: string, fallback: unknown) {
    const raw = await this.disk.read(path)
    const data = raw === null ? fallback : parse(raw, path)
    validate(path, data)
    this.raw.set(path, raw)
    return data
  }

  async read(): Promise<LocalState> {
    return this.exclusive(async () => {
      await this.recover()
      const data = emptyData()
      data.tasks = await this.rememberDocument('tasks.json', []) as PlannerData['tasks']
      data.memos = await this.rememberDocument('memos.json', []) as PlannerData['memos']
      for (const key of await this.disk.months()) {
        const rows = await this.rememberDocument(monthFile(key), {}) as Record<string, DayEntry>
        data.months[key] = Object.fromEntries(Object.entries(rows).map(([date, row]) => [date, { ...row, date }]))
      }
      const operations = decodeHistory(await this.disk.read(logPath))
      return { data, operations }
    })
  }

  private async appendLog(entry: Operation) {
    const old = await this.disk.read(logPath) ?? ''
    if (decodeHistory(old).some(row => row.id === entry.id)) return
    const separator = old && !old.endsWith('\n') ? '\n' : ''
    await this.disk.appendLog(old, separator + JSON.stringify(entry) + '\n')
  }

  private async recover() {
    const raw = await this.disk.read(pendingPath)
    if (raw === null || raw === '') return
    const pending = parse(raw, pendingPath)
    if (!object(pending) || typeof pending.path !== 'string' || !isOperation(pending.entry)) {
      throw new Error('上次保存的记录格式有误，原文件已保留。')
    }
    validate(pending.path, pending.data)
    const content = asJson(pending.data)
    const old = await this.disk.read(pending.path)
    // Do not replay somebody else's interrupted save over a later manual edit.
    if (old !== content && 'previous' in pending && old !== pending.previous &&
        !(pending.previous === null && old === '')) {
      throw new Error(pending.path + ' 有其它改动，上次未完成的保存需要先处理。')
    }
    if (old !== content) await this.disk.write(pending.path, content)
    const index = asJson({ months: await this.disk.months() })
    if (await this.disk.read(monthIndex) !== index) await this.disk.write(monthIndex, index)
    await this.appendLog(pending.entry)
    await this.disk.clearPending()
    this.raw.set(pending.path, content)
  }

  async save(change: PendingSave): Promise<Operation | null> {
    return this.exclusive(async () => {
      await this.recover()
      validate(change.path, change.data)
      const prior = decodeHistory(await this.disk.read(logPath))
      const duplicate = prior.find(entry => entry.id === change.operation.id)
      if (duplicate) return duplicate
      const old = await this.disk.read(change.path)
      if (old !== (this.raw.get(change.path) ?? null)) {
        throw new Error(change.path + ' 已被其他程序修改，请先备份当前编辑，再重新打开页面。')
      }
      const before = old === null ? (change.path.startsWith('daily/') ? {} : []) : parse(old, change.path)
      if (JSON.stringify(before) === JSON.stringify(change.data)) return null
      const entry = change.operation
      await this.disk.write(pendingPath, asJson({ path: change.path, previous: old, data: change.data, entry }))
      await this.recover()
      return entry
    })
  }
}

async function publicFile<T>(path: string, fallback: T): Promise<T> {
  const response = await fetch('./data/' + path, { cache: 'no-store' })
  if (response.status === 404) return fallback
  if (!response.ok) throw new Error('无法读取公开的数据文件。')
  return response.json() as Promise<T>
}

export async function loadPublicHistory(): Promise<Operation[]> {
  const response = await fetch('./data/' + logPath, { cache: 'no-store' })
  if (response.status === 404) return []
  if (!response.ok) throw new Error('无法读取操作日志，请稍后重试。')
  return decodeHistory(await response.text())
}

export async function loadPublic(): Promise<PlannerData> {
  const data = emptyData()
  const [tasks, memos, index] = await Promise.all([
    publicFile<PlannerData['tasks']>('tasks.json', []),
    publicFile<PlannerData['memos']>('memos.json', []),
    publicFile<{ months: string[] }>('index.json', { months: [] }),
  ])
  data.tasks = tasks
  data.memos = memos
  const months = index.months.filter(key => /^\d{4}-(0[1-9]|1[0-2])$/.test(key))
  await Promise.all(months.map(async key => {
    const rows = await publicFile<Record<string, DayEntry>>(monthFile(key), {})
    data.months[key] = Object.fromEntries(Object.entries(rows).map(([date, row]) => [date, { ...row, date }]))
  }))
  return data
}
