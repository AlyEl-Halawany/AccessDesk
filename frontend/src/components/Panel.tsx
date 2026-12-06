import React from 'react';

/**
 * The surface every screen is built from. A panel carries one idea: a title that
 * says what the data is, a hint that says how to read it, and at most one action.
 */
export const Panel: React.FC<{
  title?: React.ReactNode;
  hint?: React.ReactNode;
  action?: React.ReactNode;
  children: React.ReactNode;
  className?: string;
  bodyClassName?: string;
  /** Tables and lists manage their own padding. */
  flush?: boolean;
  as?: 'section' | 'div' | 'article';
}> = ({ title, hint, action, children, className = '', bodyClassName = '', flush = false, as: Tag = 'section' }) => (
  <Tag className={`card overflow-hidden ${className}`}>
    {(title || action) && (
      <header className="flex flex-wrap items-start justify-between gap-x-4 gap-y-2 border-b border-line px-4 py-3 sm:px-5">
        <div className="min-w-0">
          {title && <h2 className="text-[13px] font-semibold leading-tight text-ink">{title}</h2>}
          {hint && <p className="mt-0.5 text-[12px] leading-snug text-muted">{hint}</p>}
        </div>
        {action && <div className="flex shrink-0 items-center gap-1.5">{action}</div>}
      </header>
    )}
    <div className={flush ? bodyClassName : `px-4 py-4 sm:px-5 ${bodyClassName}`}>{children}</div>
  </Tag>
);

/** Small caps label used to separate blocks inside a screen. */
export const SectionLabel: React.FC<{ children: React.ReactNode; className?: string }> = ({ children, className = '' }) => (
  <h2 className={`eyebrow ${className}`}>{children}</h2>
);
