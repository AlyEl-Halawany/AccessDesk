import React, { useEffect, useMemo, useState } from 'react';
import { Link, useLocation, useNavigate } from 'react-router-dom';
import { ChevronRight, FileText, Plus, Search } from 'lucide-react';
import { useCancelRequest, useMyRequests, useRequest } from '../api/hooks';
import type { AccessRequest } from '../api/types';
import { PageHeader } from '../components/PageHeader';
import { Panel } from '../components/Panel';
import { Drawer, Dialog, rowActivation } from '../components/Overlay';
import { StatusBadge, AgingTag, Notice } from '../components/StatusBadge';
import { EmptyState, ErrorState } from '../components/EmptyState';
import { TableSkeleton } from '../components/Skeleton';
import { StageTimeline } from '../components/StageTimeline';
import {
  btnDanger,
  btnGhost,
  btnPrimary,
  btnSecondary,
  fieldClass,
  labelClass,
  selectClass,
  tableClass,
  tdClass,
  thClass,
  trInteractive,
} from '../components/ui';
import { aging, daysUntil, expiryLabel, expiryTone, formatDate, formatDateTime, isInFlight, plural } from '../lib/format';

const STATUS_OPTIONS = [
  { value: '', label: 'All statuses' },
  { value: 'PendingManager', label: 'Manager review' },
  { value: 'PendingOwner', label: 'Owner review' },
  { value: 'FlaggedForReview', label: 'SoD review' },
  { value: 'Approved', label: 'Approved' },
  { value: 'Rejected', label: 'Rejected' },
  { value: 'Cancelled', label: 'Cancelled' },
  { value: 'Expired', label: 'Expired' },
];

const DetailDrawer: React.FC<{
  requestId: number | null;
  fallback: AccessRequest | undefined;
  onClose: () => void;
  onCancelled: (message: string) => void;
}> = ({ requestId, fallback, onClose, onCancelled }) => {
  const { data, isLoading, isError, refetch } = useRequest(requestId);
  const cancel = useCancelRequest();
  const [confirmOpen, setConfirmOpen] = useState(false);
  const [cancelError, setCancelError] = useState('');
  const request = data ?? fallback;
  const cancellable = request ? isInFlight(request.status) : false;

  useEffect(() => {
    setConfirmOpen(false);
    setCancelError('');
  }, [requestId]);

  return (
    <>
      <Drawer
        open={requestId != null}
        onClose={onClose}
        title={request ? request.applicationName : 'Request'}
        subtitle={
          request ? (
            <span className="flex flex-wrap items-center gap-x-2 gap-y-1">
              <span className="mono text-faint">#{request.id}</span>
              <span aria-hidden="true">·</span>
              <span>
                {request.requestedLevel}, {request.durationDays} days
              </span>
              <span aria-hidden="true">·</span>
              <StatusBadge status={request.status} />
            </span>
          ) : undefined
        }
        footer={
          request ? (
            <>
              <button type="button" className={btnSecondary} onClick={onClose}>
                Close
              </button>
              {cancellable && (
                <button type="button" className={btnDanger} onClick={() => setConfirmOpen(true)}>
                  Cancel request
                </button>
              )}
            </>
          ) : undefined
        }
      >
        {isLoading && !request ? (
          <TableSkeleton columns={2} rows={4} label="Loading request detail" />
        ) : isError && !request ? (
          <ErrorState compact onRetry={() => void refetch()} title="Request detail could not load" />
        ) : request ? (
          <div className="space-y-5">
            <section>
              <h3 className="text-[11px] font-semibold uppercase tracking-[0.08em] text-faint">Approval path</h3>
              <StageTimeline request={request} layout="vertical" className="mt-3" />
            </section>

            <section>
              <h3 className="text-[11px] font-semibold uppercase tracking-[0.08em] text-faint">Business justification</h3>
              <p className="mt-1.5 text-[12.5px] leading-relaxed text-ink-soft">{request.justification}</p>
            </section>

            {request.rejectionReason && (
              <Notice tone="danger" title="Rejection reason">
                {request.rejectionReason}
              </Notice>
            )}

            {request.hasSodConflict && request.status !== 'Rejected' && (
              <Notice tone="warn" title="Separation-of-duties rule matched">
                A security admin must resolve this before the request can continue. You do not need to do anything.
              </Notice>
            )}

            <section>
              <h3 className="text-[11px] font-semibold uppercase tracking-[0.08em] text-faint">Record</h3>
              <dl className="mt-2 divide-y divide-line text-[12.5px]">
                {[
                  ['Submitted', formatDateTime(request.createdAt)],
                  ['Manager decision', request.managerDecisionAt ? `${request.managerApproverName} · ${formatDateTime(request.managerDecisionAt)}` : 'Pending'],
                  ['Owner decision', request.ownerDecisionAt ? `${request.ownerApproverName} · ${formatDateTime(request.ownerDecisionAt)}` : 'Pending'],
                  ['Access granted', request.accessGrantedAt ? formatDateTime(request.accessGrantedAt) : 'Not granted'],
                  ['Expires', request.expiresAt ? `${formatDate(request.expiresAt)} (${expiryLabel(daysUntil(request.expiresAt)).toLowerCase()})` : 'No expiry'],
                ].map(([term, value]) => (
                  <div key={term} className="flex items-start justify-between gap-4 py-2">
                    <dt className="text-muted">{term}</dt>
                    <dd className="text-right font-medium text-ink-soft">{value}</dd>
                  </div>
                ))}
              </dl>
            </section>

            {cancelError && (
              <Notice tone="danger" live>
                {cancelError}
              </Notice>
            )}
          </div>
        ) : null}
      </Drawer>

      <Dialog
        open={confirmOpen}
        onClose={() => setConfirmOpen(false)}
        tone="danger"
        width="sm"
        title="Cancel this request?"
        description={
          request
            ? `The request for ${request.applicationName} stops here. Approvers no longer see it and the cancellation is written to the audit log.`
            : undefined
        }
        footer={
          <>
            <button type="button" className={btnSecondary} onClick={() => setConfirmOpen(false)}>
              Keep it open
            </button>
            <button
              type="button"
              className="inline-flex h-9 items-center justify-center rounded-md bg-danger px-3.5 text-[13px] font-medium text-white hover:brightness-95 disabled:pointer-events-none disabled:opacity-45"
              disabled={cancel.isPending}
              onClick={async () => {
                if (!request) return;
                try {
                  await cancel.mutateAsync(request.id);
                  setConfirmOpen(false);
                  onCancelled(`Cancelled your request for ${request.applicationName}.`);
                  onClose();
                } catch {
                  setConfirmOpen(false);
                  setCancelError('The request could not be cancelled. It may already have been decided.');
                }
              }}
            >
              {cancel.isPending ? 'Cancelling…' : 'Cancel request'}
            </button>
          </>
        }
      />
    </>
  );
};

export const MyRequestsPage: React.FC = () => {
  const location = useLocation();
  const navigate = useNavigate();
  const [search, setSearch] = useState('');
  const [status, setStatus] = useState('');
  const [sortBy, setSortBy] = useState<'newest' | 'oldest' | 'app'>('newest');
  const [page, setPage] = useState(1);
  const [selectedId, setSelectedId] = useState<number | null>(null);
  const [result, setResult] = useState<string>('');

  const submitted = (location.state as { submitted?: string } | null)?.submitted;
  useEffect(() => {
    if (submitted) {
      setResult(submitted);
      navigate(location.pathname, { replace: true, state: null });
    }
  }, [submitted, navigate, location.pathname]);

  const { data, isLoading, isError, refetch, isFetching } = useMyRequests({ page, status, search: search.trim() || undefined });

  const requests = useMemo(() => {
    const list = [...(data?.items ?? [])];
    if (sortBy === 'oldest') list.sort((a, b) => new Date(a.createdAt).getTime() - new Date(b.createdAt).getTime());
    else if (sortBy === 'app') list.sort((a, b) => a.applicationName.localeCompare(b.applicationName));
    else list.sort((a, b) => new Date(b.createdAt).getTime() - new Date(a.createdAt).getTime());
    return list;
  }, [data, sortBy]);

  const selected = requests.find((request) => request.id === selectedId);
  const filtering = Boolean(search.trim() || status);
  const total = data?.totalCount ?? 0;

  return (
    <div className="space-y-5">
      <PageHeader
        eyebrow="My work"
        title="My requests"
        description="Everything you have submitted, where each one is in the approval path, and when the access ends."
        actions={
          <Link to="/requests/new" className={btnPrimary}>
            <Plus className="h-3.5 w-3.5" aria-hidden="true" />
            New request
          </Link>
        }
        meta={
          data ? (
            <>
              <span>
                {total} {plural(total, 'request')}
              </span>
              <span aria-hidden="true" className="text-line-strong">·</span>
              <span>{requests.filter((request) => isInFlight(request.status)).length} in flight on this page</span>
            </>
          ) : undefined
        }
      />

      <div role="status" aria-live="polite" className="empty:hidden">
        {result && (
          <Notice tone="ok" live title={result}>
            Track its progress here. You will get a notification when an approver decides.
          </Notice>
        )}
      </div>

      <Panel flush>
        <div className="flex flex-col gap-3 border-b border-line px-4 py-3 sm:flex-row sm:items-end sm:px-5">
          <div className="flex-1">
            <label htmlFor="request-search" className={labelClass}>
              Search
            </label>
            <div className="relative mt-1.5">
              <Search className="pointer-events-none absolute left-2.5 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-faint" aria-hidden="true" />
              <input
                id="request-search"
                type="search"
                value={search}
                onChange={(event) => {
                  setSearch(event.target.value);
                  setPage(1);
                }}
                placeholder="Application name"
                className={`${fieldClass} pl-8`}
              />
            </div>
          </div>
          <div className="sm:w-44">
            <label htmlFor="request-status" className={labelClass}>
              Status
            </label>
            <select
              id="request-status"
              value={status}
              onChange={(event) => {
                setStatus(event.target.value);
                setPage(1);
              }}
              className={`${selectClass} mt-1.5`}
            >
              {STATUS_OPTIONS.map((option) => (
                <option key={option.value} value={option.value}>
                  {option.label}
                </option>
              ))}
            </select>
          </div>
          <div className="sm:w-44">
            <label htmlFor="request-sort" className={labelClass}>
              Sort
            </label>
            <select
              id="request-sort"
              value={sortBy}
              onChange={(event) => setSortBy(event.target.value as typeof sortBy)}
              className={`${selectClass} mt-1.5`}
            >
              <option value="newest">Newest first</option>
              <option value="oldest">Oldest first</option>
              <option value="app">Application A–Z</option>
            </select>
          </div>
        </div>

        {isLoading ? (
          <TableSkeleton columns={5} rows={5} label="Loading your requests" />
        ) : isError ? (
          <ErrorState
            title="Your requests could not load"
            description="The governance service did not respond. Nothing has changed."
            onRetry={() => void refetch()}
            retrying={isFetching}
          />
        ) : requests.length === 0 ? (
          filtering ? (
            <EmptyState
              icon={Search}
              title="No requests match these filters"
              description={
                <>
                  {search.trim() ? `Nothing matches “${search.trim()}”` : 'Nothing is in this status'}
                  {status ? ' with the selected status' : ''}. Your other requests are still there.
                </>
              }
              action={
                <button
                  type="button"
                  className={btnSecondary}
                  onClick={() => {
                    setSearch('');
                    setStatus('');
                    setPage(1);
                  }}
                >
                  Clear filters
                </button>
              }
            />
          ) : (
            <EmptyState
              icon={FileText}
              title="You have not requested access yet"
              description="A request goes to your manager first, then to the application owner. You can track both decisions here, and cancel while it is still in flight."
              action={
                <Link to="/requests/new" className={btnPrimary}>
                  <Plus className="h-3.5 w-3.5" aria-hidden="true" />
                  Request access
                </Link>
              }
            />
          )
        ) : (
          <div className="scroll-x">
            <table className={tableClass}>
              <caption className="sr-only">
                Your access requests. Select a row to open its detail panel.
              </caption>
              <thead>
                <tr>
                  <th scope="col" className={thClass}>Application</th>
                  <th scope="col" className={`${thClass} hidden md:table-cell`}>Level</th>
                  <th scope="col" className={thClass}>Status</th>
                  <th scope="col" className={`${thClass} hidden sm:table-cell`}>Submitted</th>
                  <th scope="col" className={`${thClass} hidden lg:table-cell`}>Expires</th>
                  <th scope="col" className={`${thClass} w-8`}>
                    <span className="sr-only">Open</span>
                  </th>
                </tr>
              </thead>
              <tbody>
                {requests.map((request) => {
                  const age = aging(request.createdAt);
                  const days = daysUntil(request.expiresAt);
                  return (
                    <tr
                      key={request.id}
                      className={trInteractive}
                      onClick={() => setSelectedId(request.id)}
                      aria-label={`Open request for ${request.applicationName}`}
                      {...rowActivation(() => setSelectedId(request.id))}
                    >
                      <td className={tdClass}>
                        <p className="font-medium text-ink">{request.applicationName}</p>
                        <p className="mt-0.5 line-clamp-1 max-w-[38ch] text-[11.5px] text-muted">
                          {request.rejectionReason
                            ? `Rejected: ${request.rejectionReason}`
                            : request.justification}
                        </p>
                      </td>
                      <td className={`${tdClass} hidden text-ink-soft md:table-cell`}>
                        {request.requestedLevel}
                        <span className="text-muted"> · {request.durationDays} d</span>
                      </td>
                      <td className={tdClass}>
                        <StatusBadge status={request.status} />
                        {isInFlight(request.status) && (
                          <div className="mt-0.5">
                            <AgingTag label={age.label} tone={age.tone} />
                          </div>
                        )}
                      </td>
                      <td className={`${tdClass} hidden text-muted sm:table-cell`}>
                        <span title={formatDateTime(request.createdAt)}>{formatDate(request.createdAt)}</span>
                      </td>
                      <td className={`${tdClass} hidden lg:table-cell`}>
                        {request.expiresAt ? (
                          <span
                            className={`text-[12px] font-medium ${
                              expiryTone(days) === 'stale' ? 'text-danger' : expiryTone(days) === 'slow' ? 'text-warn' : 'text-muted'
                            }`}
                          >
                            {formatDate(request.expiresAt)}
                          </span>
                        ) : (
                          <span className="text-faint">—</span>
                        )}
                      </td>
                      <td className={`${tdClass} text-right`}>
                        <ChevronRight className="h-3.5 w-3.5 text-faint" aria-hidden="true" />
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        )}

        {data && data.totalCount > data.pageSize && (
          <div className="flex flex-wrap items-center justify-between gap-3 border-t border-line px-4 py-2.5 sm:px-5">
            <p className="text-[12px] text-muted">
              Page {data.page} of {Math.ceil(data.totalCount / data.pageSize)} · {data.totalCount} requests
            </p>
            <div className="flex gap-2">
              <button type="button" disabled={page <= 1} onClick={() => setPage((value) => value - 1)} className={btnSecondary}>
                Previous
              </button>
              <button
                type="button"
                disabled={page * data.pageSize >= data.totalCount}
                onClick={() => setPage((value) => value + 1)}
                className={btnSecondary}
              >
                Next
              </button>
            </div>
          </div>
        )}
      </Panel>

      <DetailDrawer
        requestId={selectedId}
        fallback={selected}
        onClose={() => setSelectedId(null)}
        onCancelled={(message) => setResult(message)}
      />
    </div>
  );
};
