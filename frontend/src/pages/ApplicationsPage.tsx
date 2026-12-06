import React, { useState } from 'react';
import { Link } from 'react-router-dom';
import { AppWindow, Check, Plus, ShieldAlert, ShieldCheck, Trash2, X } from 'lucide-react';
import {
  apiErrorMessage,
  useApplications,
  useCreateApplication,
  useCreateSodRule,
  useDeleteApplication,
  useDeleteSodRule,
  useDirectory,
  useFlaggedRequests,
  useResolveSodConflict,
  useSodRules,
} from '../api/hooks';
import type { FlaggedRequest } from '../api/types';
import { PageHeader } from '../components/PageHeader';
import { Panel } from '../components/Panel';
import { Dialog } from '../components/Overlay';
import { Notice, ToneChip } from '../components/StatusBadge';
import { EmptyState, ErrorState } from '../components/EmptyState';
import { TableSkeleton } from '../components/Skeleton';
import { Tabs, TabPanel } from '../components/Tabs';
import {
  btnApprove,
  btnPrimary,
  btnReject,
  btnSecondary,
  fieldClass,
  hintClass,
  labelClass,
  selectClass,
  tableClass,
  tdClass,
  textareaClass,
  thClass,
  trStatic,
} from '../components/ui';
import { aging, formatDate, plural } from '../lib/format';

const LEVELS = ['Read', 'Write', 'Admin'];

type DialogState =
  | { kind: 'create-app' }
  | { kind: 'create-rule' }
  | { kind: 'delete-app'; id: number; name: string }
  | { kind: 'delete-rule'; id: number; label: string }
  | { kind: 'resolve'; request: FlaggedRequest; allow: boolean }
  | null;

export const ApplicationsPage: React.FC = () => {
  const [tab, setTab] = useState('catalog');
  const [dialog, setDialog] = useState<DialogState>(null);
  const [formError, setFormError] = useState('');
  const [result, setResult] = useState('');

  const apps = useApplications();
  const directory = useDirectory();
  const rules = useSodRules();
  const flagged = useFlaggedRequests();

  const createApp = useCreateApplication();
  const deleteApp = useDeleteApplication();
  const createRule = useCreateSodRule();
  const deleteRule = useDeleteSodRule();
  const resolve = useResolveSodConflict();

  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [ownerId, setOwnerId] = useState('');
  const [firstAppId, setFirstAppId] = useState('');
  const [firstLevel, setFirstLevel] = useState('Admin');
  const [secondAppId, setSecondAppId] = useState('');
  const [secondLevel, setSecondLevel] = useState('Admin');
  const [ruleDescription, setRuleDescription] = useState('');
  const [blocking, setBlocking] = useState(false);
  const [note, setNote] = useState('');

  const owners = (directory.data ?? []).filter((user) => user.isActive && user.roles.includes('AppOwner'));
  const catalog = apps.data ?? [];
  const sodRules = rules.data ?? [];
  const conflicts = flagged.data ?? [];

  const close = () => {
    setDialog(null);
    setFormError('');
    setNote('');
  };

  const openCreateApp = () => {
    setOwnerId(owners[0] ? String(owners[0].id) : '');
    setDialog({ kind: 'create-app' });
  };

  return (
    <div className="space-y-5">
      <PageHeader
        eyebrow="Administration"
        title="Applications and policy"
        description="The catalogue of governed applications, the separation-of-duties rules that apply to them, and the conflicts waiting on a decision."
        actions={
          tab === 'catalog' ? (
            <button type="button" className={btnPrimary} onClick={openCreateApp}>
              <Plus className="h-3.5 w-3.5" aria-hidden="true" />
              Add application
            </button>
          ) : tab === 'sod' ? (
            <button
              type="button"
              className={btnPrimary}
              onClick={() => {
                setDialog({ kind: 'create-rule' });
              }}
            >
              <Plus className="h-3.5 w-3.5" aria-hidden="true" />
              Add rule
            </button>
          ) : undefined
        }
        meta={
          <>
            <span>
              {catalog.length} {plural(catalog.length, 'application')}
            </span>
            <span aria-hidden="true" className="text-line-strong">·</span>
            <span>
              {sodRules.length} SoD {plural(sodRules.length, 'rule')}
            </span>
            {conflicts.length > 0 && (
              <>
                <span aria-hidden="true" className="text-line-strong">·</span>
                <span className="font-medium text-danger">
                  {conflicts.length} {plural(conflicts.length, 'conflict')} open
                </span>
              </>
            )}
          </>
        }
      />

      <div role="status" aria-live="polite" className="empty:hidden">
        {result && (
          <Notice tone="ok" live title={result}>
            The change is recorded in the audit log.
          </Notice>
        )}
      </div>

      <Panel flush>
        <div className="px-4 pt-3 sm:px-5">
          <Tabs
            label="Application administration views"
            value={tab}
            onChange={setTab}
            items={[
              { id: 'catalog', label: 'Catalogue', count: catalog.length },
              { id: 'sod', label: 'SoD rules', count: sodRules.length },
              { id: 'flagged', label: 'Open conflicts', count: conflicts.length, tone: 'danger' },
            ]}
          />
        </div>

        <TabPanel id={tab}>
          {tab === 'catalog' &&
            (apps.isLoading ? (
              <TableSkeleton columns={4} rows={4} label="Loading the application catalogue" />
            ) : apps.isError ? (
              <ErrorState compact title="The catalogue could not load" onRetry={() => void apps.refetch()} />
            ) : catalog.length === 0 ? (
              <EmptyState
                icon={AppWindow}
                title="No applications are governed yet"
                description="Add an application and assign an owner. Employees can only request access to applications in this catalogue."
                action={
                  <button type="button" className={btnPrimary} onClick={openCreateApp}>
                    Add the first application
                  </button>
                }
              />
            ) : (
              <div className="scroll-x">
                <table className={tableClass}>
                  <thead>
                    <tr>
                      <th scope="col" className={thClass}>Application</th>
                      <th scope="col" className={thClass}>Owner</th>
                      <th scope="col" className={`${thClass} hidden lg:table-cell`}>Purpose</th>
                      <th scope="col" className={`${thClass} hidden sm:table-cell`}>Added</th>
                      <th scope="col" className={`${thClass} w-12 text-right`}>
                        <span className="sr-only">Actions</span>
                      </th>
                    </tr>
                  </thead>
                  <tbody>
                    {catalog.map((app) => (
                      <tr key={app.id} className={trStatic}>
                        <td className={tdClass}>
                          <p className="font-medium text-ink">{app.name}</p>
                          <p className="mono mt-0.5 text-faint">app-{app.id}</p>
                        </td>
                        <td className={`${tdClass} text-ink-soft`}>{app.ownerName}</td>
                        <td className={`${tdClass} hidden max-w-[38ch] text-muted lg:table-cell`}>
                          <span className="line-clamp-2">{app.description}</span>
                        </td>
                        <td className={`${tdClass} hidden text-muted sm:table-cell`}>{formatDate(app.createdAt)}</td>
                        <td className={`${tdClass} text-right`}>
                          <button
                            type="button"
                            aria-label={`Remove ${app.name} from the catalogue`}
                            className="inline-flex h-7 w-7 items-center justify-center rounded text-faint transition-colors hover:bg-danger-soft hover:text-danger"
                            onClick={() => setDialog({ kind: 'delete-app', id: app.id, name: app.name })}
                          >
                            <Trash2 className="h-3.5 w-3.5" aria-hidden="true" />
                          </button>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            ))}

          {tab === 'sod' &&
            (rules.isLoading ? (
              <TableSkeleton columns={3} rows={3} label="Loading separation-of-duties rules" />
            ) : sodRules.length === 0 ? (
              <EmptyState
                icon={ShieldCheck}
                tone="ok"
                title="No separation-of-duties rules"
                description="Without a rule, a person can hold any combination of access. Add one where two access types must never sit with the same person."
                action={
                  <button type="button" className={btnPrimary} onClick={() => setDialog({ kind: 'create-rule' })}>
                    Add a rule
                  </button>
                }
              />
            ) : (
              <ul>
                {sodRules.map((rule) => (
                  <li key={rule.id} className="border-b border-line px-4 py-3.5 last:border-0 sm:px-5">
                    <div className="flex flex-col gap-3 sm:flex-row sm:items-start sm:justify-between">
                      <div className="min-w-0">
                        <p className="text-[13px] text-ink">
                          <span className="font-medium">{rule.firstApplicationName}</span>
                          <span className="text-muted"> ({rule.firstLevel})</span>
                          <span className="mx-2 text-line-strong" aria-hidden="true">↔</span>
                          <span className="font-medium">{rule.secondApplicationName}</span>
                          <span className="text-muted"> ({rule.secondLevel})</span>
                        </p>
                        <p className="mt-1 max-w-[80ch] text-[12px] leading-relaxed text-muted">{rule.description}</p>
                      </div>
                      <div className="flex shrink-0 items-center gap-2">
                        <ToneChip tone={rule.isBlocking ? 'danger' : 'warn'}>
                          {rule.isBlocking ? 'Blocks the request' : 'Flags for review'}
                        </ToneChip>
                        <button
                          type="button"
                          aria-label={`Delete the rule pairing ${rule.firstApplicationName} with ${rule.secondApplicationName}`}
                          className="inline-flex h-7 w-7 items-center justify-center rounded text-faint transition-colors hover:bg-danger-soft hover:text-danger"
                          onClick={() =>
                            setDialog({
                              kind: 'delete-rule',
                              id: rule.id,
                              label: `${rule.firstApplicationName} (${rule.firstLevel}) ↔ ${rule.secondApplicationName} (${rule.secondLevel})`,
                            })
                          }
                        >
                          <Trash2 className="h-3.5 w-3.5" aria-hidden="true" />
                        </button>
                      </div>
                    </div>
                  </li>
                ))}
              </ul>
            ))}

          {tab === 'flagged' &&
            (flagged.isLoading ? (
              <TableSkeleton columns={3} rows={2} label="Loading open conflicts" />
            ) : conflicts.length === 0 ? (
              <EmptyState
                icon={ShieldCheck}
                tone="ok"
                title="No conflicts are open"
                description="Every request that matched a separation-of-duties rule has been cleared or rejected. New matches appear here after a manager approves them."
                action={
                  <Link to="/audit-logs" className={btnSecondary}>
                    See how they were resolved
                  </Link>
                }
              />
            ) : (
              <ul>
                {conflicts.map((request) => {
                  const age = aging(request.createdAt);
                  return (
                    <li key={request.id} className="border-b border-line px-4 py-4 last:border-0 sm:px-5">
                      <div className="flex flex-col gap-3 sm:flex-row sm:items-start sm:justify-between">
                        <div className="min-w-0">
                          <p className="text-[13px] text-ink">
                            <span className="font-medium">{request.requesterName}</span>
                            <span className="mx-1.5 text-line-strong" aria-hidden="true">→</span>
                            <span className="font-medium">{request.applicationName}</span>
                            <span className="ml-2 text-[12px] text-muted">
                              {request.requestedLevel} · {request.durationDays} d
                            </span>
                          </p>
                          <p className="mt-1 max-w-[80ch] text-[12px] leading-relaxed text-ink-soft">{request.justification}</p>
                          <p className="mt-1 text-[11.5px] text-muted">
                            Manager approved {age.label.replace(' in queue', '')} ago · request #{request.id}
                          </p>
                        </div>
                        <div className="flex shrink-0 items-center gap-2">
                          <button
                            type="button"
                            className={btnApprove}
                            onClick={() => setDialog({ kind: 'resolve', request, allow: true })}
                          >
                            <Check className="h-3.5 w-3.5" aria-hidden="true" />
                            Clear for approval
                          </button>
                          <button
                            type="button"
                            className={btnReject}
                            onClick={() => setDialog({ kind: 'resolve', request, allow: false })}
                          >
                            <X className="h-3.5 w-3.5" aria-hidden="true" />
                            Reject
                          </button>
                        </div>
                      </div>
                    </li>
                  );
                })}
              </ul>
            ))}
        </TabPanel>
      </Panel>

      {/* Add application */}
      <Dialog
        open={dialog?.kind === 'create-app'}
        onClose={close}
        title="Add an application"
        description="An application only becomes requestable once it is in the catalogue and has an owner."
        footer={
          <>
            <button type="button" className={btnSecondary} onClick={close}>
              Cancel
            </button>
            <button
              type="button"
              className={btnPrimary}
              disabled={!name.trim() || !ownerId || createApp.isPending}
              onClick={async () => {
                try {
                  await createApp.mutateAsync({ name: name.trim(), description: description.trim(), ownerId: Number(ownerId) });
                  setResult(`Added ${name.trim()} to the catalogue.`);
                  setName('');
                  setDescription('');
                  close();
                } catch (failure) {
                  setFormError(apiErrorMessage(failure, 'The application could not be created.'));
                }
              }}
            >
              {createApp.isPending ? 'Adding…' : 'Add application'}
            </button>
          </>
        }
      >
        <div className="space-y-3">
          {formError && (
            <Notice tone="danger" live>
              {formError}
            </Notice>
          )}
          <div>
            <label htmlFor="app-name" className={labelClass}>Name</label>
            <input id="app-name" value={name} onChange={(event) => setName(event.target.value)} className={`${fieldClass} mt-1.5`} placeholder="e.g. Snowflake Data Warehouse" />
          </div>
          <div>
            <label htmlFor="app-description" className={labelClass}>Purpose</label>
            <textarea id="app-description" rows={2} value={description} onChange={(event) => setDescription(event.target.value)} className={`${textareaClass} mt-1.5`} placeholder="What data does it hold, and who needs it?" />
          </div>
          <div>
            <label htmlFor="app-owner" className={labelClass}>Application owner</label>
            <select id="app-owner" value={ownerId} onChange={(event) => setOwnerId(event.target.value)} className={`${selectClass} mt-1.5`}>
              {owners.length === 0 && <option value="">No active application owners</option>}
              {owners.map((owner) => (
                <option key={owner.id} value={owner.id}>{owner.fullName}</option>
              ))}
            </select>
            <p className={`mt-1.5 ${hintClass}`}>Only users with the App owner role can be assigned.</p>
          </div>
        </div>
      </Dialog>

      {/* Add rule */}
      <Dialog
        open={dialog?.kind === 'create-rule'}
        onClose={close}
        title="Add a separation-of-duties rule"
        description="Pair two access types that must not be held by the same person. A blocking rule refuses the request; a flagging rule sends it to a security admin."
        footer={
          <>
            <button type="button" className={btnSecondary} onClick={close}>
              Cancel
            </button>
            <button
              type="button"
              className={btnPrimary}
              disabled={!firstAppId || !secondAppId || !ruleDescription.trim() || createRule.isPending}
              onClick={async () => {
                try {
                  await createRule.mutateAsync({
                    firstApplicationId: Number(firstAppId),
                    firstLevel,
                    secondApplicationId: Number(secondAppId),
                    secondLevel,
                    description: ruleDescription.trim(),
                    isBlocking: blocking,
                  });
                  setResult('Added the separation-of-duties rule.');
                  setRuleDescription('');
                  close();
                } catch (failure) {
                  setFormError(apiErrorMessage(failure, 'The rule could not be created.'));
                }
              }}
            >
              {createRule.isPending ? 'Adding…' : 'Add rule'}
            </button>
          </>
        }
      >
        <div className="space-y-3">
          {formError && (
            <Notice tone="danger" live>
              {formError}
            </Notice>
          )}
          <div className="grid grid-cols-2 gap-2">
            <div>
              <label htmlFor="rule-app-1" className={labelClass}>First access</label>
              <select id="rule-app-1" value={firstAppId} onChange={(event) => setFirstAppId(event.target.value)} className={`${selectClass} mt-1.5`}>
                <option value="">Application…</option>
                {catalog.map((app) => (
                  <option key={app.id} value={app.id}>{app.name}</option>
                ))}
              </select>
            </div>
            <div>
              <label htmlFor="rule-level-1" className={labelClass}>Level</label>
              <select id="rule-level-1" value={firstLevel} onChange={(event) => setFirstLevel(event.target.value)} className={`${selectClass} mt-1.5`}>
                {LEVELS.map((level) => (
                  <option key={level} value={level}>{level}</option>
                ))}
              </select>
            </div>
            <div>
              <label htmlFor="rule-app-2" className={labelClass}>Second access</label>
              <select id="rule-app-2" value={secondAppId} onChange={(event) => setSecondAppId(event.target.value)} className={`${selectClass} mt-1.5`}>
                <option value="">Application…</option>
                {catalog.map((app) => (
                  <option key={app.id} value={app.id}>{app.name}</option>
                ))}
              </select>
            </div>
            <div>
              <label htmlFor="rule-level-2" className={labelClass}>Level</label>
              <select id="rule-level-2" value={secondLevel} onChange={(event) => setSecondLevel(event.target.value)} className={`${selectClass} mt-1.5`}>
                {LEVELS.map((level) => (
                  <option key={level} value={level}>{level}</option>
                ))}
              </select>
            </div>
          </div>
          <div>
            <label htmlFor="rule-description" className={labelClass}>Why do these conflict?</label>
            <textarea id="rule-description" rows={2} value={ruleDescription} onChange={(event) => setRuleDescription(event.target.value)} className={`${textareaClass} mt-1.5`} placeholder="Explain the risk in one sentence; reviewers read this." />
          </div>
          <label className="flex items-start gap-2 text-[12.5px] text-ink-soft">
            <input type="checkbox" checked={blocking} onChange={(event) => setBlocking(event.target.checked)} className="mt-0.5" />
            <span>
              Block the request outright
              <span className="block text-[11.5px] text-muted">Otherwise it is held for a security admin to resolve.</span>
            </span>
          </label>
        </div>
      </Dialog>

      {/* Resolve conflict */}
      <Dialog
        open={dialog?.kind === 'resolve'}
        onClose={close}
        tone={dialog?.kind === 'resolve' && !dialog.allow ? 'danger' : 'default'}
        title={dialog?.kind === 'resolve' && dialog.allow ? 'Clear this conflict?' : 'Reject this request?'}
        description={
          dialog?.kind === 'resolve'
            ? `${dialog.request.requesterName} · ${dialog.request.applicationName} (${dialog.request.requestedLevel}). ${dialog.allow ? 'Clearing sends the request back to the application owner with your decision on record.' : 'Rejecting ends the request and notifies the requester.'}`
            : undefined
        }
        footer={
          <>
            <button type="button" className={btnSecondary} onClick={close}>
              Cancel
            </button>
            <button
              type="button"
              className={dialog?.kind === 'resolve' && dialog.allow ? btnPrimary : 'inline-flex h-9 items-center justify-center rounded-md bg-danger px-3.5 text-[13px] font-medium text-white hover:brightness-95 disabled:pointer-events-none disabled:opacity-45'}
              disabled={!note.trim() || resolve.isPending}
              onClick={async () => {
                if (dialog?.kind !== 'resolve') return;
                try {
                  await resolve.mutateAsync({ id: dialog.request.id, allow: dialog.allow, note: note.trim() });
                  setResult(
                    dialog.allow
                      ? `Cleared the conflict on ${dialog.request.requesterName}'s request.`
                      : `Rejected ${dialog.request.requesterName}'s request on policy grounds.`,
                  );
                  close();
                } catch (failure) {
                  setFormError(apiErrorMessage(failure, 'The decision was not recorded.'));
                }
              }}
            >
              {resolve.isPending ? 'Recording…' : dialog?.kind === 'resolve' && dialog.allow ? 'Clear conflict' : 'Reject request'}
            </button>
          </>
        }
      >
        <div>
          <label htmlFor="resolve-note" className={labelClass}>
            Decision note
          </label>
          <textarea
            id="resolve-note"
            rows={3}
            value={note}
            onChange={(event) => setNote(event.target.value)}
            className={`${textareaClass} mt-1.5`}
            placeholder="Why is the exception acceptable, or why does policy win?"
            aria-describedby="resolve-note-hint"
          />
          <p id="resolve-note-hint" className={`mt-1.5 ${hintClass}`}>
            Required. This is the evidence an auditor reads later.
          </p>
        </div>
      </Dialog>

      {/* Delete confirmations */}
      <Dialog
        open={dialog?.kind === 'delete-app' || dialog?.kind === 'delete-rule'}
        onClose={close}
        tone="danger"
        width="sm"
        title={dialog?.kind === 'delete-app' ? 'Remove this application?' : 'Delete this rule?'}
        description={
          dialog?.kind === 'delete-app'
            ? `${dialog.name} is removed from the catalogue and can no longer be requested. Existing grants are not revoked.`
            : dialog?.kind === 'delete-rule'
              ? `${dialog.label} stops being enforced. Requests already held for review stay in the queue.`
              : undefined
        }
        footer={
          <>
            <button type="button" className={btnSecondary} onClick={close}>
              Keep it
            </button>
            <button
              type="button"
              className="inline-flex h-9 items-center justify-center rounded-md bg-danger px-3.5 text-[13px] font-medium text-white hover:brightness-95 disabled:pointer-events-none disabled:opacity-45"
              disabled={deleteApp.isPending || deleteRule.isPending}
              onClick={async () => {
                if (dialog?.kind === 'delete-app') {
                  await deleteApp.mutateAsync(dialog.id);
                  setResult(`Removed ${dialog.name} from the catalogue.`);
                } else if (dialog?.kind === 'delete-rule') {
                  await deleteRule.mutateAsync(dialog.id);
                  setResult('Deleted the separation-of-duties rule.');
                }
                close();
              }}
            >
              {deleteApp.isPending || deleteRule.isPending ? 'Removing…' : 'Remove'}
            </button>
          </>
        }
      >
        <Notice tone="warn" title="This is an audited change">
          The removal is written to the audit log with your name on it.
        </Notice>
      </Dialog>
    </div>
  );
};
