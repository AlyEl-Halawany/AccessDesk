import React, { useState } from 'react';
import { useApproveRequest, usePendingApprovals, useRejectRequest } from '../api/hooks';
import type { AccessRequest } from '../api/types';
import { Dialog } from '../components/Dialog';
import { Empty, Kv, Notice, PageHead, RequestStatusBadge, Skeleton } from '../components/kit';
import { useAuth } from '../auth/AuthContext';
import { aging, formatDate, formatRelative } from '../lib/format';
import { useListKeys } from '../shell/useListKeys';
import s from '../styles/ui.module.css';

/** The queue this approver owns, read one record at a time. */
export const ApprovalInboxPage: React.FC = () => {
  const { hasRole } = useAuth();
  const { data, isLoading } = usePendingApprovals(true);
  const approve = useApproveRequest();
  const reject = useRejectRequest();

  const [decision, setDecision] = useState<{ request: AccessRequest; allow: boolean } | null>(null);
  const [note, setNote] = useState('');
  const [error, setError] = useState('');
  const [result, setResult] = useState('');

  const rows = data?.items ?? [];
  const { index, setIndex } = useListKeys(rows.length, (i) => setIndex(i));
  const selected = rows[Math.min(index, Math.max(0, rows.length - 1))];

  const submit = async () => {
    if (!decision) return;
    setError('');
    try {
      if (decision.allow) await approve.mutateAsync({ id: decision.request.id, note });
      else await reject.mutateAsync({ id: decision.request.id, reason: note || 'Rejected without a note.' });
      setResult(
        decision.allow
          ? `Approved ${decision.request.requesterName}'s request for ${decision.request.applicationName}.`
          : `Rejected ${decision.request.requesterName}'s request for ${decision.request.applicationName}.`,
      );
      setDecision(null);
      setNote('');
    } catch (failure) {
      const message = (failure as { response?: { data?: { message?: string } } })?.response?.data?.message;
      setError(message ?? 'The decision did not go through. Try again.');
    }
  };

  const stage = selected?.status === 'PendingManager' ? 'manager' : 'owner';

  return (
    <div className={s.page}>
      <PageHead
        docket={['Governance', hasRole('AppOwner') ? 'Approvals' : 'Approvals']}
        title="Approvals"
        standfirst={
          hasRole('AppOwner')
            ? 'Requests waiting on the application owner. Approving one grants the access until the date set on the request.'
            : 'Requests waiting on you as the manager. Approving sends the request to the application owner.'
        }
        aside={
          <>
            <b>{rows.length} waiting</b>
            <span>oldest {rows.length > 0 ? formatRelative(rows[0].createdAt) : '—'}</span>
          </>
        }
      />

      {result && (
        <div style={{ marginTop: 'var(--s4)' }}>
          <Notice tone="ok" title="Decision recorded">
            {result}
          </Notice>
        </div>
      )}

      <div className={s.split} style={{ paddingTop: 'var(--s4)' }}>
        <div className={s.splitList}>
          {isLoading ? (
            <Skeleton lines={5} />
          ) : rows.length === 0 ? (
            <Empty title="Nothing is waiting on you.">When a request reaches your stage it appears here, oldest first.</Empty>
          ) : (
            <div className={s.list}>
              {rows.map((request, position) => (
                <button
                  key={request.id}
                  type="button"
                  className={`${s.row} ${position === index ? s.rowSelected : ''}`}
                  onClick={() => setIndex(position)}
                  onFocus={() => setIndex(position)}
                  data-testid={`approval-row-${request.id}`}
                >
                  <span className={s.gut}>{position === index ? '▸' : ''}</span>
                  <span className={s.rowMain}>
                    <span className={s.rowName}>
                      <b>{request.requesterName}</b>
                      <i>
                        {request.applicationName} · {request.requestedLevel}
                      </i>
                    </span>
                    <span className={s.rowSub}>{request.justification}</span>
                  </span>
                  <span className={s.rowMeta}>{aging(request.createdAt).label}</span>
                  <span className={s.rowFig}>{request.durationDays} d</span>
                  <span className={s.rowKey}>⏎</span>
                </button>
              ))}
            </div>
          )}
        </div>

        <aside className={s.splitPanel}>
          {selected ? (
            <div className={s.panel} data-testid="approval-panel">
              <p className={`${s.panelEyebrow} ${s.panelEyebrowQuiet}`}>
                <span className={s.dot} aria-hidden="true" />
                Approval · waiting on the {stage}
              </p>
              <h2 className={s.panelTitle}>{selected.requesterName}</h2>
              <p className={s.panelSub}>
                {selected.applicationName} · {selected.requestedLevel} · {selected.durationDays} d
              </p>

              <div className={s.panelRule} />
              <p className={s.panelLabel}>Justification</p>
              <p className={s.panelBody}>{selected.justification}</p>

              <div className={s.panelRule} />
              <Kv
                rows={[
                  ['Status', <RequestStatusBadge status={selected.status} />],
                  ['Submitted', formatRelative(selected.createdAt)],
                  ['Ends', formatDate(new Date(Date.now() + selected.durationDays * 86_400_000).toISOString())],
                ]}
              />

              <div className={s.panelRule} />
              <div className={s.actions}>
                <button
                  type="button"
                  className={`${s.btn} ${s.btnPrimary}`}
                  onClick={() => {
                    setNote('');
                    setError('');
                    setDecision({ request: selected, allow: true });
                  }}
                  data-testid="approve-request"
                >
                  Approve
                </button>
                <button
                  type="button"
                  className={`${s.btn} ${s.btnDanger}`}
                  onClick={() => {
                    setNote('');
                    setError('');
                    setDecision({ request: selected, allow: false });
                  }}
                  data-testid="reject-request"
                >
                  Reject
                </button>
              </div>
              <p className={s.hint} style={{ marginTop: 'var(--s2)' }}>
                {stage === 'manager'
                  ? 'Approving sends it to the application owner, who grants the access.'
                  : 'Approving grants the access until the expiry date on the request.'}
              </p>
            </div>
          ) : (
            <div className={s.panel}>
              <p className={s.labelText}>Record</p>
              <p className={s.panelBody} style={{ marginTop: 'var(--s3)' }}>
                Select a request to read it.
              </p>
            </div>
          )}
        </aside>
      </div>

      <Dialog
        open={decision !== null}
        onClose={() => setDecision(null)}
        title={decision?.allow ? 'Approve request' : 'Reject request'}
        eyebrow={decision?.allow ? 'Recorded against your name' : 'The requester is told why'}
        testId="approval-dialog"
        actions={
          <>
            <button type="button" className={s.btn} onClick={() => setDecision(null)}>
              Cancel
            </button>
            <button
              type="button"
              className={`${s.btn} ${decision?.allow ? s.btnPrimary : s.btnDanger}`}
              onClick={submit}
              disabled={approve.isPending || reject.isPending}
              data-testid="confirm-approval"
            >
              {approve.isPending || reject.isPending ? 'Committing…' : decision?.allow ? 'Approve request' : 'Reject request'}
            </button>
          </>
        }
      >
        <p>
          {decision?.allow
            ? `${decision.request.requesterName} gets ${decision.request.applicationName} · ${decision.request.requestedLevel} until it expires. The decision is written to the audit chain.`
            : 'A rejection closes the request. The reason you give is shown to the requester and written to the audit chain.'}
        </p>
        <label className={s.field}>
          <span className={s.label}>{decision?.allow ? 'Note (optional)' : 'Reason (required)'}</span>
          <textarea
            className={s.textarea}
            value={note}
            onChange={(event) => setNote(event.target.value)}
            placeholder={decision?.allow ? 'Anything the record should carry.' : 'Why this access cannot be granted.'}
            data-testid="approval-note"
          />
        </label>
        {error && <p className={s.error}>{error}</p>}
      </Dialog>
    </div>
  );
};
