import React, { useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import {
  useApproveRequest,
  useAuditIntegrity,
  useAuditLogs,
  useDashboard,
  useFlaggedRequests,
  useMyRequests,
  usePendingApprovals,
  useRejectRequest,
  useResolveSodConflict,
  useReviewCampaigns,
  useSodRules,
} from '../api/hooks';
import type { AccessRequest, ExpiringGrant, FlaggedRequest, ReviewCampaign, SodRule } from '../api/types';
import { useAuth } from '../auth/AuthContext';
import { Dialog } from '../components/Dialog';
import { Badge, ChainRows, Empty, Kv, Meter, Notice, PageHead, RequestStatusBadge, Seal, SectionHead, Skeleton } from '../components/kit';
import { useListKeys } from '../shell/useListKeys';
import { aging, daysUntil, expiryLabel, formatDate, formatLongDate, formatRelative, greeting, leftLabel } from '../lib/format';
import s from '../styles/ui.module.css';

type Item =
  | { key: string; kind: 'conflict'; request: FlaggedRequest }
  | { key: string; kind: 'approval'; request: AccessRequest }
  | { key: string; kind: 'campaign'; campaign: ReviewCampaign }
  | { key: string; kind: 'expiring'; grant: ExpiringGrant };

/**
 * Home is a queue, not a dashboard: the exceptions that need a decision, the
 * certifications running, the grants about to lapse, and the record of whatever
 * is selected. One number carries the page.
 */
export const DashboardPage: React.FC = () => {
  const { user, hasRole } = useAuth();
  const isAdmin = hasRole('SecurityAdmin');
  const isApprover = hasRole('Manager', 'AppOwner');
  const isReviewer = hasRole('Manager', 'SecurityAdmin');

  const { data: summary, isLoading } = useDashboard();
  const { data: flagged } = useFlaggedRequests(isAdmin);
  const { data: pending } = usePendingApprovals(isApprover);
  const { data: campaigns } = useReviewCampaigns(isReviewer);
  const { data: rules } = useSodRules(isAdmin);
  const { data: integrity } = useAuditIntegrity(isAdmin);
  const { data: audit } = useAuditLogs({ page: 1, pageSize: 5 }, isAdmin);
  const { data: myRequests } = useMyRequests({ pageSize: 50 });

  const resolve = useResolveSodConflict();
  const approve = useApproveRequest();
  const reject = useRejectRequest();

  const [decision, setDecision] = useState<{ item: Item; allow: boolean } | null>(null);
  const [note, setNote] = useState('');
  const [error, setError] = useState('');

  const openCampaigns = (campaigns ?? []).filter((campaign) => !campaign.isCompleted);
  const expiring = summary?.expiringSoon ?? [];
  const conflicts = flagged ?? [];
  const approvals = pending?.items ?? [];
  const myInFlight = (myRequests?.items ?? []).filter((request) =>
    ['PendingManager', 'PendingOwner', 'FlaggedForReview'].includes(request.status),
  );

  const groups = useMemo(() => {
    const list: { title: string; items: Item[] }[] = [];
    if (conflicts.length > 0) {
      list.push({
        title: 'Conflicts',
        items: conflicts.map((request) => ({ key: `conflict-${request.id}`, kind: 'conflict' as const, request })),
      });
    }
    if (approvals.length > 0) {
      list.push({
        title: 'Waiting on you',
        items: approvals.map((request) => ({ key: `approval-${request.id}`, kind: 'approval' as const, request })),
      });
    }
    if (openCampaigns.length > 0) {
      list.push({
        title: 'Certification',
        items: openCampaigns.map((campaign) => ({ key: `campaign-${campaign.id}`, kind: 'campaign' as const, campaign })),
      });
    }
    if (expiring.length > 0) {
      list.push({
        title: 'Expiring',
        items: expiring.map((grant) => ({ key: `expiring-${grant.id}`, kind: 'expiring' as const, grant })),
      });
    }
    if (list.length === 0 && myInFlight.length > 0) {
      list.push({
        title: 'In flight',
        items: myInFlight.map((request) => ({ key: `request-${request.id}`, kind: 'approval' as const, request })),
      });
    }
    return list;
  }, [conflicts, approvals, openCampaigns, expiring, myInFlight]);

  const flat = groups.flatMap((group) => group.items);
  const { index, setIndex } = useListKeys(flat.length, (i) => setIndex(i));
  const selected = flat[Math.min(index, Math.max(0, flat.length - 1))];

  const inFlight = (summary?.requestsPerApp ?? []).reduce((total, row) => total + row.pending, 0);
  const exceptions = conflicts.length + (summary?.overdueReviews ?? 0);
  const chain = integrity?.isValid ? integrity.totalRecords : null;

  const ruleFor = (request: FlaggedRequest): SodRule | undefined =>
    (rules ?? []).find(
      (rule) =>
        rule.isActive &&
        ((rule.firstApplicationId === request.applicationId && rule.firstLevel === request.requestedLevel) ||
          (rule.secondApplicationId === request.applicationId && rule.secondLevel === request.requestedLevel)),
    );

  const submitDecision = async () => {
    if (!decision) return;
    setError('');
    try {
      if (decision.item.kind === 'conflict') {
        await resolve.mutateAsync({ id: decision.item.request.id, allow: decision.allow, note });
      } else if (decision.item.kind === 'approval') {
        if (decision.allow) await approve.mutateAsync({ id: decision.item.request.id, note });
        else await reject.mutateAsync({ id: decision.item.request.id, reason: note || 'Rejected without a note.' });
      }
      setDecision(null);
      setNote('');
    } catch (failure) {
      const message = (failure as { response?: { data?: { message?: string } } })?.response?.data?.message;
      setError(message ?? 'The decision did not go through. Try again.');
    }
  };

  if (isLoading || !summary) {
    return (
      <div className={s.page}>
        <Skeleton lines={6} />
      </div>
    );
  }

  const firstName = user?.fullName?.split(' ')[0] ?? '';

  return (
    <div className={s.page}>
      <PageHead
        docket={[formatLongDate(new Date()), user?.roles.includes('SecurityAdmin') ? 'Security admin' : 'Employee']}
        title={`${greeting()}, ${firstName}`}
        standfirst={
          isAdmin
            ? `${exceptions} governance ${exceptions === 1 ? 'exception needs' : 'exceptions need'} a decision, and ${inFlight} ${
                inFlight === 1 ? 'request is' : 'requests are'
              } moving through approval.`
            : `${myInFlight.length} ${myInFlight.length === 1 ? 'request is' : 'requests are'} in flight, and ${expiring.length} ${
                expiring.length === 1 ? 'grant expires' : 'grants expire'
              } within the week.`
        }
        aside={
          isApprover ? (
            <>
              <b>{summary.pendingApprovals} waiting on you</b>
              <span>median {Math.round(summary.approvalTimes[1]?.avgHours ?? 0)} h at the owner</span>
            </>
          ) : undefined
        }
      />

      <div className={s.inline} style={{ gap: 'var(--s5)', padding: 'var(--s4) 0', flexWrap: 'wrap' }} data-testid="scope-line">
        <ScopeFigure label="Open exceptions" value={exceptions} />
        {isAdmin && <ScopeFigure label="SoD conflicts" value={conflicts.length} tone={conflicts.length ? 'alert' : undefined} />}
        {isReviewer && <ScopeFigure label="Overdue campaigns" value={summary.overdueReviews} tone={summary.overdueReviews ? 'warn' : undefined} />}
        <ScopeFigure label="Requests in flight" value={inFlight} />
        {!isAdmin && <ScopeFigure label="My active access" value={summary.myActiveAccessCount} />}
        <span className={s.spacer} />
        {chain !== null ? (
          <span className={s.inline} style={{ gap: 'var(--s2)' }} data-testid="chain-status">
            <span className={s.ok} style={{ fontSize: 'var(--fs-small)' }}>
              Chain intact
            </span>
            <span className={s.mono}>{chain}</span>
          </span>
        ) : null}
      </div>

      <div className={s.split}>
        <div className={s.splitList}>
          {groups.length === 0 && (
            <Empty title="Nothing is waiting." action={<Link className={s.sectionAction} to="/requests/new">Request access</Link>}>
              No exception, approval or expiry needs you today. The audit chain is the record of that.
            </Empty>
          )}

          {groups.map((group) => (
            <section key={group.title} className={s.section} aria-labelledby={`group-${group.title}`}>
              <SectionHead
                title={group.title}
                count={group.items.length}
                action={
                  group.title === 'Certification' ? (
                    <Link className={s.sectionAction} to="/reviews">
                      Manage campaigns
                    </Link>
                  ) : group.title === 'Expiring' ? (
                    <Link className={s.sectionAction} to="/my-access">
                      All grants
                    </Link>
                  ) : group.title === 'Conflicts' ? (
                    <Link className={s.sectionAction} to="/audit-logs">
                      Audit log
                    </Link>
                  ) : undefined
                }
              />
              <div className={s.list} id={`group-${group.title}`}>
                {group.items.map((item) => {
                  const position = flat.findIndex((entry) => entry.key === item.key);
                  return (
                    <HomeRow
                      key={item.key}
                      item={item}
                      selected={item.key === selected?.key}
                      onSelect={() => setIndex(position)}
                      onOpen={() => setIndex(position)}
                    />
                  );
                })}
              </div>
            </section>
          ))}
        </div>

        <aside className={s.splitPanel}>
          <RecordPanel
            item={selected}
            chain={(audit?.items ?? []).slice(0, 5)}
            chainTotal={chain}
            rule={selected?.kind === 'conflict' ? ruleFor(selected.request) : undefined}
            others={conflicts.filter((request) => selected?.kind === 'conflict' && request.id !== selected.request.id)}
            onDecide={(allow) => {
              if (!selected) return;
              setNote('');
              setError('');
              setDecision({ item: selected, allow });
            }}
            onSelectOther={(id) => {
              const position = flat.findIndex((entry) => entry.key === `conflict-${id}`);
              if (position >= 0) setIndex(position);
            }}
          />
        </aside>
      </div>

      <Dialog
        open={decision !== null}
        onClose={() => setDecision(null)}
        title={
          decision?.item.kind === 'conflict'
            ? decision.allow
              ? 'Clear the conflict'
              : 'Reject the request'
            : decision?.allow
              ? 'Approve request'
              : 'Reject request'
        }
        eyebrow={decision?.allow ? 'Recorded against your name' : 'The requester is told why'}
        testId="decision-dialog"
        actions={
          <>
            <button type="button" className={s.btn} onClick={() => setDecision(null)}>
              Cancel
            </button>
            <button
              type="button"
              className={`${s.btn} ${decision?.allow ? s.btnPrimary : s.btnDanger}`}
              onClick={submitDecision}
              disabled={resolve.isPending || approve.isPending || reject.isPending}
              data-testid="confirm-decision"
            >
              {resolve.isPending || approve.isPending || reject.isPending
                ? 'Committing…'
                : decision?.allow
                  ? 'Commit decision'
                  : 'Reject'}
            </button>
          </>
        }
      >
        <p>
          {decision?.allow
            ? 'The decision is written to the audit chain with your name, the reason you give, and the rule it clears.'
            : 'A rejection closes the request and writes the reason you give to the audit chain.'}
        </p>
        <label className={s.field}>
          <span className={s.label}>{decision?.allow ? 'Reason (optional)' : 'Reason (required)'}</span>
          <textarea
            className={s.textarea}
            value={note}
            onChange={(event) => setNote(event.target.value)}
            placeholder={decision?.allow ? 'Why this exception is acceptable.' : 'Why this access cannot be granted.'}
            data-testid="decision-note"
          />
        </label>
        {error && <p className={s.error}>{error}</p>}
      </Dialog>
    </div>
  );
};

const ScopeFigure: React.FC<{ label: string; value: number; tone?: 'alert' | 'warn' }> = ({ label, value, tone }) => (
  <span className={s.inline} style={{ gap: 8 }}>
    <span
      className={s.mono}
      style={{
        fontSize: 15,
        color: tone === 'alert' ? 'var(--conflict)' : tone === 'warn' ? 'var(--expiring)' : 'var(--ink)',
      }}
    >
      {value}
    </span>
    <span className={s.labelText}>{label}</span>
  </span>
);

/* ------------------------------------------------------------------ rows */

const HomeRow: React.FC<{ item: Item; selected: boolean; onSelect: () => void; onOpen: () => void }> = ({
  item,
  selected,
  onSelect,
  onOpen,
}) => {
  const common = {
    className: `${s.row} ${selected ? s.rowSelected : ''}`,
    onClick: onSelect,
    onFocus: onSelect,
    'aria-current': selected ? ('true' as const) : undefined,
    type: 'button' as const,
  };

  if (item.kind === 'conflict') {
    const age = aging(item.request.createdAt);
    return (
      <button {...common} data-testid={`row-conflict-${item.request.id}`}>
        <span className={s.gut} aria-hidden="true">
          {selected ? '▸' : ''}
        </span>
        <span className={s.rowMain}>
          <span className={s.rowName}>
            <b>{item.request.requesterName}</b>
            <i>
              {item.request.applicationName} · {item.request.requestedLevel}
            </i>
          </span>
          <span className={s.rowSub}>Separation of duties · manager approved · a security admin must decide</span>
        </span>
        <span className={s.rowMeta}>{age.hours < 48 ? `${Math.round(age.hours)} h` : `${Math.floor(age.hours / 24)} d`} in queue</span>
        <span className={`${s.rowFig} ${age.tone === 'stale' || age.tone === 'slow' ? s.rowFigAlert : ''}`}>{item.request.durationDays} d term</span>
        <span className={s.rowKey}>⏎</span>
      </button>
    );
  }

  if (item.kind === 'approval') {
    return (
      <button {...common} data-testid={`row-approval-${item.request.id}`} onClick={onOpen}>
        <span className={s.gut} aria-hidden="true">
          {selected ? '▸' : ''}
        </span>
        <span className={s.rowMain}>
          <span className={s.rowName}>
            <b>{item.request.requesterName}</b>
            <i>
              {item.request.applicationName} · {item.request.requestedLevel}
            </i>
          </span>
          <span className={s.rowSub}>{item.request.justification}</span>
        </span>
        <span className={s.rowMeta}>{aging(item.request.createdAt).label}</span>
        <span className={s.rowFig}>{item.request.durationDays} d</span>
        <span className={s.rowKey}>⏎</span>
      </button>
    );
  }

  if (item.kind === 'campaign') {
    const decided = item.campaign.totalItems - item.campaign.pendingItems;
    return (
      <button {...common} data-testid={`row-campaign-${item.campaign.id}`}>
        <span className={s.gut} aria-hidden="true">
          {selected ? '▸' : ''}
        </span>
        <span className={s.rowMain}>
          <span className={s.rowName}>
            <b>{item.campaign.name}</b>
            <i>{item.campaign.isOverdue ? `overdue ${Math.abs(daysUntil(item.campaign.dueDate) ?? 0)} d` : `due ${formatDate(item.campaign.dueDate)}`}</i>
          </span>
          <span className={s.rowSub}>
            {decided} of {item.campaign.totalItems} decided · {item.campaign.revokedItems} revoked
          </span>
        </span>
        <span className={s.rowMeta}>
          <Meter
            value={decided}
            total={item.campaign.totalItems}
            tone={item.campaign.isOverdue ? 'alert' : decided === item.campaign.totalItems ? 'ok' : 'neutral'}
          />
        </span>
        <span className={`${s.rowFig} ${item.campaign.isOverdue ? s.rowFigWarn : ''}`}>
          {decided}/{item.campaign.totalItems}
        </span>
        <span className={s.rowKey}>⏎</span>
      </button>
    );
  }

  const days = daysUntil(item.grant.expiresAt);
  return (
    <button {...common} data-testid={`row-expiring-${item.grant.id}`}>
      <span className={s.gut} aria-hidden="true">
        {selected ? '▸' : ''}
      </span>
      <span className={s.rowMain}>
        <span className={s.rowName}>
          <b>{item.grant.requesterName}</b>
          <i>
            {item.grant.applicationName} · {item.grant.level}
          </i>
        </span>
        <span className={s.rowSub}>Expires {formatDate(item.grant.expiresAt)}</span>
      </span>
      <span className={s.rowMeta} aria-hidden="true" />
      <span className={`${s.rowFig} ${days !== null && days <= 3 ? s.rowFigWarn : ''}`}>{leftLabel(days)}</span>
      <span className={s.rowKey}>⏎</span>
    </button>
  );
};

/* ----------------------------------------------------------------- panel */

const RecordPanel: React.FC<{
  item?: Item;
  chain: { id: number; sequenceNumber: number; action: string; timestamp: string }[];
  chainTotal: number | null;
  rule?: SodRule;
  others: FlaggedRequest[];
  onDecide: (allow: boolean) => void;
  onSelectOther: (id: number) => void;
}> = ({ item, chain, chainTotal, rule, others, onDecide, onSelectOther }) => {
  if (!item) {
    return (
      <div className={s.panel}>
        <p className={s.labelText}>Record</p>
        <p className={s.panelBody} style={{ marginTop: 'var(--s3)' }}>
          Select a row to read the record behind it.
        </p>
      </div>
    );
  }

  if (item.kind === 'conflict') {
    const request = item.request;
    return (
      <div className={s.panel} data-testid="record-panel">
        <p className={s.panelEyebrow}>
          <span className={`${s.dot} ${s.dotLive}`} aria-hidden="true" />
          SoD conflict · open
        </p>
        <h2 className={s.panelTitle}>{request.requesterName}</h2>
        <p className={s.panelSub}>
          {request.applicationName} · {request.requestedLevel} · {aging(request.createdAt).label}
        </p>

        <div className={s.panelRule} />
        <p className={s.panelLabel}>Request path</p>
        <div className={s.pathList}>
          <div className={`${s.pathItem} ${s.pathDone}`}>
            <span className={s.pathDot} />
            <span>Submitted</span>
            <span className={s.pathTime}>{formatRelative(request.createdAt)}</span>
          </div>
          <div className={`${s.pathItem} ${s.pathDone}`}>
            <span className={s.pathDot} />
            <span>Manager approved</span>
            <span className={s.pathTime}>{formatRelative(request.createdAt)}</span>
          </div>
          <div className={`${s.pathItem} ${s.pathNow}`}>
            <span className={s.pathDot} />
            <span>Held for SoD review</span>
            <span className={s.pathTime}>now</span>
          </div>
        </div>

        <div className={s.panelRule} />
        <p className={s.panelLabel}>Why this is here</p>
        <p className={s.panelBody}>
          A manager approved it. <em>Policy says a security admin must clear or reject it</em>, because the level completes a
          combination the rule set forbids.
        </p>
        {rule && (
          <div style={{ marginTop: 'var(--s3)' }}>
            <p className={s.panelBody}>
              {rule.firstApplicationName} · {rule.firstLevel} <span className={s.faint}>against</span> {rule.secondApplicationName} ·{' '}
              {rule.secondLevel}
            </p>
            <p className={s.hint} style={{ marginTop: 4 }}>
              {rule.description}
            </p>
          </div>
        )}

        <div className={s.panelRule} />
        <p className={s.panelLabel}>Decision</p>
        <div className={s.actions}>
          <button type="button" className={`${s.btn} ${s.btnPrimary}`} onClick={() => onDecide(true)} data-testid="decision-allow">
            Clear the exception
            <span className={s.btnKey}>⌘⏎</span>
          </button>
          <button type="button" className={`${s.btn} ${s.btnDanger}`} onClick={() => onDecide(false)} data-testid="decision-deny">
            Reject the request
          </button>
        </div>

        {others.length > 0 && (
          <>
            <div className={s.panelRule} />
            <p className={s.panelLabel}>
              Also open <span>{others.length}</span>
            </p>
            {others.map((other) => (
              <button
                key={other.id}
                type="button"
                className={`${s.btn} ${s.btnQuiet} ${s.btnSmall}`}
                style={{ width: '100%', justifyContent: 'space-between' }}
                onClick={() => onSelectOther(other.id)}
              >
                <span>
                  {other.requesterName} · {other.applicationName}
                </span>
                <span className={s.mono}>{aging(other.createdAt).label}</span>
              </button>
            ))}
          </>
        )}

        <div className={s.panelFoot} data-testid="chain-foot">
          <p className={s.panelLabel}>
            Chain <b style={{ color: 'var(--verified)' }}>{chainTotal !== null ? `sealed · ${chainTotal}` : 'unverified'}</b>
          </p>
          <ChainRows entries={chain as never} limit={3} />
          <div className={s.panelSeal}>
            <span>Hash chain</span>
            <Seal records={chainTotal ?? 0} />
          </div>
        </div>
      </div>
    );
  }

  if (item.kind === 'approval') {
    const request = item.request;
    return (
      <div className={s.panel} data-testid="record-panel">
        <p className={`${s.panelEyebrow} ${s.panelEyebrowQuiet}`}>
          <span className={s.dot} aria-hidden="true" />
          {request.status === 'FlaggedForReview' ? 'Conflict · open' : 'Approval · waiting on you'}
        </p>
        <h2 className={s.panelTitle}>{request.requesterName}</h2>
        <p className={s.panelSub}>
          {request.applicationName} · {request.requestedLevel} · {request.durationDays} d
        </p>

        <div className={s.panelRule} />
        <p className={s.panelLabel}>Justification</p>
        <p className={s.panelBody}>{request.justification}</p>

        <div className={s.panelRule} />
        <p className={s.panelLabel}>Request path</p>
        <div className={s.pathList}>
          <div className={`${s.pathItem} ${s.pathDone}`}>
            <span className={s.pathDot} />
            <span>Submitted</span>
            <span className={s.pathTime}>{formatRelative(request.createdAt)}</span>
          </div>
          <div className={`${s.pathItem} ${request.managerDecisionAt ? s.pathDone : s.pathNow}`}>
            <span className={s.pathDot} />
            <span>Manager decision</span>
            <span className={s.pathTime}>{request.managerDecisionAt ? formatRelative(request.managerDecisionAt) : 'waiting'}</span>
          </div>
          <div className={`${s.pathItem} ${request.ownerDecisionAt ? s.pathDone : s.pathNow}`}>
            <span className={s.pathDot} />
            <span>Owner decision</span>
            <span className={s.pathTime}>{request.ownerDecisionAt ? formatRelative(request.ownerDecisionAt) : 'now'}</span>
          </div>
        </div>

        <div className={s.panelRule} />
        <p className={s.panelLabel}>Decision</p>
        <div className={s.actions}>
          <button type="button" className={`${s.btn} ${s.btnPrimary}`} onClick={() => onDecide(true)} data-testid="decision-allow">
            Approve
          </button>
          <button type="button" className={`${s.btn} ${s.btnDanger}`} onClick={() => onDecide(false)} data-testid="decision-deny">
            Reject
          </button>
        </div>

        <div className={s.panelFoot}>
          <p className={s.panelLabel}>
            Chain <b style={{ color: 'var(--verified)' }}>{chainTotal !== null ? `sealed · ${chainTotal}` : 'unverified'}</b>
          </p>
          <ChainRows entries={chain as never} limit={5} />
        </div>
      </div>
    );
  }

  if (item.kind === 'campaign') {
    const campaign = item.campaign;
    const decided = campaign.totalItems - campaign.pendingItems;
    return (
      <div className={s.panel} data-testid="record-panel">
        <p className={`${s.panelEyebrow} ${campaign.isOverdue ? '' : s.panelEyebrowQuiet}`}>
          <span className={s.dot} aria-hidden="true" />
          Certification · {campaign.isOverdue ? 'overdue' : 'open'}
        </p>
        <h2 className={s.panelTitle}>{campaign.name}</h2>
        <p className={s.panelSub}>
          {campaign.initiatedByName} · due {formatDate(campaign.dueDate)}
        </p>

        <div className={s.panelRule} />
        <p className={s.panelLabel}>Progress</p>
        <Meter value={decided} total={campaign.totalItems} tone={campaign.isOverdue ? 'alert' : 'ok'} />
        <div style={{ marginTop: 'var(--s3)' }}>
          <Kv
            rows={[
              ['Decided', `${decided} of ${campaign.totalItems}`],
              ['Confirmed', String(campaign.confirmedItems)],
              ['Revoked', String(campaign.revokedItems)],
              ['Left', String(campaign.pendingItems)],
            ]}
          />
        </div>

        <div className={s.panelRule} />
        <p className={s.panelBody}>
          A revocation expires the underlying grant immediately and writes a record to the chain.
        </p>

        <div className={s.panelFoot}>
          <Link className={`${s.btn} ${s.btnPrimary}`} to="/reviews">
            Open the review queue
          </Link>
        </div>
      </div>
    );
  }

  const days = daysUntil(item.grant.expiresAt);
  return (
    <div className={s.panel} data-testid="record-panel">
      <p className={`${s.panelEyebrow} ${days !== null && days <= 2 ? '' : s.panelEyebrowQuiet}`}>
        <span className={s.dot} aria-hidden="true" />
        Grant · expiring
      </p>
      <h2 className={s.panelTitle}>{item.grant.requesterName}</h2>
      <p className={s.panelSub}>
        {item.grant.applicationName} · {item.grant.level}
      </p>

      <div className={s.panelRule} />
      <p className={s.panelLabel}>Expiry</p>
      <Kv
        rows={[
          ['Expires', formatDate(item.grant.expiresAt)],
          ['In', expiryLabel(days)],
          ['Grant', `#${item.grant.id}`],
        ]}
      />

      <div className={s.panelRule} />
      <p className={s.panelBody}>
        Every grant carries the date it ends. When it lapses the access is withdrawn and the record stays.
      </p>

      <div className={s.panelFoot}>
        <div className={s.actions}>
          <Link className={s.btn} to="/my-access">
            My access
          </Link>
          <Badge tone={days !== null && days <= 3 ? 'warn' : 'neutral'}>{expiryLabel(days)}</Badge>
        </div>
      </div>
    </div>
  );
};
