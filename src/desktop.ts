import type { PlannerDisk } from './persistence'

interface Response {
  id: number
  result?: unknown
  error?: string
  action?: string
}

interface WebView {
  postMessage(data: object): void
  addEventListener(type: 'message', handler: (event: MessageEvent<Response>) => void): void
}

function createDesktop(view: WebView) {
  let sequence = 0
  const waiting = new Map<number, (response: Response) => void>()
  let onClose: (() => Promise<boolean>) | null = null
  view.addEventListener('message', async ({ data }) => {
    if (data.action === 'closing') {
      let ready = false
      try { ready = onClose ? await onClose() : true }
      finally { view.postMessage({ action: ready ? 'close' : 'stay' }) }
      return
    }
    waiting.get(data.id)?.(data)
  })

  function call<T>(action: string, path?: string, text?: string, previous?: string): Promise<T> {
    return new Promise((resolve, reject) => {
      const id = ++sequence
      const timeout = window.setTimeout(() => {
        waiting.delete(id)
        reject(new Error('本地文件操作超时，请重试。'))
      }, action.startsWith('git') ? 130000 : 30000)
      waiting.set(id, response => {
        window.clearTimeout(timeout)
        waiting.delete(id)
        if (response.error) reject(new Error(response.error))
        else resolve(response.result as T)
      })
      view.postMessage({ id, action, path, text, previous })
    })
  }

  const disk: PlannerDisk = {
    read: path => call('read', path),
    write: (path, text) => call('write', path, text),
    months: () => call('months'),
    appendLog: (previous, line) => call('append', 'operations.jsonl', line, previous),
    clearPending: () => call('done'),
  }

  return {
    disk,
    call,
    onClose(fn: () => Promise<boolean>) { onClose = fn },
  }
}

const native = (window as Window & { chrome?: { webview?: WebView } }).chrome?.webview
export const desktop = native && document.documentElement.hasAttribute('data-myblogs-app')
  ? createDesktop(native)
  : null
