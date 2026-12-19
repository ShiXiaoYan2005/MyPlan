export interface SaveNotice {
  paths: readonly string[]
  savedAt: string
  operationId?: string
}

// Future extension point. This event fires after the data and log writes finish.
export function afterSave(notice: SaveNotice): void {
  window.dispatchEvent(new CustomEvent<SaveNotice>('myblogs:after-save', {
    detail: notice,
  }))
}
