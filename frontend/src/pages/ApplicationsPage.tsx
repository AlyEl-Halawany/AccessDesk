import React, { useEffect, useState } from 'react';
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import { Trash2, ShieldAlert, Check, X } from 'lucide-react';
import { apiClient } from '../api/client';
import { PageHeader } from '../components/PageHeader';
import {
  btnApprove,
  btnPrimary,
  btnReject,
  cardClass,
  fieldClass,
  tableHead,
  textareaClass,
  tdClass,
  thClass,
} from '../components/ui';

export const ApplicationsPage: React.FC = () => {
  const queryClient = useQueryClient();
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [ownerId, setOwnerId] = useState('');
  const [formError, setFormError] = useState('');
  const [formSuccess, setFormSuccess] = useState('');

  const [firstAppId, setFirstAppId] = useState('');
  const [firstLevel, setFirstLevel] = useState('Admin');
  const [secondAppId, setSecondAppId] = useState('');
  const [secondLevel, setSecondLevel] = useState('Admin');
  const [sodDesc, setSodDesc] = useState('');
  const [sodBlocking, setSodBlocking] = useState(false);

  const { data: apps } = useQuery({
    queryKey: ['applications'],
    queryFn: async () => (await apiClient.get('/api/applications')).data,
  });

  const { data: users = [] } = useQuery({
    queryKey: ['jml-users'],
    queryFn: async () => (await apiClient.get('/api/jml/users')).data,
  });

  const owners = users.filter((user: any) => user.isActive && user.roles?.includes('AppOwner'));

  useEffect(() => {
    if (!ownerId && owners.length > 0) setOwnerId(String(owners[0].id));
  }, [ownerId, owners]);

  const { data: sodRules } = useQuery({
    queryKey: ['sod-conflicts'],
    queryFn: async () => (await apiClient.get('/api/sod-conflicts')).data,
  });

  const { data: flaggedRequests = [] } = useQuery({
    queryKey: ['flagged-requests'],
    queryFn: async () => (await apiClient.get('/api/requests/flagged')).data,
  });

  const createAppMutation = useMutation({
    mutationFn: () =>
      apiClient.post('/api/applications', {
        name,
        description,
        ownerId: Number(ownerId),
      }),
    onSuccess: () => {
      setName('');
      setDescription('');
      setFormError('');
      setFormSuccess('Application added to the catalog.');
      queryClient.invalidateQueries({ queryKey: ['applications'] });
    },
    onError: () => {
      setFormSuccess('');
      setFormError('The application could not be created. Check the details and try again.');
    },
  });

  const deleteAppMutation = useMutation({
    mutationFn: (id: number) => apiClient.delete(`/api/applications/${id}`),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['applications'] }),
  });

  const createSodMutation = useMutation({
    mutationFn: () =>
      apiClient.post('/api/sod-conflicts', {
        firstApplicationId: Number(firstAppId),
        firstLevel,
        secondApplicationId: Number(secondAppId),
        secondLevel,
        description: sodDesc,
        isBlocking: sodBlocking,
      }),
    onSuccess: () => {
      setSodDesc('');
      queryClient.invalidateQueries({ queryKey: ['sod-conflicts'] });
    },
  });

  const deleteSodMutation = useMutation({
    mutationFn: (id: number) => apiClient.delete(`/api/sod-conflicts/${id}`),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['sod-conflicts'] }),
  });

  const resolveSodMutation = useMutation({
    mutationFn: ({ id, allow, note }: { id: number; allow: boolean; note?: string }) =>
      apiClient.post(`/api/requests/${id}/sod-resolve`, { allow, note }),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['flagged-requests'] });
      queryClient.invalidateQueries({ queryKey: ['audit-logs'] });
    },
  });

  return (
    <div className="space-y-8">
      <PageHeader
        eyebrow="Catalog"
        title="Applications and SoD"
        description="Manage the application catalog, Separation of Duties rules, and flagged conflict reviews."
      />

      {flaggedRequests.length > 0 && (
        <div className={`${cardClass} border-amber-200 p-5 space-y-3`}>
          <div className="flex items-center gap-2 text-warn">
            <ShieldAlert className="h-4 w-4" />
            <h2 className="text-sm font-medium text-ink">
              Flagged SoD conflicts awaiting SecurityAdmin review ({flaggedRequests.length})
            </h2>
          </div>
          <div className="space-y-2.5">
            {flaggedRequests.map((req: any) => (
              <div
                key={req.id}
                className="flex flex-col sm:flex-row sm:items-center justify-between gap-3 rounded-lg border border-line bg-paper p-3.5"
              >
                <div>
                  <div className="text-sm font-medium text-ink">
                    {req.requesterName} → {req.applicationName} ({req.requestedLevel} · {req.durationDays}d)
                  </div>
                  <p className="text-xs text-muted mt-0.5">{req.justification}</p>
                </div>
                <div className="flex items-center gap-2 shrink-0">
                  <button
                    onClick={() =>
                      resolveSodMutation.mutate({
                        id: req.id,
                        allow: true,
                        note: 'Exception cleared by SecurityAdmin',
                      })
                    }
                    className={btnApprove}
                  >
                    <Check className="h-3.5 w-3.5" /> Clear for approval
                  </button>
                  <button
                    onClick={() =>
                      resolveSodMutation.mutate({
                        id: req.id,
                        allow: false,
                        note: 'Rejected due to Separation of Duties policy',
                      })
                    }
                    className={btnReject}
                  >
                    <X className="h-3.5 w-3.5" /> Reject
                  </button>
                </div>
              </div>
            ))}
          </div>
        </div>
      )}

      <div className="grid grid-cols-1 lg:grid-cols-3 gap-4">
        <div className={`lg:col-span-2 ${cardClass} overflow-hidden`}>
          <div className="px-5 py-4 border-b border-line">
            <h2 className="text-sm font-medium text-ink">Application catalog</h2>
          </div>
          <div className="overflow-x-auto">
            <table className="w-full text-sm text-left">
              <thead className={tableHead}>
                <tr>
                  <th className={thClass}>Name</th>
                  <th className={thClass}>Owner</th>
                  <th className={thClass}>Description</th>
                  <th className={`${thClass} text-right`}>Actions</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-line">
                {(apps ?? []).map((a: any) => (
                  <tr key={a.id} className="hover:bg-paper/60">
                    <td className={`${tdClass} font-medium text-ink`}>{a.name}</td>
                    <td className={`${tdClass} text-ink-soft`}>{a.ownerName}</td>
                    <td className={`${tdClass} text-muted text-xs`}>{a.description}</td>
                    <td className={`${tdClass} text-right`}>
                      <button
                        aria-label={`Remove ${a.name}`}
                        onClick={() => {
                          if (window.confirm(`Soft-delete ${a.name} from the active catalog?`)) {
                            deleteAppMutation.mutate(a.id);
                          }
                        }}
                        className="inline-flex items-center gap-1 text-xs text-muted hover:text-danger"
                      >
                        <Trash2 className="h-3.5 w-3.5" />
                      </button>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </div>

        <form
          onSubmit={(e) => {
            e.preventDefault();
            createAppMutation.mutate();
          }}
          className={`${cardClass} p-5 space-y-3`}
        >
          <h2 className="text-sm font-medium text-ink">Add application</h2>
          {formError && <p role="alert" className="rounded-md border border-rose-200 bg-rose-50 px-3 py-2 text-xs text-danger">{formError}</p>}
          {formSuccess && <p role="status" className="rounded-md border border-emerald-200 bg-emerald-50 px-3 py-2 text-xs text-ok">{formSuccess}</p>}
          <input required value={name} onChange={(e) => setName(e.target.value)} placeholder="Application name" className={fieldClass} />
          <textarea rows={2} value={description} onChange={(e) => setDescription(e.target.value)} placeholder="Description" className={textareaClass} />
          <select required value={ownerId} onChange={(e) => setOwnerId(e.target.value)} className={fieldClass}>
            {!ownerId && <option value="">Select an active application owner</option>}
            {owners.map((owner: any) => (
              <option key={owner.id} value={owner.id}>{owner.fullName}</option>
            ))}
          </select>
          <button type="submit" disabled={createAppMutation.isPending || !ownerId} className={`${btnPrimary} w-full`}>
            {createAppMutation.isPending ? 'Adding application…' : 'Add application'}
          </button>
        </form>
      </div>

      <div className={`${cardClass} p-5 space-y-4`}>
        <h2 className="text-sm font-medium text-ink">Separation of duties</h2>

        <form
          onSubmit={(e) => {
            e.preventDefault();
            createSodMutation.mutate();
          }}
          className="grid grid-cols-1 gap-2.5 sm:grid-cols-2 lg:grid-cols-6 rounded-lg border border-line bg-paper p-3"
        >
          <select required value={firstAppId} onChange={(e) => setFirstAppId(e.target.value)} className={fieldClass}>
            <option value="">First app…</option>
            {(apps ?? []).map((a: any) => (
              <option key={a.id} value={a.id}>{a.name}</option>
            ))}
          </select>
          <select value={firstLevel} onChange={(e) => setFirstLevel(e.target.value)} className={fieldClass}>
            <option value="Read">Read</option>
            <option value="Write">Write</option>
            <option value="Admin">Admin</option>
          </select>
          <select required value={secondAppId} onChange={(e) => setSecondAppId(e.target.value)} className={fieldClass}>
            <option value="">Second app…</option>
            {(apps ?? []).map((a: any) => (
              <option key={a.id} value={a.id}>{a.name}</option>
            ))}
          </select>
          <select value={secondLevel} onChange={(e) => setSecondLevel(e.target.value)} className={fieldClass}>
            <option value="Read">Read</option>
            <option value="Write">Write</option>
            <option value="Admin">Admin</option>
          </select>
          <input
            required
            value={sodDesc}
            onChange={(e) => setSodDesc(e.target.value)}
            placeholder="Conflict rationale"
            className={fieldClass}
          />
          <div className="flex items-center gap-2">
            <label className="flex items-center gap-1.5 text-xs text-ink-soft whitespace-nowrap">
              <input type="checkbox" checked={sodBlocking} onChange={(e) => setSodBlocking(e.target.checked)} />
              Block
            </label>
            <button type="submit" disabled={createSodMutation.isPending} className={`${btnPrimary} w-full`}>
              Add rule
            </button>
          </div>
        </form>

        <div className="space-y-2">
          {(sodRules ?? []).length === 0 ? (
            <p className="rounded-md bg-paper px-3 py-3 text-sm text-muted">No SoD rules are configured.</p>
          ) : (sodRules ?? []).map((r: any) => (
            <div key={r.id} className="p-3 rounded-md bg-paper border border-line flex items-center justify-between gap-3 text-sm">
              <div>
                <span className="font-medium text-ink">
                  {r.firstApplicationName} ({r.firstLevel})
                </span>
                <span className="mx-2 text-muted">↔</span>
                <span className="font-medium text-ink">
                  {r.secondApplicationName} ({r.secondLevel})
                </span>
                <p className="text-xs text-muted mt-1">{r.description}</p>
              </div>
              <div className="flex items-center gap-2 shrink-0">
                <span
                  className={`px-2 py-0.5 rounded-md text-[11px] font-medium ${
                    r.isBlocking ? 'bg-rose-50 text-danger ring-1 ring-rose-200' : 'bg-amber-50 text-warn ring-1 ring-amber-200'
                  }`}
                >
                  {r.isBlocking ? 'Blocking' : 'Flag for review'}
                </span>
                <button
                  aria-label={`Delete SoD rule ${r.id}`}
                  onClick={() => {
                    if (window.confirm('Remove this Separation of Duties rule?')) {
                      deleteSodMutation.mutate(r.id);
                    }
                  }}
                  className="text-muted hover:text-danger"
                >
                  <Trash2 className="h-3.5 w-3.5" />
                </button>
              </div>
            </div>
          ))}
        </div>
      </div>
    </div>
  );
};
