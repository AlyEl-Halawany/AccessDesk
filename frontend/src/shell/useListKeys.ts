import { useEffect, useRef, useState } from 'react';

const EDITABLE = new Set(['INPUT', 'TEXTAREA', 'SELECT']);

/**
 * j / k move the selection, Enter opens it, Home and End jump.
 *
 * The hook is inert while the user is typing or while a dialog owns the
 * keyboard, so it never fights the command bar or a form.
 */
export function useListKeys(count: number, onOpen: (index: number) => void, enabled = true) {
  const [index, setIndex] = useState(0);
  const openRef = useRef(onOpen);
  openRef.current = onOpen;

  useEffect(() => {
    if (count === 0) setIndex(0);
    else setIndex((current) => Math.min(current, count - 1));
  }, [count]);

  useEffect(() => {
    if (!enabled) return;
    const onKeyDown = (event: KeyboardEvent) => {
      const target = event.target as HTMLElement | null;
      if (target && (EDITABLE.has(target.tagName) || target.isContentEditable)) return;
      if (event.metaKey || event.ctrlKey || event.altKey) return;
      if (document.querySelector('[role="dialog"][aria-modal="true"]')) return;
      if (event.key !== 'j' && event.key !== 'k' && event.key !== 'Enter' && event.key !== 'Home' && event.key !== 'End') return;

      if (event.key === 'Enter') {
        if (count === 0) return;
        event.preventDefault();
        openRef.current(index);
        return;
      }
      event.preventDefault();
      setIndex((current) => {
        if (count === 0) return 0;
        if (event.key === 'j') return Math.min(count - 1, current + 1);
        if (event.key === 'k') return Math.max(0, current - 1);
        if (event.key === 'Home') return 0;
        return count - 1;
      });
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [count, enabled, index]);

  return { index, setIndex };
}
