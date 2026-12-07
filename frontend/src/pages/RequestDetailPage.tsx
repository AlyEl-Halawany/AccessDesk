import React, { useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router-dom';
import { useCancelRequest, useRequest } from '../api/hooks';
import { Badge, Empty, Kv, Notice, PageHead, RequestStatusBadge, SectionHead, Skeleton, statusLabel } from '../components/kit';
import { daysUntil, expiryLabel, formatDate, formatDateTime, formatRelative } from '../lib/format';
import s from '../styles/ui.module.css';

/** One request, read as a record: what was asked, who decided, when it ends. */
export const RequestDetailPage: React.FC = () => {
  const { id } = useParams();
  const navigate = useNavigate();
  const requestId = Number(id);
  const { data: request, isLoading, isError } = useRequest(Number.isFinite(requestId) ? requestId : null);
  const cancel = useCancelRequest();
  const [error, setError] = useState('');

  if (isLoading) {
    return (
      <div className={s.page}>
        <PageHead docket={['My work', 'Request']} title="Reading the record" />
        <div style={{ paddingTop: 'var(--s5)' }}>
          <Skeleton lines={6} />
        </div>
      </div>
    );
  }

  if (isError || !request) {
    return (
      <div className={s.page}>
        <PageHead docket={['My work', 'Request']} title="Request not found" />
        <div style={{ marginTop: 'var(--s5)' }}>
          <Empty title="This request is not on the record." action={<Link className={s.sectionAction} to="/requests">All my requests</Link>}>
            It may have been removed, or the link may belong to another account.
          </Empty>
        </div>
      </div>
    );
  }

  const inFlight = ['PendingManager', 'PendingOwner', 'FlaggedForReview'].includes(request.status);
  const days = daysUntil(request.expiresAt);

  return (
    <div className={s.page}>
      <PageHead
        docket={['My work', 'Request', `#${request.id}`]}
        title={request.applicationName}
        standfirst={request.justification}
        aside={
          <>
            <b data-testid="request-status">{statusLabel(request.status)}</b>
            <span>submitted {formatRelative(request.createdAt)}</span>
          </>
        }
      />

      <div className={s.split} style={{ paddingTop: 'var(--s5)' }}>
        <div className={s.splitList}>
          <section className={s.sectionFlush}>
            <SectionHead title="Record" count={`#${request.id}`} />
            <Kv
              rows={[
                ['Level', request.requestedLevel],
                ['Term', `${request.durationDays} days`],
                ['Submitted', formatDateTime(request.createdAt)],
                ['Manager decision', request.managerDecisionAt ? `${request.managerApproverName} · ${formatDateTime(request.managerDecisionAt)}` : '—'],
                ['Owner decision', request.ownerDecisionAt ? `${request.ownerApproverName} · ${formatDateTime(request.ownerDecisionAt)}` : '—'],
                ['Granted', formatDateTime(request.accessGrantedAt)],
                ['Expires', request.expiresAt ? `${formatDate(request.expiresAt)} · ${expiryLabel(days)}` : '—'],
              ]}
            />
          </section>

          <section className={s.section}>
            <SectionHead title="Path" />
            <div className={s.pathList}>
              <div className={`${s.pathItem} ${s.pathDone}`}>
                <span className={s.pathDot} />
                <span>Submitted</span>
                <span className={s.pathTime}>{formatRelative(request.createdAt)}</span>
              </div>
              <div className={`${s.pathItem} ${request.managerDecisionAt ? s.pathDone : inFlight ? s.pathNow : s.pathItem}`}>
                <span className={s.pathDot} />
                <span>Manager decision</span>
                <span className={s.pathTime}>{request.managerDecisionAt ? formatRelative(request.managerDecisionAt) : 'waiting'}</span>
              </div>
              <div className={`${s.pathItem} ${request.ownerDecisionAt ? s.pathDone : request.managerDecisionAt ? s.pathNow : ''}`}>
                <span className={s.pathDot} />
                <span>Owner decision</span>
                <span className={s.pathTime}>{request.ownerDecisionAt ? formatRelative(request.ownerDecisionAt) : request.managerDecisionAt ? 'waiting' : '—'}</span>
              </div>
              {request.accessGrantedAt && (
                <div className={`${s.pathItem} ${s.pathDone}`}>
                  <span className={s.pathDot} />
                  <span>Access granted</span>
                  <span className={s.pathTime}>{formatRelative(request.accessGrantedAt)}</span>
                </div>
              )}
            </div>
          </section>

          {request.rejectionReason && (
            <section className={s.section}>
              <SectionHead title="Why it was rejected" />
              <p className={s.panelBody}>{request.rejectionReason}</p>
            </section>
          )}
        </div>

        <aside className={s.splitPanel}>
          <div className={s.panel}>
            <p className={`${s.panelEyebrow} ${inFlight ? '' : s.panelEyebrowQuiet}`}>
              <span className={s.dot} aria-hidden="true" />
              {statusLabel(request.status)}
            </p>
            <h2 className={s.panelTitle}>{request.applicationName}</h2>
            <p className={s.panelSub}>
              {request.requestedLevel} · {request.durationDays} day term
            </p>

            <div className={s.panelRule} />
            <p className={s.panelLabel}>Status</p>
            <div className={s.actions}>
              <RequestStatusBadge status={request.status} />
              {request.hasSodConflict && <Badge tone="alert">SoD conflict</Badge>}
              {request.expiresAt && <Badge tone={days !== null && days <= 7 ? 'warn' : 'neutral'}>{expiryLabel(days)}</Badge>}
            </div>

            {error && (
              <div style={{ marginTop: 'var(--s3)' }}>
                <Notice tone="alert" title="Not cancelled">
                  {error}
                </Notice>
              </div>
            )}

            <div className={s.panelFoot}>
              <div className={s.actions}>
                {inFlight && (
                  <button
                    type="button"
                    className={`${s.btn} ${s.btnDanger}`}
                    onClick={async () => {
                      setError('');
                      try {
                        await cancel.mutateAsync(request.id);
                        navigate('/requests');
                      } catch {
                        setError('The request could not be cancelled. Try again.');
                      }
                    }}
                    disabled={cancel.isPending}
                    data-testid="cancel-request"
                  >
                    {cancel.isPending ? 'Cancelling…' : 'Cancel request'}
                  </button>
                )}
                <Link className={s.btn} to="/requests">
                  Back to requests
                </Link>
              </div>
            </div>
          </div>
        </aside>
      </div>
    </div>
  );
};
