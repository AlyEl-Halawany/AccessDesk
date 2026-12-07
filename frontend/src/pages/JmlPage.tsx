import React, { useMemo, useState } from 'react';
import { useDirectory, useJoiner, useLeaver, useMover } from '../api/hooks';
import { Dialog } from '../components/Dialog';
import { Badge, Notice, PageHead, SectionHead, Skeleton } from '../components/kit';
import type { DirectoryUser } from '../api/types';
import s from '../styles/ui.module.css';

/** Joiners, movers and leavers: the directory the rest of the product reads. */
export const JmlPage: React.FC = () => {
  const { data: directory, isLoading } = useDirectory(true);
  const joiner = useJoiner();
  const mover = useMover();
  const leaver = useLeaver();

  const [search, setSearch] = useState('');
  const [mode, setMode] = useState<'joiner' | 'mover' | 'leaver' | null>(null);
  const [target, setTarget] = useState<DirectoryUser | null>(null);
  const [form, setForm] = useState({ firstName: '', lastName: '', email: '', managerId: '', newManagerId: '' });
  const [result, setResult] = useState('');
  const [error, setError] = useState('');

  const rows = useMemo(() => {
    const people = directory ?? [];
    return search ? people.filter((p) => `${p.fullName} ${p.email} ${p.roles.join(' ')}`.toLowerCase().includes(search.toLowerCase())) : people;
  }, [directory, search]);

  const managers = (directory ?? []).filter((person) => person.isActive);

  const close = () => {
    setMode(null);
    setTarget(null);
    setError('');
  };

  const submit = async () => {
    setError('');
    try {
      if (mode === 'joiner') {
        await joiner.mutateAsync({
          firstName: form.firstName,
          lastName: form.lastName,
          email: form.email,
          managerId: form.managerId ? Number(form.managerId) : null,
        });
        setResult(`Added ${form.firstName} ${form.lastName}. They can sign in once a password is set.`);
      } else if (mode === 'mover' && target) {
        await mover.mutateAsync({ userId: target.id, newManagerId: Number(form.newManagerId) });
        setResult(`${target.fullName} now reports to ${managers.find((p) => String(p.id) === form.newManagerId)?.fullName ?? 'a new manager'}.`);
      } else if (mode === 'leaver' && target) {
        await leaver.mutateAsync(target.id);
        setResult(`${target.fullName} is deactivated and every active grant they held has ended.`);
      }
      setForm({ firstName: '', lastName: '', email: '', managerId: '', newManagerId: '' });
      close();
    } catch {
      setError('The change did not go through. Try again.');
    }
  };

  const busy = joiner.isPending || mover.isPending || leaver.isPending;

  return (
    <div className={s.page}>
      <PageHead
        docket={['Administration', 'Lifecycle']}
        title="Lifecycle"
        standfirst="Joiners, movers and leavers. A leaver's active grants end the moment the account is deactivated, and the record stays."
        aside={
          <>
            <b>{(directory ?? []).filter((p) => p.isActive).length} active</b>
            <span>{(directory ?? []).filter((p) => !p.isActive).length} deactivated</span>
          </>
        }
      />

      {result && (
        <div style={{ marginTop: 'var(--s4)' }}>
          <Notice tone="ok" title="Recorded">
            {result}
          </Notice>
        </div>
      )}

      <div className={s.inline} style={{ gap: 'var(--s2)', padding: 'var(--s4) 0 var(--s3)', flexWrap: 'wrap' }}>
        <button type="button" className={`${s.btn} ${s.btnPrimary} ${s.btnSmall}`} onClick={() => setMode('joiner')} data-testid="open-joiner">
          Add a joiner
        </button>
        <input
          className={s.input}
          style={{ maxWidth: 280 }}
          placeholder="Filter people"
          value={search}
          onChange={(event) => setSearch(event.target.value)}
          aria-label="Filter people"
        />
        <span className={s.spacer} />
        <span className={s.labelText}>{rows.length} shown</span>
      </div>

      {isLoading ? (
        <Skeleton lines={8} />
      ) : (
        <table className={s.table}>
          <thead>
            <tr>
              <th className={s.th}>Person</th>
              <th className={s.th}>Email</th>
              <th className={s.th}>Manager</th>
              <th className={s.th}>Roles</th>
              <th className={s.th}>State</th>
              <th className={s.th} />
            </tr>
          </thead>
          <tbody>
            {rows.map((person) => (
              <tr key={person.id} className={s.tr} data-testid={`person-row-${person.id}`}>
                <td className={`${s.td} ${s.tdName}`}>{person.fullName}</td>
                <td className={s.td}>{person.email}</td>
                <td className={s.td}>{person.managerName ?? '—'}</td>
                <td className={s.td}>{person.roles.map((role) => (role === 'AppOwner' ? 'App owner' : role === 'SecurityAdmin' ? 'Security admin' : role)).join(', ')}</td>
                <td className={s.td}>
                  <span className={s.mono} style={{ color: person.isActive ? 'var(--verified)' : 'var(--faint)' }}>
                    {person.isActive ? 'active' : 'deactivated'}
                  </span>
                </td>
                <td className={s.td} style={{ textAlign: 'right', whiteSpace: 'nowrap' }}>
                  {person.isActive && (
                    <>
                      <button
                        type="button"
                        className={`${s.btn} ${s.btnQuiet} ${s.btnSmall}`}
                        onClick={() => {
                          setTarget(person);
                          setMode('mover');
                          setForm((current) => ({ ...current, newManagerId: person.managerId ? String(person.managerId) : '' }));
                        }}
                        data-testid={`move-${person.id}`}
                      >
                        Move
                      </button>
                      <button
                        type="button"
                        className={`${s.btn} ${s.btnQuiet} ${s.btnSmall}`}
                        onClick={() => {
                          setTarget(person);
                          setMode('leaver');
                        }}
                        data-testid={`leave-${person.id}`}
                      >
                        Make leaver
                      </button>
                    </>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}

      <div style={{ marginTop: 'var(--s5)' }}>
        <SectionHead title="What each event does" />
        <p className={s.hint} style={{ maxWidth: '70ch' }}>
          A joiner gets an account with no access. A mover changes who approves them, which changes the approval path of everything
          they request next. A leaver loses every active grant immediately.
        </p>
      </div>

      <Dialog
        open={mode !== null}
        onClose={close}
        title={mode === 'joiner' ? 'Add a joiner' : mode === 'mover' ? `Move ${target?.fullName ?? ''}` : `Make ${target?.fullName ?? ''} a leaver`}
        eyebrow={mode === 'joiner' ? 'New account, no access' : mode === 'mover' ? 'Changes the approval path' : 'Ends every active grant'}
        testId="jml-dialog"
        actions={
          <>
            <button type="button" className={s.btn} onClick={close}>
              Cancel
            </button>
            <button
              type="button"
              className={`${s.btn} ${mode === 'leaver' ? s.btnDanger : s.btnPrimary}`}
              onClick={submit}
              disabled={busy || (mode === 'joiner' && (!form.firstName || !form.email)) || (mode === 'mover' && !form.newManagerId)}
              data-testid="confirm-jml"
            >
              {busy ? 'Committing…' : mode === 'joiner' ? 'Add person' : mode === 'mover' ? 'Move' : 'Deactivate and end access'}
            </button>
          </>
        }
      >
        {mode === 'joiner' && (
          <>
            <div className={s.columns} style={{ gap: 'var(--s3)' }}>
              <label className={s.field}>
                <span className={s.label}>First name</span>
                <input className={s.input} value={form.firstName} onChange={(event) => setForm({ ...form, firstName: event.target.value })} data-testid="joiner-first" />
              </label>
              <label className={s.field}>
                <span className={s.label}>Last name</span>
                <input className={s.input} value={form.lastName} onChange={(event) => setForm({ ...form, lastName: event.target.value })} data-testid="joiner-last" />
              </label>
            </div>
            <label className={s.field}>
              <span className={s.label}>Work email</span>
              <input className={s.input} value={form.email} onChange={(event) => setForm({ ...form, email: event.target.value })} placeholder="name@accessdesk.dev" data-testid="joiner-email" />
            </label>
            <label className={s.field}>
              <span className={s.label}>Manager</span>
              <select className={s.select} value={form.managerId} onChange={(event) => setForm({ ...form, managerId: event.target.value })}>
                <option value="">No manager</option>
                {managers.map((person) => (
                  <option key={person.id} value={person.id}>
                    {person.fullName}
                  </option>
                ))}
              </select>
            </label>
          </>
        )}

        {mode === 'mover' && (
          <label className={s.field}>
            <span className={s.label}>New manager</span>
            <select className={s.select} value={form.newManagerId} onChange={(event) => setForm({ ...form, newManagerId: event.target.value })} data-testid="mover-manager">
              <option value="">Select a manager…</option>
              {managers
                .filter((person) => person.id !== target?.id)
                .map((person) => (
                  <option key={person.id} value={person.id}>
                    {person.fullName}
                  </option>
                ))}
            </select>
          </label>
        )}

        {mode === 'leaver' && (
          <p>
            {target?.fullName} loses every active grant immediately and the account is deactivated. This cannot be undone from this
            screen.
          </p>
        )}

        {error && <p className={s.error}>{error}</p>}
      </Dialog>
    </div>
  );
};
