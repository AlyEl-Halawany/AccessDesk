import React, { useState } from 'react';
import { useApplications, useCreateApplication, useCreateSodRule, useDeleteApplication, useDeleteSodRule, useDirectory, useSodRules } from '../api/hooks';
import { Dialog } from '../components/Dialog';
import { Badge, Empty, Notice, PageHead, SectionHead, Skeleton } from '../components/kit';
import s from '../styles/ui.module.css';

const LEVELS = ['Read', 'Write', 'Admin'];

/** The catalogue and the rules that stop one person holding two conflicting powers. */
export const ApplicationsPage: React.FC = () => {
  const { data: applications, isLoading } = useApplications();
  const { data: rules } = useSodRules(true);
  const { data: directory } = useDirectory(true);
  const createApplication = useCreateApplication();
  const deleteApplication = useDeleteApplication();
  const createRule = useCreateSodRule();
  const deleteRule = useDeleteSodRule();

  const [appOpen, setAppOpen] = useState(false);
  const [ruleOpen, setRuleOpen] = useState(false);
  const [appForm, setAppForm] = useState({ name: '', description: '', ownerId: '' });
  const [ruleForm, setRuleForm] = useState({
    firstApplicationId: '',
    firstLevel: 'Admin',
    secondApplicationId: '',
    secondLevel: 'Read',
    description: '',
    isBlocking: true,
  });
  const [result, setResult] = useState('');
  const [error, setError] = useState('');

  const owners = (directory ?? []).filter((person) => person.isActive);

  return (
    <div className={s.page}>
      <PageHead
        docket={['Administration', 'Applications']}
        title="Applications and policy"
        standfirst="What can be requested, who owns each application, and which combinations of access one person may not hold at once."
        aside={
          <>
            <b>{applications?.length ?? 0} applications</b>
            <span>{rules?.length ?? 0} separation rules</span>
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

      <section className={s.section}>
        <SectionHead
          title="Catalogue"
          count={applications?.length ?? 0}
          action={
            <button type="button" className={s.sectionAction} onClick={() => setAppOpen(true)} data-testid="open-new-application">
              Add an application
            </button>
          }
        />
        {isLoading ? (
          <Skeleton lines={4} />
        ) : (applications ?? []).length === 0 ? (
          <Empty title="No applications.">Nothing can be requested until an application is in the catalogue.</Empty>
        ) : (
          <table className={s.table}>
            <thead>
              <tr>
                <th className={s.th}>Application</th>
                <th className={s.th}>Owner</th>
                <th className={s.th}>What it holds</th>
                <th className={s.th} />
              </tr>
            </thead>
            <tbody>
              {(applications ?? []).map((application) => (
                <tr key={application.id} className={s.tr} data-testid={`application-row-${application.id}`}>
                  <td className={`${s.td} ${s.tdName}`}>{application.name}</td>
                  <td className={s.td}>{application.ownerName}</td>
                  <td className={s.td}>{application.description}</td>
                  <td className={s.td} style={{ textAlign: 'right' }}>
                    <button
                      type="button"
                      className={`${s.btn} ${s.btnQuiet} ${s.btnSmall}`}
                      onClick={async () => {
                        await deleteApplication.mutateAsync(application.id);
                        setResult(`${application.name} was removed from the catalogue.`);
                      }}
                    >
                      Remove
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </section>

      <section className={s.section}>
        <SectionHead
          title="Separation of duties"
          count={rules?.length ?? 0}
          action={
            <button type="button" className={s.sectionAction} onClick={() => setRuleOpen(true)} data-testid="open-new-rule">
              Add a rule
            </button>
          }
        />
        {(rules ?? []).length === 0 ? (
          <Empty title="No rules.">Without a rule, any combination of access can sit with one person.</Empty>
        ) : (
          <table className={s.table}>
            <thead>
              <tr>
                <th className={s.th}>Holding this</th>
                <th className={s.th}>With this</th>
                <th className={s.th}>Why it is forbidden</th>
                <th className={s.th}>Kind</th>
                <th className={s.th} />
              </tr>
            </thead>
            <tbody>
              {(rules ?? []).map((rule) => (
                <tr key={rule.id} className={s.tr} data-testid={`rule-row-${rule.id}`}>
                  <td className={`${s.td} ${s.tdName}`}>
                    {rule.firstApplicationName} · {rule.firstLevel}
                  </td>
                  <td className={s.td}>
                    {rule.secondApplicationName} · {rule.secondLevel}
                  </td>
                  <td className={s.td}>{rule.description}</td>
                  <td className={s.td}>{rule.isBlocking ? <Badge tone="alert">blocking</Badge> : <Badge>advisory</Badge>}</td>
                  <td className={s.td} style={{ textAlign: 'right' }}>
                    <button
                      type="button"
                      className={`${s.btn} ${s.btnQuiet} ${s.btnSmall}`}
                      onClick={async () => {
                        await deleteRule.mutateAsync(rule.id);
                        setResult('The rule was removed.');
                      }}
                    >
                      Remove
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </section>

      <Dialog
        open={appOpen}
        onClose={() => setAppOpen(false)}
        title="Add an application"
        eyebrow="Becomes requestable immediately"
        testId="application-dialog"
        actions={
          <>
            <button type="button" className={s.btn} onClick={() => setAppOpen(false)}>
              Cancel
            </button>
            <button
              type="button"
              className={`${s.btn} ${s.btnPrimary}`}
              disabled={createApplication.isPending || appForm.name.trim().length < 2 || !appForm.ownerId}
              onClick={async () => {
                setError('');
                try {
                  await createApplication.mutateAsync({
                    name: appForm.name.trim(),
                    description: appForm.description.trim(),
                    ownerId: Number(appForm.ownerId),
                  });
                  setResult(`${appForm.name} was added to the catalogue.`);
                  setAppForm({ name: '', description: '', ownerId: '' });
                  setAppOpen(false);
                } catch {
                  setError('The application was not created.');
                }
              }}
              data-testid="create-application"
            >
              {createApplication.isPending ? 'Adding…' : 'Add application'}
            </button>
          </>
        }
      >
        <label className={s.field}>
          <span className={s.label}>Name</span>
          <input className={s.input} value={appForm.name} onChange={(event) => setAppForm({ ...appForm, name: event.target.value })} data-testid="application-name" />
        </label>
        <label className={s.field}>
          <span className={s.label}>What it holds</span>
          <textarea
            className={s.textarea}
            value={appForm.description}
            onChange={(event) => setAppForm({ ...appForm, description: event.target.value })}
            placeholder="One line the requester and the owner both read."
          />
        </label>
        <label className={s.field}>
          <span className={s.label}>Owner</span>
          <select className={s.select} value={appForm.ownerId} onChange={(event) => setAppForm({ ...appForm, ownerId: event.target.value })} data-testid="application-owner">
            <option value="">Select an owner…</option>
            {owners.map((person) => (
              <option key={person.id} value={person.id}>
                {person.fullName}
              </option>
            ))}
          </select>
        </label>
        {error && <p className={s.error}>{error}</p>}
      </Dialog>

      <Dialog
        open={ruleOpen}
        onClose={() => setRuleOpen(false)}
        title="Add a separation rule"
        eyebrow="Two entitlements one person may not hold"
        testId="rule-dialog"
        actions={
          <>
            <button type="button" className={s.btn} onClick={() => setRuleOpen(false)}>
              Cancel
            </button>
            <button
              type="button"
              className={`${s.btn} ${s.btnPrimary}`}
              disabled={createRule.isPending || !ruleForm.firstApplicationId || !ruleForm.secondApplicationId || !ruleForm.description}
              onClick={async () => {
                setError('');
                try {
                  await createRule.mutateAsync({
                    firstApplicationId: Number(ruleForm.firstApplicationId),
                    firstLevel: ruleForm.firstLevel,
                    secondApplicationId: Number(ruleForm.secondApplicationId),
                    secondLevel: ruleForm.secondLevel,
                    description: ruleForm.description,
                    isBlocking: ruleForm.isBlocking,
                  });
                  setResult('The rule is in force.');
                  setRuleOpen(false);
                } catch {
                  setError('The rule was not created.');
                }
              }}
              data-testid="create-rule"
            >
              {createRule.isPending ? 'Adding…' : 'Add rule'}
            </button>
          </>
        }
      >
        <div className={s.columns} style={{ gap: 'var(--s3)' }}>
          <label className={s.field}>
            <span className={s.label}>First application</span>
            <select className={s.select} value={ruleForm.firstApplicationId} onChange={(event) => setRuleForm({ ...ruleForm, firstApplicationId: event.target.value })}>
              <option value="">Select…</option>
              {(applications ?? []).map((application) => (
                <option key={application.id} value={application.id}>
                  {application.name}
                </option>
              ))}
            </select>
          </label>
          <label className={s.field}>
            <span className={s.label}>Level</span>
            <select className={s.select} value={ruleForm.firstLevel} onChange={(event) => setRuleForm({ ...ruleForm, firstLevel: event.target.value })}>
              {LEVELS.map((level) => (
                <option key={level} value={level}>
                  {level}
                </option>
              ))}
            </select>
          </label>
        </div>
        <div className={s.columns} style={{ gap: 'var(--s3)' }}>
          <label className={s.field}>
            <span className={s.label}>Second application</span>
            <select className={s.select} value={ruleForm.secondApplicationId} onChange={(event) => setRuleForm({ ...ruleForm, secondApplicationId: event.target.value })}>
              <option value="">Select…</option>
              {(applications ?? []).map((application) => (
                <option key={application.id} value={application.id}>
                  {application.name}
                </option>
              ))}
            </select>
          </label>
          <label className={s.field}>
            <span className={s.label}>Level</span>
            <select className={s.select} value={ruleForm.secondLevel} onChange={(event) => setRuleForm({ ...ruleForm, secondLevel: event.target.value })}>
              {LEVELS.map((level) => (
                <option key={level} value={level}>
                  {level}
                </option>
              ))}
            </select>
          </label>
        </div>
        <label className={s.field}>
          <span className={s.label}>Why it is forbidden</span>
          <textarea
            className={s.textarea}
            value={ruleForm.description}
            onChange={(event) => setRuleForm({ ...ruleForm, description: event.target.value })}
            placeholder="Paying people and auditing the ledger cannot sit with one person."
          />
        </label>
        <label className={s.inline} style={{ gap: 'var(--s2)' }}>
          <input
            type="checkbox"
            checked={ruleForm.isBlocking}
            onChange={(event) => setRuleForm({ ...ruleForm, isBlocking: event.target.checked })}
          />
          <span className={s.label}>Blocking: a request that matches stops for a security admin</span>
        </label>
        {error && <p className={s.error}>{error}</p>}
      </Dialog>
    </div>
  );
};
