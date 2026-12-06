import React from 'react';
import { Link } from 'react-router-dom';
import {
  ArrowRight,
  ClipboardCheck,
  Clock,
  Inbox,
  KeyRound,
  Plus,
  ShieldAlert,
  ShieldCheck,
  TriangleAlert,
} from 'lucide-react';
import { useAuth } from '../auth/AuthContext';
import {
  useAuditIntegrity,
  useAuditLogs,
  useDashboard,
  useFlaggedRequests,
  useMyAccess,
  useMyRequests,
  useMyReviewItems,
  usePendingApprovals,
  useReviewCampaigns,
} from '../api/hooks';
import type { AccessRequest, ReviewCampaign, ReviewItem } from '../api/types';
import { Panel } from '../components/Panel';
import { PrimaryStat, Stat, DistributionBar, ProgressLine } from '../components/Metric';
import { StatusBadge, AgingTag, ToneChip, statusMeta } from '../components/StatusBadge';
import { EmptyState, ErrorState } from '../components/EmptyState';
import { MetricSkeleton, TableSkeleton, ListSkeleton } from '../components/Skeleton';
import { btnPrimary, btnSecondary, linkClass, tdClass, thClass, tableClass, trInteractive } from '../components/ui';
import {
  aging,
  daysUntil,
  expiryLabel,
  expiryTone,
  formatAuditAction,
  formatDate,
  formatLongDate,
  formatRelative,
  greeting,
  isInFlight,
  plural,
} from '../lib/format';

/* ------------------------------------------------------------------ header */

const HomeHeader: React.FC<{ headline: React.ReactNode; name: string }> = ({ headline, name }) => (
  <header>
    <p className="eyebrow">{formatLongDate(new Date())}</p>
    <h1 className="mt-1.5 font-serif text-[27px] leading-tight tracking-[-0.01em] text-ink sm:text-[31px]">
      {greeting()}, {name}
    </h1>
    <p className="mt-2 max-w-[70ch] text-[13.5px] leading-relaxed text-ink-soft">{headline}</p>
  </header>
);

/* ------------------------------------------------------------- queue rows */

const QueueRow: React.FC<{ request: AccessRequest }> = ({ request }) => {
  const age = aging(request.createdAt);
  return (
    <li className="border-b border-line/70 last:border-0">
      <Link
        to="/approvals"
        className="flex items-center gap-3 px-4 py-3 transition-colors hover:bg-sunken sm:px-5"
        aria-label={`Open ${request.requesterName}'s request for ${request.applicationName} in the approval inbox`}
      >
        <div className="min-w-0 flex-1">
          <p className="truncate text-[13px] text-ink">
            <span className="font-medium">{request.requesterName}</span>
            <span className="mx-1.5 text-line-strong">→</span>
            <span className="font-medium">{request.applicationName}</span>
            <span className="ml-2 text-[12px] text-muted">
              {request.requestedLevel} · {request.durationDays} d
            </span>
          </p>
          <p className="mt-0.5 line-clamp-1 text-[12px] text-muted">{request.justification}</p>
        </div>
        <div className="hidden shrink-0 text-right sm:block">
          <StatusBadge status={request.status} />
          <div className="mt-0.5">
            <AgingTag label={age.label} tone={age.tone} />
          </div>
        </div>
        <ArrowRight className="h-3.5 w-3.5 shrink-0 text-faint" aria-hidden="true" />
      </Link>
    </li>
  );
};

/* -------------------------------------------------------- approver surface */

const ApproverSurface: React.FC<{
  pending: AccessRequest[] | undefined;
  isLoading: boolean;
  isError: boolean;
  onRetry: () => void;
  reviewItems: ReviewItem[] | undefined;
  isManager: boolean;
}> = ({ pending, isLoading, isError, onRetry, reviewItems, isManager }) => {
  const queue = pending ?? [];
  const buckets = { fresh: 0, steady: 0, slow: 0, stale: 0 };
  for (const request of queue) {
    const tone = aging(request.createdAt).tone;
    buckets[tone] += 1;
  }
  const overThreeDays = buckets.slow + buckets.stale;
  const oldest = queue.length
    ? queue.reduce((a, b) => (new Date(a.createdAt) < new Date(b.createdAt) ? a : b))
    : null;
  const overdueItems = (reviewItems ?? []).filter((item) => item.isOverdue).length;

  return (
    <>
      <Panel
        title="Waiting on your decision"
        hint={
          queue.length > 0
            ? 'Oldest first. Every item here is blocked on you, not on the requester.'
            : 'Requests that need your sign-off land here.'
        }
        action={
          queue.length > 0 ? (
            <Link to="/approvals" className={btnPrimary}>
              Open approval inbox
              <ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />
            </Link>
          ) : undefined
        }
        flush
      >
        {isLoading ? (
          <div className="grid gap-6 px-5 py-5 lg:grid-cols-[minmax(0,15rem)_minmax(0,1fr)]">
            <MetricSkeleton />
            <div className="space-y-3">
              <MetricSkeleton />
            </div>
          </div>
        ) : isError ? (
          <ErrorState compact onRetry={onRetry} retrying={false} />
        ) : queue.length === 0 ? (
          <EmptyState
            icon={Inbox}
            tone="ok"
            title="Your queue is clear"
            description={
              isManager
                ? 'Nothing is waiting on you. When someone on your team requests access, it appears here and in your inbox within a minute of submission.'
                : 'Nothing is waiting on you. Owner approvals appear here as soon as a manager approves a request for an application you own.'
            }
            action={
              <Link to="/reviews" className={btnSecondary}>
                <ClipboardCheck className="h-3.5 w-3.5" aria-hidden="true" />
                Check access reviews
              </Link>
            }
          />
        ) : (
          <>
            <div className="grid gap-5 border-b border-line px-4 py-4 sm:px-5 lg:grid-cols-[minmax(0,15rem)_minmax(0,1fr)] lg:gap-8">
              <PrimaryStat
                label="In your queue"
                value={queue.length}
                unit={plural(queue.length, 'request')}
                tone={overThreeDays > 0 ? 'warn' : 'default'}
                hint={
                  overThreeDays > 0
                    ? `${overThreeDays} ${plural(overThreeDays, 'request')} older than three days. ${oldest ? `The oldest has waited ${aging(oldest.createdAt).label.replace(' in queue', '')}.` : ''}`
                    : 'All of these arrived in the last three days.'
                }
              />
              <div className="self-center">
                <DistributionBar
                  segments={[
                    { key: 'fresh', label: 'under 1 day', count: buckets.fresh, className: 'bg-[#7fb8b0]' },
                    { key: 'steady', label: '1–3 days', count: buckets.steady, className: 'bg-[#d4a94a]' },
                    { key: 'slow', label: '3–7 days', count: buckets.slow, className: 'bg-[#c07a2c]' },
                    { key: 'stale', label: 'over 7 days', count: buckets.stale, className: 'bg-danger' },
                  ]}
                  caption="Age of each request since submission. Anything past three days is worth a decision today."
                />
              </div>
            </div>
            <ul>
              {queue.slice(0, 5).map((request) => (
                <QueueRow key={request.id} request={request} />
              ))}
            </ul>
          </>
        )}
      </Panel>

      {isManager && (
        <Panel
          title="Certifications assigned to you"
          hint="Access reviews that need your decision as the employee’s manager."
          action={
            <Link to="/reviews" className={btnSecondary}>
              Review queue
            </Link>
          }
        >
          {!reviewItems ? (
            <MetricSkeleton />
          ) : reviewItems.length === 0 ? (
            <div className="flex items-center gap-2.5 text-[12.5px] text-muted">
              <ShieldCheck className="h-4 w-4 shrink-0 text-ok" aria-hidden="true" />
              No certification items are waiting on you.
            </div>
          ) : (
            <div className="flex items-start justify-between gap-4">
              <div>
                <p className="text-[19px] font-semibold leading-none tabular text-ink">{reviewItems.length}</p>
                <p className="mt-1.5 text-[12px] text-muted">
                  {plural(reviewItems.length, 'access item')} to confirm or revoke
                  {overdueItems > 0 && (
                    <>
                      {' · '}
                      <span className="font-medium text-danger">{overdueItems} overdue</span>
                    </>
                  )}
                </p>
              </div>
              <ToneChip tone={overdueItems > 0 ? 'danger' : 'warn'}>
                due {formatDate(reviewItems[0]?.dueDate)}
              </ToneChip>
            </div>
          )}
        </Panel>
      )}
    </>
  );
};

/* ------------------------------------------------------- requester surface */

const GrantRow: React.FC<{ grant: AccessRequest }> = ({ grant }) => {
  const days = daysUntil(grant.expiresAt);
  const tone = expiryTone(days);
  return (
    <li className="flex items-center gap-3 border-b border-line/70 px-4 py-2.5 last:border-0 sm:px-5">
      <KeyRound className="h-3.5 w-3.5 shrink-0 text-faint" aria-hidden="true" />
      <div className="min-w-0 flex-1">
        <p className="truncate text-[12.5px] font-medium text-ink">{grant.applicationName}</p>
        <p className="text-[11.5px] text-muted">
          {grant.requestedLevel} · granted {formatDate(grant.accessGrantedAt)}
        </p>
      </div>
      <span
        className={`shrink-0 text-[11.5px] font-medium ${
          tone === 'stale' ? 'text-danger' : tone === 'slow' ? 'text-warn' : 'text-muted'
        }`}
      >
        {expiryLabel(days)}
      </span>
    </li>
  );
};

const InFlightRow: React.FC<{ request: AccessRequest }> = ({ request }) => {
  return (
    <li className="border-b border-line/70 px-4 py-2.5 last:border-0 sm:px-5">
      <div className="flex items-center justify-between gap-3">
        <p className="truncate text-[12.5px] font-medium text-ink">{request.applicationName}</p>
        <StatusBadge status={request.status} />
      </div>
      <p className="mt-0.5 text-[11.5px] text-muted">
        {request.requestedLevel} · {request.durationDays} d · submitted {formatRelative(request.createdAt)}
      </p>
    </li>
  );
};

const RequesterSurface: React.FC<{
  grants: AccessRequest[] | undefined;
  grantsLoading: boolean;
  inFlight: AccessRequest[];
  inFlightLoading: boolean;
  expiringSoon: { id: number; applicationName: string; level: string; expiresAt: string }[];
}> = ({ grants, grantsLoading, inFlight, inFlightLoading, expiringSoon }) => {
  const active = grants ?? [];
  const soonest = active
    .map((grant) => ({ grant, days: daysUntil(grant.expiresAt) }))
    .filter((entry) => entry.days != null)
    .sort((a, b) => (a.days ?? 0) - (b.days ?? 0))[0];

  return (
    <Panel
      title="Your access"
      hint="What you hold right now, and when it runs out."
      action={
        <Link to="/my-access" className={btnSecondary}>
          All access
        </Link>
      }
      flush
    >
      {grantsLoading ? (
        <div className="px-5 py-5">
          <MetricSkeleton />
        </div>
      ) : active.length === 0 && inFlight.length === 0 ? (
        <EmptyState
          icon={KeyRound}
          title="You do not hold any access yet"
          description="Once a request is approved by your manager and the application owner, the grant appears here with its expiry date."
          action={
            <Link to="/requests/new" className={btnPrimary}>
              <Plus className="h-3.5 w-3.5" aria-hidden="true" />
              Request access
            </Link>
          }
        />
      ) : (
        <>
          <div className="grid grid-cols-2 divide-x divide-line border-b border-line">
            <div className="px-4 py-3 sm:px-5">
              <Stat
                label="Active grants"
                value={active.length}
                hint={soonest ? `${soonest.grant.applicationName} — ${expiryLabel(soonest.days).toLowerCase()}` : 'No expiry dates set'}
              />
            </div>
            <div className="px-4 py-3 sm:px-5">
              <Stat
                label="In flight"
                value={inFlight.length}
                hint={inFlight.length > 0 ? 'Awaiting a decision' : 'Nothing submitted'}
                tone={inFlight.length > 0 ? 'warn' : 'default'}
              />
            </div>
          </div>

          {expiringSoon.length > 0 && (
            <div className="border-b border-line bg-warn-soft/60 px-4 py-2.5 sm:px-5">
              <p className="flex items-center gap-1.5 text-[12px] font-medium text-warn">
                <Clock className="h-3.5 w-3.5" aria-hidden="true" />
                {expiringSoon.length} {plural(expiringSoon.length, 'grant')} expiring within 7 days
              </p>
              <p className="mt-0.5 text-[11.5px] text-warn/90">
                {expiringSoon.map((grant) => `${grant.applicationName} (${expiryLabel(daysUntil(grant.expiresAt)).toLowerCase()})`).join(', ')}
              </p>
            </div>
          )}

          {active.length > 0 && (
            <ul>
              {active.slice(0, 4).map((grant) => (
                <GrantRow key={grant.id} grant={grant} />
              ))}
            </ul>
          )}

          {(inFlight.length > 0 || inFlightLoading) && (
            <div className="border-t border-line">
              <p className="px-4 pb-1 pt-3 text-[11px] font-semibold uppercase tracking-[0.08em] text-faint sm:px-5">
                In flight
              </p>
              {inFlightLoading ? (
                <div className="px-5 pb-4">
                  <MetricSkeleton />
                </div>
              ) : (
                <ul>
                  {inFlight.slice(0, 3).map((request) => (
                    <InFlightRow key={request.id} request={request} />
                  ))}
                </ul>
              )}
            </div>
          )}

          <div className="flex items-center justify-between gap-3 border-t border-line px-4 py-2.5 sm:px-5">
            <Link to="/requests" className={linkClass + ' text-[12.5px] font-medium'}>
              See request history
            </Link>
            <Link to="/requests/new" className="inline-flex items-center gap-1 text-[12.5px] font-medium text-accent hover:underline">
              Request more
              <ArrowRight className="h-3 w-3" aria-hidden="true" />
            </Link>
          </div>
        </>
      )}
    </Panel>
  );
};

/* ------------------------------------------------------------ admin panels */

const AdminPosture: React.FC<{
  flagged: number | undefined;
  flaggedLoading: boolean;
  overdueReviews: number | undefined;
  pendingOrg: number | undefined;
  campaigns: ReviewCampaign[] | undefined;
  integrity: { isValid: boolean; totalRecords: number } | undefined;
}> = ({ flagged, flaggedLoading, overdueReviews, pendingOrg, campaigns, integrity }) => {
  const openIssues = (flagged ?? 0) + (overdueReviews ?? 0);
  return (
    <Panel
      title="Governance exceptions"
      hint="Items that need a security admin decision, ordered by policy risk."
      action={
        <Link to="/applications" className={btnSecondary}>
          SoD queue
        </Link>
      }
      flush
    >
      {flaggedLoading ? (
        <div className="px-5 py-5">
          <MetricSkeleton />
        </div>
      ) : (
        <>
          <div className="grid gap-5 border-b border-line px-4 py-4 sm:px-5 lg:grid-cols-[minmax(0,15rem)_minmax(0,1fr)] lg:gap-8">
            <PrimaryStat
              label="Open exceptions"
              value={openIssues}
              unit={plural(openIssues, 'item')}
              tone={openIssues > 0 ? 'danger' : 'ok'}
              hint={
                openIssues > 0
                  ? 'Separation-of-duties conflicts and certification campaigns past their due date.'
                  : 'No separation-of-duties conflicts or overdue campaigns right now.'
              }
            />
            <dl className="grid grid-cols-2 gap-x-6 gap-y-4 self-center sm:grid-cols-3">
              <div>
                <dt className="text-[11.5px] text-muted">SoD conflicts</dt>
                <dd className={`mt-1 text-[17px] font-semibold leading-none tabular ${(flagged ?? 0) > 0 ? 'text-danger' : 'text-ink'}`}>
                  {flagged ?? 0}
                </dd>
              </div>
              <div>
                <dt className="text-[11.5px] text-muted">Overdue campaigns</dt>
                <dd className={`mt-1 text-[17px] font-semibold leading-none tabular ${(overdueReviews ?? 0) > 0 ? 'text-warn' : 'text-ink'}`}>
                  {overdueReviews ?? 0}
                </dd>
              </div>
              <div>
                <dt className="text-[11.5px] text-muted">Requests in flight</dt>
                <dd className="mt-1 text-[17px] font-semibold leading-none tabular text-ink">{pendingOrg ?? 0}</dd>
              </div>
              <div className="col-span-2 sm:col-span-3">
                <dt className="text-[11.5px] text-muted">Audit chain</dt>
                <dd className="mt-1 flex items-center gap-1.5 text-[12.5px] font-medium">
                  {integrity ? (
                    integrity.isValid ? (
                      <>
                        <ShieldCheck className="h-3.5 w-3.5 text-ok" aria-hidden="true" />
                        <span className="text-ok">Verified across {integrity.totalRecords} records</span>
                      </>
                    ) : (
                      <>
                        <ShieldAlert className="h-3.5 w-3.5 text-danger" aria-hidden="true" />
                        <span className="text-danger">Integrity violation detected</span>
                      </>
                    )
                  ) : (
                    <span className="text-muted">Checking…</span>
                  )}
                </dd>
              </div>
            </dl>
          </div>

          <div className="px-4 py-3 sm:px-5">
            <div className="flex items-center justify-between gap-3 pb-2">
              <p className="text-[11px] font-semibold uppercase tracking-[0.08em] text-faint">Certification campaigns</p>
              <Link to="/reviews" className="text-[12px] font-medium text-accent hover:underline">
                Manage
              </Link>
            </div>
            {!campaigns ? (
              <MetricSkeleton />
            ) : campaigns.length === 0 ? (
              <p className="text-[12.5px] text-muted">
                No campaign has been launched. Start one to have managers certify the access their reports hold.
              </p>
            ) : (
              <ul className="space-y-2.5">
                {campaigns.slice(0, 3).map((campaign) => {
                  const decided = campaign.confirmedItems + campaign.revokedItems;
                  return (
                    <li key={campaign.id}>
                      <div className="flex items-baseline justify-between gap-3">
                        <p className="truncate text-[12.5px] font-medium text-ink">{campaign.name}</p>
                        <span
                          className={`shrink-0 text-[11px] font-medium ${
                            campaign.isOverdue ? 'text-danger' : campaign.isCompleted ? 'text-ok' : 'text-warn'
                          }`}
                        >
                          {campaign.isCompleted
                            ? 'Complete'
                            : campaign.isOverdue
                              ? `Overdue by ${Math.abs(daysUntil(campaign.dueDate) ?? 0)} d`
                              : `Due ${formatDate(campaign.dueDate)}`}
                        </span>
                      </div>
                      <div className="mt-1.5 max-w-md">
                        <ProgressLine
                          value={decided}
                          total={campaign.totalItems}
                          tone={campaign.isOverdue ? 'danger' : campaign.isCompleted ? 'ok' : 'accent'}
                        />
                      </div>
                      <p className="mt-1 text-[11px] text-muted">
                        {decided} of {campaign.totalItems} decided · {campaign.revokedItems} revoked
                      </p>
                    </li>
                  );
                })}
              </ul>
            )}
          </div>
        </>
      )}
    </Panel>
  );
};

const FlaggedList: React.FC<{ flagged: { id: number; requesterName: string; applicationName: string; requestedLevel: string; createdAt: string }[] }> = ({
  flagged,
}) => (
  <Panel
    title="Separation-of-duties conflicts"
    hint="A manager approved these; policy says a security admin must clear or reject them."
    action={
      <Link to="/applications" className={btnSecondary}>
        Resolve
      </Link>
    }
    flush
  >
    <ul>
      {flagged.slice(0, 4).map((request) => {
        const age = aging(request.createdAt);
        return (
          <li key={request.id} className="flex items-center gap-3 border-b border-line/70 px-4 py-2.5 last:border-0 sm:px-5">
            <TriangleAlert className="h-3.5 w-3.5 shrink-0 text-danger" aria-hidden="true" />
            <div className="min-w-0 flex-1">
              <p className="truncate text-[12.5px] text-ink">
                <span className="font-medium">{request.requesterName}</span>
                <span className="mx-1.5 text-line-strong">→</span>
                {request.applicationName} · {request.requestedLevel}
              </p>
            </div>
            <AgingTag label={age.label} tone={age.tone} />
          </li>
        );
      })}
    </ul>
  </Panel>
);

const RecentAudit: React.FC<{ entries: { id: number; action: string; actorName: string; timestamp: string; entityType: string }[] | undefined }> = ({
  entries,
}) => (
  <Panel
    title="Recent audit activity"
    hint="Append-only record of the latest security-relevant actions."
    action={
      <Link to="/audit-logs" className={btnSecondary}>
        Open audit log
      </Link>
    }
    flush
  >
    {!entries ? (
      <div className="px-5 py-4">
        <ListSkeleton rows={3} label="Loading recent audit activity" />
      </div>
    ) : (
      <ul>
        {entries.slice(0, 5).map((entry) => (
          <li key={entry.id} className="flex items-baseline gap-3 border-b border-line/70 px-4 py-2.5 last:border-0 sm:px-5">
            <span className="mono shrink-0 text-faint">#{entry.id}</span>
            <div className="min-w-0 flex-1">
              <p className="truncate text-[12.5px] text-ink">{formatAuditAction(entry.action)}</p>
              <p className="text-[11px] text-muted">
                {entry.actorName} · {formatRelative(entry.timestamp)}
              </p>
            </div>
          </li>
        ))}
      </ul>
    )}
  </Panel>
);

/* ------------------------------------------------------------------- page */

export const DashboardPage: React.FC = () => {
  const { user, hasRole } = useAuth();
  const isAdmin = hasRole('SecurityAdmin');
  const isManager = hasRole('Manager');
  const isApprover = hasRole('Manager', 'AppOwner');

  const summary = useDashboard();
  const pending = usePendingApprovals(isApprover);
  const access = useMyAccess();
  const reviewItems = useMyReviewItems(isManager || isAdmin);
  const flagged = useFlaggedRequests(isAdmin);
  const campaigns = useReviewCampaigns(isAdmin);
  const audit = useAuditLogs({ pageSize: 6 }, isAdmin);
  const integrity = useAuditIntegrity(isAdmin);

  const grants = access.data?.items;
  const myRequests = useMyRequests({ pageSize: 50 });
  const inFlight = (myRequests.data?.items ?? []).filter((request) => isInFlight(request.status));

  const myPending = myRequests.data ? inFlight.length : (summary.data?.myPendingRequestsCount ?? 0);
  const expiringSoon = summary.data?.expiringSoon ?? [];
  const queue = pending.data?.items ?? [];

  const headline = (() => {
    if (summary.isLoading) return 'Loading your workspace…';
    if (isAdmin) {
      const issues = (flagged.data?.length ?? 0) + (summary.data?.overdueReviews ?? 0);
      return issues > 0
        ? `${issues} governance ${plural(issues, 'exception')} need a decision, and ${summary.data?.pendingApprovals ?? 0} requests are moving through approval.`
        : `No governance exceptions are open. ${summary.data?.pendingApprovals ?? 0} requests are moving through approval and the audit chain is intact.`;
    }
    if (isApprover) {
      const overThree = queue.filter((request) => aging(request.createdAt).hours >= 72).length;
      if (queue.length === 0) return 'Your approval queue is clear. Nothing is waiting on your decision right now.';
      return `${queue.length} ${plural(queue.length, 'request')} waiting on your decision${overThree > 0 ? `, ${overThree} of them older than three days` : ''}.`;
    }
    const active = grants?.length ?? 0;
    const soon = expiringSoon.length;
    if (active === 0 && myPending === 0) return 'You have no access granted yet. Start with a request and it will route to your manager, then the application owner.';
    return `${active} ${plural(active, 'application')} you can use today${soon > 0 ? `, ${soon} of them expiring within a week` : ''}${myPending > 0 ? `, and ${myPending} ${plural(myPending, 'request')} in flight` : ''}.`;
  })();

  return (
    <div className="space-y-6">
      <HomeHeader headline={headline} name={user?.fullName ?? ''} />

      {isAdmin && (
        <>
          <AdminPosture
            flagged={flagged.data?.length}
            flaggedLoading={flagged.isLoading}
            overdueReviews={summary.data?.overdueReviews}
            pendingOrg={summary.data?.pendingApprovals}
            campaigns={campaigns.data}
            integrity={integrity.data}
          />
          <div className="grid gap-4 lg:grid-cols-2">
            {flagged.data && flagged.data.length > 0 ? (
              <FlaggedList flagged={flagged.data} />
            ) : (
              <Panel title="Separation-of-duties conflicts" hint="Requests held because a policy rule matched.">
                {flagged.isLoading ? (
                  <ListSkeleton rows={2} label="Loading flagged conflicts" />
                ) : (
                  <EmptyState
                    icon={ShieldCheck}
                    tone="ok"
                    compact
                    title="No conflicts are open"
                    description="Every request that matched a separation-of-duties rule has been resolved."
                  />
                )}
              </Panel>
            )}
            <RecentAudit entries={audit.data?.items} />
          </div>
        </>
      )}

      {isApprover && (
        <div className={`grid items-start gap-4 ${isManager ? 'lg:grid-cols-[minmax(0,1.65fr)_minmax(0,1fr)]' : ''}`}>
          <ApproverSurface
            pending={pending.data?.items}
            isLoading={pending.isLoading}
            isError={pending.isError}
            onRetry={() => void pending.refetch()}
            reviewItems={reviewItems.data}
            isManager={isManager}
          />
          {isManager && (
            <div className="space-y-4">
              <Panel title="Your grants expiring" hint="Approved access of yours that ends within seven days." flush>
                {summary.isLoading ? (
                  <div className="px-5 py-4">
                    <ListSkeleton rows={2} label="Loading expiring access" />
                  </div>
                ) : expiringSoon.length === 0 ? (
                  <EmptyState
                    icon={Clock}
                    compact
                    title="Nothing of yours expires this week"
                    description="None of your approved grants reaches its expiry date in the next seven days."
                  />
                ) : (
                  <ul>
                    {expiringSoon.slice(0, 4).map((grant) => {
                      const days = daysUntil(grant.expiresAt);
                      return (
                        <li key={grant.id} className="flex items-center justify-between gap-3 border-b border-line/70 px-4 py-2.5 last:border-0 sm:px-5">
                          <div className="min-w-0">
                            <p className="truncate text-[12.5px] font-medium text-ink">{grant.requesterName}</p>
                            <p className="truncate text-[11.5px] text-muted">
                              {grant.applicationName} · {grant.level}
                            </p>
                          </div>
                          <span className={`shrink-0 text-[11.5px] font-medium ${(days ?? 0) <= 2 ? 'text-danger' : 'text-warn'}`}>
                            {expiryLabel(days)}
                          </span>
                        </li>
                      );
                    })}
                  </ul>
                )}
              </Panel>
            </div>
          )}
        </div>
      )}

      {!isAdmin && (!isApprover || (grants?.length ?? 0) > 0 || inFlight.length > 0) && (
        <RequesterSurface
          grants={grants}
          grantsLoading={access.isLoading}
          inFlight={inFlight}
          inFlightLoading={myRequests.isLoading}
          expiringSoon={expiringSoon}
        />
      )}

      {isAdmin && (
        <Panel title="Access expiring across the organisation" hint="Every approved grant that ends within seven days." flush>
          {summary.isLoading ? (
            <TableSkeleton columns={4} rows={3} label="Loading expiring access" />
          ) : expiringSoon.length === 0 ? (
            <EmptyState
              icon={Clock}
              compact
              title="No grants expire this week"
              description="Expiry dates are set when a request is approved. Nothing reaches its end date in the next seven days."
            />
          ) : (
            <div className="scroll-x">
              <table className={tableClass}>
                <thead>
                  <tr>
                    <th scope="col" className={thClass}>Person</th>
                    <th scope="col" className={thClass}>Application</th>
                    <th scope="col" className={thClass}>Level</th>
                    <th scope="col" className={`${thClass} text-right`}>Expires</th>
                  </tr>
                </thead>
                <tbody>
                  {expiringSoon.map((grant) => {
                    const days = daysUntil(grant.expiresAt);
                    return (
                      <tr key={grant.id} className={trInteractive}>
                        <td className={`${tdClass} font-medium text-ink`}>{grant.requesterName}</td>
                        <td className={`${tdClass} text-ink-soft`}>{grant.applicationName}</td>
                        <td className={`${tdClass} text-muted`}>{grant.level}</td>
                        <td className={`${tdClass} text-right`}>
                          <span className={`text-[12px] font-medium ${(days ?? 0) <= 2 ? 'text-danger' : 'text-warn'}`}>
                            {expiryLabel(days)}
                          </span>
                        </td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>
          )}
        </Panel>
      )}
    </div>
  );
};
