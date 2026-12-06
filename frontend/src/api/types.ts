/**
 * Shapes returned by the AccessDesk API. These mirror the DTOs on the server
 * (AccessRequestDto, AuditLogDto, the dashboard projection, and the anonymous
 * objects returned by the controllers). No field here is invented client-side.
 */

export type RequestStatus =
  | 'PendingManager'
  | 'PendingOwner'
  | 'Approved'
  | 'Rejected'
  | 'Cancelled'
  | 'Expired'
  | 'FlaggedForReview';

export interface AccessRequest {
  id: number;
  requesterId: number;
  requesterName: string;
  applicationId: number;
  applicationName: string;
  requestedLevel: string;
  justification: string;
  durationDays: number;
  status: RequestStatus;
  createdAt: string;
  accessGrantedAt: string | null;
  expiresAt: string | null;
  rejectionReason: string | null;
  managerApproverName: string | null;
  managerDecisionAt: string | null;
  ownerApproverName: string | null;
  ownerDecisionAt: string | null;
  hasSodConflict: boolean;
}

export interface Paged<T> {
  items: T[];
  totalCount: number;
  page: number;
  pageSize: number;
}

export interface ExpiringGrant {
  id: number;
  requesterName: string;
  applicationName: string;
  level: string;
  expiresAt: string;
}

export interface DashboardSummary {
  pendingApprovals: number;
  expiringSoonCount: number;
  expiringSoon: ExpiringGrant[];
  overdueReviews: number;
  myActiveAccessCount: number;
  myPendingRequestsCount: number;
  requestsPerApp: {
    applicationName: string;
    total: number;
    approved: number;
    pending: number;
    rejected: number;
  }[];
  approvalTimes: { stage: string; avgHours: number }[];
}

export interface Application {
  id: number;
  name: string;
  description: string;
  ownerId: number;
  ownerName: string;
  isActive: boolean;
  createdAt: string;
}

export interface SodRule {
  id: number;
  firstApplicationId: number;
  firstApplicationName: string;
  firstLevel: string;
  secondApplicationId: number;
  secondApplicationName: string;
  secondLevel: string;
  description: string;
  isBlocking: boolean;
  isActive: boolean;
}

export interface FlaggedRequest {
  id: number;
  requesterId: number;
  requesterName: string;
  applicationId: number;
  applicationName: string;
  requestedLevel: string;
  justification: string;
  durationDays: number;
  status: string;
  createdAt: string;
  hasSodConflict: boolean;
}

export interface ReviewCampaign {
  id: number;
  name: string;
  initiatedByName: string;
  startDate: string;
  dueDate: string;
  completedAt: string | null;
  isCompleted: boolean;
  isOverdue: boolean;
  totalItems: number;
  pendingItems: number;
  confirmedItems: number;
  revokedItems: number;
}

export interface ReviewItem {
  id: number;
  accessReviewId: number;
  campaignName: string;
  dueDate: string;
  isOverdue: boolean;
  accessRequestId: number;
  employeeName: string;
  employeeEmail: string;
  applicationName: string;
  requestedLevel: string;
  accessGrantedAt: string | null;
  expiresAt: string | null;
}

export interface AuditLogEntry {
  id: number;
  sequenceNumber: number;
  actorId: number | null;
  actorName: string;
  action: string;
  entityType: string;
  entityId: number;
  outcome: string;
  correlationId: string | null;
  oldValues: string | null;
  newValues: string | null;
  details: string | null;
  timestamp: string;
  accessRequestId: number | null;
  previousHash: string;
  recordHash: string;
}

export interface AuditIntegrity {
  isValid: boolean;
  totalRecords: number;
  brokenAtSequenceNumber: number | null;
  reason: string | null;
}

export interface Notification {
  id: number;
  type: string;
  message: string;
  link: string | null;
  isRead: boolean;
  createdAt: string;
  readAt: string | null;
}

export interface NotificationPage {
  unreadCount: number;
  totalCount: number;
  page: number;
  pageSize: number;
  items: Notification[];
}

export interface DirectoryUser {
  id: number;
  fullName: string;
  email: string;
  managerId: number | null;
  managerName: string | null;
  isActive: boolean;
  deactivatedAt: string | null;
  roles: string[];
}
