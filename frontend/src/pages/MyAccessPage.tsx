import React from 'react';
import { Link } from 'react-router-dom';
import { ArrowRight, CalendarClock, KeyRound, Plus } from 'lucide-react';
import { useMyAccess } from '../api/hooks';
import type { AccessRequest } from '../api/types';
import { PageHeader } from '../components/PageHeader';
import { Panel } from '../components/Panel';
import { PrimaryStat } from '../components/Metric';
import { EmptyState, ErrorState } from '../components/EmptyState';
import { MetricSkeleton } from '../components/Skeleton';
import { btnPrimary, btnSecondary, linkClass } from '../components/ui';
import { daysUntil, expiryLabel, expiryTone, formatDate, plural } from '../lib/format';

const toneBar: Record<string, string> = {
  fresh: 'bg-ok',
  steady: 'bg-accent',
  slow: 'bg-[#c07a2c]',
  stale: 'bg-danger',
};

/** Remaining fraction of the grant window, so the bar means something. */
function remainingFraction(grant: AccessRequest): number {
  if (!grant.expiresAt || !grant.accessGrantedAt) return 1;
  const start = new Date(grant.accessGrantedAt).getTime();
  const end = new Date(grant.expiresAt).getTime();
  const now = Date.now();
  if (end <= start) return 0;
  return Math.min(1, Math.max(0, (end - now) / (end - start)));
}

const GrantCard: React.FC<{ grant: AccessRequest }> = ({ grant }) => {
  const days = daysUntil(grant.expiresAt);
  const tone = expiryTone(days);
  const fraction = remainingFraction(grant);
  return (
    <article className="card flex flex-col p-4">
      <div className="flex items-start justify-between gap-3">
        <div className="min-w-0">
          <h3 className="truncate text-[14px] font-semibold text-ink">{grant.applicationName}</h3>
          <p className="mt-0.5 text-[12px] text-muted">
            {grant.requestedLevel} access · {grant.durationDays} day term
          </p>
        </div>
        <span className="shrink-0 rounded bg-sunken px-1.5 py-0.5 text-[11px] font-medium text-ink-soft">
          {grant.requestedLevel}
        </span>
      </div>

      <p className="mt-3 line-clamp-2 text-[12px] leading-relaxed text-muted">{grant.justification}</p>

      <div className="mt-auto pt-3">
        <div className="h-1 w-full overflow-hidden rounded-full bg-sunken" aria-hidden="true">
          <div className={`h-full rounded-full ${toneBar[tone]}`} style={{ width: `${Math.round(fraction * 100)}%` }} />
        </div>
        <div className="mt-2 flex items-center justify-between gap-3">
          <span className="text-[11.5px] text-muted">
            Granted {formatDate(grant.accessGrantedAt)} · ends {formatDate(grant.expiresAt)}
          </span>
          <span
            className={`shrink-0 text-[11.5px] font-medium ${
              tone === 'stale' ? 'text-danger' : tone === 'slow' ? 'text-warn' : 'text-muted'
            }`}
          >
            {expiryLabel(days)}
          </span>
        </div>
      </div>
    </article>
  );
};

export const MyAccessPage: React.FC = () => {
  const { data, isLoading, isError, refetch, isFetching } = useMyAccess();
  const grants = [...(data?.items ?? [])].sort(
    (a, b) => new Date(a.expiresAt ?? 8.64e15).getTime() - new Date(b.expiresAt ?? 8.64e15).getTime(),
  );

  const soonest = grants[0];
  const soonestDays = soonest ? daysUntil(soonest.expiresAt) : null;
  const expiringSoon = grants.filter((grant) => {
    const days = daysUntil(grant.expiresAt);
    return days != null && days <= 7;
  });

  return (
    <div className="space-y-5">
      <PageHeader
        eyebrow="My work"
        title="My access"
        description="What you can use right now. Every grant ends on its expiry date, and you can request an extension before it does."
        actions={
          <Link to="/requests/new" className={btnPrimary}>
            <Plus className="h-3.5 w-3.5" aria-hidden="true" />
            Request access
          </Link>
        }
        meta={
          data ? (
            <>
              <span>
                {grants.length} active {plural(grants.length, 'grant')}
              </span>
              {expiringSoon.length > 0 && (
                <>
                  <span aria-hidden="true" className="text-line-strong">·</span>
                  <span className="font-medium text-warn">
                    {expiringSoon.length} {plural(expiringSoon.length, 'grant')} ending within 7 days
                  </span>
                </>
              )}
            </>
          ) : undefined
        }
      />

      {isLoading ? (
        <Panel>
          <MetricSkeleton />
        </Panel>
      ) : isError ? (
        <Panel>
          <ErrorState
            title="Your access could not load"
            description="The governance service did not respond. Your access has not changed."
            onRetry={() => void refetch()}
            retrying={isFetching}
          />
        </Panel>
      ) : grants.length === 0 ? (
        <Panel>
          <EmptyState
            icon={KeyRound}
            title="You do not hold any access yet"
            description="Approved access appears here with an expiry date. Nothing is granted without a request, a manager decision, and the application owner’s approval."
            action={
              <Link to="/requests/new" className={btnPrimary}>
                <Plus className="h-3.5 w-3.5" aria-hidden="true" />
                Request your first application
              </Link>
            }
          />
        </Panel>
      ) : (
        <>
          {soonest && soonestDays != null && soonestDays <= 7 && (
            <section className="card overflow-hidden">
              <div className="flex flex-col gap-4 p-5 sm:flex-row sm:items-center sm:justify-between">
                <div className="flex items-start gap-4">
                  <span className="mt-1 flex h-9 w-9 shrink-0 items-center justify-center rounded-full border border-warn/30 bg-warn-soft text-warn">
                    <CalendarClock className="h-4 w-4" aria-hidden="true" />
                  </span>
                  <div>
                    <p className="eyebrow">Next to expire</p>
                    <p className="mt-1 text-[15px] font-semibold text-ink">
                      {soonest.applicationName} ends {expiryLabel(soonestDays).toLowerCase()}
                    </p>
                    <p className="mt-1 max-w-[60ch] text-[12.5px] leading-relaxed text-muted">
                      On {formatDate(soonest.expiresAt)} this {soonest.requestedLevel.toLowerCase()} grant stops working.
                      Request an extension now if the work continues; otherwise let it lapse.
                    </p>
                  </div>
                </div>
                <div className="flex shrink-0 items-center gap-2">
                  <Link to="/requests/new" className={btnSecondary}>
                    Request extension
                  </Link>
                  <Link to="/requests" className={btnSecondary}>
                    See request
                  </Link>
                </div>
              </div>
            </section>
          )}

          <div className="grid gap-4 sm:grid-cols-2 xl:grid-cols-3">
            {grants.map((grant) => (
              <GrantCard key={grant.id} grant={grant} />
            ))}
          </div>

          <Panel title="How long access lasts" hint="Every grant is time-bound by policy.">
            <div className="grid gap-6 sm:grid-cols-[minmax(0,12rem)_minmax(0,1fr)]">
              <PrimaryStat
                label="Soonest expiry"
                value={soonestDays ?? '—'}
                unit={soonestDays != null ? plural(Math.abs(soonestDays), 'day') : undefined}
                tone={soonestDays != null && soonestDays <= 7 ? 'warn' : 'default'}
                hint={soonest ? `${soonest.applicationName}, ${expiryLabel(soonestDays).toLowerCase()}` : undefined}
              />
              <div className="text-[12.5px] leading-relaxed text-muted">
                <p>
                  When a grant expires, the access is removed automatically and an audit record is written. Nothing carries
                  over to the next term.
                </p>
                <p className="mt-2">
                  An extension is a new request: it goes back to your manager and the application owner, and it starts from
                  the day it is approved.
                </p>
                <p className="mt-2">
                  Need a grant that should not be here?{' '}
                  <Link to="/requests" className={linkClass}>
                    Find the request
                  </Link>{' '}
                  and check who approved it, or ask a security admin to review it.
                </p>
              </div>
            </div>
          </Panel>
        </>
      )}
    </div>
  );
};
