import { reactive } from 'vue'
import { desktop } from './desktop'

export const providers = ['GitHub', 'Gitee'] as const
export type Provider = typeof providers[number]
export type SyncConfig = { GitHub: string, Gitee: string, source: boolean }
export const git = reactive({
  mode: 'local' as 'local' | 'push', GitHub: '', Gitee: '', source: false,
  status: '正在检查 Git…', error: '', committing: false, pushing: false, configuring: false,
  results: { GitHub: '', Gitee: '' }, last: '',
})
const explain = (reason: unknown) => reason instanceof Error ? reason.message : '请检查本机 Git 配置。'
let nextPush = false
let nextInteractive = false

export async function initializeGit() {
  if (!desktop) return
  try {
    const config = await desktop.call<SyncConfig & {mode: 'local' | 'push'}>('git.get')
    Object.assign(git, config)
    git.status = config.mode === 'local' ? '本地 Git 已开启' : '已配置自动推送'
    for (const name of providers) {
      if (!config[name]) continue
      git.results[name] = '正在检查连接…'
      const update = (message: string) => {
        if (git[name] === config[name] && git.results[name] === '正在检查连接…') git.results[name] = message
      }
      void desktop.call('git.check', name).then(() => update('已连接')).catch(() => update('暂未连通，保存时重试'))
    }
  } catch (error) {
    git.status = 'Git 初始化失败'
    git.error = explain(error)
  }
}

async function push(interactive: boolean) {
  if (!desktop || git.mode !== 'push') return
  if (git.pushing) {
    nextPush = true
    nextInteractive ||= interactive
    return
  }
  git.pushing = true
  try {
    do {
      nextPush = false
      const login = interactive || nextInteractive
      nextInteractive = false
      interactive = false
      git.status = '正在推送…'
      const active = providers.filter(name => git[name])
      const failed: string[] = []
      await Promise.all(active.map(async name => {
        git.results[name] = '正在推送…'
        try {
          await desktop!.call(login ? 'git.pushNow' : 'git.push', name)
          git.results[name] = '推送成功 · ' + new Date().toLocaleTimeString()
        } catch (error) {
          git.results[name] = explain(error)
          failed.push(name)
        }
      }))
      if (!git.committing && git.status === '正在推送…') {
        git.error = failed.length ? failed.join('、') + ' 推送失败。提交已保留，下次保存会重试。' : ''
        git.status = failed.length ? '本地已提交 · 有推送待重试' : active.join('、') + ' 已同步'
      }
    } while (nextPush)
  } finally { git.pushing = false }
}

export async function trackSave(label: string, manual = false) {
  if (!desktop) return
  git.committing = true
  git.error = ''
  git.status = '正在提交…'
  try {
    git.last = await desktop.call<string>('git.commit', undefined, label)
    git.status = '本地 Git 已更新'
    if (git.mode === 'push') void push(manual)
  } catch (error) {
    git.status = '文件已保存 · Git 待重试'
    git.error = explain(error)
  } finally { git.committing = false }
}

export async function configure(config: SyncConfig) {
  if (!desktop) return
  git.configuring = true
  try {
    const saved = await desktop.call<SyncConfig>('git.set', undefined, JSON.stringify(config))
    Object.assign(git, saved)
    git.error = ''
    git.results = { GitHub: '', Gitee: '' }
    git.status = '本地 Git 已开启'
    if (git.mode === 'push' || saved.source) await trackSave('同步本地记录', true)
  } finally { git.configuring = false }
}
