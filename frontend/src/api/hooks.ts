import { useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { apiClient } from './client';
import type {
  AccessRequest,
  Application,
  AuditIntegrity,
  AuditLogEntry,
  DashboardSummary,
  DirectoryUser,
  FlaggedRequest,
  NotificationPage,
  Paged,
  CampaignDetail,
  ProvisionedIdentityPage,
  ProvisioningTarget,
  ReconciliationReport,
  ReviewCampaign,
  ReviewItem,
  SecurityQueue,
  SodRule,
} from './types';

/** Every cache key in one place so invalidation stays honest. */
export const qk = {
  dashboard: ['dashboard'] as const,
  myRequests: (filter: string) => ['my-requests', filter] as const,
  request: (id: number) => ['request', id] as const,
  myAccess: ['my-access'] as const,
  pendingApprovals: ['pending-approvals'] as const,
  flagged: ['flagged-requests'] as const,
  applications: ['applications'] as const,
  sodRules: ['sod-conflicts'] as const,
  campaigns: ['review-campaigns'] as const,
  reviewItems: ['my-review-items'] as const,
  auditLogs: (filter: string) => ['audit-logs', filter] as const,
  auditIntegrity: ['audit-integrity'] as const,
  notifications: ['notifications'] as const,
  unreadCount: ['unread-count'] as const,
  directory: ['directory'] as const,
  securityQueue: (filter: string) => ['security-queue', filter] as const,
  provisioningTargets: ['provisioning-targets'] as const,
  provisionedIdentities: (targetId: number, driftOnly: boolean) => ['provisioned-identities', targetId, driftOnly] as const,
  campaign: (id: number) => ['campaign', id] as const,
};

/** Anything that changes a request invalidates the same set of views. */
function invalidateRequestViews(client: QueryClient) {
  client.invalidateQueries({ queryKey: qk.dashboard });
  client.invalidateQueries({ queryKey: qk.pendingApprovals });
  client.invalidateQueries({ queryKey: qk.flagged });
  client.invalidateQueries({ queryKey: ['my-requests'] });
  client.invalidateQueries({ queryKey: qk.myAccess });
  client.invalidateQueries({ queryKey: ['request'] });
  client.invalidateQueries({ queryKey: ['audit-logs'] });
}

/** Server-side validation and conflict messages are what the user needs to read. */
export function apiErrorMessage(error: unknown, fallback: string): string {
  const data = (error as { response?: { data?: { message?: string; errors?: Record<string, string[]> } } })?.response?.data;
  if (data?.errors) {
    const first = Object.values(data.errors).flat()[0];
    if (first) return first;
  }
  return data?.message ?? fallback;
}

/* ----------------------------------------------------------------- reads */

export function useDashboard() {
  return useQuery({
    queryKey: qk.dashboard,
    queryFn: async () => (await apiClient.get<DashboardSummary>('/api/dashboard')).data,
  });
}

export function useMyRequests(options: { page?: number; pageSize?: number; status?: string; search?: string } = {}) {
  const { page = 1, pageSize = 20, status, search } = options;
  const filter = `${page}|${pageSize}|${status ?? ''}|${search ?? ''}`;
  return useQuery({
    queryKey: qk.myRequests(filter),
    queryFn: async () => {
      const params = new URLSearchParams({ page: String(page), pageSize: String(pageSize) });
      if (status) params.set('status', status);
      if (search) params.set('search', search);
      return (await apiClient.get<Paged<AccessRequest>>(`/api/requests/my?${params.toString()}`)).data;
    },
    placeholderData: (previous) => previous,
  });
}

export function useMyAccess() {
  return useQuery({
    queryKey: qk.myAccess,
    queryFn: async () => (await apiClient.get<Paged<AccessRequest>>('/api/requests/my-access')).data,
  });
}

export function useRequest(id: number | null) {
  return useQuery({
    queryKey: qk.request(id ?? 0),
    queryFn: async () => (await apiClient.get<AccessRequest>(`/api/requests/${id}`)).data,
    enabled: id != null,
  });
}

export function usePendingApprovals(enabled = true) {
  return useQuery({
    queryKey: qk.pendingApprovals,
    queryFn: async () => (await apiClient.get<Paged<AccessRequest>>('/api/requests/pending?pageSize=50')).data,
    enabled,
  });
}

export function useFlaggedRequests(enabled = true) {
  return useQuery({
    queryKey: qk.flagged,
    queryFn: async () => (await apiClient.get<FlaggedRequest[]>('/api/requests/flagged')).data,
    enabled,
  });
}

export function useApplications() {
  return useQuery({
    queryKey: qk.applications,
    queryFn: async () => (await apiClient.get<Application[]>('/api/applications')).data,
  });
}

export function useSodRules(enabled = true) {
  return useQuery({
    queryKey: qk.sodRules,
    queryFn: async () => (await apiClient.get<SodRule[]>('/api/sod-conflicts')).data,
    enabled,
  });
}

export function useReviewCampaigns(enabled = true) {
  return useQuery({
    queryKey: qk.campaigns,
    queryFn: async () => (await apiClient.get<ReviewCampaign[]>('/api/reviews')).data,
    enabled,
  });
}

export function useMyReviewItems(enabled = true) {
  return useQuery({
    queryKey: qk.reviewItems,
    queryFn: async () => (await apiClient.get<ReviewItem[]>('/api/reviews/my-pending')).data,
    enabled,
  });
}

export function useAuditLogs(options: { page?: number; pageSize?: number; action?: string; entityType?: string } = {}, enabled = true) {
  const { page = 1, pageSize = 25, action, entityType } = options;
  const filter = `${page}|${pageSize}|${action ?? ''}|${entityType ?? ''}`;
  return useQuery({
    queryKey: qk.auditLogs(filter),
    queryFn: async () => {
      const params = new URLSearchParams({ page: String(page), pageSize: String(pageSize) });
      if (action) params.set('action', action);
      if (entityType) params.set('entityType', entityType);
      return (await apiClient.get<Paged<AuditLogEntry>>(`/api/audit-logs?${params.toString()}`)).data;
    },
    placeholderData: (previous) => previous,
    enabled,
  });
}

export function useAuditIntegrity(enabled = true) {
  return useQuery({
    queryKey: qk.auditIntegrity,
    queryFn: async () => (await apiClient.get<AuditIntegrity>('/api/audit-logs/verify')).data,
    enabled,
  });
}

export function useNotifications() {
  return useQuery({
    queryKey: qk.notifications,
    queryFn: async () => (await apiClient.get<NotificationPage>('/api/notifications?pageSize=50')).data,
  });
}

export function useUnreadCount(enabled = true) {
  return useQuery({
    queryKey: qk.unreadCount,
    queryFn: async () => (await apiClient.get<{ unreadCount: number }>('/api/notifications/unread-count')).data,
    refetchInterval: 60_000,
    enabled,
  });
}

export function useDirectory(enabled = true) {
  return useQuery({
    queryKey: qk.directory,
    queryFn: async () => (await apiClient.get<DirectoryUser[]>('/api/jml/users')).data,
    enabled,
  });
}

/* ------------------------------------------------------------- mutations */

export function useApproveRequest() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: ({ id, note }: { id: number; note?: string }) =>
      apiClient.post(`/api/requests/${id}/approve`, { note: note ?? null }),
    onSuccess: () => invalidateRequestViews(client),
  });
}

export function useRejectRequest() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: ({ id, reason }: { id: number; reason: string }) =>
      apiClient.post(`/api/requests/${id}/reject`, { reason }),
    onSuccess: () => invalidateRequestViews(client),
  });
}

export function useCancelRequest() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: (id: number) => apiClient.post(`/api/requests/${id}/cancel`),
    onSuccess: () => invalidateRequestViews(client),
  });
}

export function useResolveSodConflict() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: ({ id, allow, note }: { id: number; allow: boolean; note: string }) =>
      apiClient.post(`/api/requests/${id}/sod-resolve`, { allow, note }),
    onSuccess: () => invalidateRequestViews(client),
  });
}

export function useSubmitRequest() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: async (body: { applicationId: number; requestedLevel: string; durationDays: number; justification: string }) =>
      (await apiClient.post<{ requestId: number; hasSodConflict: boolean }>('/api/requests', body)).data,
    onSuccess: () => invalidateRequestViews(client),
  });
}

export function useDecideReviewItem() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: ({ itemId, confirm, note }: { itemId: number; confirm: boolean; note: string }) =>
      apiClient.post(`/api/reviews/items/${itemId}/decide`, { confirm, note }),
    onSuccess: () => {
      client.invalidateQueries({ queryKey: qk.reviewItems });
      client.invalidateQueries({ queryKey: qk.campaigns });
      client.invalidateQueries({ queryKey: qk.dashboard });
      client.invalidateQueries({ queryKey: qk.myAccess });
      client.invalidateQueries({ queryKey: ['audit-logs'] });
    },
  });
}

export function useStartCampaign() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: (body: {
      name: string;
      dueInDays: number;
      scope: 'AllActiveGrants' | 'Application' | 'Manager';
      applicationId: number | null;
      managerId: number | null;
      revokeOnNonResponse: boolean;
    }) => apiClient.post('/api/reviews', body),
    onSuccess: () => {
      client.invalidateQueries({ queryKey: qk.campaigns });
      client.invalidateQueries({ queryKey: qk.reviewItems });
      client.invalidateQueries({ queryKey: qk.dashboard });
    },
  });
}

export function useCreateApplication() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: (body: { name: string; description: string; ownerId: number }) =>
      apiClient.post('/api/applications', body),
    onSuccess: () => client.invalidateQueries({ queryKey: qk.applications }),
  });
}

export function useDeleteApplication() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: (id: number) => apiClient.delete(`/api/applications/${id}`),
    onSuccess: () => client.invalidateQueries({ queryKey: qk.applications }),
  });
}

export function useCreateSodRule() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: (body: {
      firstApplicationId: number;
      firstLevel: string;
      secondApplicationId: number;
      secondLevel: string;
      description: string;
      isBlocking: boolean;
    }) => apiClient.post('/api/sod-conflicts', body),
    onSuccess: () => client.invalidateQueries({ queryKey: qk.sodRules }),
  });
}

export function useDeleteSodRule() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: (id: number) => apiClient.delete(`/api/sod-conflicts/${id}`),
    onSuccess: () => client.invalidateQueries({ queryKey: qk.sodRules }),
  });
}

export function useJoiner() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: (body: { firstName: string; lastName: string; email: string; managerId: number | null }) =>
      apiClient.post('/api/jml/joiner', { ...body, role: 'Employee', initialPassword: null }),
    onSuccess: () => {
      client.invalidateQueries({ queryKey: qk.directory });
      client.invalidateQueries({ queryKey: ['audit-logs'] });
    },
  });
}

export function useMover() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: (body: { userId: number; newManagerId: number }) => apiClient.post('/api/jml/mover', body),
    onSuccess: () => {
      client.invalidateQueries({ queryKey: qk.directory });
      client.invalidateQueries({ queryKey: qk.reviewItems });
      client.invalidateQueries({ queryKey: ['audit-logs'] });
    },
  });
}

export function useLeaver() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: (userId: number) => apiClient.post('/api/jml/leaver', { userId }),
    onSuccess: () => {
      client.invalidateQueries({ queryKey: qk.directory });
      client.invalidateQueries({ queryKey: ['audit-logs'] });
    },
  });
}

export function useMarkNotificationRead() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: (id: number) => apiClient.post(`/api/notifications/${id}/read`),
    onSuccess: () => {
      client.invalidateQueries({ queryKey: qk.notifications });
      client.invalidateQueries({ queryKey: qk.unreadCount });
    },
  });
}

export function useMarkAllNotificationsRead() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: () => apiClient.post('/api/notifications/read-all'),
    onSuccess: () => {
      client.invalidateQueries({ queryKey: qk.notifications });
      client.invalidateQueries({ queryKey: qk.unreadCount });
    },
  });
}

/* ------------------------------------------------------- security queue */

export function useSecurityQueue(options: { limit?: number; band?: string; kind?: string } = {}, enabled = true) {
  const { limit = 200, band, kind } = options;
  const filter = `${limit}|${band ?? ''}|${kind ?? ''}`;
  return useQuery({
    queryKey: qk.securityQueue(filter),
    queryFn: async () => {
      const params = new URLSearchParams({ limit: String(limit) });
      if (band) params.set('band', band);
      if (kind) params.set('kind', kind);
      return (await apiClient.get<SecurityQueue>(`/api/security/queue?${params.toString()}`)).data;
    },
    placeholderData: (previous) => previous,
    enabled,
  });
}

/* ---------------------------------------------------------- provisioning */

export function useProvisioningTargets(enabled = true) {
  return useQuery({
    queryKey: qk.provisioningTargets,
    queryFn: async () => (await apiClient.get<ProvisioningTarget[]>('/api/provisioning/targets')).data,
    enabled,
  });
}

export function useProvisionedIdentities(targetId: number | null, driftOnly = false) {
  return useQuery({
    queryKey: qk.provisionedIdentities(targetId ?? 0, driftOnly),
    queryFn: async () =>
      (
        await apiClient.get<ProvisionedIdentityPage>(
          `/api/provisioning/targets/${targetId}/identities?pageSize=200${driftOnly ? '&driftOnly=true' : ''}`,
        )
      ).data,
    enabled: targetId != null,
  });
}

export function useReconcileTarget() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: async (targetId: number) =>
      (await apiClient.post<ReconciliationReport>(`/api/provisioning/targets/${targetId}/reconcile`)).data,
    onSuccess: () => {
      client.invalidateQueries({ queryKey: ['provisioning-targets'] });
      client.invalidateQueries({ queryKey: ['provisioned-identities'] });
      client.invalidateQueries({ queryKey: ['audit-logs'] });
    },
  });
}

export function useResyncIdentity() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: ({ targetId, userId }: { targetId: number; userId: number }) =>
      apiClient.post(`/api/provisioning/targets/${targetId}/identities/${userId}/resync`),
    onSuccess: () => client.invalidateQueries({ queryKey: ['provisioned-identities'] }),
  });
}

/* ---------------------------------------------- review campaign lifecycle */

export function useCampaign(id: number | null) {
  return useQuery({
    queryKey: qk.campaign(id ?? 0),
    queryFn: async () => (await apiClient.get<CampaignDetail>(`/api/reviews/${id}?page=1&pageSize=200`)).data,
    enabled: id != null,
  });
}

export function useBulkDecide() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: async ({ campaignId, itemIds, confirm, note }: { campaignId: number; itemIds: number[]; confirm: boolean; note: string }) =>
      (
        await apiClient.post<{ decided: number; revokedRequests: number; skipped: { itemId: number; reason: string }[] }>(
          `/api/reviews/${campaignId}/items/bulk-decide`,
          { itemIds, confirm, note },
        )
      ).data,
    onSuccess: () => {
      client.invalidateQueries({ queryKey: qk.campaigns });
      client.invalidateQueries({ queryKey: ['campaign'] });
      client.invalidateQueries({ queryKey: qk.reviewItems });
      client.invalidateQueries({ queryKey: qk.dashboard });
      client.invalidateQueries({ queryKey: qk.myAccess });
      client.invalidateQueries({ queryKey: ['audit-logs'] });
    },
  });
}

export function useCloseCampaign() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: async ({ campaignId, reason }: { campaignId: number; reason: string }) =>
      (
        await apiClient.post<{ undecidedAtClose: number; revokedOnNonResponse: number; revokedWithoutActiveGrant: number }>(
          `/api/reviews/${campaignId}/close`,
          { reason },
        )
      ).data,
    onSuccess: () => {
      client.invalidateQueries({ queryKey: qk.campaigns });
      client.invalidateQueries({ queryKey: ['campaign'] });
      client.invalidateQueries({ queryKey: qk.dashboard });
      client.invalidateQueries({ queryKey: ['audit-logs'] });
    },
  });
}

export function useReopenCampaign() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: async ({ campaignId, reselect }: { campaignId: number; reselect: boolean }) =>
      (
        await apiClient.post<{ reopenCount: number; itemsAdded: number }>(`/api/reviews/${campaignId}/reopen`, { reselect })
      ).data,
    onSuccess: () => {
      client.invalidateQueries({ queryKey: qk.campaigns });
      client.invalidateQueries({ queryKey: ['campaign'] });
    },
  });
}
