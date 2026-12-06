import React, { useState } from 'react';
import { Link } from 'react-router-dom';
import { ClipboardCheck, Plus, ShieldCheck } from 'lucide-react';
import { apiErrorMessage, useDecideReviewItem, useMyReviewItems, useReviewCampaigns, useStartCampaign } from '../api/hooks';
import type { ReviewItem } from '../api/types';
import { useAuth } from '../auth/AuthContext';
import { PageHeader } from '../components/PageHeader';
import { Panel } from '../components/Panel';
import { Dialog } from '../components/Overlay';
import { Notice, StatusBadge } from '../components/StatusBadge';
import { ProgressLine } from '../components/Metric';
import { EmptyState, ErrorState } from '../components/EmptyState';
import { ListSkeleton, TableSkeleton } from '../components/Skeleton';
import { Tabs, TabPanel } from '../components/Tabs';
import {
  btnApprove,
  btnPrimary,
  btnReject,
  btnSecondary,
  fieldClass,
  hintClass,
  labelClass,
  tableClass,
  tdClass,
  textareaClass,
  thClass,
  trStatic,
} from '../components/ui';
import { daysUntil, formatDate, formatDateTime, plural } from '../lib/format';

type Pending = { item: ReviewItem; confirm: boolean } | null;

export const AccessReviewsPage: React.FC = () => {
  const { hasRole } = useAuth();
  const isAdmin = hasRole('SecurityAdmin');
  const [tab, setTab] = useState('assigned');
  const [decision, setDecision] = useState<Pending>(null);
  const [note, setNote] = useState('');
  const [actionError, setActionError] = useState('');
  const [result, setResult] = useState('');
  const [launchOpen, setLaunchOpen] = useState(false);
  const [campaignName, setCampaignName] = useState('');
  const [dueInDays, setDueInDays] = useState(14);
  const [launchError, setLaunchError] = useState('');

  const items = useMyReviewItems();
  const campaigns = useReviewCampaigns(isAdmin);
  const decide = useDecideReviewItem();
  const start = useStartCampaign();

  const assigned = items.data ?? [];
  const overdue = assigned.filter((item) => item.isOverdue).length;
  const openCampaigns = (campaigns.data ?? []).filter((campaign) => !campaign.isCompleted);

  const submitDecision = async () => {
    if (!decision) return;
    setActionError('');
    try {
      await decide.mutateAsync({ itemId: decision.item.id, confirm: decision.confirm, note: note.trim() || (decision.confirm ? 'Confirmed during review' : 'Revoked during review') });
      setResult(
        decision.confirm
          ? `Confirmed ${decision.item.employeeName}'s access to ${decision.item.applicationName}.`
          : `Revoked ${decision.item.employeeName}'s access to ${decision.item.applicationName}. The grant is now expired.`,
      );
      setDecision(null);
      setNote('');
    } catch (failure) {
      setActionError(apiErrorMessage(failure, 'The decision was not recorded. Refresh and try again.'));
      setDecision(null);
    }
  };

  return (
    <div className="space-y-5">
      <PageHeader
        eyebrow="Governance"
        title="Access reviews"
        description="Managers certify that the access their team holds is still needed. Revoking during a review ends the grant immediately."
        actions={
          isAdmin ? (
            <button type="button" className={btnPrimary} onClick={() => setLaunchOpen(true)}>
              <Plus className="h-3.5 w-3.5" aria-hidden="true" />
              Launch campaign
            </button>
          ) : undefined
        }
        meta={
          <>
            <span>
              {assigned.length} {plural(assigned.length, 'item')} assigned to you
            </span>
            {overdue > 0 && (
              <>
                <span aria-hidden="true" className="text-line-strong">·</span>
                <span className="font-medium text-danger">{overdue} overdue</span>
              </>
            )}
            {isAdmin && openCampaigns.length > 0 && (
              <>
                <span aria-hidden="true" className="text-line-strong">·</span>
                <span>
                  {openCampaigns.length} open {plural(openCampaigns.length, 'campaign')}
                </span>
              </>
            )}
          </>
        }
      />

      <div role="status" aria-live="polite" className="empty:hidden">
        {result && (
          <Notice tone="ok" live title={result}>
            The decision is recorded in the audit log.
          </Notice>
        )}
      </div>
      {actionError && (
        <Notice tone="danger" live title="Decision not recorded">
          {actionError}
        </Notice>
      )}

      <Panel flush>
        <div className="px-4 pt-3 sm:px-5">
          <Tabs
            label="Access review views"
            value={tab}
            onChange={setTab}
            items={[
              { id: 'assigned', label: 'Assigned to me', count: assigned.length, tone: overdue > 0 ? 'danger' : 'default' },
              ...(isAdmin ? [{ id: 'campaigns', label: 'Campaigns', count: campaigns.data?.length }] : []),
            ]}
          />
        </div>

        <TabPanel id={tab}>
          {tab === 'assigned' ? (
            items.isLoading ? (
              <ListSkeleton rows={3} label="Loading your review items" />
            ) : items.isError ? (
              <ErrorState compact title="Review items could not load" onRetry={() => void items.refetch()} />
            ) : assigned.length === 0 ? (
              <EmptyState
                icon={ShieldCheck}
                tone="ok"
                title="Nothing is assigned to you"
                description="You have certified every access item for the campaigns you are part of. A security admin can start a new campaign at any time."
                action={
                  isAdmin ? (
                    <button type="button" className={btnSecondary} onClick={() => setLaunchOpen(true)}>
                      Launch a campaign
                    </button>
                  ) : undefined
                }
              />
            ) : (
              <ul>
                {assigned.map((item) => {
                  const days = daysUntil(item.dueDate);
                  return (
                    <li key={item.id} className="border-b border-line px-4 py-3.5 last:border-0 sm:px-5">
                      <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
                        <div className="min-w-0">
                          <p className="text-[13px] text-ink">
                            <span className="font-medium">{item.employeeName}</span>
                            <span className="mx-1.5 text-line-strong">→</span>
                            <span className="font-medium">{item.applicationName}</span>
                            <span className="ml-2 text-[12px] text-muted">{item.requestedLevel}</span>
                          </p>
                          <p className="mt-0.5 text-[11.5px] text-muted">
                            {item.campaignName} · due {formatDate(item.dueDate)}
                            {item.isOverdue && <span className="ml-2 font-medium text-danger">Overdue</span>}
                            {!item.isOverdue && days != null && days <= 3 && (
                              <span className="ml-2 font-medium text-warn">{days <= 0 ? 'Due today' : `${days} d left`}</span>
                            )}
                          </p>
                          <p className="mt-0.5 text-[11px] text-faint">
                            Held since {formatDate(item.accessGrantedAt)} · ends {formatDate(item.expiresAt)}
                          </p>
                        </div>
                        <div className="flex shrink-0 items-center gap-2">
                          <button type="button" className={btnApprove} onClick={() => setDecision({ item, confirm: true })}>
                            Confirm
                          </button>
                          <button type="button" className={btnReject} onClick={() => setDecision({ item, confirm: false })}>
                            Revoke
                          </button>
                        </div>
                      </div>
                    </li>
                  );
                })}
              </ul>
            )
          ) : campaigns.isLoading ? (
            <TableSkeleton columns={4} rows={3} label="Loading campaigns" />
          ) : (campaigns.data ?? []).length === 0 ? (
            <EmptyState
              icon={ClipboardCheck}
              title="No certification campaigns yet"
              description="A campaign asks every manager to confirm or revoke the access their reports hold. Nothing is being certified right now."
              action={
                <button type="button" className={btnPrimary} onClick={() => setLaunchOpen(true)}>
                  Launch the first campaign
                </button>
              }
            />
          ) : (
            <div className="scroll-x">
              <table className={tableClass}>
                <thead>
                  <tr>
                    <th scope="col" className={thClass}>Campaign</th>
                    <th scope="col" className={`${thClass} hidden sm:table-cell`}>Due</th>
                    <th scope="col" className={thClass}>Progress</th>
                    <th scope="col" className={`${thClass} text-right`}>Status</th>
                  </tr>
                </thead>
                <tbody>
                  {(campaigns.data ?? []).map((campaign) => {
                    const decided = campaign.confirmedItems + campaign.revokedItems;
                    return (
                      <tr key={campaign.id} className={trStatic}>
                        <td className={tdClass}>
                          <p className="font-medium text-ink">{campaign.name}</p>
                          <p className="mt-0.5 text-[11.5px] text-muted">
                            Started by {campaign.initiatedByName} · {campaign.totalItems} {plural(campaign.totalItems, 'item')}
                          </p>
                        </td>
                        <td className={`${tdClass} hidden text-muted sm:table-cell`}>{formatDate(campaign.dueDate)}</td>
                        <td className={`${tdClass} w-48`}>
                          <ProgressLine
                            value={decided}
                            total={campaign.totalItems}
                            tone={campaign.isOverdue ? 'danger' : campaign.isCompleted ? 'ok' : 'accent'}
                          />
                          <p className="mt-1 text-[11px] text-muted">
                            {decided}/{campaign.totalItems} decided · {campaign.revokedItems} revoked
                          </p>
                        </td>
                        <td className={`${tdClass} text-right`}>
                          <span
                            className={`text-[12px] font-medium ${
                              campaign.isCompleted ? 'text-ok' : campaign.isOverdue ? 'text-danger' : 'text-warn'
                            }`}
                          >
                            {campaign.isCompleted ? 'Completed' : campaign.isOverdue ? 'Overdue' : 'In progress'}
                          </span>
                        </td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>
          )}
        </TabPanel>
      </Panel>

      <Dialog
        open={decision != null}
        onClose={() => {
          setDecision(null);
          setNote('');
        }}
        tone={decision?.confirm ? 'default' : 'danger'}
        title={decision?.confirm ? 'Confirm this access?' : 'Revoke this access?'}
        description={
          decision
            ? `${decision.item.employeeName} · ${decision.item.applicationName} (${decision.item.requestedLevel}), certified in ${decision.item.campaignName}.`
            : undefined
        }
        footer={
          <>
            <button
              type="button"
              className={btnSecondary}
              onClick={() => {
                setDecision(null);
                setNote('');
              }}
            >
              Cancel
            </button>
            <button
              type="button"
              className={decision?.confirm ? btnPrimary : 'inline-flex h-9 items-center justify-center rounded-md bg-danger px-3.5 text-[13px] font-medium text-white hover:brightness-95 disabled:pointer-events-none disabled:opacity-45'}
              onClick={() => void submitDecision()}
              disabled={decide.isPending}
            >
              {decide.isPending ? 'Recording…' : decision?.confirm ? 'Confirm access' : 'Revoke access'}
            </button>
          </>
        }
      >
        <div className="space-y-3">
          <p className="text-[12.5px] leading-relaxed text-muted">
            {decision?.confirm
              ? 'The employee keeps this access until its expiry date. You are certifying that the work still needs it.'
              : 'The grant ends immediately and the employee is notified. This cannot be undone from here; they would have to request access again.'}
          </p>
          <div>
            <label htmlFor="review-note" className={labelClass}>
              Note <span className="font-normal text-muted">(stored on the audit record)</span>
            </label>
            <textarea
              id="review-note"
              rows={2}
              value={note}
              onChange={(event) => setNote(event.target.value)}
              className={`${textareaClass} mt-1.5`}
              placeholder={decision?.confirm ? 'Why is this still needed?' : 'Why is this no longer needed?'}
            />
          </div>
        </div>
      </Dialog>

      <Dialog
        open={launchOpen}
        onClose={() => setLaunchOpen(false)}
        title="Launch a certification campaign"
        description="Every manager receives one review item per active grant their reports hold. They have until the due date to confirm or revoke each one."
        footer={
          <>
            <button type="button" className={btnSecondary} onClick={() => setLaunchOpen(false)}>
              Cancel
            </button>
            <button
              type="button"
              className={btnPrimary}
              disabled={!campaignName.trim() || start.isPending}
              onClick={async () => {
                try {
                  await start.mutateAsync({ name: campaignName.trim(), dueInDays });
                  setLaunchOpen(false);
                  setCampaignName('');
                  setLaunchError('');
                  setResult('Campaign launched. Reviewers have been notified.');
                  setTab('campaigns');
                } catch (failure) {
                  setLaunchError(apiErrorMessage(failure, 'The campaign could not be launched.'));
                }
              }}
            >
              {start.isPending ? 'Launching…' : 'Launch campaign'}
            </button>
          </>
        }
      >
        <div className="space-y-3">
          {launchError && (
            <Notice tone="danger" live>
              {launchError}
            </Notice>
          )}
          <div>
            <label htmlFor="campaign-name" className={labelClass}>
              Campaign name
            </label>
            <input
              id="campaign-name"
              value={campaignName}
              onChange={(event) => setCampaignName(event.target.value)}
              className={`${fieldClass} mt-1.5`}
              placeholder="e.g. Q1 2027 Access Certification"
            />
          </div>
          <div>
            <label htmlFor="campaign-due" className={labelClass}>
              Due in days
            </label>
            <input
              id="campaign-due"
              type="number"
              min={1}
              max={90}
              value={dueInDays}
              onChange={(event) => setDueInDays(Number(event.target.value))}
              className={`${fieldClass} mt-1.5 sm:max-w-32`}
            />
            <p className={`mt-1.5 ${hintClass}`}>Due {formatDateTime(new Date(Date.now() + dueInDays * 86_400_000).toISOString())}.</p>
          </div>
        </div>
      </Dialog>

      {!isAdmin && (
        <p className="text-[12px] text-muted">
          Campaigns are launched by a security admin.{' '}
          <Link to="/requests" className="text-accent hover:underline">
            Back to your requests
          </Link>
          .
        </p>
      )}
    </div>
  );
};
