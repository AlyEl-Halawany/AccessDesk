import React, { useMemo, useState } from 'react';
import { useApplications } from '../api/hooks';
import {
  useProvisionedIdentities,
  useProvisioningTargets,
  useReconcileTarget,
  useResyncIdentity,
} from '../api/hooks';
import type { ProvisioningTarget, ReconciliationReport } from '../api/types';
import { Dialog } from '../components/Dialog';
import { Badge, Empty, Kv, Notice, PageHead, SectionHead, Skeleton } from '../components/kit';
import { formatRelative } from '../lib/format';
import { useListKeys } from '../shell/useListKeys';
import s from '../styles/ui.module.css';
import f from './ProvisioningPage.module.css';

/**
 * The downstream targets and what they actually hold.
 *
 * Nothing on this screen writes to a target directly: a resync enqueues the same outbox message a
 * lifecycle event does, so an operator's retry has the same durability and idempotency as an
 * automatic one. Reconciliation only reports - the panel says so, because "we found drift" and
 * "we fixed drift" are different promises.
 */
export const ProvisioningPage: React.FC = () => {
  const { data: targets, isLoading } = useProvisioningTargets();
  const { data: applications } = useApplications();
  const [index, setIndex] = useState(0);
  const keys = useListKeys(targets?.length ?? 0, (i) => setIndex(i));

  const selected: ProvisioningTarget | undefined = targets?.[Math.min(keys.index, Math.max(0, (targets?.length ?? 0) - 1))];
  const { data: identities } = useProvisionedIdentities(selected?.id ?? null);
  const reconcile = useReconcileTarget();
  const resync = useResyncIdentity();

  const [report, setReport] = useState<ReconciliationReport | null>(null);
  const [error, setError] = useState('');
  const [createOpen, setCreateOpen] = useState(false);
  const [form, setForm] = useState({ applicationId: '', name: '', baseUrl: '', groupDisplayName: '' });

  const drift = useMemo(
    () => (identities?.items ?? []).filter((i) => i.lastError !== null || i.externalId === null),
    [identities],
  );

  const runReconcile = async () => {
    if (!selected) return;
    setError('');
    try {
      const result = await reconcile.mutateAsync(selected.id);
      setReport(result);
    } catch {
      setError('The reconciliation did not run. The target may be unreachable.');
    }
  };

  return (
    <div className={s.page} data-testid="provisioning-page">
      <PageHead
        docket={['Administration', 'Provisioning']}
        title="Provisioning"
        standfirst="Where lifecycle changes are pushed. A change is an outbox message before it is an HTTP call, so a target that is down delays the work instead of losing it."
        aside={
          <>
            <b>{targets?.length ?? 0} targets</b>
            <span>{targets?.filter((t) => t.isEnabled).length ?? 0} enabled</span>
          </>
        }
      />

      <div className={s.split} style={{ paddingTop: 'var(--s4)' }}>
        <div className={s.splitList}>
          {isLoading ? (
            <Skeleton lines={5} />
          ) : (targets ?? []).length === 0 ? (
            <Empty
              title="No target is connected."
              action={
                <button type="button" className={`${s.btn} ${s.btnPrimary}`} onClick={() => setCreateOpen(true)} data-testid="new-target">
                  Connect a target
                </button>
              }
            >
              A target is one application's SCIM 2.0 endpoint. Joiner, mover and leaver changes are pushed to it through the outbox.
            </Empty>
          ) : (
            <section className={s.section}>
              <SectionHead
                title="Targets"
                count={targets?.length ?? 0}
                action={
                  <button type="button" className={s.sectionAction} onClick={() => setCreateOpen(true)} data-testid="new-target">
                    Connect a target
                  </button>
                }
              />
              <div className={s.list}>
                {(targets ?? []).map((target, position) => {
                  const active = target.id === selected?.id;
                  return (
                    <button
                      key={target.id}
                      type="button"
                      className={`${s.row} ${s.rowWide} ${active ? s.rowSelected : ''}`}
                      onClick={() => {
                        setIndex(position);
                        setReport(null);
                      }}
                      onFocus={() => setIndex(position)}
                      data-testid={`target-row-${target.id}`}
                    >
                      <span className={s.gut}>{active ? '▸' : ''}</span>
                      <span className={s.rowMain}>
                        <span className={s.rowName}>
                          <b>{target.name}</b>
                          <i>{target.applicationName}</i>
                        </span>
                        <span className={s.rowSub}>
                          {target.groupDisplayName} · {target.linkedIdentities} linked
                        </span>
                      </span>
                      <span className={s.rowMeta}>
                        {target.isEnabled ? <Badge tone="ok">enabled</Badge> : <Badge>disabled</Badge>}
                      </span>
                      <span className={`${s.rowFig} ${(target.lastDriftCount ?? 0) > 0 ? s.rowFigWarn : ''}`}>
                        {target.lastDriftCount === null ? '—' : target.lastDriftCount}
                      </span>
                      <span className={s.rowKey}>⏎</span>
                    </button>
                  );
                })}
              </div>
            </section>
          )}
        </div>

        <aside className={s.splitPanel}>
          {selected ? (
            <div className={s.panel} data-testid="target-panel">
              <p className={`${s.panelEyebrow} ${(selected.lastDriftCount ?? 0) > 0 ? '' : s.panelEyebrowQuiet}`}>
                <span className={s.dot} aria-hidden="true" />
                Target · {selected.isEnabled ? 'receiving changes' : 'disabled'}
              </p>
              <h2 className={s.panelTitle}>{selected.name}</h2>
              <p className={s.panelSub}>{selected.applicationName}</p>

              <div className={s.panelRule} />
              <Kv
                rows={[
                  ['Base URL', selected.baseUrl],
                  ['Group', selected.groupDisplayName],
                  ['Credentials', selected.credentialReference ?? 'none'],
                  ['Linked identities', String(selected.linkedIdentities)],
                  ['Last reconciled', selected.lastReconciledAt ? formatRelative(selected.lastReconciledAt) : 'never'],
                  ['Drift found', selected.lastDriftCount === null ? 'never checked' : String(selected.lastDriftCount)],
                ]}
              />

              <div className={s.panelRule} />
              <div className={s.actions}>
                <button
                  type="button"
                  className={s.btn}
                  onClick={runReconcile}
                  disabled={reconcile.isPending}
                  data-testid="reconcile-target"
                >
                  {reconcile.isPending ? 'Reconciling…' : 'Reconcile now'}
                </button>
              </div>
              {error && <p className={s.error}>{error}</p>}

              {report && (
                <div data-testid="reconcile-report">
                  <div className={s.panelRule} />
                  <p className={s.panelLabel}>
                    {report.isClean ? 'No drift' : `${report.driftCount} finding(s)`} · {report.checkedUsers} checked ·{' '}
                    {report.durationMs} ms
                  </p>
                  {report.findings.length === 0 ? (
                    <p className={s.panelBody}>AccessDesk and the target agree about every person it knows.</p>
                  ) : (
                    <div>
                      {report.findings.slice(0, 12).map((finding, position) => (
                        <div className={f.finding} key={`${finding.kind}-${finding.userName}-${position}`} data-testid={`drift-finding-${finding.kind}`}>
                          <span className={f.findingKind}>{finding.kind}</span>
                          <span className={f.findingUser}>{finding.userName ?? '—'}</span>
                          <span className={f.findingPair}>
                            <span>intended {finding.intended}</span>
                            <span>actual {finding.actual}</span>
                          </span>
                          <p className={f.findingDetail}>{finding.detail}</p>
                        </div>
                      ))}
                      {report.findings.length > 12 && (
                        <p className={s.panelFoot}>and {report.findings.length - 12} more</p>
                      )}
                    </div>
                  )}
                  <p className={s.panelFoot}>
                    Reconciliation reports; it does not write. A resync pushes what AccessDesk intends for one person.
                  </p>
                </div>
              )}

              <div className={s.panelRule} />
              <p className={s.panelLabel}>Held in the target</p>
              {identities && identities.items.length > 0 ? (
                <div data-testid="target-identities">
                  {identities.items.slice(0, 20).map((identity) => (
                    <div className={f.identityRow} key={identity.id} data-testid={`identity-row-${identity.userId}`}>
                      <span>
                        <span className={s.rowName}>
                          <b>{identity.fullName}</b>
                        </span>
                        <span className={s.rowSub}>
                          {identity.lastOperation ?? 'never written'}
                          {identity.lastError ? ` · ${identity.lastError}` : ''}
                        </span>
                      </span>
                      <span className={s.rowMeta}>
                        {identity.externalId === null ? (
                          <Badge tone="warn">not in target</Badge>
                        ) : identity.observedActive ? (
                          <Badge tone="ok">active</Badge>
                        ) : (
                          <Badge>deactivated</Badge>
                        )}
                      </span>
                      <button
                        type="button"
                        className={s.btnSmall}
                        onClick={() => resync.mutate({ targetId: selected.id, userId: identity.userId })}
                        data-testid={`resync-${identity.userId}`}
                      >
                        Resync
                      </button>
                    </div>
                  ))}
                  <p className={s.panelFoot}>
                    {identities.totalCount} linked · {drift.length} with a problem on this page
                  </p>
                </div>
              ) : (
                <p className={s.panelBody}>Nothing has been pushed to this target yet.</p>
              )}
            </div>
          ) : (
            <div className={s.panel}>
              <p className={s.labelText}>Target</p>
              <p className={s.panelBody} style={{ marginTop: 'var(--s3)' }}>
                Select a target to read what it holds.
              </p>
            </div>
          )}
        </aside>
      </div>

      <Dialog
        open={createOpen}
        onClose={() => setCreateOpen(false)}
        title="Connect a target"
        eyebrow="One SCIM 2.0 endpoint per application"
        testId="new-target-dialog"
        actions={
          <>
            <button type="button" className={s.btn} onClick={() => setCreateOpen(false)}>
              Cancel
            </button>
            <button
              type="button"
              className={`${s.btn} ${s.btnPrimary}`}
              disabled={!form.applicationId || form.name.trim().length < 3 || !form.baseUrl.startsWith('http')}
              onClick={async () => {
                const { apiClient } = await import('../api/client');
                await apiClient.post('/api/provisioning/targets', {
                  applicationId: Number(form.applicationId),
                  name: form.name.trim(),
                  baseUrl: form.baseUrl.trim(),
                  credentialReference: null,
                  groupDisplayName: form.groupDisplayName.trim() || 'users',
                });
                setCreateOpen(false);
                setForm({ applicationId: '', name: '', baseUrl: '', groupDisplayName: '' });
              }}
              data-testid="create-target"
            >
              Connect
            </button>
          </>
        }
      >
        <label className={s.field}>
          <span className={s.label}>Application</span>
          <select
            className={s.select}
            value={form.applicationId}
            onChange={(event) => setForm({ ...form, applicationId: event.target.value })}
            data-testid="target-application"
          >
            <option value="">Choose an application</option>
            {(applications ?? []).map((application) => (
              <option key={application.id} value={application.id}>
                {application.name}
              </option>
            ))}
          </select>
        </label>
        <div className={f.formRow}>
          <label className={s.field}>
            <span className={s.label}>Name</span>
            <input
              className={s.input}
              value={form.name}
              onChange={(event) => setForm({ ...form, name: event.target.value })}
              placeholder="GitHub SCIM"
              data-testid="target-name"
            />
          </label>
          <label className={s.field}>
            <span className={s.label}>Access group</span>
            <input
              className={s.input}
              value={form.groupDisplayName}
              onChange={(event) => setForm({ ...form, groupDisplayName: event.target.value })}
              placeholder="github-users"
              data-testid="target-group"
            />
          </label>
        </div>
        <label className={s.field}>
          <span className={s.label}>SCIM base URL</span>
          <input
            className={s.input}
            value={form.baseUrl}
            onChange={(event) => setForm({ ...form, baseUrl: event.target.value })}
            placeholder="https://scim.example.com/v2"
            data-testid="target-base-url"
          />
        </label>
        <p className={s.hint}>
          Credentials come from the configured credential store by reference, so no secret is typed on this screen.
        </p>
      </Dialog>
    </div>
  );
};
