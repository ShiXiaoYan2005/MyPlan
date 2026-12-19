<script setup lang="ts">
import { statusOn, type PlanTask } from './model'

defineProps<{
  task: PlanTask
  day: string
  context?: string
  editable: boolean
}>()

const emit = defineEmits<{ toggle: []; edit: [] }>()

function toggle(event: Event) {
  const checkbox = event.target as HTMLInputElement
  checkbox.checked = !checkbox.checked
  emit('toggle')
}
</script>

<template>
  <li class="plan-row" :class="{ 'is-done': statusOn(task, day) === '已完成' }">
    <label class="plan-check">
      <input type="checkbox" :checked="statusOn(task, day) === '已完成'" :disabled="!editable" @change="toggle">
      <span>{{ task.title }}</span>
    </label>
    <span v-if="statusOn(task, day) === '部分完成'" class="chip amber">部分完成</span>
    <small v-if="context" class="row-context">{{ context }}</small>
    <button type="button" class="quiet-button row-edit" :disabled="!editable" :aria-label="'编辑 ' + task.title" @click="$emit('edit')">编辑</button>
  </li>
</template>
