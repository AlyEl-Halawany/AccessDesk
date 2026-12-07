import React from 'react';
import { Link } from 'react-router-dom';
import { useMyAccess } from '../api/hooks';
import type { AccessRequest } from '../api/types';
import { Empty, PageHead, SectionHead, Skeleton } from '../components/kit';
import { daysUntil, expiryLabel, formatDate, leftLabel } from '../lib/format';
import s from '../styles/ui.module.css';

const tone = (days: number | null) => (days !== null && days <= 3 ? 'alert' : days !== null && days <= 14 ? 'warn' : 'ok');

const GrantRow: React.FC<{ grant: AccessRequest }> = ({ grant }) => {
  const days = daysUntil(grant.expiresAt);
  const band = tone(days);
  return (
    <Link to={`/requests/${grant.id}`} className={s.row} data-testid={`grant-${grant.id}`}>
      <span className={s.gut} aria-hidden="true" />
      <span className={s.rowMain}>
        <span className={s.rowName}>
          <b>{grant.applicationName}</b>
          <i>{grant.requestedLevel}</i>
        </span>
        <span className={s.rowSub}>{grant.justification}</span>
      </span>
      <span className={s.rowMeta}>expires {formatDate(grant.expiresAt)}</span>
      <span className={`${s.rowFig} ${band === 'alert' ? s.rowFigAlert : band === 'warn' ? s.rowFigWarn : ''}`}>
        {leftLabel(days)}
      </span>
      <span className={s.rowKey}>⏎</span>
    </Link>
  );
};

/** What this account can reach right now, and when each of those ends. */
export const MyAccessPage: React.FC = () => {
  const { data, isLoading } = useMyAccess();
  const grants = data?.items ?? [];
  const soon = grants.filter((grant) => {
    const days = daysUntil(grant.expiresAt);
    return days !== null && days <= 7;
  });
  const later = grants.filter((grant) => {
    const days = daysUntil(grant.expiresAt);
    return days === null || days > 7;
  });
  const earliest = [...grants].sort((a, b) => new Date(a.expiresAt ?? 0).getTime() - new Date(b.expiresAt ?? 0).getTime())[0];

  return (
    <div className={s.page}>
      <PageHead
        docket={['My work', 'My access']}
        title="My access"
        standfirst="Everything this account can reach right now. Every grant carries the date it ends; nothing here is permanent."
        aside={
          <>
            <b>{grants.length} grants</b>
            <span>{earliest ? `next expiry ${formatDate(earliest.expiresAt)}` : 'nothing expiring'}</span>
          </>
        }
      />

      {isLoading ? (
        <div style={{ paddingTop: 'var(--s5)' }}>
          <Skeleton lines={5} />
        </div>
      ) : grants.length === 0 ? (
        <div style={{ paddingTop: 'var(--s5)' }}>
          <Empty title="No active access." action={<Link className={s.sectionAction} to="/requests/new">Request access</Link>}>
            You hold no grants at the moment. Anything you request appears here once the owner approves it.
          </Empty>
        </div>
      ) : (
        <>
          {soon.length > 0 && (
            <section className={s.section}>
              <SectionHead title="Ends within seven days" count={soon.length} />
              <div className={s.list}>
                {soon.map((grant) => (
                  <GrantRow key={grant.id} grant={grant} />
                ))}
              </div>
            </section>
          )}

          <section className={s.section}>
            <SectionHead title="Running" count={later.length} />
            <div className={s.list}>
              {later.map((grant) => (
                <GrantRow key={grant.id} grant={grant} />
              ))}
            </div>
          </section>
        </>
      )}
    </div>
  );
};
