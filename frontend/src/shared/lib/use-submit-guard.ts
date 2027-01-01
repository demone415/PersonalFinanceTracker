import { useEffect, useRef } from 'react'

/** Closes the gap between the first submit and React rendering the pending state. */
export function useSubmitGuard(submitting: boolean) {
  const locked = useRef(false)
  useEffect(() => {
    if (!submitting) locked.current = false
  }, [submitting])
  return (submit: () => void) => {
    if (locked.current || submitting) return
    locked.current = true
    try { submit() } catch (error) { locked.current = false; throw error }
  }
}
