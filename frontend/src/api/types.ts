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
  scope: ReviewScope;
  scopeApplicationId: number | null;
  scopeManagerId: number | null;
  revokeOnNonResponse: boolean;
  closureReason: string | null;
  reopenCount: number;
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

/* ------------------------------------------------------- security queue */

export type RiskBand = 'Low' | 'Moderate' | 'High' | 'Critical';
export type SodSeverity = 'None' | 'Advisory' | 'Blocking';

/** One weighted input, as the server scored it. The points are what the score is made of. */
export interface RiskFactor {
  key: string;
  label: string;
  weight: number;
  input: string;
  normalized: number;
  points: number;
  explanation: string;
}

export interface SecurityQueueItem {
  kind: 'StandingGrant' | 'SodFlag';
  requestId: number;
  userId: number;
  employeeName: string;
  applicationId: number;
  applicationName: string;
  level: string;
  status: string;
  expiresAt: string | null;
  daysToExpiry: number | null;
  daysSinceLastActivity: number;
  sodSeverity: SodSeverity;
  score: number;
  band: RiskBand;
  factors: RiskFactor[];
}

export interface SecurityQueue {
  generatedAt: string;
  considered: number;
  matched: number;
  returned: number;
  thresholds: { critical: number; high: number; moderate: number; totalWeight: number };
  items: SecurityQueueItem[];
}

/* ---------------------------------------------------------- provisioning */

export interface ProvisioningTarget {
  id: number;
  name: string;
  applicationId: number;
  applicationName: string;
  baseUrl: string;
  credentialReference: string | null;
  groupDisplayName: string;
  isEnabled: boolean;
  lastReconciledAt: string | null;
  lastDriftCount: number | null;
  linkedIdentities: number;
}

export interface ProvisionedIdentity {
  id: number;
  userId: number;
  userName: string;
  fullName: string;
  externalId: string | null;
  observedActive: boolean;
  observedGroups: string[];
  observedAt: string | null;
  lastOperation: string | null;
  lastAppliedAt: string | null;
  lastOperationKey: string | null;
  lastError: string | null;
}

export interface ProvisionedIdentityPage {
  id: number;
  name: string;
  groupDisplayName: string;
  lastReconciledAt: string | null;
  lastDriftCount: number | null;
  page: number;
  pageSize: number;
  totalCount: number;
  items: ProvisionedIdentity[];
}

export interface DriftFinding {
  kind: string;
  userId: number | null;
  userName: string | null;
  detail: string;
  intended: string;
  actual: string;
}

export interface ReconciliationReport {
  targetId: number;
  targetName: string;
  startedAt: string;
  completedAt: string;
  durationMs: number;
  checkedUsers: number;
  unmanagedInTarget: number;
  driftCount: number;
  isClean: boolean;
  findings: DriftFinding[];
}

/* ---------------------------------------------- review campaign lifecycle */

export type ReviewScope = 'AllActiveGrants' | 'Application' | 'Manager';

export interface CampaignDetail {
  id: number;
  name: string;
  initiatedByName: string;
  startDate: string;
  dueDate: string;
  completedAt: string | null;
  isCompleted: boolean;
  isOverdue: boolean;
  scope: ReviewScope;
  scopeApplicationId: number | null;
  scopeManagerId: number | null;
  revokeOnNonResponse: boolean;
  closureReason: string | null;
  reopenCount: number;
  totalItems: number;
  pendingItems: number;
  confirmedItems: number;
  revokedItems: number;
  page: number;
  pageSize: number;
  items: CampaignItem[];
}

export interface CampaignItem {
  id: number;
  accessRequestId: number;
  employeeName: string;
  employeeEmail: string;
  applicationName: string;
  requestedLevel: string;
  accessGrantedAt: string | null;
  expiresAt: string | null;
  reviewerId: number;
  reviewerName: string;
  decision: 'Confirmed' | 'Revoked' | null;
  decidedAt: string | null;
  reviewNote: string | null;
}
