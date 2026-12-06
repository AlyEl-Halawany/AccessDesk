import React, { useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import { ArrowRightLeft, Search, UserRoundPlus, UserRoundX, Users } from 'lucide-react';
import { apiErrorMessage, useDirectory, useJoiner, useLeaver, useMover } from '../api/hooks';
import type { DirectoryUser } from '../api/types';
import { PageHeader } from '../components/PageHeader';
import { Panel } from '../components/Panel';
import { Drawer, Dialog } from '../components/Overlay';
import { Notice } from '../components/StatusBadge';
import { EmptyState, ErrorState } from '../components/EmptyState';
import { TableSkeleton } from '../components/Skeleton';
import {
  btnDanger,
  btnPrimary,
  btnSecondary,
  fieldClass,
  hintClass,
  labelClass,
  selectClass,
  tableClass,
  tdClass,
  thClass,
  trStatic,
} from '../components/ui';
import { formatDate, initials, plural } from '../lib/format';

export const JmlPage: React.FC = () => {
  const [search, setSearch] = useState('');
  const [showInactive, setShowInactive] = useState(true);
  const [joinerOpen, setJoinerOpen] = useState(false);
  const [leaverTarget, setLeaverTarget] = useState<DirectoryUser | null>(null);
  const [formError, setFormError] = useState('');
  const [result, setResult] = useState('');

  const [firstName, setFirstName] = useState('');
  const [lastName, setLastName] = useState('');
  const [email, setEmail] = useState('');
  const [managerId, setManagerId] = useState('');

  const directory = useDirectory();
  const joiner = useJoiner();
  const mover = useMover();
  const leaver = useLeaver();

  const users = directory.data ?? [];
  const managers = users.filter((user) => user.isActive && user.roles.includes('Manager'));

  const visible = useMemo(() => {
    const term = search.trim().toLowerCase();
    return users.filter((user) => {
      if (!showInactive && !user.isActive) return false;
      if (!term) return true;
      return (
        user.fullName.toLowerCase().includes(term) ||
        user.email.toLowerCase().includes(term) ||
        (user.managerName ?? '').toLowerCase().includes(term)
      );
    });
  }, [users, search, showInactive]);

  const activeCount = users.filter((user) => user.isActive).length;
  const inactiveCount = users.length - activeCount;

  return (
    <div className="space-y-5">
      <PageHeader
        eyebrow="Administration"
        title="Lifecycle"
        description="Joiner, mover and leaver events. A leaver revokes active grants and refresh tokens immediately; a mover flags the person’s access for review."
        actions={
          <button type="button" className={btnPrimary} onClick={() => setJoinerOpen(true)}>
            <UserRoundPlus className="h-3.5 w-3.5" aria-hidden="true" />
            Onboard employee
          </button>
        }
        meta={
          <>
            <span>
              {activeCount} active {plural(activeCount, 'person', 'people')}
            </span>
            <span aria-hidden="true" className="text-line-strong">·</span>
            <span>{inactiveCount} deactivated</span>
          </>
        }
      />

      <div role="status" aria-live="polite" className="empty:hidden">
        {result && (
          <Notice tone="ok" live title={result}>
            The event is recorded in the audit log.
          </Notice>
        )}
      </div>

      <Panel
        title="Employee directory"
        hint="Who is active, who they report to, and the lifecycle actions available to them."
        flush
        action={
          <Link to="/audit-logs" className={btnSecondary}>
            Lifecycle history
          </Link>
        }
      >
        <div className="flex flex-col gap-3 border-b border-line px-4 py-3 sm:flex-row sm:items-center sm:px-5">
          <div className="flex-1">
            <label htmlFor="directory-search" className="sr-only">
              Search the directory
            </label>
            <div className="relative">
              <Search className="pointer-events-none absolute left-2.5 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-faint" aria-hidden="true" />
              <input
                id="directory-search"
                type="search"
                value={search}
                onChange={(event) => setSearch(event.target.value)}
                placeholder="Search by name, email, or manager"
                className={`${fieldClass} pl-8`}
              />
            </div>
          </div>
          <label className="flex items-center gap-2 text-[12.5px] text-ink-soft">
            <input type="checkbox" checked={showInactive} onChange={(event) => setShowInactive(event.target.checked)} />
            Include deactivated people
          </label>
        </div>

        {directory.isLoading ? (
          <TableSkeleton columns={5} rows={6} label="Loading the employee directory" />
        ) : directory.isError ? (
          <ErrorState
            title="The directory could not load"
            description="The governance service did not respond. No lifecycle action has been taken."
            onRetry={() => void directory.refetch()}
            retrying={directory.isFetching}
          />
        ) : visible.length === 0 ? (
          <EmptyState
            icon={Users}
            title={search.trim() ? 'No one matches that search' : 'The directory is empty'}
            description={
              search.trim()
                ? `Nothing matches “${search.trim()}”. Clear the search to see all ${users.length} people.`
                : 'Onboard the first employee to create an account and assign a manager.'
            }
            action={
              search.trim() ? (
                <button type="button" className={btnSecondary} onClick={() => setSearch('')}>
                  Clear search
                </button>
              ) : (
                <button type="button" className={btnPrimary} onClick={() => setJoinerOpen(true)}>
                  Onboard employee
                </button>
              )
            }
          />
        ) : (
          <div className="scroll-x">
            <table className={tableClass}>
              <thead>
                <tr>
                  <th scope="col" className={thClass}>Employee</th>
                  <th scope="col" className={`${thClass} hidden md:table-cell`}>Manager</th>
                  <th scope="col" className={`${thClass} hidden lg:table-cell`}>Roles</th>
                  <th scope="col" className={thClass}>Status</th>
                  <th scope="col" className={`${thClass} text-right`}>Lifecycle actions</th>
                </tr>
              </thead>
              <tbody>
                {visible.map((user) => (
                  <tr key={user.id} className={trStatic}>
                    <td className={tdClass}>
                      <div className="flex items-center gap-2.5">
                        <span className="flex h-7 w-7 shrink-0 items-center justify-center rounded-full bg-sunken text-[10.5px] font-semibold text-muted">
                          {initials(user.fullName)}
                        </span>
                        <div className="min-w-0">
                          <p className="truncate font-medium text-ink">{user.fullName}</p>
                          <p className="truncate text-[11.5px] text-muted">{user.email}</p>
                        </div>
                      </div>
                    </td>
                    <td className={`${tdClass} hidden text-ink-soft md:table-cell`}>
                      {user.managerName ?? <span className="text-faint">Unassigned</span>}
                    </td>
                    <td className={`${tdClass} hidden lg:table-cell`}>
                      <div className="flex flex-wrap gap-1">
                        {user.roles.map((role) => (
                          <span key={role} className="rounded bg-sunken px-1.5 py-px text-[10.5px] font-medium text-ink-soft">
                            {role === 'AppOwner' ? 'App owner' : role === 'SecurityAdmin' ? 'Security admin' : role}
                          </span>
                        ))}
                      </div>
                    </td>
                    <td className={tdClass}>
                      <span className={`text-[12px] font-medium ${user.isActive ? 'text-ok' : 'text-muted'}`}>
                        {user.isActive ? 'Active' : 'Deactivated'}
                      </span>
                      {!user.isActive && user.deactivatedAt && (
                        <p className="text-[11px] text-faint">{formatDate(user.deactivatedAt)}</p>
                      )}
                    </td>
                    <td className={tdClass}>
                      <div className="flex items-center justify-end gap-2">
                        {user.isActive ? (
                          <>
                            <label htmlFor={`mover-${user.id}`} className="sr-only">
                              New manager for {user.fullName}
                            </label>
                            <select
                              id={`mover-${user.id}`}
                              defaultValue=""
                              disabled={mover.isPending}
                              onChange={async (event) => {
                                const value = event.target.value;
                                if (!value) return;
                                try {
                                  await mover.mutateAsync({ userId: user.id, newManagerId: Number(value) });
                                  setResult(`Changed ${user.fullName}'s manager. Their active access is now flagged for review.`);
                                } catch (failure) {
                                  setFormError(apiErrorMessage(failure, 'The manager change could not be applied.'));
                                }
                                event.target.value = '';
                              }}
                              className="h-8 max-w-36 rounded-md border border-line bg-surface px-2 text-[12px]"
                            >
                              <option value="">Change manager…</option>
                              {managers
                                .filter((manager) => manager.id !== user.id && manager.id !== user.managerId)
                                .map((manager) => (
                                  <option key={manager.id} value={manager.id}>
                                    {manager.fullName}
                                  </option>
                                ))}
                            </select>
                            <button
                              type="button"
                              onClick={() => setLeaverTarget(user)}
                              className="inline-flex h-8 items-center gap-1 rounded-md border border-danger/25 px-2 text-[12px] font-medium text-danger transition-colors hover:bg-danger-soft"
                            >
                              <UserRoundX className="h-3.5 w-3.5" aria-hidden="true" />
                              Leaver
                            </button>
                          </>
                        ) : (
                          <span className="text-[11.5px] text-faint">No actions</span>
                        )}
                      </div>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </Panel>

      {formError && (
        <Notice tone="danger" live title="Lifecycle action failed">
          {formError}
        </Notice>
      )}

      <Drawer
        open={joinerOpen}
        onClose={() => setJoinerOpen(false)}
        title="Onboard an employee"
        subtitle="Creates an Employee account and assigns a manager."
        footer={
          <>
            <button type="button" className={btnSecondary} onClick={() => setJoinerOpen(false)}>
              Cancel
            </button>
            <button
              type="button"
              className={btnPrimary}
              disabled={!firstName.trim() || !lastName.trim() || !email.trim() || joiner.isPending}
              onClick={async () => {
                setFormError('');
                try {
                  await joiner.mutateAsync({
                    firstName: firstName.trim(),
                    lastName: lastName.trim(),
                    email: email.trim(),
                    managerId: managerId ? Number(managerId) : null,
                  });
                  setResult(`Onboarded ${firstName.trim()} ${lastName.trim()}.`);
                  setFirstName('');
                  setLastName('');
                  setEmail('');
                  setManagerId('');
                  setJoinerOpen(false);
                } catch (failure) {
                  setFormError(apiErrorMessage(failure, 'The account could not be created.'));
                }
              }}
            >
              {joiner.isPending ? 'Creating…' : 'Create account'}
            </button>
          </>
        }
      >
        <div className="space-y-4">
          <Notice tone="info" title="What this creates">
            An active Employee account with no access. Access is requested separately and needs two approvals.
          </Notice>
          <div className="grid grid-cols-2 gap-3">
            <div>
              <label htmlFor="joiner-first" className={labelClass}>First name</label>
              <input id="joiner-first" value={firstName} onChange={(event) => setFirstName(event.target.value)} className={`${fieldClass} mt-1.5`} />
            </div>
            <div>
              <label htmlFor="joiner-last" className={labelClass}>Last name</label>
              <input id="joiner-last" value={lastName} onChange={(event) => setLastName(event.target.value)} className={`${fieldClass} mt-1.5`} />
            </div>
          </div>
          <div>
            <label htmlFor="joiner-email" className={labelClass}>Work email</label>
            <input id="joiner-email" type="email" value={email} onChange={(event) => setEmail(event.target.value)} className={`${fieldClass} mt-1.5`} placeholder="name@company.com" />
          </div>
          <div>
            <label htmlFor="joiner-manager" className={labelClass}>Manager</label>
            <select id="joiner-manager" value={managerId} onChange={(event) => setManagerId(event.target.value)} className={`${selectClass} mt-1.5`}>
              <option value="">No manager assigned</option>
              {managers.map((manager) => (
                <option key={manager.id} value={manager.id}>{manager.fullName}</option>
              ))}
            </select>
            <p className={`mt-1.5 ${hintClass}`}>
              Without a manager the person cannot submit a request, because there is no first approver.
            </p>
          </div>
          <p className={hintClass}>
            The development seeder uses demo credentials. A production deployment needs a real onboarding credential flow
            before this button is enabled for live use.
          </p>
        </div>
      </Drawer>

      <Dialog
        open={leaverTarget != null}
        onClose={() => setLeaverTarget(null)}
        tone="danger"
        title="Process leaver"
        description={
          leaverTarget
            ? `${leaverTarget.fullName} is deactivated. Every active grant is revoked and every refresh token is invalidated, so open sessions cannot continue.`
            : undefined
        }
        footer={
          <>
            <button type="button" className={btnSecondary} onClick={() => setLeaverTarget(null)}>
              Cancel
            </button>
            <button
              type="button"
              className={btnDanger}
              disabled={leaver.isPending}
              onClick={async () => {
                if (!leaverTarget) return;
                try {
                  await leaver.mutateAsync(leaverTarget.id);
                  setResult(`Processed the leaver event for ${leaverTarget.fullName}.`);
                  setLeaverTarget(null);
                } catch (failure) {
                  setFormError(apiErrorMessage(failure, 'The leaver event could not be processed.'));
                  setLeaverTarget(null);
                }
              }}
            >
              {leaver.isPending ? 'Processing…' : 'Process leaver'}
            </button>
          </>
        }
      >
        <Notice tone="warn" title="This cannot be undone from this screen">
          Re-activating a leaver means onboarding them again. Confirm the departure before continuing.
        </Notice>
      </Dialog>
    </div>
  );
};
