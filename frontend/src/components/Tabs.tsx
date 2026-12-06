import React, { useRef } from 'react';

export interface TabItem {
  id: string;
  label: string;
  count?: number;
  tone?: 'default' | 'danger';
}

/**
 * Tabs with real keyboard semantics: one tab stop for the group, arrows move
 * between tabs, Home/End jump to the ends. The active tab owns the panel.
 */
export const Tabs: React.FC<{
  items: TabItem[];
  value: string;
  onChange: (id: string) => void;
  label: string;
  className?: string;
}> = ({ items, value, onChange, label, className = '' }) => {
  const refs = useRef<Record<string, HTMLButtonElement | null>>({});

  const move = (index: number) => {
    const next = items[(index + items.length) % items.length];
    onChange(next.id);
    refs.current[next.id]?.focus();
  };

  return (
    <div role="tablist" aria-label={label} className={`flex flex-wrap items-center gap-1 border-b border-line ${className}`}>
      {items.map((item, index) => {
        const active = item.id === value;
        return (
          <button
            key={item.id}
            ref={(node) => {
              refs.current[item.id] = node;
            }}
            role="tab"
            type="button"
            id={`tab-${item.id}`}
            aria-selected={active}
            aria-controls={`panel-${item.id}`}
            tabIndex={active ? 0 : -1}
            onClick={() => onChange(item.id)}
            onKeyDown={(event) => {
              if (event.key === 'ArrowRight') {
                event.preventDefault();
                move(index + 1);
              } else if (event.key === 'ArrowLeft') {
                event.preventDefault();
                move(index - 1);
              } else if (event.key === 'Home') {
                event.preventDefault();
                move(0);
              } else if (event.key === 'End') {
                event.preventDefault();
                move(items.length - 1);
              }
            }}
            className={`-mb-px flex items-center gap-1.5 border-b-2 px-3 py-2.5 text-[13px] font-medium transition-colors ${
              active
                ? 'border-accent text-ink'
                : 'border-transparent text-muted hover:border-line-strong hover:text-ink-soft'
            }`}
          >
            {item.label}
            {item.count !== undefined && (
              <span
                className={`rounded px-1.5 py-px text-[11px] font-semibold tabular ${
                  item.tone === 'danger' && item.count > 0
                    ? 'bg-danger-soft text-danger'
                    : active
                      ? 'bg-accent-soft text-accent'
                      : 'bg-sunken text-muted'
                }`}
              >
                {item.count}
              </span>
            )}
          </button>
        );
      })}
    </div>
  );
};

export const TabPanel: React.FC<{ id: string; children: React.ReactNode }> = ({ id, children }) => (
  <div role="tabpanel" id={`panel-${id}`} aria-labelledby={`tab-${id}`} tabIndex={0} className="focus-visible:outline-none">
    {children}
  </div>
);
