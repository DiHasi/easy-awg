<script setup lang="ts">
import type { AdminPasskey } from '~/composables/usePasskeys'

const props = defineProps<{ passwordChanges: number }>()

const { available, browserSupported, add, list, remove } = usePasskeys()
const { isStandby } = usePanelState()
const { isDemo } = useSession()
const keys = ref<AdminPasskey[]>([])
const loading = ref(false)
const loadError = ref('')
const dialog = ref<'add' | 'remove' | null>(null)
const selected = ref<AdminPasskey | null>(null)
const name = ref('')
const password = ref('')
const saving = ref(false)
const errorMessage = ref('')
const visible = computed(() => available.value && !isDemo.value)

watch([visible, () => props.passwordChanges], async ([show]) => {
  if (!show) return

  loading.value = true
  loadError.value = ''
  try {
    keys.value = await list()
  } catch (error) {
    loadError.value = describeError(error, 'Could not load passkeys.')
  } finally {
    loading.value = false
  }
}, { immediate: true })

function openDialog(key?: AdminPasskey) {
  selected.value = key ?? null
  name.value = ''
  password.value = ''
  errorMessage.value = ''
  dialog.value = key ? 'remove' : 'add'
}

function closeDialog() {
  password.value = ''
  dialog.value = null
}

async function submit() {
  if (saving.value || !password.value || !dialog.value) return

  saving.value = true
  errorMessage.value = ''
  const currentPassword = password.value
  password.value = ''

  try {
    if (dialog.value === 'add') {
      keys.value = [...keys.value, await add(name.value.trim(), currentPassword)]
    } else if (selected.value) {
      const { id } = selected.value
      await remove(id, currentPassword)
      keys.value = keys.value.filter(key => key.id !== id)
    }

    closeDialog()
  } catch (error) {
    if (!isPasskeyPromptDismissed(error)) {
      errorMessage.value = describeError(error, 'Could not update your passkeys.')
    }
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <AppCard
    v-if="visible"
    title="Passkeys"
    description="Sign in with the confirmation method you use to unlock your device."
  >
    <template
      v-if="!isStandby && browserSupported"
      #actions
    >
      <UButton
        icon="i-lucide-fingerprint"
        @click="openDialog()"
      >
        Add passkey
      </UButton>
    </template>

    <UAlert
      v-if="loadError"
      color="error"
      variant="subtle"
      :description="loadError"
    />
    <p
      v-else-if="loading"
      class="text-sm text-muted"
    >
      Loading passkeys…
    </p>
    <p
      v-else-if="keys.length === 0"
      class="text-sm text-muted"
    >
      You have no passkeys yet.
    </p>
    <ul
      v-else
      class="divide-y divide-default"
    >
      <li
        v-for="key in keys"
        :key="key.id"
        class="flex flex-wrap items-center gap-x-3 gap-y-2 py-3 first:pt-0 last:pb-0"
      >
        <span class="font-medium text-highlighted">{{ key.name }}</span>
        <span class="text-sm text-muted">added {{ formatUtc(key.createdAt) }}</span>
        <UButton
          v-if="!isStandby"
          class="ms-auto"
          color="error"
          variant="ghost"
          size="sm"
          :aria-label="`Remove passkey ${key.name}`"
          @click="openDialog(key)"
        >
          Remove
        </UButton>
      </li>
    </ul>

    <UModal
      :open="dialog !== null"
      :title="dialog === 'remove' ? 'Remove passkey' : 'Add a passkey'"
      :description="dialog === 'remove' ? `Confirm your password to remove ${selected?.name}.` : 'Confirm your password, then follow the prompt from your device.'"
      :dismissible="!saving"
      @update:open="(open: boolean) => !open && closeDialog()"
    >
      <template #body>
        <form
          class="flex flex-col gap-4"
          @submit.prevent="submit"
        >
          <UFormField
            v-if="dialog === 'add'"
            label="Passkey name"
          >
            <UInput
              v-model="name"
              class="w-full"
              maxlength="80"
              placeholder="My laptop"
            />
          </UFormField>
          <UFormField label="Current password">
            <UInput
              v-model="password"
              class="w-full"
              type="password"
              autocomplete="current-password"
            />
          </UFormField>
          <UAlert
            v-if="errorMessage"
            color="error"
            variant="subtle"
            :description="errorMessage"
          />
          <div class="flex justify-end gap-2">
            <UButton
              type="button"
              color="neutral"
              variant="ghost"
              :disabled="saving"
              @click="closeDialog"
            >
              Cancel
            </UButton>
            <UButton
              type="submit"
              :color="dialog === 'remove' ? 'error' : 'primary'"
              :disabled="!password || (dialog === 'add' && !name.trim())"
              :loading="saving"
            >
              {{ dialog === 'remove' ? 'Remove passkey' : 'Add passkey' }}
            </UButton>
          </div>
        </form>
      </template>
    </UModal>
  </AppCard>
</template>
