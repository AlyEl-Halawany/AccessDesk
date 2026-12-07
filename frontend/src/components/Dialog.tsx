import React, { useEffect, useRef } from 'react';
import styles from '../styles/ui.module.css';

const FOCUSABLE =
  'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

interface Props {
  open: boolean;
  onClose: () => void;
  title: string;
  eyebrow?: string;
  children: React.ReactNode;
  actions?: React.ReactNode;
  testId?: string;
}

/**
 * One dialog for the product. It traps focus, closes on Escape and on a
 * backdrop press, and returns focus to whatever opened it.
 */
export const Dialog: React.FC<Props> = ({ open, onClose, title, eyebrow, children, actions, testId }) => {
  const panelRef = useRef<HTMLDivElement>(null);
  const restoreRef = useRef<HTMLElement | null>(null);

  useEffect(() => {
    if (!open) return;
    restoreRef.current = document.activeElement as HTMLElement | null;
    const panel = panelRef.current;
    const items = panel ? Array.from(panel.querySelectorAll<HTMLElement>(FOCUSABLE)) : [];
    (items[0] ?? panel)?.focus();

    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        onClose();
        return;
      }
      if (event.key !== 'Tab' || items.length === 0) return;
      const first = items[0];
      const last = items[items.length - 1];
      if (!event.shiftKey && document.activeElement === last) {
        event.preventDefault();
        first.focus();
      } else if (event.shiftKey && document.activeElement === first) {
        event.preventDefault();
        last.focus();
      }
    };
    document.addEventListener('keydown', onKey, true);
    const previousOverflow = document.body.style.overflow;
    document.body.style.overflow = 'hidden';
    return () => {
      document.removeEventListener('keydown', onKey, true);
      document.body.style.overflow = previousOverflow;
      restoreRef.current?.focus();
    };
  }, [open, onClose]);

  if (!open) return null;

  return (
    <div
      className={styles.overlay}
      onMouseDown={(event) => {
        if (event.target === event.currentTarget) onClose();
      }}
    >
      <div
        ref={panelRef}
        role="dialog"
        aria-modal="true"
        aria-label={title}
        className={styles.dialog}
        tabIndex={-1}
        data-testid={testId}
      >
        <div className={styles.dialogHead}>
          <div>
            {eyebrow && <p className={styles.labelText}>{eyebrow}</p>}
            <h2 className={styles.dialogTitle}>{title}</h2>
          </div>
          <button type="button" className={`${styles.btn} ${styles.btnQuiet} ${styles.btnSmall}`} onClick={onClose}>
            Close
          </button>
        </div>
        <div className={styles.dialogBody}>{children}</div>
        {actions && <div className={styles.dialogActions}>{actions}</div>}
      </div>
    </div>
  );
};
