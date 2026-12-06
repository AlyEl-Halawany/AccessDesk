import React, { useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import { useAuth } from '../auth/AuthContext';
import { Check, ChevronDown, Inbox, X } from 'lucide-react';
import { useApproveRequest, usePendingApprovals, useRejectRequest } from '../api/hooks';
import type { AccessRequest } from '../api/types';
import { PageHeader } from '../components/PageHeader';
import { Panel } from '../components/Panel';
import { Dialog } from '../components/Overlay';
import { StatusBadge, AgingTag, Notice } from '../components/StatusBadge';
import { EmptyState, ErrorState } from '../components/EmptyState';
import { ListSkeleton } from '../components/Skeleton';
import { StageTimeline } from '../components/StageTimeline';
import { Tabs, TabPanel } from '../components/Tabs';
import {
  btnApprove,
  btnGhost,
  btnPrimary,
  btnReject,
  btnSecondary,
  labelClass,
  textareaClass,
} from '../components/ui';
import { aging, formatDateTime, formatRelative, plural } from '../lib/format';

type Decision = { kind: 'approve' | 'reject'; request: AccessRequest } | null;

const RequestCard: React.FC<{
  request: AccessRequest;
  onDecide: (decision: Decision) => void;
  busy: boolean;
}> = ({ request, onDecide, busy }) => {
  const [expanded, setExpanded] = useState(false);
  const age = aging(request.createdAt);
  const detailsId = `details-${request.id}`;

  return (
    <li className="border-b border-line last:border-0">
      <div className="flex flex-col gap-3 px-4 py-4 sm:flex-row sm:items-start sm:justify-between sm:gap-6 sm:px-5">
        <div className="min-w-0 flex-1">
          <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
            <p className="text-[13.5px] font-medium text-ink">{request.requesterName}</p>
            <span className="text-line-strong" aria-hidden="true">
              →
            </span>
            <p className="text-[13.5px] font-medium text-ink">{request.applicationName}</p>
            <span className="rounded bg-sunken px-1.5 py-0.5 text-[11px] font-medium text-ink-soft">
              {request.requestedLevel} · {request.durationDays} d
            </span>
            <StatusBadge status={request.status} />
          </div>

          <p className="mt-1.5 max-w-[70ch] text-[12.5px] leading-relaxed text-ink-soft">{request.justification}</p>

          <div className="mt-2 flex flex-wrap items-center gap-x-3 gap-y-1 text-[11.5px] text-muted">
            <AgingTag label={age.label} tone={age.tone} title={`Submitted ${formatDateTime(request.createdAt)}`} />
            <span aria-hidden="true" className="text-line-strong">
              ·
            </span>
            <span>Submitted {formatRelative(request.createdAt)}</span>
            {request.managerDecisionAt && (
              <>
                <span aria-hidden="true" className="text-line-strong">
                  ·
                </span>
                <span>Manager approved {formatRelative(request.managerDecisionAt)}</span>
              </>
            )}
            {request.hasSodConflict && (
              <>
                <span aria-hidden="true" className="text-line-strong">
                  ·
                </span>
                <span className="font-medium text-danger">SoD conflict on file</span>
              </>
            )}
          </div>

          <button
            type="button"
            onClick={() => setExpanded((value) => !value)}
            aria-expanded={expanded}
            aria-controls={detailsId}
            className="mt-2 inline-flex items-center gap-1 text-[12px] font-medium text-accent hover:underline"
          >
            <ChevronDown className={`h-3.5 w-3.5 transition-transform ${expanded ? 'rotate-180' : ''}`} aria-hidden="true" />
            {expanded ? 'Hide request detail' : 'Request detail'}
          </button>
        </div>

        <div className="flex shrink-0 items-center gap-2">
          <button type="button" disabled={busy} onClick={() => onDecide({ kind: 'approve', request })} className={btnApprove}>
            <Check className="h-3.5 w-3.5" aria-hidden="true" />
            Approve
          </button>
          <button type="button" disabled={busy} onClick={() => onDecide({ kind: 'reject', request })} className={btnReject}>
            <X className="h-3.5 w-3.5" aria-hidden="true" />
            Reject
          </button>
        </div>
      </div>

      {expanded && (
        <div id={detailsId} className="border-t border-line bg-sunken/60 px-4 py-4 sm:px-5">
          <p className="mb-3 text-[11px] font-semibold uppercase tracking-[0.08em] text-faint">Approval path</p>
          <StageTimeline request={request} />
          <dl className="mt-4 grid grid-cols-2 gap-x-6 gap-y-2 text-[12px] sm:grid-cols-4">
            <div>
              <dt className="text-muted">Request</dt>
              <dd className="mono text-ink-soft">#{request.id}</dd>
            </div>
            <div>
              <dt className="text-muted">Duration</dt>
              <dd className="text-ink-soft">{request.durationDays} days</dd>
            </div>
            <div>
              <dt className="text-muted">Manager</dt>
              <dd className="text-ink-soft">{request.managerApproverName ?? 'Not decided'}</dd>
            </div>
            <div>
              <dt className="text-muted">Owner</dt>
              <dd className="text-ink-soft">{request.ownerApproverName ?? 'Not decided'}</dd>
            </div>
          </dl>
        </div>
      )}
    </li>
  );
};

export const ApprovalInboxPage: React.FC = () => {
  const { hasRole } = useAuth();
  const holdsManager = hasRole('Manager');
  const holdsOwner = hasRole('AppOwner');
  const { data, isLoading, isError, refetch, isFetching } = usePendingApprovals();
  const approve = useApproveRequest();
  const reject = useRejectRequest();

  const [tab, setTab] = useState('all');
  const [decision, setDecision] = useState<Decision>(null);
  const [note, setNote] = useState('');
  const [reason, setReason] = useState('');
  const [actionError, setActionError] = useState('');
  const [result, setResult] = useState('');

  const queue = data?.items ?? [];
  const managerItems = useMemo(() => queue.filter((request) => request.status === 'PendingManager'), [queue]);
  const ownerItems = useMemo(() => queue.filter((request) => request.status === 'PendingOwner'), [queue]);

  const visible = tab === 'manager' ? managerItems : tab === 'owner' ? ownerItems : queue;
  const oldest = queue.length ? queue.reduce((a, b) => (new Date(a.createdAt) < new Date(b.createdAt) ? a : b)) : null;
  const overThreeDays = queue.filter((request) => aging(request.createdAt).hours >= 72).length;
  const busy = approve.isPending || reject.isPending;

  const closeDialog = () => {
    setDecision(null);
    setNote('');
    setReason('');
  };

  const submitDecision = async () => {
    if (!decision) return;
    setActionError('');
    try {
      if (decision.kind === 'approve') {
        await approve.mutateAsync({ id: decision.request.id, note: note.trim() || undefined });
        setResult(`Approved ${decision.request.requesterName}'s request for ${decision.request.applicationName}.`);
      } else {
        await reject.mutateAsync({ id: decision.request.id, reason: reason.trim() });
        setResult(`Rejected ${decision.request.requesterName}'s request for ${decision.request.applicationName}.`);
      }
      closeDialog();
    } catch {
      setActionError(
        decision.kind === 'approve'
          ? 'The approval did not go through. The request may have already been decided. Refresh and try again.'
          : 'The rejection did not go through. Refresh the queue and try again.',
      );
    }
  };

  const rejectReasonValid = reason.trim().length >= 10;

  return (
    <div className="space-y-5">
      <PageHeader
        eyebrow="Governance"
        title="Approval inbox"
        description="Requests blocked on your decision. Approving moves a request to the next stage; rejecting ends it and requires a reason for the audit record."
        actions={
          <button type="button" onClick={() => void refetch()} disabled={isFetching} className={btnSecondary}>
            {isFetching ? 'Refreshing…' : 'Refresh'}
          </button>
        }
        meta={
          !isLoading && queue.length > 0 ? (
            <>
              <span>
                {queue.length} {plural(queue.length, 'request')} waiting
              </span>
              {oldest && (
                <>
                  <span aria-hidden="true" className="text-line-strong">·</span>
                  <span className={overThreeDays > 0 ? 'font-medium text-warn' : undefined}>
                    oldest {aging(oldest.createdAt).label}
                  </span>
                </>
              )}
              {overThreeDays > 0 && (
                <>
                  <span aria-hidden="true" className="text-line-strong">·</span>
                  <span>{overThreeDays} past three days</span>
                </>
              )}
            </>
          ) : undefined
        }
      />

      <div role="status" aria-live="polite" className="empty:hidden">
        {result && (
          <Notice tone="ok" live title={result}>
            The next stage has been notified and the decision is in the audit log.
          </Notice>
        )}
      </div>

      {actionError && (
        <Notice tone="danger" live title="Decision not recorded">
          {actionError}
        </Notice>
      )}

      <Panel flush>
        {isLoading ? (
          <div className="px-4 py-4 sm:px-5">
            <ListSkeleton rows={4} label="Loading the approval queue" />
          </div>
        ) : isError ? (
          <ErrorState
            title="The approval queue could not load"
            description="The governance service did not respond. No decisions have been recorded."
            onRetry={() => void refetch()}
            retrying={isFetching}
          />
        ) : queue.length === 0 ? (
          <EmptyState
            icon={Inbox}
            tone="ok"
            title="Nothing is waiting on you"
            description={
              <>
                Your queue is empty. Requests land here the moment an employee submits and you are the next approver in the
                path. If you expected something, check that it was submitted for an application you own, and that the
                requester’s manager has already approved it.
              </>
            }
            action={
              <div className="flex flex-wrap items-center justify-center gap-2">
                <Link to="/reviews" className={btnPrimary}>
                  Review your certifications
                </Link>
                <Link to="/requests" className={btnSecondary}>
                  My own requests
                </Link>
              </div>
            }
          />
        ) : (
          <>
            <div className="px-4 pt-3 sm:px-5">
              {holdsManager && holdsOwner ? (
                <Tabs
                  label="Filter the approval queue by stage"
                  value={tab}
                  onChange={setTab}
                  items={[
                    { id: 'all', label: 'All', count: queue.length },
                    { id: 'manager', label: 'Manager review', count: managerItems.length },
                    { id: 'owner', label: 'Owner review', count: ownerItems.length },
                  ]}
                />
              ) : (
                <p className="pb-2.5 text-[12px] text-muted">
                  {holdsManager
                    ? 'Showing manager reviews for the people who report to you.'
                    : 'Showing owner reviews for the applications you own.'}
                </p>
              )}
            </div>
            <TabPanel id={tab}>
              {visible.length === 0 ? (
                <EmptyState
                  icon={Inbox}
                  compact
                  title="No requests at this stage"
                  description="Switch back to All to see the rest of your queue."
                  action={
                    <button type="button" className={btnGhost} onClick={() => setTab('all')}>
                      Show all requests
                    </button>
                  }
                />
              ) : (
                <ul>
                  {visible.map((request) => (
                    <RequestCard key={request.id} request={request} onDecide={setDecision} busy={busy} />
                  ))}
                </ul>
              )}
            </TabPanel>
          </>
        )}
      </Panel>

      <Dialog
        open={decision?.kind === 'approve'}
        onClose={closeDialog}
        title="Approve this request?"
        description={
          decision
            ? `${decision.request.requesterName} · ${decision.request.applicationName} · ${decision.request.requestedLevel}, ${decision.request.durationDays} days.`
            : undefined
        }
        footer={
          <>
            <button type="button" className={btnSecondary} onClick={closeDialog}>
              Cancel
            </button>
            <button type="button" className={btnPrimary} onClick={() => void submitDecision()} disabled={busy}>
              {busy ? 'Recording…' : 'Approve request'}
            </button>
          </>
        }
      >
        <div className="space-y-3">
          <p className="text-[12.5px] leading-relaxed text-muted">
            {decision?.request.status === 'PendingManager'
              ? 'This moves the request to the application owner. Access is not granted until they approve.'
              : 'This grants access immediately and sets the expiry date. The requester is notified.'}
          </p>
          <div>
            <label htmlFor="approve-note" className={labelClass}>
              Note <span className="font-normal text-muted">(optional, stored on the audit record)</span>
            </label>
            <textarea
              id="approve-note"
              rows={2}
              value={note}
              onChange={(event) => setNote(event.target.value)}
              className={`${textareaClass} mt-1.5`}
              placeholder="e.g. Confirmed scope with the platform team."
            />
          </div>
        </div>
      </Dialog>

      <Dialog
        open={decision?.kind === 'reject'}
        onClose={closeDialog}
        tone="danger"
        title="Reject this request?"
        description={
          decision
            ? `${decision.request.requesterName} · ${decision.request.applicationName}. The requester is notified and the reason is written to the audit log.`
            : undefined
        }
        footer={
          <>
            <button type="button" className={btnSecondary} onClick={closeDialog}>
              Keep request open
            </button>
            <button
              type="button"
              className="inline-flex h-9 items-center justify-center gap-1.5 rounded-md bg-danger px-3.5 text-[13px] font-medium text-white transition-colors hover:brightness-95 disabled:pointer-events-none disabled:opacity-45"
              onClick={() => void submitDecision()}
              disabled={!rejectReasonValid || busy}
            >
              {busy ? 'Recording…' : 'Reject request'}
            </button>
          </>
        }
      >
        <div>
          <label htmlFor="reject-reason" className={labelClass}>
            Reason for rejection
          </label>
          <textarea
            id="reject-reason"
            rows={3}
            value={reason}
            onChange={(event) => setReason(event.target.value)}
            aria-describedby="reject-reason-hint"
            aria-invalid={reason.length > 0 && !rejectReasonValid}
            className={`${textareaClass} mt-1.5`}
            placeholder="Explain what the requester should change or why the access is not appropriate."
          />
          <p id="reject-reason-hint" className="mt-1.5 text-[11.5px] text-muted">
            At least 10 characters. The requester sees this verbatim.{' '}
            {reason.trim().length > 0 && !rejectReasonValid && (
              <span className="font-medium text-danger">{10 - reason.trim().length} more characters needed.</span>
            )}
          </p>
        </div>
      </Dialog>
    </div>
  );
};
