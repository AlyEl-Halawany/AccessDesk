import React, { useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { useAuth } from '../auth/AuthContext';
import { Notice } from '../components/kit';
import s from '../styles/ui.module.css';
import styles from './LoginPage.module.css';

const DEMO_ACCOUNTS = import.meta.env.DEV
  ? [
      { label: 'Charlie Dev', email: 'charlie@accessdesk.dev', pass: 'Employee@123!', role: 'Employee' },
      { label: 'Alice Manager', email: 'alice@accessdesk.dev', pass: 'Manager@123!', role: 'Manager' },
      { label: 'Bob Owner', email: 'bob@accessdesk.dev', pass: 'Owner@123!', role: 'App owner' },
      { label: 'Security Admin', email: 'admin@accessdesk.dev', pass: 'Admin@123!', role: 'Security admin' },
    ]
  : [];

const FACTS: [string, string][] = [
  ['Two approvals', 'Manager, then the application owner. No single person grants access alone.'],
  ['Time-bound', 'Every grant carries the date it ends, set at approval rather than on a cleanup ticket.'],
  ['Hash-chained', 'Each audit record hashes the one before it, so a changed entry is detectable.'],
];

export const LoginPage: React.FC = () => {
  const { login } = useAuth();
  const navigate = useNavigate();
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [error, setError] = useState('');
  const [loading, setLoading] = useState(false);

  const handleSubmit = async (event: React.FormEvent) => {
    event.preventDefault();
    setError('');
    setLoading(true);
    try {
      await login(email, password);
      navigate('/');
    } catch (failure) {
      const message = (failure as { response?: { data?: { message?: string } } })?.response?.data?.message;
      setError(message ?? 'Those credentials were not accepted. Check the email and password.');
    } finally {
      setLoading(false);
    }
  };

  return (
    <div className={styles.screen}>
      <aside className={styles.statement}>
        <div className={styles.brand}>
          AccessDesk
          <span className={styles.brandTag}>IGA</span>
        </div>

        <div>
          <p className={styles.docket}>Identity and access governance</p>
          <h1 className={styles.headline}>Every grant has an owner, an end date, and a record.</h1>
          <p className={styles.lede}>
            Request time-bound access, route it through two approvals, and keep separation of duties, certifications and the audit
            chain in one console.
          </p>
        </div>

        <dl className={styles.facts}>
          {FACTS.map(([term, detail], index) => (
            <div key={term} className={styles.fact}>
              <dt className={styles.factTerm}>
                <span className={styles.factIndex}>{String(index + 1).padStart(2, '0')}</span>
                {term}
              </dt>
              <dd className={styles.factDetail}>{detail}</dd>
            </div>
          ))}
        </dl>
      </aside>

      <main className={styles.formSide}>
        <div className={styles.formWrap}>
          <p className={s.labelText}>Sign in</p>
          <h2 className={styles.formTitle}>Access the console</h2>
          <p className={styles.formLede}>Use your work account. What you can open follows the roles on that account.</p>

          {error && (
            <div style={{ marginTop: 'var(--s4)' }}>
              <Notice tone="alert" title="Sign-in failed">
                {error}
              </Notice>
            </div>
          )}

          <form onSubmit={handleSubmit} className={styles.form} noValidate>
            <label className={s.field}>
              <span className={s.label}>Work email</span>
              <input
                type="email"
                autoComplete="username"
                required
                value={email}
                onChange={(event) => setEmail(event.target.value)}
                className={s.input}
                placeholder="you@company.com"
                data-testid="login-email"
              />
            </label>
            <label className={s.field}>
              <span className={s.label}>Password</span>
              <input
                type="password"
                autoComplete="current-password"
                required
                value={password}
                onChange={(event) => setPassword(event.target.value)}
                className={s.input}
                placeholder="Your password"
                data-testid="login-password"
              />
            </label>
            <button type="submit" className={`${s.btn} ${s.btnPrimary}`} disabled={loading} data-testid="login-submit">
              {loading ? 'Signing in…' : 'Sign in'}
            </button>
          </form>

          <p className={styles.smallPrint}>
            Sessions are short-lived. Refresh tokens are revoked when an account is deactivated.
          </p>

          {DEMO_ACCOUNTS.length > 0 && (
            <section className={styles.demo} aria-labelledby="demo-heading">
              <p id="demo-heading" className={s.labelText}>
                Development accounts
              </p>
              <p className={s.hint}>Fills the form with a seeded account. Not present in a production build.</p>
              <div className={styles.demoList}>
                {DEMO_ACCOUNTS.map((account) => (
                  <button
                    key={account.email}
                    type="button"
                    className={styles.demoButton}
                    data-testid={`demo-${account.email.split('@')[0]}`}
                    onClick={() => {
                      setEmail(account.email);
                      setPassword(account.pass);
                    }}
                  >
                    <span className={styles.demoRole}>{account.role}</span>
                    <span className={styles.demoName}>{account.label}</span>
                  </button>
                ))}
              </div>
            </section>
          )}
        </div>
      </main>
    </div>
  );
};
