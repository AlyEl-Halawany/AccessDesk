import React, { useState } from 'react';
import { ChevronDown, ShieldAlert, ShieldCheck, ShieldQuestion } from 'lucide-react';
import { useAuditIntegrity, useAuditLogs } from '../api/hooks';
import type { AuditLogEntry } from '../api/types';
import { PageHeader } from '../components/PageHeader';
import { Panel } from '../components/Panel';
import { Notice } from '../components/StatusBadge';
import { EmptyState, ErrorState } from '../components/EmptyState';
import { TableSkeleton } from '../components/Skeleton';
import {
  btnSecondary,
  fieldClass,
  hintClass,
  labelClass,
  selectClass,
  tableClass,
  tdClass,
  thClass,
  trStatic,
} from '../components/ui';
import { formatAuditAction, formatDateTime, plural } from '../lib/format';

const ENTITY_TYPES = ['AccessRequest', 'Application', 'ApplicationUser', 'AccessReview', 'SodConflict'];

/** A compact picture of the hash chain: each block links to the one before it. */
const ChainStrip: React.FC<{ records: number; valid: boolean }> = ({ records, valid }) => {
  const blocks = Math.min(14, Math.max(4, records));
  return (
    <div className="flex items-center gap-1" aria-hidden="true">
      {Array.from({ length: blocks }).map((_, index) => (
        <React.Fragment key={index}>
          <span
            className={`h-5 w-3 rounded-[2px] border ${
              valid ? 'border-ok/50 bg-ok/25' : index === blocks - 1 ? 'border-danger/60 bg-danger/30' : 'border-ok/40 bg-ok/15'
            }`}
          />
          {index < blocks - 1 && <span className={`h-px w-2 ${valid ? 'bg-ok/40' : 'bg-line-strong'}`} />}
        </React.Fragment>
      ))}
    </div>
  );
};

const EntryRow: React.FC<{ entry: AuditLogEntry }> = ({ entry }) => {
  const [open, setOpen] = useState(false);
  const panelId = `audit-detail-${entry.id}`;
  const failed = entry.outcome && entry.outcome !== 'Success';

  return (
    <>
      <tr className={trStatic}>
        <td className={`${tdClass} mono text-faint`}>#{entry.sequenceNumber}</td>
        <td className={`${tdClass} whitespace-nowrap text-[12px] text-muted`}>{formatDateTime(entry.timestamp)}</td>
        <td className={`${tdClass} whitespace-nowrap font-medium text-ink`}>{entry.actorName}</td>
        <td className={tdClass}>
          <span className="text-[12.5px] text-ink">{formatAuditAction(entry.action)}</span>
          {failed && <span className="ml-2 rounded bg-danger-soft px-1.5 py-px text-[10.5px] font-medium text-danger">{entry.outcome}</span>}
        </td>
        <td className={`${tdClass} hidden whitespace-nowrap text-[12px] text-ink-soft md:table-cell`}>
          {entry.entityType} <span className="text-muted">#{entry.entityId}</span>
        </td>
        <td className={`${tdClass} text-right`}>
          <button
            type="button"
            className="inline-flex h-7 w-7 items-center justify-center rounded text-muted transition-colors hover:bg-surface hover:text-ink"
            aria-expanded={open}
            aria-controls={panelId}
            aria-label={`${open ? 'Hide' : 'Show'} detail for audit record ${entry.sequenceNumber}`}
            onClick={() => setOpen((value) => !value)}
          >
            <ChevronDown className={`h-4 w-4 transition-transform ${open ? 'rotate-180' : ''}`} aria-hidden="true" />
          </button>
        </td>
      </tr>
      {open && (
        <tr id={panelId} className="bg-sunken/70">
          <td colSpan={6} className="px-4 py-4 sm:px-5">
            <div className="grid gap-4 lg:grid-cols-2">
              <div>
                <p className="text-[11px] font-semibold uppercase tracking-[0.08em] text-faint">What happened</p>
                <p className="mt-1.5 text-[12.5px] leading-relaxed text-ink-soft">{entry.details ?? 'No detail was recorded for this action.'}</p>
                {(entry.oldValues || entry.newValues) && (
                  <p className="mt-2 text-[12px] text-muted">
                    <span className="font-medium text-ink-soft">State change:</span>{' '}
                    <span className="mono">{entry.oldValues ?? '—'}</span> → <span className="mono">{entry.newValues ?? '—'}</span>
                  </p>
                )}
              </div>
              <dl className="space-y-1.5 text-[12px]">
                <div className="flex items-baseline justify-between gap-4">
                  <dt className="text-muted">Correlation</dt>
                  <dd className="mono text-ink-soft">{entry.correlationId ?? '—'}</dd>
                </div>
                <div className="flex items-baseline justify-between gap-4">
                  <dt className="text-muted">Access request</dt>
                  <dd className="text-ink-soft">{entry.accessRequestId ? `#${entry.accessRequestId}` : '—'}</dd>
                </div>
                <div className="flex items-baseline justify-between gap-4">
                  <dt className="shrink-0 text-muted">Previous hash</dt>
                  <dd className="mono truncate text-ink-soft" title={entry.previousHash}>{entry.previousHash.slice(0, 24)}…</dd>
                </div>
                <div className="flex items-baseline justify-between gap-4">
                  <dt className="shrink-0 text-muted">Record hash</dt>
                  <dd className="mono truncate text-ink-soft" title={entry.recordHash}>{entry.recordHash.slice(0, 24)}…</dd>
                </div>
              </dl>
            </div>
          </td>
        </tr>
      )}
    </>
  );
};

export const AuditLogPage: React.FC = () => {
  const [action, setAction] = useState('');
  const [entityType, setEntityType] = useState('');
  const [page, setPage] = useState(1);

  const logs = useAuditLogs({ page, action: action.trim() || undefined, entityType: entityType || undefined });
  const integrity = useAuditIntegrity();

  const entries = logs.data?.items ?? [];
  const total = logs.data?.totalCount ?? 0;
  const filtering = Boolean(action.trim() || entityType);

  return (
    <div className="space-y-5">
      <PageHeader
        eyebrow="Administration"
        title="Audit log"
        description="Append-only record of security-relevant actions. Each record hashes the one before it, so a modified or deleted entry breaks the chain."
        actions={
          <button type="button" className={btnSecondary} onClick={() => void integrity.refetch()} disabled={integrity.isFetching}>
            <ShieldCheck className="h-3.5 w-3.5 text-accent" aria-hidden="true" />
            {integrity.isFetching ? 'Verifying…' : 'Verify hash chain'}
          </button>
        }
        meta={
          <>
            <span>
              {total} {plural(total, 'record')}
            </span>
            <span aria-hidden="true" className="text-line-strong">·</span>
            <span>Newest first</span>
          </>
        }
      />

      <section className="card overflow-hidden" aria-labelledby="integrity-heading">
        <div className="flex flex-col gap-4 p-4 sm:flex-row sm:items-center sm:justify-between sm:p-5">
          <div className="flex items-start gap-3.5">
            <span
              className={`flex h-10 w-10 shrink-0 items-center justify-center rounded-full border ${
                integrity.isLoading
                  ? 'border-line bg-sunken text-muted'
                  : integrity.data?.isValid
                    ? 'border-ok/30 bg-ok-soft text-ok'
                    : 'border-danger/30 bg-danger-soft text-danger'
              }`}
            >
              {integrity.isLoading ? (
                <ShieldQuestion className="h-4 w-4" aria-hidden="true" />
              ) : integrity.data?.isValid ? (
                <ShieldCheck className="h-4 w-4" aria-hidden="true" />
              ) : (
                <ShieldAlert className="h-4 w-4" aria-hidden="true" />
              )}
            </span>
            <div>
              <h2 id="integrity-heading" className="text-[14px] font-semibold text-ink">
                {integrity.isLoading
                  ? 'Checking the hash chain'
                  : integrity.data?.isValid
                    ? 'Chain intact'
                    : 'Integrity violation'}
              </h2>
              <p className="mt-0.5 max-w-[70ch] text-[12.5px] leading-relaxed text-muted">
                {integrity.isLoading
                  ? 'Walking every record from the first to the last.'
                  : integrity.data?.isValid
                    ? `All ${integrity.data.totalRecords} records link to their predecessor. No entry has been altered, removed, or reordered.`
                    : integrity.data
                      ? `The chain breaks at sequence #${integrity.data.brokenAtSequenceNumber}: ${integrity.data.reason}. Treat everything after that point as unverified.`
                      : 'Verification did not return a result. Try again.'}
              </p>
            </div>
          </div>
          {integrity.data && (
            <div className="shrink-0 text-right">
              <ChainStrip records={integrity.data.totalRecords} valid={integrity.data.isValid} />
              <p className="mt-1.5 text-[11px] text-muted">SHA-256 linked · {integrity.data.totalRecords} records</p>
            </div>
          )}
        </div>
        {integrity.isError && (
          <div className="border-t border-line px-4 py-2.5 sm:px-5">
            <Notice tone="danger" title="Verification could not run">
              The integrity endpoint did not respond. This is not evidence of tampering; it is a failed check.
            </Notice>
          </div>
        )}
      </section>

      <Panel flush>
        <div className="flex flex-col gap-3 border-b border-line px-4 py-3 sm:flex-row sm:items-end sm:px-5">
          <div className="flex-1">
            <label htmlFor="audit-action" className={labelClass}>
              Action contains
            </label>
            <input
              id="audit-action"
              value={action}
              onChange={(event) => {
                setAction(event.target.value);
                setPage(1);
              }}
              placeholder="Approved, Leaver, Review…"
              className={`${fieldClass} mt-1.5`}
              aria-describedby="audit-action-hint"
            />
            <p id="audit-action-hint" className={`mt-1.5 ${hintClass}`}>
              Matches any part of the recorded action name.
            </p>
          </div>
          <div className="sm:w-56">
            <label htmlFor="audit-entity" className={labelClass}>
              Entity type
            </label>
            <select
              id="audit-entity"
              value={entityType}
              onChange={(event) => {
                setEntityType(event.target.value);
                setPage(1);
              }}
              className={`${selectClass} mt-1.5`}
            >
              <option value="">All entity types</option>
              {ENTITY_TYPES.map((type) => (
                <option key={type} value={type}>
                  {type}
                </option>
              ))}
            </select>
          </div>
        </div>

        {logs.isLoading ? (
          <TableSkeleton columns={6} rows={6} label="Loading audit records" />
        ) : logs.isError ? (
          <ErrorState
            title="Audit records could not load"
            description="The governance service did not respond. The audit log itself is append-only and unchanged."
            onRetry={() => void logs.refetch()}
            retrying={logs.isFetching}
          />
        ) : entries.length === 0 ? (
          filtering ? (
            <EmptyState
              icon={ShieldQuestion}
              title="No records match these filters"
              description="The audit log has records, just none that match this action and entity type. Widen the filter to see more."
              action={
                <button
                  type="button"
                  className={btnSecondary}
                  onClick={() => {
                    setAction('');
                    setEntityType('');
                    setPage(1);
                  }}
                >
                  Clear filters
                </button>
              }
            />
          ) : (
            <EmptyState
              icon={ShieldQuestion}
              title="No audit records yet"
              description="Records appear as soon as someone submits a request, an approver decides, or a lifecycle event is processed."
            />
          )
        ) : (
          <div className="scroll-x">
            <table className={tableClass}>
              <caption className="sr-only">Audit records, newest first. Expand a row for the full record and hashes.</caption>
              <thead>
                <tr>
                  <th scope="col" className={thClass}>Seq</th>
                  <th scope="col" className={thClass}>Time</th>
                  <th scope="col" className={thClass}>Actor</th>
                  <th scope="col" className={thClass}>Action</th>
                  <th scope="col" className={`${thClass} hidden md:table-cell`}>Entity</th>
                  <th scope="col" className={`${thClass} w-24 text-right`}>
                    <span className="sr-only">Detail</span>
                  </th>
                </tr>
              </thead>
              <tbody>
                {entries.map((entry) => (
                  <EntryRow key={entry.id} entry={entry} />
                ))}
              </tbody>
            </table>
          </div>
        )}

        {logs.data && logs.data.totalCount > logs.data.pageSize && (
          <div className="flex flex-wrap items-center justify-between gap-3 border-t border-line px-4 py-2.5 sm:px-5">
            <p className="text-[12px] text-muted">
              Page {logs.data.page} of {Math.ceil(logs.data.totalCount / logs.data.pageSize)} · {logs.data.totalCount} records
            </p>
            <div className="flex gap-2">
              <button type="button" disabled={page <= 1} onClick={() => setPage((value) => value - 1)} className={btnSecondary}>
                Previous
              </button>
              <button
                type="button"
                disabled={page * logs.data.pageSize >= logs.data.totalCount}
                onClick={() => setPage((value) => value + 1)}
                className={btnSecondary}
              >
                Next
              </button>
            </div>
          </div>
        )}
      </Panel>

      <p className="text-[11.5px] text-muted">
        Records cannot be edited or deleted from this screen. Verification walks the append-only store from the first
        record to the last and reports the first sequence number whose hash no longer matches.
      </p>
    </div>
  );
};
