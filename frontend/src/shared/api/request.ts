const modifyingMethods = new Set(['POST', 'PUT', 'PATCH', 'DELETE'])

export const uncertainOutcomeMessage = 'Результат операции неизвестен: сервер мог её выполнить. Проверьте данные перед новой отправкой, чтобы не создать дубликат.'

export class UncertainOutcomeError extends Error {
  constructor() {
    super(uncertainOutcomeMessage)
    this.name = 'UncertainOutcomeError'
  }
}

/** A single invocation is one action. Its retries reuse the same headers and body. */
export async function request<T>(url: string, init: RequestInit = {}, canRetry: () => Promise<boolean> = async () => true): Promise<T> {
  const method = (init.method ?? 'GET').toUpperCase()
  const modifying = modifyingMethods.has(method)
  const headers = new Headers(init.headers)
  if (modifying && !headers.has('Idempotency-Key')) headers.set('Idempotency-Key', crypto.randomUUID())
  if (!(init.body instanceof FormData) && !headers.has('Content-Type')) headers.set('Content-Type', 'application/json')
  const options = { ...init, headers }
  let uncertain = false

  for (let attempt = 0; attempt < 3; attempt++) {
    if (attempt > 0) {
      await new Promise((resolve) => setTimeout(resolve, attempt * 500))
      let sameUser = false
      try { sameUser = await canRetry() } catch { /* Session could not be verified. */ }
      if (!sameUser) throw new UncertainOutcomeError()
    }
    let response: Response
    try {
      response = await fetch(url, options)
    } catch (error) {
      if (!modifying) throw error
      if (init.signal?.aborted) throw new UncertainOutcomeError()
      uncertain = true
      continue
    }
    if (!response.ok) {
      if (modifying && uncertain && response.status === 409 && response.headers.get('Idempotency-Status') === 'pending') continue
      if (uncertain) throw new UncertainOutcomeError()
      throw new Error(`Request failed: ${response.status} ${response.statusText}`)
    }
    if (response.status === 204 || response.headers.get('content-length') === '0') return undefined as T
    try {
      return await response.json() as T
    } catch (error) {
      if (!modifying) throw error
      if (init.signal?.aborted) throw new UncertainOutcomeError()
      uncertain = true
    }
  }
  throw new UncertainOutcomeError()
}
