<script setup lang="ts">
const open = defineModel<boolean>('open', { default: false })
const toast = useToast()
const panelUrl = ref('')
const token = ref('')
const botToken = ref('')
const chatId = ref('')

watch(open, (value) => {
  if (value && !panelUrl.value && import.meta.client) {
    panelUrl.value = window.location.origin
  }
  if (!value) {
    token.value = ''
    botToken.value = ''
    chatId.value = ''
  }
})

const valid = computed(() => {
  try {
    const url = new URL(panelUrl.value)
    return url.protocol === 'https:' && !url.username && !url.password && !url.search && !url.hash
      && token.value.trim().length >= 32 && !!botToken.value.trim() && !!chatId.value.trim()
      && ![panelUrl.value, token.value, botToken.value, chatId.value].some(value => /[\r\n\0]/.test(value))
  } catch {
    return false
  }
})

function quote(value: string) {
  const apostrophe = String.fromCharCode(39)
  return apostrophe + value.replaceAll(apostrophe, `${apostrophe}"${apostrophe}"${apostrophe}`) + apostrophe
}

const command = computed(() => {
  const values = {
    AWG_ROLE: 'notifier',
    AWG_CONTROL_URL: panelUrl.value.trim(),
    AWG_NOTIFIER_TOKEN: token.value.trim(),
    AWG_NOTIFY_TELEGRAM_BOT_TOKEN: botToken.value.trim(),
    AWG_NOTIFY_TELEGRAM_CHAT_ID: chatId.value.trim()
  }
  const args = Object.entries(values).map(([key, value]) => `-e ${quote(`${key}=${value}`)}`).join(' ')
  return `docker run -d --name awg-notifier --restart unless-stopped --user 1654:1654 --cap-drop ALL --security-opt no-new-privileges:true ${args} dihasi/awg-node:1.20.0`
})

async function copy() {
  try {
    await navigator.clipboard.writeText(command.value)
    toast.add({ title: 'Command copied', color: 'success', icon: 'i-lucide-check' })
  } catch {
    toast.add({ title: 'Could not copy. Select the command and copy it manually.', color: 'error' })
  }
}
</script>

<template>
  <UModal v-model:open="open" title="Install a remote notifier" description="Run the generated command on a server that can reach the panel and Telegram.">
    <template #body>
      <div class="flex flex-col gap-4">
        <UFormField label="Panel URL" description="Use an HTTPS address reachable from the notifier.">
          <UInput v-model="panelUrl" class="w-full" placeholder="https://panel.example.com" />
        </UFormField>
        <UFormField label="Notifier token" description="Enter the AWG_NOTIFIER_TOKEN configured on the panel, at least 32 characters.">
          <UInput v-model="token" class="w-full" type="password" autocomplete="off" />
        </UFormField>
        <UFormField label="Telegram bot token">
          <UInput v-model="botToken" class="w-full" type="password" autocomplete="off" />
        </UFormField>
        <UFormField label="Telegram chat ID">
          <UInput v-model="chatId" class="w-full" autocomplete="off" />
        </UFormField>
        <p class="text-sm text-muted">
          The command contains both tokens. Anyone with access to the shell history or Docker on the server can read them. Share the command securely.
        </p>
        <template v-if="valid">
          <pre class="whitespace-pre-wrap break-all rounded-lg bg-elevated p-3 text-xs select-all">{{ command }}</pre>
          <UButton icon="i-lucide-copy" @click="copy">
            Copy command
          </UButton>
        </template>
      </div>
    </template>
  </UModal>
</template>
