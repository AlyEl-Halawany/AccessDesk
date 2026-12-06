import React from 'react';

/**
 * The one number a screen is about. Everything else on the screen is smaller
 * than this on purpose.
 */
export const PrimaryStat: React.FC<{
  label: string;
  value: React.ReactNode;
  unit?: string;
  hint?: React.ReactNode;
  action?: React.ReactNode;
  tone?: 'default' | 'warn' | 'danger' | 'ok';
}> = ({ label, value, unit, hint, action, tone = 'default' }) => {
  const valueTone =
    tone === 'danger' ? 'text-danger' : tone === 'warn' ? 'text-warn' : tone === 'ok' ? 'text-ok' : 'text-ink';
  return (
    <div className="flex flex-col">
      <p className="eyebrow">{label}</p>
      <div className="mt-2 flex items-baseline gap-2">
        <span className={`font-serif text-[40px] leading-none tracking-[-0.02em] tabular ${valueTone}`}>{value}</span>
        {unit && <span className="text-[13px] font-medium text-muted">{unit}</span>}
      </div>
      {hint && <p className="mt-2 max-w-[36ch] text-[12px] leading-relaxed text-muted">{hint}</p>}
      {action && <div className="mt-3">{action}</div>}
    </div>
  );
};

/** Secondary numbers: readable, deliberately quieter than the primary stat. */
export const Stat: React.FC<{
  label: string;
  value: React.ReactNode;
  hint?: React.ReactNode;
  tone?: 'default' | 'warn' | 'danger' | 'ok';
  className?: string;
}> = ({ label, value, hint, tone = 'default', className = '' }) => {
  const valueTone =
    tone === 'danger' ? 'text-danger' : tone === 'warn' ? 'text-warn' : tone === 'ok' ? 'text-ok' : 'text-ink';
  return (
    <div className={className}>
      <p className="text-[11.5px] font-medium text-muted">{label}</p>
      <p className={`mt-1 text-[19px] font-semibold leading-none tabular ${valueTone}`}>{value}</p>
      {hint && <p className="mt-1.5 text-[11.5px] leading-snug text-muted">{hint}</p>}
    </div>
  );
};

export interface Segment {
  key: string;
  label: string;
  count: number;
  className: string;
}

/**
 * Queue shape in one line: how much of the backlog is fresh, and how much has
 * been sitting long enough to be someone's problem.
 */
export const DistributionBar: React.FC<{ segments: Segment[]; caption?: string }> = ({ segments, caption }) => {
  const total = segments.reduce((sum, segment) => sum + segment.count, 0);
  if (total === 0) return null;

  return (
    <div>
      <div className="flex h-2 w-full overflow-hidden rounded-full bg-sunken" role="img" aria-label={segments.map((s) => `${s.label}: ${s.count}`).join(', ')}>
        {segments.map((segment) =>
          segment.count > 0 ? (
            <span
              key={segment.key}
              className={`h-full ${segment.className}`}
              style={{ width: `${(segment.count / total) * 100}%` }}
            />
          ) : null,
        )}
      </div>
      <ul className="mt-2.5 flex flex-wrap items-center gap-x-4 gap-y-1.5">
        {segments.map((segment) => (
          <li key={segment.key} className="flex items-center gap-1.5 text-[11.5px] text-muted">
            <span className={`h-1.5 w-1.5 rounded-full ${segment.className}`} aria-hidden="true" />
            <span className="tabular font-medium text-ink-soft">{segment.count}</span>
            {segment.label}
          </li>
        ))}
      </ul>
      {caption && <p className="mt-2 text-[11.5px] text-muted">{caption}</p>}
    </div>
  );
};

/** Thin progress line used for campaign completion. */
export const ProgressLine: React.FC<{ value: number; total: number; tone?: 'accent' | 'ok' | 'danger' }> = ({
  value,
  total,
  tone = 'accent',
}) => {
  const pct = total === 0 ? 0 : Math.min(100, Math.round((value / total) * 100));
  const bar = tone === 'danger' ? 'bg-danger' : tone === 'ok' ? 'bg-ok' : 'bg-accent';
  return (
    <div className="flex items-center gap-2.5">
      <div className="h-1.5 w-full min-w-16 overflow-hidden rounded-full bg-sunken" role="presentation">
        <div className={`h-full rounded-full ${bar}`} style={{ width: `${pct}%` }} />
      </div>
      <span className="shrink-0 text-[11.5px] tabular text-muted">{pct}%</span>
    </div>
  );
};
