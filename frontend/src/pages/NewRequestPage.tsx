import React, { useMemo, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { apiErrorMessage, useApplications, useSubmitRequest } from '../api/hooks';
import { Notice, PageHead, SectionHead } from '../components/kit';
import { formatDate } from '../lib/format';
import s from '../styles/ui.module.css';
import styles from './NewRequestPage.module.css';

const LEVELS = [
  { value: 'Read', hint: 'View data and reports. No changes.' },
  { value: 'Write', hint: 'Create and change records.' },
  { value: 'Admin', hint: 'Manage configuration, users and permissions.' },
];

const DURATIONS = [7, 14, 30, 60, 90, 180, 365];

/**
 * A request is a small document: what, how much, for how long, and why. The
 * right column says what will happen to it before it is submitted.
 */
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

  const length = justification.trim().length;
  const valid = length >= 20;
  const canSubmit = Boolean(applicationId) && valid && !submit.isPending;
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
            ? `Submitted your request for ${selectedApp?.name}. It matched a separation-of-duties rule, so a security admin reviews it before it continues.`
            : `Submitted your request for ${selectedApp?.name}. It is now with your manager.`,
        },
      });
    } catch (failure) {
      setError(apiErrorMessage(failure, 'The request could not be submitted. Check the details and try again.'));
    }
  };

  return (
    <div className={s.page}>
      <PageHead
        docket={['My work', 'New request']}
        title="Request access"
        standfirst="Access is time-bound and needs two approvals: your manager, then the application owner. Say what the work is so both can decide quickly."
        aside={
          <>
            <b>Two approvals</b>
            <span>Manager, then owner</span>
          </>
        }
      />

      <div className={styles.grid}>
        <form className={styles.form} onSubmit={handleSubmit} noValidate>
          {error && (
            <Notice tone="alert" title="Request not submitted">
              {error}
            </Notice>
          )}

          <div className={s.field}>
            <label className={s.label} htmlFor="application">
              Application
            </label>
            <select
              id="application"
              className={s.select}
              value={applicationId}
              onChange={(event) => setApplicationId(event.target.value)}
              disabled={applications.isLoading}
              data-testid="new-request-application"
            >
              <option value="">Select an application…</option>
              {(applications.data ?? []).map((app) => (
                <option key={app.id} value={app.id}>
                  {app.name} — owner {app.ownerName}
                </option>
              ))}
            </select>
            <p className={s.hint}>{selectedApp ? selectedApp.description : 'The catalogue lists every application in scope for governance.'}</p>
          </div>

          <fieldset className={styles.fieldset}>
            <legend className={s.label}>Access level</legend>
            <div className={styles.levels}>
              {LEVELS.map((option) => (
                <label key={option.value} className={`${styles.level} ${level === option.value ? styles.levelActive : ''}`}>
                  <input
                    type="radio"
                    name="level"
                    value={option.value}
                    checked={level === option.value}
                    onChange={() => setLevel(option.value)}
                    className={styles.marker}
                  />
                  <span className={styles.levelName}>{option.value}</span>
                  <span className={styles.levelHint}>{option.hint}</span>
                </label>
              ))}
            </div>
          </fieldset>

          <div className={s.field}>
            <label className={s.label} htmlFor="duration">
              For how long
            </label>
            <select
              id="duration"
              className={s.select}
              value={duration}
              onChange={(event) => setDuration(Number(event.target.value))}
            >
              {DURATIONS.map((days) => (
                <option key={days} value={days}>
                  {days} days
                </option>
              ))}
            </select>
            <p className={s.hint}>The grant expires on {formatDate(expiry.toISOString())} and is withdrawn automatically.</p>
          </div>

          <div className={s.field}>
            <label className={s.label} htmlFor="justification">
              Justification
            </label>
            <textarea
              id="justification"
              className={s.textarea}
              value={justification}
              onChange={(event) => setJustification(event.target.value)}
              placeholder="What the work is, and why this level for this long."
              aria-describedby="justification-hint"
              data-testid="new-request-justification"
            />
            <p id="justification-hint" className={touched && !valid ? s.error : s.hint}>
              {touched && !valid ? `At least 20 characters. You have ${length}.` : `${length} characters. Both approvers read this.`}
            </p>
          </div>

          <div className={s.actions}>
            <button type="submit" className={`${s.btn} ${s.btnPrimary}`} disabled={!canSubmit} data-testid="new-request-submit">
              {submit.isPending ? 'Submitting…' : 'Submit request'}
            </button>
            <button type="button" className={`${s.btn} ${s.btnQuiet}`} onClick={() => navigate('/requests')}>
              Cancel
            </button>
          </div>
        </form>

        <aside className={styles.side}>
          <SectionHead title="What happens next" />
          <div className={s.pathList}>
            <div className={s.pathItem}>
              <span className={s.pathDot} />
              <span>You submit it</span>
              <span className={s.pathTime}>now</span>
            </div>
            <div className={s.pathItem}>
              <span className={s.pathDot} />
              <span>Your manager decides</span>
              <span className={s.pathTime}>first</span>
            </div>
            <div className={s.pathItem}>
              <span className={s.pathDot} />
              <span>{selectedApp ? `${selectedApp.ownerName} decides` : 'The owner decides'}</span>
              <span className={s.pathTime}>second</span>
            </div>
            <div className={s.pathItem}>
              <span className={s.pathDot} />
              <span>Access ends</span>
              <span className={s.pathTime}>{formatDate(expiry.toISOString())}</span>
            </div>
          </div>

          <div className={s.sideNote}>
            <p className={s.labelText}>Separation of duties</p>
            <p className={s.hint}>
              If the level you ask for completes a forbidden combination with access you already hold, the request stops here and a
              security admin decides it.
            </p>
          </div>
        </aside>
      </div>
    </div>
  );
};
