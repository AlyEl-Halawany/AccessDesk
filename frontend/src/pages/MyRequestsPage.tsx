import React, { useMemo, useState } from 'react';
import { Link, useLocation } from 'react-router-dom';
import { useMyRequests } from '../api/hooks';
import { Badge, Empty, Notice, PageHead, RequestStatusBadge, Skeleton } from '../components/kit';
import { aging, formatDate, formatRelative, isInFlight } from '../lib/format';
import { useListKeys } from '../shell/useListKeys';
import s from '../styles/ui.module.css';

type Filter = 'all' | 'inflight' | 'active' | 'closed';

const FILTERS: { id: Filter; label: string }[] = [
  { id: 'all', label: 'All' },
  { id: 'inflight', label: 'In flight' },
  { id: 'active', label: 'Active' },
  { id: 'closed', label: 'Closed' },
];

export const MyRequestsPage: React.FC = () => {
  const location = useLocation();
  const submitted = (location.state as { submitted?: string } | null)?.submitted;
  const [filter, setFilter] = useState<Filter>('all');
  const [search, setSearch] = useState('');
  const { data, isLoading } = useMyRequests({ pageSize: 50 });

  const rows = useMemo(() => {
    const items = data?.items ?? [];
    return items.filter((request) => {
      const matchesFilter =
        filter === 'all'
          ? true
          : filter === 'inflight'
            ? isInFlight(request.status)
            : filter === 'active'
              ? request.status === 'Approved'
              : ['Rejected', 'Cancelled', 'Expired'].includes(request.status);
      const matchesSearch = search
        ? `${request.applicationName} ${request.justification} ${request.status}`.toLowerCase().includes(search.toLowerCase())
        : true;
      return matchesFilter && matchesSearch;
    });
  }, [data, filter, search]);

  const { index, setIndex } = useListKeys(rows.length, () => undefined);

  return (
    <div className={s.page}>
      <PageHead
        docket={['My work', 'Requests']}
        title="My requests"
        standfirst="Every request you have made, what it is waiting on, and the date the access ends."
        aside={
          <>
            <b>{data?.totalCount ?? 0} total</b>
            <span>{(data?.items ?? []).filter((request) => isInFlight(request.status)).length} in flight</span>
          </>
        }
      />

      {submitted && (
        <div style={{ marginTop: 'var(--s4)' }}>
          <Notice tone="ok" title="Request submitted">
            {submitted}
          </Notice>
        </div>
      )}

      <div className={s.inline} style={{ gap: 'var(--s2)', padding: 'var(--s4) 0 var(--s3)', flexWrap: 'wrap' }}>
        {FILTERS.map((option) => (
          <button
            key={option.id}
            type="button"
            className={`${s.btn} ${s.btnSmall} ${filter === option.id ? s.btnPrimary : s.btnQuiet}`}
            onClick={() => setFilter(option.id)}
            aria-pressed={filter === option.id}
            data-testid={`filter-${option.id}`}
          >
            {option.label}
          </button>
        ))}
        <span className={s.spacer} />
        <input
          className={s.input}
          style={{ maxWidth: 260 }}
          placeholder="Filter by application or text"
          value={search}
          onChange={(event) => setSearch(event.target.value)}
          aria-label="Filter requests"
        />
      </div>

      {isLoading ? (
        <Skeleton lines={6} />
      ) : rows.length === 0 ? (
        <Empty title="Nothing here yet." action={<Link className={s.sectionAction} to="/requests/new">Request access</Link>}>
          No request matches this filter. Requests you submit appear here with what they are waiting on.
        </Empty>
      ) : (
        <div className={s.list}>
          {rows.map((request, position) => (
            <Link
              key={request.id}
              to={`/requests/${request.id}`}
              className={`${s.row} ${position === index ? s.rowSelected : ''}`}
              onMouseEnter={() => setIndex(position)}
              onFocus={() => setIndex(position)}
              data-testid={`request-row-${request.id}`}
            >
              <span className={s.gut}>{position === index ? '▸' : ''}</span>
              <span className={s.rowMain}>
                <span className={s.rowName}>
                  <b>{request.applicationName}</b>
                  <i>{request.requestedLevel}</i>
                </span>
                <span className={s.rowSub}>{request.justification}</span>
              </span>
              <span className={s.rowMeta}>
                <RequestStatusBadge status={request.status} />
              </span>
              <span className={s.rowFig}>{formatDate(request.expiresAt ?? request.createdAt)}</span>
              <span className={s.rowKey}>⏎</span>
            </Link>
          ))}
        </div>
      )}

      <p className={s.hint} style={{ marginTop: 'var(--s4)' }}>
        {rows.length} shown · newest first · a request that is rejected or expired stays on the record.
      </p>
    </div>
  );
};

export const RequestRowMeta: React.FC<{ createdAt: string }> = ({ createdAt }) => (
  <>
    <Badge>{aging(createdAt).label}</Badge> · {formatRelative(createdAt)}
  </>
);
