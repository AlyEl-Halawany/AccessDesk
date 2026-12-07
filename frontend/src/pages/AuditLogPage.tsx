import React, { useState } from 'react';
import { useAuditIntegrity, useAuditLogs } from '../api/hooks';
import { Empty, Kv, Notice, PageHead, Seal, SectionHead, Skeleton } from '../components/kit';
import { formatAuditAction, formatDateTime, formatRelative, shortHash } from '../lib/format';
import { useListKeys } from '../shell/useListKeys';
import s from '../styles/ui.module.css';

const ENTITIES = ['AccessRequest', 'AccessReview', 'User', 'Application', 'SodRule'];

/** The append-only record, and the proof that nobody has edited it. */
export const AuditLogPage: React.FC = () => {
  const [page, setPage] = useState(1);
  const [action, setAction] = useState('');
  const [entityType, setEntityType] = useState('');
  const [verifiedAt, setVerifiedAt] = useState<string>('');

  const { data, isLoading } = useAuditLogs({ page, pageSize: 20, action: action || undefined, entityType: entityType || undefined });
  const integrity = useAuditIntegrity(true);

  const rows = data?.items ?? [];
  const { index, setIndex } = useListKeys(rows.length, (i) => setIndex(i));
  const selected = rows[Math.min(index, Math.max(0, rows.length - 1))];

  const verify = async () => {
    const result = await integrity.refetch();
    if (result.data?.isValid) {
      setVerifiedAt(new Date().toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' }));
    }
  };

  return (
    <div className={s.page}>
      <PageHead
        docket={['Administration', 'Audit log']}
        title="Audit log"
        standfirst="Every decision, revocation and administrative change, in sequence. Each record hashes the one before it, so a changed entry breaks the chain."
        aside={
          <>
            <b>{integrity.data?.totalRecords ?? 0} records</b>
            <span>{integrity.data?.isValid ? 'chain intact' : 'chain broken'}</span>
          </>
        }
      />

      <div className={s.inline} style={{ gap: 'var(--s4)', padding: 'var(--s4) 0', flexWrap: 'wrap' }}>
        {integrity.data?.isValid ? (
          <span className={s.inline} style={{ gap: 'var(--s3)' }} data-testid="chain-status">
            <Seal records={integrity.data.totalRecords} />
            <span className={s.ok} style={{ fontSize: 'var(--fs-small)' }}>
              Chain intact{verifiedAt ? ` · verified at ${verifiedAt}` : ''}
            </span>
          </span>
        ) : integrity.data ? (
          <Notice tone="alert" title="Chain broken">
            Record #{integrity.data.brokenAtSequenceNumber}: {integrity.data.reason}
          </Notice>
        ) : null}
        <span className={s.spacer} />
        <button type="button" className={`${s.btn} ${s.btnSmall}`} onClick={verify} disabled={integrity.isFetching} data-testid="verify-chain">
          {integrity.isFetching ? 'Verifying…' : 'Verify chain'}
        </button>
      </div>

      <div className={s.inline} style={{ gap: 'var(--s2)', paddingBottom: 'var(--s3)', flexWrap: 'wrap' }}>
        <input
          className={s.input}
          style={{ maxWidth: 260 }}
          placeholder="Filter by action"
          value={action}
          onChange={(event) => {
            setPage(1);
            setAction(event.target.value);
          }}
          aria-label="Filter by action"
          data-testid="audit-filter"
        />
        <select
          className={s.select}
          style={{ maxWidth: 200 }}
          value={entityType}
          onChange={(event) => {
            setPage(1);
            setEntityType(event.target.value);
          }}
          aria-label="Filter by entity"
        >
          <option value="">Every entity</option>
          {ENTITIES.map((entity) => (
            <option key={entity} value={entity}>
              {entity}
            </option>
          ))}
        </select>
        <span className={s.spacer} />
        <span className={s.labelText}>
          page {data?.page ?? 1} of {Math.max(1, Math.ceil((data?.totalCount ?? 0) / (data?.pageSize ?? 50)))}
        </span>
        <button type="button" className={`${s.btn} ${s.btnSmall}`} onClick={() => setPage((p) => Math.max(1, p - 1))} disabled={page <= 1}>
          Previous
        </button>
        <button
          type="button"
          className={`${s.btn} ${s.btnSmall}`}
          onClick={() => setPage((p) => p + 1)}
          disabled={(data?.totalCount ?? 0) <= page * (data?.pageSize ?? 50)}
        >
          Next
        </button>
      </div>

      <div className={s.split}>
        <div className={s.splitList}>
          {isLoading ? (
            <Skeleton lines={8} />
          ) : rows.length === 0 ? (
            <Empty title="No record matches.">Clear the filter to read the chain from the start.</Empty>
          ) : (
            <table className={s.table}>
              <thead>
                <tr>
                  <th className={s.th} style={{ width: 64 }}>
                    Seq
                  </th>
                  <th className={s.th}>Action</th>
                  <th className={s.th}>Actor</th>
                  <th className={s.th}>Entity</th>
                  <th className={s.th} style={{ textAlign: 'right' }}>
                    When
                  </th>
                </tr>
              </thead>
              <tbody>
                {rows.map((entry, position) => (
                  <tr
                    key={entry.id}
                    className={`${s.tr} ${position === index ? s.trSelected : ''}`}
                    onClick={() => setIndex(position)}
                    onMouseEnter={() => setIndex(position)}
                    tabIndex={0}
                    onFocus={() => setIndex(position)}
                    style={{ cursor: 'pointer' }}
                    data-testid={`audit-row-${entry.sequenceNumber}`}
                  >
                    <td className={`${s.td} ${s.tdNum}`}>#{entry.sequenceNumber}</td>
                    <td className={`${s.td} ${s.tdName}`}>{formatAuditAction(entry.action)}</td>
                    <td className={s.td}>{entry.actorName}</td>
                    <td className={s.td}>
                      {entry.entityType} {entry.entityId}
                    </td>
                    <td className={`${s.td} ${s.tdNum}`}>{formatRelative(entry.timestamp)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
        </div>

        <aside className={s.splitPanel}>
          {selected ? (
            <div className={s.panel} data-testid="audit-panel">
              <p className={`${s.panelEyebrow} ${s.panelEyebrowQuiet}`}>
                <span className={s.dot} aria-hidden="true" />
                Record · #{selected.sequenceNumber}
              </p>
              <h2 className={s.panelTitle}>{formatAuditAction(selected.action)}</h2>
              <p className={s.panelSub}>
                {selected.actorName} · {formatDateTime(selected.timestamp)}
              </p>

              <div className={s.panelRule} />
              <Kv
                rows={[
                  ['Entity', `${selected.entityType} ${selected.entityId}`],
                  ['Outcome', selected.outcome],
                  ['Request', selected.accessRequestId ? `#${selected.accessRequestId}` : '—'],
                  ['Correlation', shortHash(selected.correlationId, 10)],
                ]}
              />

              <div className={s.panelRule} />
              <p className={s.panelLabel}>Hash</p>
              <div className={s.stackTight}>
                <p className={s.mono} style={{ wordBreak: 'break-all', color: 'var(--muted)' }}>
                  {selected.recordHash}
                </p>
                <p className={s.labelText} style={{ marginTop: 6 }}>
                  Previous
                </p>
                <p className={s.mono} style={{ wordBreak: 'break-all', color: 'var(--faint)' }}>
                  {selected.previousHash}
                </p>
              </div>

              {selected.details && (
                <>
                  <div className={s.panelRule} />
                  <p className={s.panelLabel}>Detail</p>
                  <p className={s.panelBody}>{selected.details}</p>
                </>
              )}
            </div>
          ) : (
            <div className={s.panel}>
              <p className={s.labelText}>Record</p>
              <p className={s.panelBody} style={{ marginTop: 'var(--s3)' }}>
                Select a record to read its hashes.
              </p>
            </div>
          )}
        </aside>
      </div>

      <div style={{ marginTop: 'var(--s5)' }}>
        <SectionHead title="What the chain proves" />
        <p className={s.hint} style={{ maxWidth: '70ch' }}>
          Each record stores the hash of the one before it. Verifying recomputes every hash in order: if a single field of a single
          record were edited, the recomputation would stop matching at that sequence number.
        </p>
      </div>
    </div>
  );
};
