import {
  browserSupportsWebAuthn,
  startAuthentication,
  startRegistration
} from '@simplewebauthn/browser'
import type {
  PublicKeyCredentialCreationOptionsJSON,
  PublicKeyCredentialRequestOptionsJSON
} from '@simplewebauthn/browser'

interface PasskeyOptions<T> {
  attemptId: string
  options: T
}

export interface AdminPasskey {
  id: string
  name: string
  createdAt: string
}

export function usePasskeys() {
  const api = useControlApi()
  const available = ref(false)
  const browserSupported = ref(false)

  onMounted(async () => {
    browserSupported.value = window.isSecureContext && browserSupportsWebAuthn()
    try {
      available.value = (await api.get<{ enabled: boolean }>('/auth/passkeys/status')).enabled
    } catch {
      // The password form is available independently of WebAuthn.
    }
  })

  async function signIn() {
    const { attemptId, options } = await api.post<PasskeyOptions<PublicKeyCredentialRequestOptionsJSON>>('/auth/passkeys/options')
    const credential = await startAuthentication({ optionsJSON: options })
    await api.post('/auth/passkeys/verify', { attemptId, credential })
  }

  async function add(name: string, currentPassword: string) {
    const { attemptId, options } = await api.post<PasskeyOptions<PublicKeyCredentialCreationOptionsJSON>>(
      '/admins/passkeys/options', { name, currentPassword }
    )
    const credential = await startRegistration({ optionsJSON: options })
    return await api.post<AdminPasskey>('/admins/passkeys/verify', { attemptId, credential })
  }

  function list() {
    return api.get<AdminPasskey[]>('/admins/passkeys')
  }

  function remove(id: string, currentPassword: string) {
    return api.del<undefined>(`/admins/passkeys/${encodeURIComponent(id)}`, { currentPassword })
  }

  return { available, browserSupported, signIn, add, list, remove }
}

export function isPasskeyPromptDismissed(error: unknown) {
  return error instanceof Error && (error.name === 'NotAllowedError' || error.name === 'AbortError')
}
