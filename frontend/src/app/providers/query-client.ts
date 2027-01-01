import { QueryClient } from '@tanstack/react-query'

/**
 * Shared TanStack Query client. Defaults tuned for a finance dashboard:
 * data is reasonably fresh for a minute and retried once on failure.
 */
export const queryClient = new QueryClient({
  defaultOptions: {
    // Mutations retry inside the HTTP client, where the idempotency key survives.
    mutations: { retry: false },
    queries: {
      staleTime: 60_000,
      retry: 1,
      refetchOnWindowFocus: false,
    },
  },
})
