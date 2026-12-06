import React from 'react';

/**
 * The top of every screen: what this is, why it matters, and the one action.
 * `meta` holds low-emphasis facts (counts, last refresh) that sit under the title.
 */
export const PageHeader: React.FC<{
  eyebrow?: string;
  title: React.ReactNode;
  description?: React.ReactNode;
  actions?: React.ReactNode;
  meta?: React.ReactNode;
}> = ({ eyebrow, title, description, actions, meta }) => (
  <div className="flex flex-col gap-4 border-b border-line pb-5 sm:flex-row sm:items-start sm:justify-between">
    <div className="min-w-0 max-w-2xl">
      {eyebrow && <p className="eyebrow mb-1.5">{eyebrow}</p>}
      <h1 className="font-serif text-[26px] leading-[1.15] tracking-[-0.01em] text-ink sm:text-[29px]">{title}</h1>
      {description && <p className="mt-2 text-[13px] leading-relaxed text-muted">{description}</p>}
      {meta && <div className="mt-2.5 flex flex-wrap items-center gap-x-3 gap-y-1 text-[12px] text-muted">{meta}</div>}
    </div>
    {actions && <div className="flex shrink-0 flex-wrap items-center gap-2">{actions}</div>}
  </div>
);

/** A short separator used inside `meta`. */
export const MetaDot: React.FC = () => <span className="text-line-strong" aria-hidden="true">·</span>;
