import React from 'react';
import { AlertTriangle, RotateCw } from 'lucide-react';
import type { LucideIcon } from 'lucide-react';
import { btnSecondary } from './ui';
import type { Tone } from './StatusBadge';

/**
 * An empty state has to answer three things: what would be here, why it is not,
 * and what to do next. A cleared queue is a good outcome, so it reads green.
 */
export const EmptyState: React.FC<{
  icon: LucideIcon;
  title: string;
  description?: React.ReactNode;
  action?: React.ReactNode;
  tone?: Tone | 'plain';
  compact?: boolean;
}> = ({ icon: Icon, title, description, action, tone = 'plain', compact = false }) => {
  const ring =
    tone === 'ok'
      ? 'border-ok/30 bg-ok-soft text-ok'
      : tone === 'danger'
        ? 'border-danger/25 bg-danger-soft text-danger'
        : tone === 'warn'
          ? 'border-warn/25 bg-warn-soft text-warn'
          : 'border-line bg-sunken text-muted';

  return (
    <div className={`flex flex-col items-center text-center ${compact ? 'px-4 py-7' : 'px-6 py-12'}`}>
      <span className={`flex h-9 w-9 items-center justify-center rounded-full border ${ring}`}>
        <Icon className="h-4 w-4" aria-hidden="true" />
      </span>
      <h3 className="mt-3 text-[13.5px] font-semibold text-ink">{title}</h3>
      {description && (
        <p className="mt-1 max-w-[46ch] text-[12.5px] leading-relaxed text-muted">{description}</p>
      )}
      {action && <div className="mt-4">{action}</div>}
    </div>
  );
};

/** A failed read is not an empty list: say what failed and offer the retry. */
export const ErrorState: React.FC<{
  title?: string;
  description?: React.ReactNode;
  onRetry?: () => void;
  retrying?: boolean;
  compact?: boolean;
}> = ({
  title = 'This section could not load',
  description = 'The governance service did not respond. Nothing has been changed.',
  onRetry,
  retrying = false,
  compact = false,
}) => (
  <div
    role="alert"
    className={`flex flex-col items-center text-center ${compact ? 'px-4 py-7' : 'px-6 py-11'}`}
  >
    <span className="flex h-9 w-9 items-center justify-center rounded-full border border-danger/25 bg-danger-soft text-danger">
      <AlertTriangle className="h-4 w-4" aria-hidden="true" />
    </span>
    <h3 className="mt-3 text-[13.5px] font-semibold text-ink">{title}</h3>
    <p className="mt-1 max-w-[48ch] text-[12.5px] leading-relaxed text-muted">{description}</p>
    {onRetry && (
      <button type="button" onClick={onRetry} disabled={retrying} className={`${btnSecondary} mt-4`}>
        <RotateCw className={`h-3.5 w-3.5 ${retrying ? 'animate-spin' : ''}`} aria-hidden="true" />
        {retrying ? 'Retrying…' : 'Try again'}
      </button>
    )}
  </div>
);
