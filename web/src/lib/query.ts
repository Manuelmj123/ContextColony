import { MutationCache, QueryClient } from '@tanstack/react-query'
import { ApiError } from '@/api/client'

type Notify = (title: string, description: string) => void
let notifyError: Notify | null = null

/** Wired by the toast layer so mutation failures surface as toasts globally. */
export function setErrorNotifier(fn: Notify | null) {
  notifyError = fn
}

export const queryClient = new QueryClient({
  defaultOptions: {
    queries: {
      staleTime: 15_000,
      refetchOnWindowFocus: false,
      retry: (count, err) => {
        if (err instanceof ApiError && err.status >= 400 && err.status < 500) return false
        return count < 2
      },
    },
  },
  mutationCache: new MutationCache({
    onError: (err, _vars, _ctx, mutation) => {
      if (mutation.meta?.silent) return
      if (err instanceof ApiError && err.status === 401) return
      if (err instanceof ApiError) notifyError?.(err.title, err.message)
      else notifyError?.('Something went wrong', (err as Error).message)
    },
  }),
})

declare module '@tanstack/react-query' {
  interface Register {
    mutationMeta: { silent?: boolean }
  }
}
