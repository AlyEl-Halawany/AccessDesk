import React from 'react';
import { AlertCircle, CheckCircle2, Clock, ShieldAlert, Info } from 'lucide-react';
import type { LucideIcon } from 'lucide-react';

export type Tone = 'ok' | 'warn' | 'danger' | 'info' | 'neutral';

export const toneDot: Record<Tone, string> = {
  ok: 'bg-ok',
  warn: 'bg-warn',
  danger: 'bg-danger',
  info: 'bg-info',
  neutral: 'bg-line-strong',
};

export const toneChip: Record<Tone, string> = {
  ok: 'bg-ok-soft text-ok',
  warn: 'bg-warn-soft text-warn',
  danger: 'bg-danger-soft text-danger',
  info: 'bg-info-soft text-info',
  neutral: 'bg-sunken text-muted',
};

export const toneText: Record<Tone, string> = {
  ok: 'text-ok',
  warn: 'text-warn',
  danger: 'text-danger',
  info: 'text-info',
  neutral: 'text-muted',
};

const toneIcon: Record<Tone, LucideIcon> = {
  ok: CheckCircle2,
  warn: Clock,
  danger: AlertCircle,
  info: Info,
  neutral: Info,
};

const STATUS: Record<string, { label: string; tone: Tone; description: string }> = {
  PendingManager: {
    label: 'Manager review',
    tone: 'warn',
    description: 'Waiting for the requester’s manager to decide.',
  },
  PendingOwner: {
    label: 'Owner review',
    tone: 'info',
    description: 'The manager approved it; waiting for the application owner.',
  },
  Approved: { label: 'Approved', tone: 'ok', description: 'Access is granted until it expires.' },
  Rejected: { label: 'Rejected', tone: 'danger', description: 'An approver declined the request.' },
  Cancelled: { label: 'Cancelled', tone: 'neutral', description: 'The requester withdrew it before a decision.' },
  Expired: { label: 'Expired', tone: 'neutral', description: 'The grant reached its expiry date.' },
  FlaggedForReview: {
    label: 'SoD review',
    tone: 'danger',
    description: 'A separation-of-duties rule matched; a security admin must resolve it.',
  },
};

export function statusMeta(status: string) {
  return (
    STATUS[status] ?? {
      label: status,
      tone: 'neutral' as Tone,
      description: 'Unknown status.',
    }
  );
}

/** Status as a dot plus a label: scannable in a dense table, not a wall of pills. */
export const StatusBadge: React.FC<{ status: string; className?: string }> = ({ status, className = '' }) => {
  const { label, tone, description } = statusMeta(status);
  return (
    <span
      className={`inline-flex items-center gap-1.5 whitespace-nowrap text-[12px] font-medium ${toneText[tone]} ${className}`}
      title={description}
    >
      <span className={`h-1.5 w-1.5 shrink-0 rounded-full ${toneDot[tone]}`} aria-hidden="true" />
      {label}
    </span>
  );
};

/** A quieter variant for filters and counts. */
export const ToneChip: React.FC<{ tone: Tone; children: React.ReactNode; className?: string }> = ({
  tone,
  children,
  className = '',
}) => (
  <span
    className={`inline-flex items-center gap-1 rounded px-1.5 py-0.5 text-[11px] font-medium ${toneChip[tone]} ${className}`}
  >
    {children}
  </span>
);

/** Queue-age bands map onto the four semantic tones. */
const agingTone: Record<string, Tone> = {
  fresh: 'neutral',
  steady: 'neutral',
  slow: 'warn',
  stale: 'danger',
};

/** Age of an item in a queue, with a severity band the eye can read at a glance. */
export const AgingTag: React.FC<{ label: string; tone: string; title?: string }> = ({ label, tone, title }) => {
  const resolved = agingTone[tone] ?? (tone as Tone);
  return (
    <span className={`inline-flex items-center gap-1.5 text-[11.5px] font-medium ${toneText[resolved]}`} title={title}>
      <Clock className="h-3 w-3" aria-hidden="true" />
      {label}
    </span>
  );
};

/** Inline notice used for action results and policy explanations. */
export const Notice: React.FC<{
  tone: Tone;
  title?: string;
  children?: React.ReactNode;
  action?: React.ReactNode;
  icon?: LucideIcon;
  live?: boolean;
}> = ({ tone, title, children, action, icon, live = false }) => {
  const Icon = icon ?? toneIcon[tone];
  const surface =
    tone === 'danger'
      ? 'border-danger/25 bg-danger-soft'
      : tone === 'warn'
        ? 'border-warn/25 bg-warn-soft'
        : tone === 'ok'
          ? 'border-ok/25 bg-ok-soft'
          : tone === 'info'
            ? 'border-info/25 bg-info-soft'
            : 'border-line bg-sunken';

  return (
    <div
      className={`flex items-start gap-2.5 rounded-lg border px-3.5 py-2.5 ${surface}`}
      role={live ? (tone === 'danger' ? 'alert' : 'status') : undefined}
    >
      <Icon className={`mt-0.5 h-4 w-4 shrink-0 ${toneText[tone]}`} aria-hidden="true" />
      <div className="min-w-0 flex-1">
        {title && <p className={`text-[12.5px] font-semibold ${toneText[tone]}`}>{title}</p>}
        {children && <div className={`text-[12.5px] leading-relaxed ${tone === 'neutral' ? 'text-muted' : toneText[tone]}`}>{children}</div>}
      </div>
      {action && <div className="shrink-0">{action}</div>}
    </div>
  );
};

export const IntegrityIcon = ShieldAlert;
