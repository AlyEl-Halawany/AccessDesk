import React, { useMemo, useState } from 'react';
import { useDecideReviewItem, useMyReviewItems, useReviewCampaigns, useStartCampaign } from '../api/hooks';
import type { ReviewCampaign, ReviewItem } from '../api/types';
import { Dialog } from '../components/Dialog';
import { Badge, Empty, Kv, Meter, Notice, PageHead, SectionHead, Skeleton } from '../components/kit';
import { useAuth } from '../auth/AuthContext';
import { daysUntil, formatDate, leftLabel } from '../lib/format';
import { useListKeys } from '../shell/useListKeys';
import s from '../styles/ui.module.css';

type Item =
  | { key: string; kind: 'campaign'; campaign: ReviewCampaign }
  | { key: string; kind: 'review'; review: ReviewItem };

/** Certifications: the campaigns running, and the items waiting on this reviewer. */
export const AccessReviewsPage: React.FC = () => {
  const { hasRole } = useAuth();
  const isAdmin = hasRole('SecurityAdmin');
  const { data: campaigns, isLoading } = useReviewCampaigns(true);
  const { data: items } = useMyReviewItems(true);
  const decide = useDecideReviewItem();
  const start = useStartCampaign();

  const [pending, setPending] = useState<{ review: ReviewItem; confirm: boolean } | null>(null);
  const [note, setNote] = useState('');
  const [error, setError] = useState('');
  const [result, setResult] = useState('');
  const [startOpen, setStartOpen] = useState(false);
  const [campaignName, setCampaignName] = useState('');
  const [dueInDays, setDueInDays] = useState(14);

  const groups = useMemo(() => {
    const list: { title: string; items: Item[] }[] = [];
    const open = (campaigns ?? []).filter((campaign) => !campaign.isCompleted);
    const done = (campaigns ?? []).filter((campaign) => campaign.isCompleted);
    if ((items ?? []).length > 0) {
      list.push({ title: 'Waiting on you', items: (items ?? []).map((review) => ({ key: `r-${review.id}`, kind: 'review' as const, review })) });
    }
    if (open.length > 0) {
      list.push({ title: 'Running campaigns', items: open.map((campaign) => ({ key: `c-${campaign.id}`, kind: 'campaign' as const, campaign })) });
    }
    if (done.length > 0) {
      list.push({ title: 'Closed', items: done.map((campaign) => ({ key: `c-${campaign.id}`, kind: 'campaign' as const, campaign })) });
    }
    return list;
  }, [campaigns, items]);

  const flat = groups.flatMap((group) => group.items);
  const { index, setIndex } = useListKeys(flat.length, (i) => setIndex(i));
  const selected = flat[Math.min(index, Math.max(0, flat.length - 1))];

  const submitDecision = async () => {
    if (!pending) return;
    setError('');
    try {
      await decide.mutateAsync({ itemId: pending.review.id, confirm: pending.confirm, note });
      setResult(
        pending.confirm
          ? `Confirmed ${pending.review.employeeName}'s ${pending.review.applicationName} access.`
          : `Revoked ${pending.review.employeeName}'s ${pending.review.applicationName} access. The grant has ended.`,
      );
      setPending(null);
      setNote('');
    } catch {
      setError('The decision did not go through. Try again.');
    }
  };

  return (
    <div className={s.page}>
      <PageHead
        docket={['Governance', 'Access reviews']}
        title="Access reviews"
        standfirst="A certification asks the owner of each grant to confirm it is still needed. Revoking ends the access immediately and writes the record."
        aside={
          <>
            <b>{(items ?? []).length} items on you</b>
            <span>{groups[1]?.items.length ?? 0} campaigns running</span>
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
          ) : flat.length === 0 ? (
            <Empty title="Nothing to certify.">A campaign appears here once a security admin starts one.</Empty>
          ) : (
            groups.map((group) => (
              <section key={group.title} className={s.section}>
                <SectionHead
                  title={group.title}
                  count={group.items.length}
                  action={
                    group.title === 'Running campaigns' && isAdmin ? (
                      <button type="button" className={s.sectionAction} onClick={() => setStartOpen(true)} data-testid="start-campaign">
                        Start a campaign
                      </button>
                    ) : undefined
                  }
                />
                <div className={s.list}>
                  {group.items.map((item) => {
                    const position = flat.findIndex((entry) => entry.key === item.key);
                    const active = item.key === selected?.key;
                    if (item.kind === 'review') {
                      return (
                        <button
                          key={item.key}
                          type="button"
                          className={`${s.row} ${active ? s.rowSelected : ''}`}
                          onClick={() => setIndex(position)}
                          onFocus={() => setIndex(position)}
                          data-testid={`review-row-${item.review.id}`}
                        >
                          <span className={s.gut}>{active ? '▸' : ''}</span>
                          <span className={s.rowMain}>
                            <span className={s.rowName}>
                              <b>{item.review.employeeName}</b>
                              <i>
                                {item.review.applicationName} · {item.review.requestedLevel}
                              </i>
                            </span>
                            <span className={s.rowSub}>{item.review.campaignName}</span>
                          </span>
                          <span className={s.rowMeta}>{item.review.isOverdue ? 'overdue' : `due ${formatDate(item.review.dueDate)}`}</span>
                          <span className={s.rowFig}>{leftLabel(daysUntil(item.review.expiresAt))}</span>
                          <span className={s.rowKey}>⏎</span>
                        </button>
                      );
                    }
                    const decided = item.campaign.totalItems - item.campaign.pendingItems;
                    return (
                      <button
                        key={item.key}
                        type="button"
                        className={`${s.row} ${s.rowWide} ${active ? s.rowSelected : ''}`}
                        onClick={() => setIndex(position)}
                        onFocus={() => setIndex(position)}
                        data-testid={`campaign-row-${item.campaign.id}`}
                      >
                        <span className={s.gut}>{active ? '▸' : ''}</span>
                        <span className={s.rowMain}>
                          <span className={s.rowName}>
                            <b>{item.campaign.name}</b>
                            <i>{item.campaign.isOverdue ? 'overdue' : item.campaign.isCompleted ? 'complete' : `due ${formatDate(item.campaign.dueDate)}`}</i>
                          </span>
                          <span className={s.rowSub}>
                            {decided} of {item.campaign.totalItems} decided · {item.campaign.revokedItems} revoked
                          </span>
                        </span>
                        <span className={s.rowMeta}>
                          <Meter
                            value={decided}
                            total={item.campaign.totalItems}
                            tone={item.campaign.isOverdue ? 'alert' : item.campaign.isCompleted ? 'ok' : 'neutral'}
                          />
                        </span>
                        <span className={`${s.rowFig} ${item.campaign.isOverdue ? s.rowFigWarn : ''}`}>
                          {decided}/{item.campaign.totalItems}
                        </span>
                        <span className={s.rowKey}>⏎</span>
                      </button>
                    );
                  })}
                </div>
              </section>
            ))
          )}
        </div>

        <aside className={s.splitPanel}>
          {selected?.kind === 'review' ? (
            <div className={s.panel} data-testid="review-panel">
              <p className={s.panelEyebrow}>
                <span className={s.dot} aria-hidden="true" />
                Certification · {selected.review.isOverdue ? 'overdue' : 'open'}
              </p>
              <h2 className={s.panelTitle}>{selected.review.employeeName}</h2>
              <p className={s.panelSub}>
                {selected.review.applicationName} · {selected.review.requestedLevel}
              </p>

              <div className={s.panelRule} />
              <Kv
                rows={[
                  ['Campaign', selected.review.campaignName],
                  ['Due', formatDate(selected.review.dueDate)],
                  ['Granted', formatDate(selected.review.accessGrantedAt)],
                  ['Expires', formatDate(selected.review.expiresAt)],
                  ['Email', selected.review.employeeEmail],
                ]}
              />

              <div className={s.panelRule} />
              <p className={s.panelBody}>
                Confirming keeps the grant until its expiry date. Revoking ends it now and writes the revocation to the chain.
              </p>

              <div className={s.panelRule} />
              <div className={s.actions}>
                <button
                  type="button"
                  className={`${s.btn} ${s.btnPrimary}`}
                  onClick={() => {
                    setNote('');
                    setError('');
                    setPending({ review: selected.review, confirm: true });
                  }}
                  data-testid="confirm-item"
                >
                  Confirm access
                </button>
                <button
                  type="button"
                  className={`${s.btn} ${s.btnDanger}`}
                  onClick={() => {
                    setNote('');
                    setError('');
                    setPending({ review: selected.review, confirm: false });
                  }}
                  data-testid="revoke-item"
                >
                  Revoke
                </button>
              </div>
            </div>
          ) : selected?.kind === 'campaign' ? (
            <div className={s.panel} data-testid="campaign-panel">
              <p className={`${s.panelEyebrow} ${selected.campaign.isOverdue ? '' : s.panelEyebrowQuiet}`}>
                <span className={s.dot} aria-hidden="true" />
                Campaign · {selected.campaign.isCompleted ? 'closed' : selected.campaign.isOverdue ? 'overdue' : 'running'}
              </p>
              <h2 className={s.panelTitle}>{selected.campaign.name}</h2>
              <p className={s.panelSub}>
                {selected.campaign.initiatedByName} · due {formatDate(selected.campaign.dueDate)}
              </p>

              <div className={s.panelRule} />
              <p className={s.panelLabel}>Progress</p>
              <Meter
                value={selected.campaign.totalItems - selected.campaign.pendingItems}
                total={selected.campaign.totalItems}
                tone={selected.campaign.isCompleted ? 'ok' : selected.campaign.isOverdue ? 'alert' : 'neutral'}
              />
              <div style={{ marginTop: 'var(--s3)' }}>
                <Kv
                  rows={[
                    ['Items', String(selected.campaign.totalItems)],
                    ['Confirmed', String(selected.campaign.confirmedItems)],
                    ['Revoked', String(selected.campaign.revokedItems)],
                    ['Left', String(selected.campaign.pendingItems)],
                    ['Days left', selected.campaign.isCompleted ? 'closed' : String(Math.max(0, daysUntil(selected.campaign.dueDate) ?? 0))],
                  ]}
                />
              </div>

              {selected.campaign.isCompleted && (
                <div style={{ marginTop: 'var(--s3)' }}>
                  <Badge tone="ok">closed {formatDate(selected.campaign.completedAt)}</Badge>
                </div>
              )}
            </div>
          ) : (
            <div className={s.panel}>
              <p className={s.labelText}>Record</p>
              <p className={s.panelBody} style={{ marginTop: 'var(--s3)' }}>
                Select an item or a campaign to read it.
              </p>
            </div>
          )}
        </aside>
      </div>

      <Dialog
        open={pending !== null}
        onClose={() => setPending(null)}
        title={pending?.confirm ? 'Confirm access' : 'Revoke access'}
        eyebrow={pending?.confirm ? 'Keeps the grant to its expiry' : 'Ends the grant now'}
        testId="review-dialog"
        actions={
          <>
            <button type="button" className={s.btn} onClick={() => setPending(null)}>
              Cancel
            </button>
            <button
              type="button"
              className={`${s.btn} ${pending?.confirm ? s.btnPrimary : s.btnDanger}`}
              onClick={submitDecision}
              disabled={decide.isPending}
              data-testid="confirm-review"
            >
              {decide.isPending ? 'Committing…' : pending?.confirm ? 'Confirm access' : 'Revoke access'}
            </button>
          </>
        }
      >
        <p>
          {pending?.confirm
            ? `${pending.review.employeeName} keeps ${pending.review.applicationName} · ${pending.review.requestedLevel} until ${formatDate(pending.review.expiresAt)}.`
            : `${pending?.review.employeeName} loses ${pending?.review.applicationName} immediately. The revocation is written to the audit chain.`}
        </p>
        <label className={s.field}>
          <span className={s.label}>Note (optional)</span>
          <textarea className={s.textarea} value={note} onChange={(event) => setNote(event.target.value)} placeholder="What you checked." />
        </label>
        {error && <p className={s.error}>{error}</p>}
      </Dialog>

      <Dialog
        open={startOpen}
        onClose={() => setStartOpen(false)}
        title="Start a campaign"
        eyebrow="Every active grant becomes an item"
        testId="start-campaign-dialog"
        actions={
          <>
            <button type="button" className={s.btn} onClick={() => setStartOpen(false)}>
              Cancel
            </button>
            <button
              type="button"
              className={`${s.btn} ${s.btnPrimary}`}
              disabled={start.isPending || campaignName.trim().length < 3}
              onClick={async () => {
                await start.mutateAsync({ name: campaignName.trim(), dueInDays });
                setCampaignName('');
                setStartOpen(false);
              }}
              data-testid="create-campaign"
            >
              {start.isPending ? 'Starting…' : 'Start campaign'}
            </button>
          </>
        }
      >
        <label className={s.field}>
          <span className={s.label}>Name</span>
          <input
            className={s.input}
            value={campaignName}
            onChange={(event) => setCampaignName(event.target.value)}
            placeholder="Q1 2027 Access Certification"
            data-testid="campaign-name"
          />
        </label>
        <label className={s.field}>
          <span className={s.label}>Due in</span>
          <select className={s.select} value={dueInDays} onChange={(event) => setDueInDays(Number(event.target.value))}>
            {[7, 14, 21, 30].map((days) => (
              <option key={days} value={days}>
                {days} days
              </option>
            ))}
          </select>
        </label>
      </Dialog>
    </div>
  );
};
