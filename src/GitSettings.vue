<script setup lang="ts">
import { computed, reactive, ref } from 'vue'
import { desktop } from './desktop'
import { git, configure, providers, trackSave, type Provider, type SyncConfig } from './sync'

const props = defineProps<{ busy: boolean }>()
const form = reactive<SyncConfig>({ source: git.source, GitHub: git.GitHub, Gitee: git.Gitee })
const note = ref('')
const checks = reactive({ GitHub: '', Gitee: '' })
const testing = ref('')
const busy = computed(() => props.busy || git.configuring || git.committing || git.pushing || !!testing.value)
const changed = computed(() => form.source !== git.source || providers.some(name => form[name].trim() !== git[name]))
const remote = computed(() => providers.some(name => form[name].trim()))

async function test(name: Provider) {
  testing.value = name
  checks[name] = '正在连接…'
  try {
    await desktop!.call('git.test', name, form[name].trim())
    checks[name] = '仓库可读取，推送时验证写入权限。'
  } catch (error) { checks[name] = (error as Error).message }
  finally { testing.value = '' }
}

async function apply() {
  note.value = ''
  try {
    if (changed.value) await configure({ source: form.source, GitHub: form.GitHub.trim(), Gitee: form.Gitee.trim() })
    else await trackSave('同步本地记录', true)
    checks.GitHub = checks.Gitee = ''
  } catch (error) { note.value = (error as Error).message }
}
</script>

<template>
  <section class="panes settings-pane" aria-label="设置">
    <form class="main-pane" @submit.prevent="apply">
      <div class="page-heading"><p class="muted">设置</p><h1>保存与同步</h1></div>
      <p class="muted">每次修改自动保存在本机并提交到 main。下方都留空时，只在本地记录。</p>
      <div class="editor">
        <div v-for="name in providers" :key="name">
          <label :for="name">{{ name }}</label>
          <div class="controls">
            <input :id="name" v-model="form[name]" :placeholder="'https://' + name.toLowerCase() + '.com/用户名/仓库名.git'" :disabled="busy" autocomplete="off" spellcheck="false" @input="checks[name]=''">
            <button type="button" class="secondary-button" :disabled="busy || !form[name].trim()" @click="test(name)">测试连接</button>
          </div>
          <small class="muted">{{ checks[name] || (form[name] === git[name] ? git.results[name] : '') }}</small>
        </div>
        <p class="muted">可以填写一个或两个空仓库。推荐 HTTPS，首次连接按 Git 提示登录。也支持已配置的 SSH。请勿把令牌或私钥填进地址。</p>
      </div>
      <label class="include-code"><input type="checkbox" v-model="form.source" :disabled="busy">同时提交项目源码和构建配置</label>
      <p v-if="remote" class="privacy-note">推送包含计划、复盘、备忘、操作日志和全部提交历史。建议使用私有仓库。取消勾选不会删除已提交的源码。</p>
      <p v-if="note" role="alert" class="danger">{{ note }}</p>
      <div class="editor-actions">
        <button class="primary-button" :disabled="busy">
          {{ !changed ? (remote ? '立即同步' : '检查本地提交') : remote ? '保存设置并推送' : '保存设置' }}
        </button>
      </div>
    </form>
    <aside class="side-pane">
      <h2>当前状态</h2>
      <dl class="counts">
        <div><dt>本地目录</dt><dd>./data</dd></div>
        <div><dt>分支</dt><dd>main</dd></div>
        <div><dt>Git</dt><dd>{{ git.status }}</dd></div>
        <div v-if="git.last"><dt>最近提交</dt><dd>{{ git.last }}</dd></div>
        <template v-if="git.mode === 'push'">
          <div v-for="name in providers.filter(n => git[n])" :key="name"><dt>{{ name }}</dt><dd>{{ git.results[name] || '已配置' }}</dd></div>
        </template>
      </dl>
      <p v-if="git.error" role="alert" class="danger">{{ git.error }}</p>
      <p class="muted">断网时先在本地提交，下一次修改或点击「立即同步」时补推。清空地址并保存，可停止自动推送。</p>
    </aside>
  </section>
</template>

<style scoped>
.include-code { display:flex; align-items:center; gap:8px; font-size:14px; margin:18px 0; cursor:pointer; }
.include-code input { accent-color: var(--accent); }
.controls { margin-top: 5px; }
.editor, aside p, .editor-actions { font-size: 14px; margin-top: 20px; }
.privacy-note { color: var(--warm); background: var(--warm-bg); padding: 10px 14px; border-radius: 8px; }
.counts dd { text-align: right; max-width: 70%; }
</style>
