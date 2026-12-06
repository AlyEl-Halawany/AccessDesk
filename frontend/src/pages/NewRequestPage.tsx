import React, { useMemo, useState } from 'react';
import { Link, useNavigate } from 'react-router-dom';
import { ArrowLeft, Check, Info } from 'lucide-react';
import { useApplications, useSubmitRequest } from '../api/hooks';
import { apiErrorMessage } from '../api/hooks';
import { PageHeader } from '../components/PageHeader';
import { Panel } from '../components/Panel';
import { Notice } from '../components/StatusBadge';
import { ErrorState } from '../components/EmptyState';
import { Skeleton } from '../components/Skeleton';
import { btnPrimary, btnSecondary, fieldClass, hintClass, labelClass, selectClass, textareaClass } from '../components/ui';
import { formatDate } from '../lib/format';

const LEVELS = [
  { value: 'Read', label: 'Read', hint: 'View data and reports. No changes.' },
  { value: 'Write', label: 'Write', hint: 'Create and change records.' },
  { value: 'Admin', label: 'Admin', hint: 'Manage configuration, users, and permissions.' },
];

const DURATIONS = [7, 14, 30, 60, 90, 180, 365];

export const NewRequestPage: React.FC = () => {
  const navigate = useNavigate();
  const applications = useApplications();
  const submit = useSubmitRequest();

  const [applicationId, setApplicationId] = useState('');
  const [level, setLevel] = useState('Read');
  const [duration, setDuration] = useState(30);
  const [justification, setJustification] = useState('');
  const [error, setError] = useState('');
  const [touched, setTouched] = useState(false);

  const selectedApp = useMemo(
    () => applications.data?.find((app) => String(app.id) === applicationId),
    [applications.data, applicationId],
  );

  const justificationLength = justification.trim().length;
  const justificationValid = justificationLength >= 20;
  const canSubmit = Boolean(applicationId) && justificationValid && !submit.isPending;
  const expiry = new Date(Date.now() + duration * 86_400_000);

  const handleSubmit = async (event: React.FormEvent) => {
    event.preventDefault();
    setTouched(true);
    setError('');
    if (!canSubmit) return;
    try {
      const result = await submit.mutateAsync({
        applicationId: Number(applicationId),
        requestedLevel: level,
        durationDays: duration,
        justification: justification.trim(),
      });
      navigate('/requests', {
        state: {
          submitted: result.hasSodConflict
            ? `Submitted your request for ${selectedApp?.name}. It matched a separation-of-duties rule, so a security admin will review it before it continues.`
            : `Submitted your request for ${selectedApp?.name}. It is now with your manager.`,
        },
      });
    } catch (failure) {
      setError(apiErrorMessage(failure, 'The request could not be submitted. Check the details and try again.'));
    }
  };

  return (
    <div className="space-y-5">
      <PageHeader
        eyebrow="My work"
        title="Request access"
        description="Access is time-bound and needs two approvals: your manager, then the application owner. Say what the work is so both can decide quickly."
        actions={
          <Link to="/requests" className={btnSecondary}>
            <ArrowLeft className="h-3.5 w-3.5" aria-hidden="true" />
            Back to my requests
          </Link>
        }
      />

      <div className="grid gap-4 lg:grid-cols-[minmax(0,1.55fr)_minmax(0,1fr)] lg:items-start">
        <Panel title="Request detail" hint="Only the fields that matter to the approvers.">
          {applications.isError ? (
            <ErrorState
              compact
              title="The application catalogue could not load"
              description="Without it there is nothing to request. Try again in a moment."
              onRetry={() => void applications.refetch()}
            />
          ) : (
            <form onSubmit={handleSubmit} className="space-y-5" noValidate>
              {error && (
                <Notice tone="danger" live title="Request not submitted">
                  {error}
                </Notice>
              )}

              <div>
                <label htmlFor="application" className={labelClass}>
                  Application
                </label>
                {applications.isLoading ? (
                  <Skeleton className="mt-1.5 h-9 w-full" />
                ) : (
                  <select
                    id="application"
                    required
                    value={applicationId}
                    onChange={(event) => setApplicationId(event.target.value)}
                    className={`${selectClass} mt-1.5`}
                    aria-describedby="application-hint"
                  >
                    <option value="">Select an application…</option>
                    {(applications.data ?? []).map((app) => (
                      <option key={app.id} value={app.id}>
                        {app.name} — owner {app.ownerName}
                      </option>
                    ))}
                  </select>
                )}
                <p id="application-hint" className={`mt-1.5 ${hintClass}`}>
                  {selectedApp ? selectedApp.description : 'The catalogue lists every application in scope for governance.'}
                </p>
              </div>

              <fieldset>
                <legend className={labelClass}>Access level</legend>
                <div className="mt-1.5 grid gap-2 sm:grid-cols-3">
                  {LEVELS.map((option) => {
                    const active = level === option.value;
                    return (
                      <label
                        key={option.value}
                        className={`flex cursor-pointer flex-col rounded-md border px-3 py-2.5 transition-colors ${
                          active ? 'border-accent bg-accent-soft' : 'border-line bg-surface hover:border-line-strong'
                        }`}
                      >
                        <span className="flex items-center gap-2">
                          <input
                            type="radio"
                            name="access-level"
                            value={option.value}
                            checked={active}
                            onChange={() => setLevel(option.value)}
                            className="sr-only"
                          />
                          <span
                            className={`flex h-3.5 w-3.5 items-center justify-center rounded-full border ${
                              active ? 'border-accent bg-accent text-white' : 'border-line-strong'
                            }`}
                            aria-hidden="true"
                          >
                            {active && <Check className="h-2.5 w-2.5" />}
                          </span>
                          <span className="text-[13px] font-medium text-ink">{option.label}</span>
                        </span>
                        <span className="mt-1 pl-5.5 text-[11.5px] leading-snug text-muted">{option.hint}</span>
                      </label>
                    );
                  })}
                </div>
              </fieldset>

              <div>
                <label htmlFor="duration" className={labelClass}>
                  How long do you need it?
                </label>
                <select
                  id="duration"
                  value={duration}
                  onChange={(event) => setDuration(Number(event.target.value))}
                  className={`${selectClass} mt-1.5 sm:max-w-xs`}
                  aria-describedby="duration-hint"
                >
                  {DURATIONS.map((days) => (
                    <option key={days} value={days}>
                      {days} days
                    </option>
                  ))}
                </select>
                <p id="duration-hint" className={`mt-1.5 ${hintClass}`}>
                  Access would end on <span className="font-medium text-ink-soft">{formatDate(expiry.toISOString())}</span> if
                  both approvals land today. Shorter terms are approved faster.
                </p>
              </div>

              <div>
                <label htmlFor="justification" className={labelClass}>
                  Business justification
                </label>
                <textarea
                  id="justification"
                  rows={4}
                  required
                  value={justification}
                  onChange={(event) => setJustification(event.target.value)}
                  onBlur={() => setTouched(true)}
                  aria-describedby="justification-hint"
                  aria-invalid={touched && !justificationValid}
                  className={`${textareaClass} mt-1.5`}
                  placeholder="What work needs this access, and why can it not be done with what you have?"
                />
                <div id="justification-hint" className="mt-1.5 flex items-center justify-between gap-3">
                  <p className={hintClass}>Both approvers read this. At least 20 characters.</p>
                  <p
                    className={`shrink-0 text-[11.5px] tabular ${
                      justificationValid ? 'text-ok' : touched ? 'text-danger' : 'text-muted'
                    }`}
                  >
                    {justificationLength}/20
                  </p>
                </div>
              </div>

              <div className="flex flex-wrap items-center justify-end gap-2 border-t border-line pt-4">
                <Link to="/requests" className={btnSecondary}>
                  Cancel
                </Link>
                <button type="submit" disabled={!canSubmit} className={btnPrimary}>
                  {submit.isPending ? 'Submitting…' : 'Submit request'}
                </button>
              </div>
            </form>
          )}
        </Panel>

        <div className="space-y-4">
          <Panel title="What happens next">
            <ol className="space-y-3.5">
              {[
                {
                  label: 'Your manager reviews it',
                  detail: selectedApp ? `${selectedApp.ownerName !== 'Unknown' ? 'Your manager decides' : 'Your manager decides'} first, usually within a day.` : 'Your manager decides first, usually within a day.',
                },
                {
                  label: 'The application owner decides',
                  detail: selectedApp ? `${selectedApp.ownerName} owns ${selectedApp.name} and makes the final call.` : 'The application owner makes the final call.',
                },
                {
                  label: 'Access is granted with an expiry date',
                  detail: `The grant ends automatically after ${duration} days. No one has to remember to remove it.`,
                },
              ].map((step, index) => (
                <li key={step.label} className="flex gap-3">
                  <span className="mt-0.5 flex h-5 w-5 shrink-0 items-center justify-center rounded-full border border-line bg-sunken text-[11px] font-semibold text-muted">
                    {index + 1}
                  </span>
                  <div>
                    <p className="text-[12.5px] font-medium text-ink">{step.label}</p>
                    <p className="mt-0.5 text-[11.5px] leading-relaxed text-muted">{step.detail}</p>
                  </div>
                </li>
              ))}
            </ol>
          </Panel>

          <Panel title="Policies that apply">
            <ul className="space-y-2.5 text-[12px] leading-relaxed text-muted">
              <li className="flex gap-2">
                <Info className="mt-0.5 h-3.5 w-3.5 shrink-0 text-faint" aria-hidden="true" />
                <span>
                  Separation-of-duties rules can hold a request for a security admin. You will see the request marked{' '}
                  <span className="font-medium text-ink-soft">SoD review</span> instead of pending.
                </span>
              </li>
              <li className="flex gap-2">
                <Info className="mt-0.5 h-3.5 w-3.5 shrink-0 text-faint" aria-hidden="true" />
                <span>You can cancel while the request is still in flight. Once granted, it must be reviewed or left to expire.</span>
              </li>
              <li className="flex gap-2">
                <Info className="mt-0.5 h-3.5 w-3.5 shrink-0 text-faint" aria-hidden="true" />
                <span>Every submission, decision, and expiry is written to the append-only audit log.</span>
              </li>
            </ul>
          </Panel>
        </div>
      </div>
    </div>
  );
};
