/** Date, number and label formatting shared by every screen. */

const DAY = 86_400_000;

const dateFmt = new Intl.DateTimeFormat('en-GB', {
  day: 'numeric',
  month: 'short',
  year: 'numeric',
});
const dateTimeFmt = new Intl.DateTimeFormat('en-GB', {
  day: 'numeric',
  month: 'short',
  year: 'numeric',
  hour: '2-digit',
  minute: '2-digit',
  hour12: false,
});
const timeFmt = new Intl.DateTimeFormat('en-GB', { hour: '2-digit', minute: '2-digit', hour12: false });
const weekdayFmt = new Intl.DateTimeFormat('en-GB', { weekday: 'long', day: 'numeric', month: 'long' });

export const formatDate = (value?: string | null) => (value ? dateFmt.format(new Date(value)) : '—');
export const formatDateTime = (value?: string | null) => (value ? dateTimeFmt.format(new Date(value)) : '—');
export const formatTime = (value?: string | null) => (value ? timeFmt.format(new Date(value)) : '—');
export const formatLongDate = (value: Date) => weekdayFmt.format(value);

/** Whole days from now until `value`. Negative when the date has passed. */
export function daysUntil(value?: string | null): number | null {
  if (!value) return null;
  return Math.ceil((new Date(value).getTime() - Date.now()) / DAY);
}

/** Hours elapsed since `value`. */
export function hoursSince(value?: string | null): number | null {
  if (!value) return null;
  return (Date.now() - new Date(value).getTime()) / 3_600_000;
}

export function formatRelative(value?: string | null): string {
  if (!value) return '—';
  const diffMs = new Date(value).getTime() - Date.now();
  const past = diffMs < 0;
  const mins = Math.round(Math.abs(diffMs) / 60_000);
  if (mins < 2) return past ? 'just now' : 'in a moment';
  if (mins < 60) return past ? `${mins} min ago` : `in ${mins} min`;
  const hours = Math.round(mins / 60);
  if (hours < 24) return past ? `${hours} h ago` : `in ${hours} h`;
  const days = Math.round(hours / 24);
  if (days < 31) return past ? `${days} d ago` : `in ${days} d`;
  const months = Math.round(days / 30);
  return past ? `${months} mo ago` : `in ${months} mo`;
}

export function formatHours(hours?: number | null): string {
  if (hours == null) return '—';
  if (hours < 1) return `${Math.round(hours * 60)} min`;
  if (hours < 48) return `${hours.toFixed(hours < 10 ? 1 : 0)} h`;
  return `${(hours / 24).toFixed(1)} d`;
}

export type AgingTone = 'fresh' | 'steady' | 'slow' | 'stale';

/** Age of an item sitting in a queue, in hours, with a severity band. */
export function aging(createdAt: string): { hours: number; label: string; tone: AgingTone } {
  const hours = hoursSince(createdAt) ?? 0;
  if (hours < 24) return { hours, label: `${Math.max(1, Math.round(hours))} h in queue`, tone: 'fresh' };
  const days = Math.floor(hours / 24);
  if (days < 3) return { hours, label: `${days} d in queue`, tone: 'steady' };
  if (days < 7) return { hours, label: `${days} d in queue`, tone: 'slow' };
  return { hours, label: `${days} d in queue`, tone: 'stale' };
}

/** Expiry countdown band used by grants and expiry lists. */
export function expiryTone(days: number | null): AgingTone {
  if (days == null) return 'steady';
  if (days <= 2) return 'stale';
  if (days <= 7) return 'slow';
  if (days <= 30) return 'steady';
  return 'fresh';
}

/** Compact days-remaining figure for the right-hand column of a row. */
export function leftLabel(days: number | null): string {
  if (days == null) return 'No expiry';
  if (days < 0) return `${Math.abs(days)} d over`;
  if (days === 0) return 'Today';
  return `${days} d left`;
}

export function expiryLabel(days: number | null): string {
  if (days == null) return 'No expiry';
  if (days < 0) return `Expired ${Math.abs(days)} d ago`;
  if (days === 0) return 'Expires today';
  if (days === 1) return 'Expires tomorrow';
  return `Expires in ${days} d`;
}

export function initials(name?: string | null): string {
  if (!name) return '—';
  return name
    .split(' ')
    .filter(Boolean)
    .slice(0, 2)
    .map((part) => part[0]?.toUpperCase())
    .join('');
}

export function plural(count: number, singular: string, pluralForm?: string): string {
  return count === 1 ? singular : (pluralForm ?? `${singular}s`);
}

/** "PendingOwner" -> "Pending owner"; "AccessRequest" -> "Access request". */
export function humanize(value: string): string {
  const spaced = value
    .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .replace(/[._]/g, ' ');
  return spaced.charAt(0).toUpperCase() + spaced.slice(1).toLowerCase();
}

/** Audit actions arrive as "AccessRequest.ApprovedByOwner". */
export function formatAuditAction(action: string): string {
  return action
    .replace(/\./g, ' · ')
    .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .replace(/\s+/g, ' ')
    .trim();
}

export function shortHash(hash?: string | null, length = 12): string {
  if (!hash) return '—';
  return `${hash.slice(0, length)}…`;
}

export function greeting(date = new Date()): string {
  const hour = date.getHours();
  if (hour < 12) return 'Good morning';
  if (hour < 18) return 'Good afternoon';
  return 'Good evening';
}

export function firstName(fullName?: string | null): string {
  return fullName?.split(' ')[0] ?? '';
}

/** Requests that are still moving through the approval workflow. */
export const IN_FLIGHT_STATUSES = ['PendingManager', 'PendingOwner', 'FlaggedForReview'] as const;

export function isInFlight(status: string): boolean {
  return (IN_FLIGHT_STATUSES as readonly string[]).includes(status);
}
