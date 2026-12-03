import React, { useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import { apiClient } from '../api/client';
import { StatusBadge } from '../components/StatusBadge';
import { PageHeader } from '../components/PageHeader';
import { LoadingState } from '../components/EmptyState';
import { btnPrimary, btnSecondary, cardClass, fieldClass, tableHead, thClass, tdClass } from '../components/ui';

function StageProgress({ status }: { status: string }) {
  const steps = ['Manager', 'Owner', 'Active'];
  const activeIdx =
    status === 'PendingManager' ? 0 : status === 'PendingOwner' ? 1 : status === 'Approved' ? 3 : -1;

  if (status === 'Rejected' || status === 'Cancelled' || status === 'Expired' || status === 'FlaggedForReview') {
    return <StatusBadge status={status} />;
  }

  return (
    <div className="space-y-1.5">
      <StatusBadge status={status} />
      <div className="flex items-center gap-1 text-[10px] text-muted">
        {steps.map((step, i) => (
          <span key={step} className="flex items-center gap-1">
            <span
              className={`inline-block h-1.5 w-1.5 rounded-full ${
                i < activeIdx ? 'bg-ok' : i === activeIdx ? 'bg-accent' : 'bg-line'
              }`}
            />
            <span className={i <= activeIdx ? 'text-ink-soft font-medium' : ''}>{step}</span>
            {i < steps.length - 1 && <span className="text-line">→</span>}
          </span>
        ))}
      </div>
    </div>
  );
}

export const MyRequestsPage: React.FC = () => {
  const queryClient = useQueryClient();
  const [search, setSearch] = useState('');
  const [status, setStatus] = useState('');
  const [sortBy, setSortBy] = useState<'newest' | 'oldest' | 'app'>('newest');
  const [page, setPage] = useState(1);

  const { data, isLoading, isError } = useQuery({
    queryKey: ['my-requests', search, status, page],
    queryFn: async () => {
      const params = new URLSearchParams({ page: String(page), pageSize: '20' });
      if (search.trim()) params.set('search', search.trim());
      if (status) params.set('status', status);
      return (await apiClient.get(`/api/requests/my?${params.toString()}`)).data;
    },
  });

  const requests = useMemo(() => {
    const list = [...(data?.items ?? [])];
    if (sortBy === 'oldest') list.sort((a, b) => new Date(a.createdAt).getTime() - new Date(b.createdAt).getTime());
    else if (sortBy === 'app') list.sort((a, b) => a.applicationName.localeCompare(b.applicationName));
    return list;
  }, [data, sortBy]);

  const cancelMutation = useMutation({
    mutationFn: (id: number) => apiClient.post(`/api/requests/${id}/cancel`),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['my-requests'] }),
  });

  if (isLoading) return <LoadingState label="Loading your requests…" />;

  return (
    <div className="space-y-6">
      <PageHeader
        eyebrow="Requests"
        title="My requests"
        description="Track multi-stage approval progress for access you have submitted."
        actions={
          <Link to="/requests/new" className={btnPrimary}>
            New request
          </Link>
        }
      />

      <div className={`${cardClass} grid grid-cols-1 gap-3 p-4 sm:grid-cols-3`}>
        <input
          aria-label="Search by application"
          value={search}
          onChange={(e) => {
            setSearch(e.target.value);
            setPage(1);
          }}
          placeholder="Filter by application name…"
          className={fieldClass}
        />
        <select
          aria-label="Filter by status"
          value={status}
          onChange={(e) => {
            setStatus(e.target.value);
            setPage(1);
          }}
          className={fieldClass}
        >
          <option value="">All statuses</option>
          <option value="PendingManager">PendingManager</option>
          <option value="PendingOwner">PendingOwner</option>
          <option value="FlaggedForReview">FlaggedForReview</option>
          <option value="Approved">Approved</option>
          <option value="Rejected">Rejected</option>
          <option value="Cancelled">Cancelled</option>
          <option value="Expired">Expired</option>
        </select>
        <select
          aria-label="Sort requests"
          value={sortBy}
          onChange={(e) => setSortBy(e.target.value as 'newest' | 'oldest' | 'app')}
          className={fieldClass}
        >
          <option value="newest">Sort: Newest first</option>
          <option value="oldest">Sort: Oldest first</option>
          <option value="app">Sort: Application A–Z</option>
        </select>
      </div>

      {isError && (
        <div role="alert" className="rounded-xl border border-rose-200 bg-rose-50 px-4 py-3 text-sm text-danger">
          Could not load your requests. Please try again.
        </div>
      )}

      <div className={`${cardClass} overflow-hidden`}>
        <div className="overflow-x-auto">
          <table className="w-full text-sm text-left">
            <thead className={tableHead}>
              <tr>
                <th className={thClass}>Application</th>
                <th className={thClass}>Level</th>
                <th className={thClass}>Duration</th>
                <th className={thClass}>Stage &amp; Status</th>
                <th className={thClass}>Submitted</th>
                <th className={thClass}>Notes</th>
                <th className={`${thClass} text-right`}>Actions</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-line">
              {requests.length === 0 ? (
                <tr>
                  <td colSpan={7} className="py-12 text-center text-muted">
                    No matching access requests found.
                  </td>
                </tr>
              ) : (
                requests.map((r: any) => {
                  const canCancel =
                    r.status === 'PendingManager' || r.status === 'PendingOwner' || r.status === 'FlaggedForReview';
                  return (
                    <tr key={r.id} className="hover:bg-paper/60">
                      <td className={`${tdClass} font-medium text-ink`}>{r.applicationName}</td>
                      <td className={`${tdClass} text-ink-soft`}>{r.requestedLevel}</td>
                      <td className={`${tdClass} text-ink-soft`}>{r.durationDays} days</td>
                      <td className={tdClass}>
                        <StageProgress status={r.status} />
                      </td>
                      <td className={`${tdClass} text-muted`}>{new Date(r.createdAt).toLocaleDateString()}</td>
                      <td className={`${tdClass} text-xs text-ink-soft max-w-xs truncate`}>
                        {r.rejectionReason
                          ? `Rejected: ${r.rejectionReason}`
                          : r.hasSodConflict
                            ? 'SoD conflict flagged for SecurityAdmin'
                            : r.justification}
                      </td>
                      <td className={`${tdClass} text-right`}>
                        {canCancel && (
                          <button
                            onClick={() => {
                              if (window.confirm(`Cancel request #${r.id} for ${r.applicationName}?`)) {
                                cancelMutation.mutate(r.id);
                              }
                            }}
                            className="text-xs font-medium text-danger hover:underline"
                          >
                            Cancel
                          </button>
                        )}
                      </td>
                    </tr>
                  );
                })
              )}
            </tbody>
          </table>
        </div>
      </div>

      {data && data.totalCount > 20 && (
        <div className="flex items-center justify-between text-xs text-muted">
          <span>
            Page {page} · {data.totalCount} total
          </span>
          <div className="flex gap-2">
            <button disabled={page <= 1} onClick={() => setPage((p) => p - 1)} className={btnSecondary}>
              Previous
            </button>
            <button disabled={page * 20 >= data.totalCount} onClick={() => setPage((p) => p + 1)} className={btnSecondary}>
              Next
            </button>
          </div>
        </div>
      )}
    </div>
  );
};
