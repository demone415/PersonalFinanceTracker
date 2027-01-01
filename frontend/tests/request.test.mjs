import { test, afterEach } from 'node:test'
import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import ts from 'typescript'

// Use the project's existing compiler so this also runs on Node 22 releases
// that predate built-in TypeScript stripping.
const source = await readFile(new URL('../src/shared/api/request.ts', import.meta.url), 'utf8')
const js = ts.transpileModule(source, { compilerOptions: { module: ts.ModuleKind.ESNext, target: ts.ScriptTarget.ES2022 } }).outputText
const { request, UncertainOutcomeError } = await import(`data:text/javascript;base64,${Buffer.from(js).toString('base64')}`)

const originalFetch = globalThis.fetch
afterEach(() => { globalThis.fetch = originalFetch })

test('writes have distinct UUIDs for distinct actions and GET has none', async () => {
  const keys = []
  globalThis.fetch = async (_url, init) => {
    keys.push(init.headers.get('Idempotency-Key'))
    return new Response(null, { status: 204 })
  }
  for (const method of ['POST', 'PUT', 'PATCH', 'DELETE', 'POST', 'GET']) {
    await request('/api/v1/test', { method })
  }
  assert.equal(new Set(keys.slice(0, 5)).size, 5)
  for (const key of keys.slice(0, 5)) assert.match(key, /^[0-9a-f-]{36}$/)
  assert.equal(keys[5], null)
})

test('retries a lost response and in-progress conflict with the same key and multipart body', async () => {
  const calls = []
  const form = new FormData()
  form.append('file', new Blob(['workbook']), 'test.xlsx')
  globalThis.fetch = async (_url, init) => {
    calls.push(init)
    if (calls.length === 1) throw new TypeError('network failure')
    if (calls.length === 2) return new Response(null, { status: 409, headers: { 'Idempotency-Status': 'pending' } })
    return Response.json({ jobId: 'job' })
  }
  assert.deepEqual(await request('/api/v1/accruals/import', { method: 'POST', body: form }), { jobId: 'job' })
  assert.equal(new Set(calls.map((c) => c.headers.get('Idempotency-Key'))).size, 1)
  assert.ok(calls.every((c) => c.body === form && !c.headers.has('Content-Type')))
})

test('halts retries after user change and reports uncertainty', async () => {
  let calls = 0
  let currentUser = 'first'
  globalThis.fetch = async () => { calls++; throw new TypeError('offline') }
  setTimeout(() => { currentUser = 'second' }, 50)
  await assert.rejects(request('/api/v1/accruals', { method: 'POST' }, async () => currentUser === 'first'), UncertainOutcomeError)
  assert.equal(calls, 1)
})

test('reports uncertainty if retries cannot establish the original outcome', async () => {
  globalThis.fetch = async () => { throw new TypeError('offline') }
  await assert.rejects(request('/api/v1/accruals/scan-qr', { method: 'POST' }), UncertainOutcomeError)
})

test('does not retry an ordinary HTTP error', async () => {
  let calls = 0
  globalThis.fetch = async () => { calls++; return new Response(null, { status: 400 }) }
  await assert.rejects(request('/api/v1/accruals/export', { method: 'POST' }), /400/)
  assert.equal(calls, 1)
})
