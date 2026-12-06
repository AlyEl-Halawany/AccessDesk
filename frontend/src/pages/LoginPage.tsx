import React, { useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { ArrowRight, Lock, ShieldCheck } from 'lucide-react';
import { useAuth } from '../auth/AuthContext';
import { Notice } from '../components/StatusBadge';
import { btnPrimary, fieldClass, hintClass, labelClass } from '../components/ui';

const DEMO_ACCOUNTS = import.meta.env.DEV
  ? [
      { label: 'Charlie Dev', email: 'charlie@accessdesk.dev', pass: 'Employee@123!', role: 'Employee' },
      { label: 'Alice Manager', email: 'alice@accessdesk.dev', pass: 'Manager@123!', role: 'Manager' },
      { label: 'Bob Owner', email: 'bob@accessdesk.dev', pass: 'Owner@123!', role: 'App owner' },
      { label: 'Security Admin', email: 'admin@accessdesk.dev', pass: 'Admin@123!', role: 'Security admin' },
    ]
  : [];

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
    <div className="grid min-h-screen bg-canvas lg:grid-cols-[minmax(0,1fr)_minmax(0,34rem)]">
      <aside className="hidden flex-col justify-between bg-rail px-10 py-10 lg:flex xl:px-14">
        <div>
          <div className="flex items-baseline gap-2">
            <span className="font-serif text-[22px] leading-none text-white">AccessDesk</span>
            <span className="text-[9px] font-medium uppercase tracking-[0.2em] text-rail-dim">IGA</span>
          </div>
          <h1 className="mt-14 max-w-[22ch] font-serif text-[34px] leading-[1.15] text-white">
            Every grant has an owner, an end date, and a record.
          </h1>
          <p className="mt-5 max-w-[42ch] text-[13px] leading-relaxed text-rail-text">
            Request time-bound access, route it through manager and application-owner approval, and keep separation-of-duties,
            certifications and the audit trail in one console.
          </p>
        </div>

        <dl className="space-y-5 border-t border-rail-line pt-6">
          {[
            ['Two-stage approval', 'Manager, then the application owner. No single person can grant access alone.'],
            ['Time-bound by default', 'Every grant expires on a date set at approval, not on a cleanup ticket.'],
            ['Hash-chained audit', 'Each record hashes the one before it, so a changed entry is detectable.'],
          ].map(([term, detail]) => (
            <div key={term} className="flex gap-3">
              <ShieldCheck className="mt-0.5 h-4 w-4 shrink-0 text-[#7dd3c7]" aria-hidden="true" />
              <div>
                <dt className="text-[12.5px] font-medium text-white">{term}</dt>
                <dd className="mt-0.5 max-w-[44ch] text-[12px] leading-relaxed text-rail-dim">{detail}</dd>
              </div>
            </div>
          ))}
        </dl>
      </aside>

      <main className="flex items-center justify-center px-5 py-12 sm:px-8">
        <div className="w-full max-w-[23rem]">
          <div className="lg:hidden">
            <span className="font-serif text-[22px] text-ink">AccessDesk</span>
            <p className="mt-1 text-[12.5px] text-muted">Identity and access governance</p>
          </div>

          <div className="mt-10 lg:mt-0">
            <p className="eyebrow">Sign in</p>
            <h2 className="mt-1.5 font-serif text-[25px] leading-tight text-ink">Access the console</h2>
            <p className="mt-2 text-[12.5px] leading-relaxed text-muted">
              Use your work account. Access to each area follows the roles on that account.
            </p>
          </div>

          {error && (
            <div className="mt-5">
              <Notice tone="danger" live title="Sign-in failed">
                {error}
              </Notice>
            </div>
          )}

          <form onSubmit={handleSubmit} className="mt-5 space-y-4">
            <div>
              <label htmlFor="email" className={labelClass}>
                Work email
              </label>
              <input
                id="email"
                type="email"
                autoComplete="username"
                required
                value={email}
                onChange={(event) => setEmail(event.target.value)}
                className={`${fieldClass} mt-1.5 h-10`}
                placeholder="you@company.com"
              />
            </div>
            <div>
              <label htmlFor="password" className={labelClass}>
                Password
              </label>
              <input
                id="password"
                type="password"
                autoComplete="current-password"
                required
                value={password}
                onChange={(event) => setPassword(event.target.value)}
                className={`${fieldClass} mt-1.5 h-10`}
                placeholder="Your password"
              />
            </div>
            <button type="submit" disabled={loading} className={`${btnPrimary} h-10 w-full`}>
              {loading ? 'Signing in…' : 'Sign in'}
              {!loading && <ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />}
            </button>
          </form>

          <p className="mt-4 flex items-start gap-1.5 text-[11.5px] leading-relaxed text-muted">
            <Lock className="mt-0.5 h-3 w-3 shrink-0" aria-hidden="true" />
            Sessions are short-lived and refresh tokens are revoked when an account is deactivated.
          </p>

          {DEMO_ACCOUNTS.length > 0 && (
            <section className="mt-8 border-t border-line pt-5" aria-labelledby="demo-heading">
              <h2 id="demo-heading" className="eyebrow">
                Development accounts
              </h2>
              <p className={`mt-1 ${hintClass}`}>Fills the form with a seeded account. Not available in production builds.</p>
              <div className="mt-3 grid grid-cols-2 gap-2">
                {DEMO_ACCOUNTS.map((account) => (
                  <button
                    key={account.email}
                    type="button"
                    onClick={() => {
                      setEmail(account.email);
                      setPassword(account.pass);
                    }}
                    className="rounded-md border border-line bg-surface px-2.5 py-2 text-left transition-colors hover:border-line-strong hover:bg-sunken"
                  >
                    <span className="block text-[10px] font-medium uppercase tracking-[0.08em] text-faint">{account.role}</span>
                    <span className="mt-0.5 block text-[12px] font-medium text-ink">{account.label}</span>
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
