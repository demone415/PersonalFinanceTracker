import { env } from '@/shared/config/env'
import { useToastStore } from '@/shared/lib/toast'
import { request, UncertainOutcomeError } from './request'
import { supabase } from './supabase'

/** Requests to the application API only; GoTrue uses its own client. */
export async function http<T>(path: string, init?: RequestInit): Promise<T> {
  const { data } = await supabase.auth.getSession()
  const session = data.session
  const headers = new Headers(init?.headers)
  if (session?.access_token) headers.set('Authorization', `Bearer ${session.access_token}`)
  try {
    return await request<T>(`${env.apiUrl}${path}`, { ...init, headers }, async () => {
      const current = await supabase.auth.getSession()
      return current.data.session?.user.id === session?.user.id
    })
  } catch (error) {
    if (error instanceof UncertainOutcomeError) useToastStore.getState().show(error.message, 'error')
    throw error
  }
}
