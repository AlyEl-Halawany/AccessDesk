import React from 'react';
import type { AuditLogEntry, RequestStatus } from '../api/types';
import { formatRelative } from '../lib/format';
import s from '../styles/ui.module.css';

/* ------------------------------------------------------------------ head */

export const PageHead: React.FC<{
  docket: string[];
  title: string;
  standfirst?: React.ReactNode;
  aside?: React.ReactNode;
}> = ({ docket, title, standfirst, aside }) => (
  <header className={s.pageHead}>
    <div>
      <p className={s.docket}>
        {docket.map((part) => (
          <span key={part}>{part}</span>
        ))}
      </p>
      <h1 className={s.title}>{title}</h1>
      {standfirst && <p className={s.standfirst}>{standfirst}</p>}
    </div>
    {aside && <div className={s.pageHeadAside}>{aside}</div>}
  </header>
);

/* --------------------------------------------------------------- section */

export const SectionHead: React.FC<{ title: string; count?: number | string; action?: React.ReactNode }> = ({
  title,
  count,
  action,
}) => (
  <div className={s.sectionHead}>
    <h2 className={s.sectionTitle}>{title}</h2>
    {count !== undefined && <span className={s.sectionCount}>{count}</span>}
    <span className={s.sectionRule} aria-hidden="true" />
    {action}
  </div>
);

/* ---------------------------------------------------------------- badges */

type Tone = 'neutral' | 'ok' | 'warn' | 'alert';

export const Badge: React.FC<{ tone?: Tone; children: React.ReactNode }> = ({ tone = 'neutral', children }) => (
  <span
    className={`${s.badge} ${tone === 'ok' ? s.badgeOk : tone === 'warn' ? s.badgeWarn : tone === 'alert' ? s.badgeAlert : ''}`}
  >
    {children}
  </span>
);

const STATUS: Record<RequestStatus, { label: string; tone: Tone }> = {
  PendingManager: { label: 'With manager', tone: 'neutral' },
  PendingOwner: { label: 'With owner', tone: 'neutral' },
  Approved: { label: 'Active', tone: 'ok' },
  Rejected: { label: 'Rejected', tone: 'alert' },
  Cancelled: { label: 'Cancelled', tone: 'neutral' },
  Expired: { label: 'Expired', tone: 'neutral' },
  FlaggedForReview: { label: 'Conflict', tone: 'alert' },
};

export const statusLabel = (status: RequestStatus) => STATUS[status]?.label ?? status;
export const statusTone = (status: RequestStatus): Tone => STATUS[status]?.tone ?? 'neutral';

export const RequestStatusBadge: React.FC<{ status: RequestStatus }> = ({ status }) => (
  <Badge tone={statusTone(status)}>{statusLabel(status)}</Badge>
);

/* ----------------------------------------------------------------- meter */

export const Meter: React.FC<{ value: number; total: number; tone?: 'neutral' | 'ok' | 'warn' | 'alert' }> = ({
  value,
  total,
  tone = 'neutral',
}) => {
  const pct = total > 0 ? Math.max(0, Math.min(100, Math.round((value / total) * 100))) : 0;
  return (
    <span
      className={`${s.meter} ${tone === 'ok' ? s.meterOk : tone === 'warn' ? s.meterWarn : tone === 'alert' ? s.meterAlert : ''}`}
      role="img"
      aria-label={`${pct}% complete`}
    >
      <span className={s.meterTrack}>
        <span className={s.meterFill} style={{ width: `${pct}%` }} />
      </span>
    </span>
  );
};

/* ---------------------------------------------------------------- notice */

export const Notice: React.FC<{ tone?: 'ok' | 'warn' | 'alert' | 'neutral'; title: string; children?: React.ReactNode }> = ({
  tone = 'neutral',
  title,
  children,
}) => (
  <div
    className={`${s.notice} ${tone === 'ok' ? s.noticeOk : tone === 'warn' ? s.noticeWarn : tone === 'alert' ? s.noticeAlert : ''}`}
    role={tone === 'alert' ? 'alert' : undefined}
  >
    <p className={s.noticeTitle}>{title}</p>
    {children && <p className={s.noticeBody}>{children}</p>}
  </div>
);

/* ----------------------------------------------------------------- empty */

export const Empty: React.FC<{ title: string; children?: React.ReactNode; action?: React.ReactNode }> = ({
  title,
  children,
  action,
}) => (
  <div className={s.empty}>
    <p className={s.emptyTitle}>{title}</p>
    {children && <p className={s.emptyBody}>{children}</p>}
    {action}
  </div>
);

/* -------------------------------------------------------------- skeleton */

export const Skeleton: React.FC<{ lines?: number }> = ({ lines = 3 }) => (
  <div className={s.stack} aria-hidden="true">
    {Array.from({ length: lines }).map((_, index) => (
      <div key={index} className={s.skeleton} style={{ width: `${90 - index * 12}%` }} />
    ))}
  </div>
);

/* ------------------------------------------------------------------ seal */

export const Seal: React.FC<{ records: number; range?: string }> = ({ records, range }) => (
  <span className={s.seal}>
    Chain verified <b>{records} records</b> {range && <span>· {range}</span>}
  </span>
);

/* -------------------------------------------------------------------- kv */

export const Kv: React.FC<{ rows: [string, React.ReactNode][] }> = ({ rows }) => (
  <dl className={s.kv}>
    {rows.map(([key, value]) => (
      <div key={key} className={s.kvRow}>
        <dt className={s.kvKey}>{key}</dt>
        <span className={s.kvLeader} aria-hidden="true" />
        <dd className={s.kvValue}>{value}</dd>
      </div>
    ))}
  </dl>
);

/* ----------------------------------------------------------------- chain */

export const ChainRows: React.FC<{ entries: AuditLogEntry[]; limit?: number }> = ({ entries, limit = 5 }) => (
  <div className={s.chain}>
    {entries.slice(0, limit).map((entry) => (
      <div key={entry.id} className={s.chainRow}>
        <span className={s.chainSeq}>#{entry.sequenceNumber}</span>
        <span className={s.chainAction}>{entry.action.replace(/\s·\s/g, ' · ')}</span>
        <span className={s.chainTime}>{formatRelative(entry.timestamp)}</span>
      </div>
    ))}
  </div>
);
