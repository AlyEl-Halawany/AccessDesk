/**
 * A stand-in for the AccessDesk API, for the browser tests and for screenshots.
 *
 * The real API is a .NET service with a SQL Server database. Neither runs in this
 * environment, so this file implements the same routes over in-memory state, seeded
 * with the same people, applications and governance facts the product ships with.
 *
 * It is a test double, not a second implementation: no validation beyond what the
 * screens exercise, no persistence, no hashing beyond a deterministic chain.
 *
 *   node e2e/mock-api.mjs [--port 5201]
 */
import { createServer } from 'node:http';
import { createHash, randomUUID } from 'node:crypto';

const PORT = Number(process.argv.includes('--port') ? process.argv[process.argv.indexOf('--port') + 1] : 5201);
const HOUR = 3_600_000;
const DAY = 24 * HOUR;
const now = () => Date.now();
const iso = (ms) => new Date(ms).toISOString();
const ago = (hours) => iso(now() - hours * HOUR);
const ahead = (days) => iso(now() + days * DAY);

/* ------------------------------------------------------------------ people */

const people = [
  { id: 1, fullName: 'Charlie Dev', email: 'charlie@accessdesk.dev', password: 'Employee@123!', roles: ['Employee'], managerId: 2, isActive: true, trustBoundary: 'Internal', lastActivityDaysAgo: 3 },
  { id: 2, fullName: 'Alice Manager', email: 'alice@accessdesk.dev', password: 'Manager@123!', roles: ['Manager', 'Employee'], managerId: null, isActive: true, trustBoundary: 'Internal', lastActivityDaysAgo: 0 },
  { id: 3, fullName: 'Bob Owner', email: 'bob@accessdesk.dev', password: 'Owner@123!', roles: ['AppOwner', 'Employee'], managerId: 2, isActive: true, trustBoundary: 'Internal', lastActivityDaysAgo: 6 },
  { id: 4, fullName: 'Dana Security', email: 'admin@accessdesk.dev', password: 'Admin@123!', roles: ['SecurityAdmin', 'Employee'], managerId: null, isActive: true, trustBoundary: 'Internal', lastActivityDaysAgo: 1 },
  { id: 5, fullName: 'Diana Analyst', email: 'diana@accessdesk.dev', password: 'Employee@123!', roles: ['Employee'], managerId: 2, isActive: true, trustBoundary: 'Internal', lastActivityDaysAgo: 22 },
  { id: 6, fullName: 'Ines Costa', email: 'ines@accessdesk.dev', password: 'Employee@123!', roles: ['Employee'], managerId: 2, isActive: true, trustBoundary: 'Internal', lastActivityDaysAgo: 47 },
  { id: 7, fullName: 'Evan Support', email: 'evan@accessdesk.dev', password: 'Employee@123!', roles: ['Employee'], managerId: 2, isActive: true, trustBoundary: 'Internal', lastActivityDaysAgo: 9 },
  { id: 8, fullName: 'Noah Bennett', email: 'noah@accessdesk.dev', password: 'Employee@123!', roles: ['Employee'], managerId: 2, isActive: false, trustBoundary: 'Internal', lastActivityDaysAgo: 96 },
];

const person = (id) => people.find((p) => p.id === id);

/* ------------------------------------------------------------ applications */

const applications = [
  { id: 1, name: 'GitHub Enterprise', description: 'Source control for product engineering. Owner approves every level above read.', ownerId: 3, createdAt: ago(9_000) },
  { id: 2, name: 'Confluence', description: 'Internal documentation space, including the runbooks and the policy set.', ownerId: 3, createdAt: ago(9_000) },
  { id: 3, name: 'Payroll System', description: 'Salary, tax and bank details for every employee. Administering it moves money.', ownerId: 3, createdAt: ago(8_000) },
  { id: 4, name: 'Financial Audit Tool', description: 'Read access to the ledger and to audit working papers.', ownerId: 3, createdAt: ago(8_000) },
  { id: 5, name: 'Salesforce CRM', description: 'Customer records, contracts and the support queue.', ownerId: 3, createdAt: ago(7_000) },
];
const application = (id) => applications.find((a) => a.id === id);
const applicationDto = (a) => ({ ...a, ownerName: person(a.ownerId)?.fullName ?? '—', isActive: true });

/* ------------------------------------------------------------- access requests */

let requestSeq = 100;
const requests = [];

function addRequest(row) {
  const request = {
    id: ++requestSeq,
    requesterId: row.requesterId,
    applicationId: row.applicationId,
    requestedLevel: row.requestedLevel,
    justification: row.justification,
    durationDays: row.durationDays ?? 30,
    status: row.status ?? 'PendingManager',
    createdAt: row.createdAt ?? ago(1),
    accessGrantedAt: row.accessGrantedAt ?? null,
    expiresAt: row.expiresAt ?? null,
    rejectionReason: row.rejectionReason ?? null,
    managerApproverName: row.managerApproverName ?? null,
    managerDecisionAt: row.managerDecisionAt ?? null,
    ownerApproverName: row.ownerApproverName ?? null,
    ownerDecisionAt: row.ownerDecisionAt ?? null,
    hasSodConflict: row.hasSodConflict ?? false,
  };
  requests.push(request);
  return request;
}

const requestDto = (r) => ({
  ...r,
  requesterName: person(r.requesterId)?.fullName ?? '—',
  applicationName: application(r.applicationId)?.name ?? '—',
});

// The queue a security admin wakes up to.
addRequest({ requesterId: 5, applicationId: 3, requestedLevel: 'Admin', justification: 'Covering payroll runs for the quarter close while the payroll lead is on leave.', durationDays: 14, status: 'FlaggedForReview', createdAt: ago(49), hasSodConflict: true, managerApproverName: 'Alice Manager', managerDecisionAt: ago(50) });
addRequest({ requesterId: 6, applicationId: 4, requestedLevel: 'Admin', justification: 'Audit season: needs to manage the working papers shared with the external auditor.', durationDays: 21, status: 'FlaggedForReview', createdAt: ago(145), hasSodConflict: true, managerApproverName: 'Alice Manager', managerDecisionAt: ago(146) });
addRequest({ requesterId: 1, applicationId: 1, requestedLevel: 'Write', justification: 'Release engineering rotation starts Monday; needs push rights on the deploy repositories.', durationDays: 60, status: 'PendingManager', createdAt: ago(5) });
addRequest({ requesterId: 7, applicationId: 5, requestedLevel: 'Read', justification: 'Support queue triage for the EMEA shift.', durationDays: 90, status: 'PendingOwner', createdAt: ago(28), managerApproverName: 'Alice Manager', managerDecisionAt: ago(26) });
addRequest({ requesterId: 1, applicationId: 2, requestedLevel: 'Read', justification: 'Reading the platform runbooks.', durationDays: 30, status: 'Approved', createdAt: ago(240), accessGrantedAt: ago(230), expiresAt: ahead(6), managerApproverName: 'Alice Manager', managerDecisionAt: ago(236), ownerApproverName: 'Bob Owner', ownerDecisionAt: ago(230) });
addRequest({ requesterId: 1, applicationId: 1, requestedLevel: 'Write', justification: 'Release engineering rotation.', durationDays: 30, status: 'Approved', createdAt: ago(300), accessGrantedAt: ago(290), expiresAt: ahead(2), managerApproverName: 'Alice Manager', managerDecisionAt: ago(296), ownerApproverName: 'Bob Owner', ownerDecisionAt: ago(290) });
addRequest({ requesterId: 5, applicationId: 4, requestedLevel: 'Read', justification: 'Quarterly control testing.', durationDays: 30, status: 'Approved', createdAt: ago(400), accessGrantedAt: ago(390), expiresAt: ahead(4), managerApproverName: 'Alice Manager', managerDecisionAt: ago(396), ownerApproverName: 'Bob Owner', ownerDecisionAt: ago(390) });
addRequest({ requesterId: 7, applicationId: 5, requestedLevel: 'Read', justification: 'Support queue triage.', durationDays: 30, status: 'Approved', createdAt: ago(500), accessGrantedAt: ago(490), expiresAt: ahead(3), managerApproverName: 'Alice Manager', managerDecisionAt: ago(496), ownerApproverName: 'Bob Owner', ownerDecisionAt: ago(490) });
addRequest({ requesterId: 6, applicationId: 3, requestedLevel: 'Admin', justification: 'Payroll administration for the contractor cohort.', durationDays: 60, status: 'Approved', createdAt: ago(700), accessGrantedAt: ago(690), expiresAt: ahead(41), managerApproverName: 'Alice Manager', managerDecisionAt: ago(696), ownerApproverName: 'Bob Owner', ownerDecisionAt: ago(690) });
addRequest({ requesterId: 5, applicationId: 1, requestedLevel: 'Read', justification: 'Reading the frontend repository.', durationDays: 30, status: 'Approved', createdAt: ago(800), accessGrantedAt: ago(790), expiresAt: ahead(58), managerApproverName: 'Alice Manager', managerDecisionAt: ago(796), ownerApproverName: 'Bob Owner', ownerDecisionAt: ago(790) });
addRequest({ requesterId: 8, applicationId: 2, requestedLevel: 'Write', justification: 'Documenting the migration plan.', durationDays: 30, status: 'Rejected', createdAt: ago(900), rejectionReason: 'Requested for a leaver account; access is not granted to accounts in offboarding.', managerApproverName: 'Alice Manager', managerDecisionAt: ago(898) });

const inFlight = () => requests.filter((r) => ['PendingManager', 'PendingOwner', 'FlaggedForReview'].includes(r.status));
const activeGrants = () => requests.filter((r) => r.status === 'Approved' && r.expiresAt && new Date(r.expiresAt).getTime() > now());
const expiringSoon = () =>
  activeGrants()
    .filter((r) => new Date(r.expiresAt).getTime() - now() < 8 * DAY)
    .sort((a, b) => new Date(a.expiresAt) - new Date(b.expiresAt));

/* ------------------------------------------------------------ separation of duties */

const sodRules = [
  { id: 1, firstApplicationId: 3, firstLevel: 'Admin', secondApplicationId: 4, secondLevel: 'Read', description: 'Paying people and auditing the ledger cannot sit with one person.', isBlocking: true, isActive: true },
  { id: 2, firstApplicationId: 3, firstLevel: 'Admin', secondApplicationId: 4, secondLevel: 'Admin', description: 'Administering payroll and administering the audit tool is a control failure.', isBlocking: true, isActive: true },
  { id: 3, firstApplicationId: 1, firstLevel: 'Admin', secondApplicationId: 2, secondLevel: 'Write', description: 'Changing deploy pipelines and the published runbooks together bypasses review.', isBlocking: false, isActive: true },
];
const sodDto = (r) => ({
  ...r,
  firstApplicationName: application(r.firstApplicationId)?.name ?? '—',
  secondApplicationName: application(r.secondApplicationId)?.name ?? '—',
});

/* --------------------------------------------------------------- certifications */

const campaigns = [
  { id: 1, name: 'Q4 2026 Access Certification', initiatedByName: 'Dana Security', startDate: ago(720), dueDate: ahead(6), completedAt: null, isCompleted: false, isOverdue: false, totalItems: 24, pendingItems: 14, confirmedItems: 8, revokedItems: 2 },
  { id: 2, name: 'Contractor Access Recertification', initiatedByName: 'Dana Security', startDate: ago(1_100), dueDate: ago(72), completedAt: null, isCompleted: false, isOverdue: true, totalItems: 11, pendingItems: 5, confirmedItems: 4, revokedItems: 2 },
  { id: 3, name: 'Q3 2026 Access Certification', initiatedByName: 'Dana Security', startDate: ago(2_600), dueDate: ago(1_400), completedAt: ago(1_420), isCompleted: true, isOverdue: false, totalItems: 31, pendingItems: 0, confirmedItems: 26, revokedItems: 5 },
];

let reviewItemSeq = 40;
const reviewItems = [];
function addReviewItem(row) {
  reviewItems.push({ id: ++reviewItemSeq, accessReviewId: row.accessReviewId ?? 1, accessRequestId: row.accessRequestId ?? null, ...row });
}
for (const grant of activeGrants().slice(0, 6)) {
  addReviewItem({
    accessRequestId: grant.id,
    employeeName: person(grant.requesterId)?.fullName ?? '—',
    employeeEmail: person(grant.requesterId)?.email ?? '—',
    applicationName: application(grant.applicationId)?.name ?? '—',
    requestedLevel: grant.requestedLevel,
    accessGrantedAt: grant.accessGrantedAt,
    expiresAt: grant.expiresAt,
  });
}
const reviewItemDto = (i) => {
  const campaign = campaigns.find((c) => c.id === i.accessReviewId);
  return { ...i, campaignName: campaign?.name ?? '—', dueDate: campaign?.dueDate ?? null, isOverdue: campaign?.isOverdue ?? false };
};

/* ------------------------------------------------------------------ audit chain */

const audit = [];
let previousHash = '0000000000000000000000000000000000000000000000000000000000000000';
function appendAudit({ actorName, action, entityType, entityId, outcome = 'Success', details = null, at }) {
  const sequenceNumber = audit.length + 1;
  const timestamp = at ?? iso(now());
  const recordHash = createHash('sha256')
    .update(`${sequenceNumber}|${timestamp}|${action}|${entityType}|${entityId}|${previousHash}`)
    .digest('hex');
  audit.push({
    id: sequenceNumber,
    sequenceNumber,
    actorId: null,
    actorName,
    action,
    entityType,
    entityId,
    outcome,
    correlationId: randomUUID(),
    oldValues: null,
    newValues: null,
    details,
    timestamp,
    accessRequestId: entityType === 'AccessRequest' ? entityId : null,
    previousHash,
    recordHash,
  });
  previousHash = recordHash;
}

const seedAudit = [
  ['Access Review · Item Revoked', 'AccessReview', 3, 'Noah Bennett', 7],
  ['JML · Leaver Processed', 'User', 8, 'Dana Security', 7],
  ['Access Request · Approved By Owner', 'AccessRequest', 108, 'Bob Owner', 230],
  ['Access Request · Approved By Manager', 'AccessRequest', 108, 'Alice Manager', 236],
  ['Access Request · Submitted', 'AccessRequest', 108, 'Charlie Dev', 240],
];
for (let i = 0; i < 59; i += 1) {
  seedAudit.push(['Access Review · Item Confirmed', 'AccessReview', 1, 'Dana Security', 12 + i * 9]);
}
for (const [action, entityType, entityId, actorName, hoursAgo] of seedAudit.reverse()) {
  appendAudit({ actorName, action, entityType, entityId, at: ago(hoursAgo) });
}

/* -------------------------------------------------------------------- notifications */

let notificationSeq = 0;
const notifications = [
  { type: 'SodConflict', message: 'Diana Analyst requested Payroll System · Admin and it conflicts with Financial Audit Tool · Read.', link: '/', isRead: false, createdAt: ago(1) },
  { type: 'ApprovalRequired', message: 'Evan Support is waiting on the application owner for Salesforce CRM · Read.', link: '/approvals', isRead: false, createdAt: ago(3) },
  { type: 'CertificationDue', message: 'Q4 2026 Access Certification is due in 6 days with 14 items left.', link: '/reviews', isRead: false, createdAt: ago(9) },
  { type: 'AccessExpiring', message: 'Charlie Dev loses GitHub Enterprise · Write in 2 days.', link: '/my-access', isRead: true, createdAt: ago(26) },
  { type: 'RequestDecided', message: 'Bob Owner approved your Confluence · Read request.', link: '/requests', isRead: true, createdAt: ago(230) },
].map((n) => ({ ...n, id: ++notificationSeq, readAt: n.isRead ? ago(1) : null }));

/* ------------------------------------------------------------------------ helpers */

function dashboardSummary(viewer) {
  const myRequests = requests.filter((r) => r.requesterId === viewer.id);
  return {
    pendingApprovals: pendingFor(viewer).length,
    expiringSoonCount: expiringSoon().length,
    expiringSoon: expiringSoon().map((r) => ({
      id: r.id,
      requesterName: person(r.requesterId)?.fullName ?? '—',
      applicationName: application(r.applicationId)?.name ?? '—',
      level: r.requestedLevel,
      expiresAt: r.expiresAt,
    })),
    overdueReviews: campaigns.filter((c) => c.isOverdue).length,
    myActiveAccessCount: myRequests.filter((r) => r.status === 'Approved').length,
    myPendingRequestsCount: myRequests.filter((r) => ['PendingManager', 'PendingOwner', 'FlaggedForReview'].includes(r.status)).length,
    requestsPerApp: applications.map((a) => {
      const rows = requests.filter((r) => r.applicationId === a.id);
      return {
        applicationName: a.name,
        total: rows.length,
        approved: rows.filter((r) => r.status === 'Approved').length,
        pending: rows.filter((r) => ['PendingManager', 'PendingOwner', 'FlaggedForReview'].includes(r.status)).length,
        rejected: rows.filter((r) => r.status === 'Rejected').length,
      };
    }),
    approvalTimes: [
      { stage: 'Manager', avgHours: 6.4 },
      { stage: 'Application owner', avgHours: 19.2 },
    ],
  };
}

function pendingFor(viewer) {
  const isManager = viewer.roles.includes('Manager');
  const isOwner = viewer.roles.includes('AppOwner');
  return requests.filter((r) => {
    if (r.status === 'PendingManager') return isManager && person(r.requesterId)?.managerId === viewer.id;
    if (r.status === 'PendingOwner') return isOwner && application(r.applicationId)?.ownerId === viewer.id;
    if (r.status === 'FlaggedForReview') return viewer.roles.includes('SecurityAdmin');
    return false;
  });
}

const page = (items, p, size) => ({ items, totalCount: items.length, page: p, pageSize: size });

function send(res, status, body) {
  const payload = body === undefined ? '' : JSON.stringify(body);
  res.writeHead(status, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' });
  res.end(payload);
}

async function body(req) {
  const chunks = [];
  for await (const chunk of req) chunks.push(chunk);
  if (chunks.length === 0) return {};
  try {
    return JSON.parse(Buffer.concat(chunks).toString('utf8'));
  } catch {
    return {};
  }
}

const tokens = new Map();
function issue(user) {
  const accessToken = `mock.${Buffer.from(`${user.id}:${randomUUID()}`).toString('base64url')}`;
  tokens.set(accessToken, user.id);
  return { accessToken, refreshToken: `refresh.${accessToken}`, user: { id: user.id, fullName: user.fullName, email: user.email, roles: user.roles } };
}

function viewerFor(req) {
  const header = req.headers.authorization ?? '';
  const token = header.startsWith('Bearer ') ? header.slice(7) : null;
  const id = token ? tokens.get(token) : null;
  return people.find((p) => p.id === id) ?? null;
}

/* -------------------------------------------------------------------------- routes */

/* --------------------------------------------------------- risk scoring */

// Mirrors src/AccessDesk.Domain/Risk/RiskScorer.cs: five whole-point weights that sum to 100,
// each factor rounded away from zero before the total, so the score the screen shows is the sum
// of the points it lists. Kept here so the queue's arithmetic is the product's arithmetic.
const RISK = { privilege: 30, sod: 25, expiry: 15, dormancy: 20, boundary: 10 };
const RISK_TOTAL = 100;
const EXPIRY_HORIZON = 365;
const DORMANCY_HORIZON = 90;
const BOUNDARY_RANK = { Internal: 0, Partner: 1, Public: 2 };

function riskFactor(key, label, weight, input, normalized, explanation) {
  const clamped = Math.min(1, Math.max(0, normalized));
  return { key, label, weight, input, normalized: clamped, points: Math.round(clamped * weight), explanation };
}

function scoreRisk({ level, sodSeverity, daysToExpiry, daysSinceActivity, userBoundary, applicationBoundary }) {
  const factors = [];

  const privilegeNorm = level === 'Admin' ? 1 : level === 'Write' ? 0.6 : 0;
  factors.push(
    riskFactor(
      'privilege',
      'Privilege level',
      RISK.privilege,
      level,
      privilegeNorm,
      level === 'Admin'
        ? "Administrative access can change the application's configuration and data."
        : level === 'Write'
          ? 'Write access can change data the application holds.'
          : 'Read access observes data without changing it.',
    ),
  );

  const sodNorm = sodSeverity === 'Blocking' ? 1 : sodSeverity === 'Advisory' ? 0.5 : 0;
  factors.push(
    riskFactor(
      'sod',
      'Separation of duties',
      RISK.sod,
      sodSeverity,
      sodNorm,
      sodSeverity === 'Blocking'
        ? 'A blocking rule matches: this grant combines with another the person holds and the pair must not meet in one person.'
        : sodSeverity === 'Advisory'
          ? 'An advisory rule matches: this grant combines with another the person holds, and the combination needs a decision.'
          : 'No active separation-of-duties rule matches this grant.',
    ),
  );

  if (daysToExpiry === null) {
    factors.push(
      riskFactor('expiry', 'Time to expiry', RISK.expiry, 'no expiry', 1, 'The grant has no expiry date, so nothing ends it without a decision.'),
    );
  } else {
    const days = Math.min(EXPIRY_HORIZON, Math.max(0, daysToExpiry));
    factors.push(
      riskFactor(
        'expiry',
        'Time to expiry',
        RISK.expiry,
        `${daysToExpiry} day(s)`,
        Math.round((1 - days / EXPIRY_HORIZON) * 10000) / 10000,
        daysToExpiry <= 0
          ? 'The grant is past its expiry and should already have lapsed.'
          : `The grant lapses in ${daysToExpiry} day(s), so its standing exposure is bounded.`,
      ),
    );
  }

  const idle = Math.min(DORMANCY_HORIZON, Math.max(0, daysSinceActivity));
  factors.push(
    riskFactor(
      'dormancy',
      'Dormancy',
      RISK.dormancy,
      `${daysSinceActivity} day(s) idle`,
      Math.round((idle / DORMANCY_HORIZON) * 10000) / 10000,
      daysSinceActivity <= 0
        ? 'The account was used today.'
        : `The account has not been used for ${daysSinceActivity} day(s); ${DORMANCY_HORIZON} days is treated as fully dormant.`,
    ),
  );

  const gap = Math.abs((BOUNDARY_RANK[userBoundary] ?? 0) - (BOUNDARY_RANK[applicationBoundary] ?? 0));
  factors.push(
    riskFactor(
      'boundary',
      'Trust boundary',
      RISK.boundary,
      gap === 0 ? `${userBoundary} to ${applicationBoundary}` : `${userBoundary} to ${applicationBoundary} (${gap} step(s))`,
      Math.round((gap / 2) * 10000) / 10000,
      gap === 0
        ? 'The person and the application sit inside the same trust boundary.'
        : `The grant crosses from ${userBoundary} to ${applicationBoundary}, moving access between trust levels.`,
    ),
  );

  const score = factors.reduce((sum, factor) => sum + factor.points, 0);
  const band = score >= 70 ? 'Critical' : score >= 45 ? 'High' : score >= 25 ? 'Moderate' : 'Low';
  return { score, band, factors };
}

/** The worst exposure this grant carries: does the person also hold the other half of a rule? */
function sodSeverityFor(candidate, heldByUser, rules) {
  let severity = 'None';
  for (const rule of rules) {
    if (!rule.isActive) continue;
    const isFirst = rule.firstApplicationId === candidate.applicationId && rule.firstLevel === candidate.requestedLevel;
    const isSecond = rule.secondApplicationId === candidate.applicationId && rule.secondLevel === candidate.requestedLevel;
    if (!isFirst && !isSecond) continue;
    const otherApp = isFirst ? rule.secondApplicationId : rule.firstApplicationId;
    const otherLevel = isFirst ? rule.secondLevel : rule.firstLevel;
    const holdsOther = heldByUser.some((h) => h.applicationId === otherApp && h.requestedLevel === otherLevel);
    if (!holdsOther) continue;
    const next = rule.isBlocking ? 'Blocking' : 'Advisory';
    if (next === 'Blocking' || severity === 'None') severity = next;
  }
  return severity;
}

const securityQueue = () => {
  const nowMs = now();
  const candidates = requests.filter((r) => r.status === 'Approved' || r.status === 'FlaggedForReview');
  const approved = requests.filter((r) => r.status === 'Approved');

  const items = candidates.map((request) => {
    const holder = person(request.requesterId);
    const applicationRow = application(request.applicationId);
    const heldByUser = approved.filter((r) => r.requesterId === request.requesterId);
    const severity = sodSeverityFor(request, heldByUser, sodRules);
    const daysToExpiry = request.expiresAt === null ? null : Math.floor((new Date(request.expiresAt).getTime() - nowMs) / DAY);
    const daysSinceLastActivity = holder?.lastActivityDaysAgo ?? 0;
    const assessment = scoreRisk({
      level: request.requestedLevel,
      sodSeverity: severity,
      daysToExpiry,
      daysSinceActivity: daysSinceLastActivity,
      userBoundary: holder?.trustBoundary ?? 'Internal',
      applicationBoundary: applicationRow?.trustBoundary ?? 'Internal',
    });

    return {
      kind: request.status === 'FlaggedForReview' ? 'SodFlag' : 'StandingGrant',
      requestId: request.id,
      userId: request.requesterId,
      employeeName: holder?.fullName ?? '—',
      applicationId: request.applicationId,
      applicationName: applicationRow?.name ?? '—',
      level: request.requestedLevel,
      status: request.status,
      expiresAt: request.expiresAt,
      daysToExpiry,
      daysSinceLastActivity,
      sodSeverity: severity,
      score: assessment.score,
      band: assessment.band,
      factors: assessment.factors,
    };
  });

  return items.sort(
    (a, b) =>
      b.score - a.score ||
      (a.expiresAt === null ? Number.MAX_SAFE_INTEGER : new Date(a.expiresAt).getTime()) -
        (b.expiresAt === null ? Number.MAX_SAFE_INTEGER : new Date(b.expiresAt).getTime()) ||
      a.requestId - b.requestId,
  );
};

/* ------------------------------------------------------------ provisioning */

const provisioningTargets = [
  {
    id: 1,
    name: 'GitHub Enterprise SCIM',
    applicationId: 1,
    baseUrl: 'https://api.github.com/scim/v2/organizations/accessdesk',
    credentialReference: 'scim-github',
    groupDisplayName: 'accessdesk-engineers',
    isEnabled: true,
    lastReconciledAt: ago(2),
    lastDriftCount: 1,
  },
  {
    id: 2,
    name: 'Salesforce CRM SCIM',
    applicationId: 5,
    baseUrl: 'https://accessdesk.my.salesforce.com/services/scim/v2',
    credentialReference: 'scim-salesforce',
    groupDisplayName: 'crm-support',
    isEnabled: true,
    lastReconciledAt: ago(26),
    lastDriftCount: 0,
  },
  {
    id: 3,
    name: 'Confluence SCIM',
    applicationId: 2,
    baseUrl: 'https://accessdesk.atlassian.com/scim/v2',
    credentialReference: null,
    groupDisplayName: 'documentation',
    isEnabled: false,
    lastReconciledAt: null,
    lastDriftCount: null,
  },
];

const provisionedIdentities = {
  1: [
    { id: 1, userId: 1, externalId: 'gh-1042', observedActive: true, observedGroups: ['accessdesk-engineers'], observedAt: ago(2), lastOperation: 'ProvisionUser', lastAppliedAt: ago(50), lastOperationKey: 'provision:1:1:write', lastError: null },
    { id: 2, userId: 5, externalId: 'gh-1051', observedActive: true, observedGroups: ['accessdesk-engineers'], observedAt: ago(2), lastOperation: 'ProvisionUser', lastAppliedAt: ago(160), lastOperationKey: 'provision:5:1:read', lastError: null },
    { id: 3, userId: 7, externalId: null, observedActive: false, observedGroups: [], observedAt: null, lastOperation: 'ProvisionUser', lastAppliedAt: ago(2), lastOperationKey: 'provision:7:1:write', lastError: 'The target answered 503; the message is scheduled for retry.' },
    { id: 4, userId: 8, externalId: 'gh-1063', observedActive: false, observedGroups: [], observedAt: ago(7), lastOperation: 'DeactivateUser', lastAppliedAt: ago(7), lastOperationKey: 'deactivate:8:1', lastError: null },
  ],
  2: [
    { id: 5, userId: 7, externalId: '0055g00000AbCdE', observedActive: true, observedGroups: ['crm-support'], observedAt: ago(26), lastOperation: 'ProvisionUser', lastAppliedAt: ago(490), lastOperationKey: 'provision:7:5:read', lastError: null },
    { id: 6, userId: 5, externalId: '0055g00000AbCdF', observedActive: true, observedGroups: ['crm-support'], observedAt: ago(26), lastOperation: 'ProvisionUser', lastAppliedAt: ago(390), lastOperationKey: 'provision:5:5:read', lastError: null },
  ],
  3: [],
};

const provisioningTargetDto = (target) => ({
  ...target,
  applicationName: application(target.applicationId)?.name ?? '—',
  linkedIdentities: (provisionedIdentities[target.id] ?? []).length,
});

const provisionedIdentityDto = (row) => ({
  ...row,
  userName: (person(row.userId)?.email ?? '').split('@')[0],
  fullName: person(row.userId)?.fullName ?? '—',
});

const server = createServer(async (req, res) => {
  const url = new URL(req.url ?? '/', 'http://localhost');
  const path = url.pathname;
  const method = req.method ?? 'GET';
  const query = url.searchParams;

  if (path === '/health') return send(res, 200, { status: 'ok' });

  if (path === '/api/auth/login' && method === 'POST') {
    const { email, password } = await body(req);
    const user = people.find((p) => p.email === String(email ?? '').toLowerCase() && p.password === password);
    if (!user) return send(res, 401, { message: 'Those credentials were not accepted. Check the email and password.' });
    return send(res, 200, issue(user));
  }

  if (path === '/api/auth/refresh' && method === 'POST') {
    const { refreshToken } = await body(req);
    const id = tokens.get(String(refreshToken ?? '').replace(/^refresh\./, ''));
    const user = people.find((p) => p.id === id);
    if (!user) return send(res, 401, { message: 'Session expired.' });
    return send(res, 200, issue(user));
  }

  if (path === '/api/auth/logout' && method === 'POST') {
    const { refreshToken } = await body(req);
    tokens.delete(String(refreshToken ?? '').replace(/^refresh\./, ''));
    return send(res, 204);
  }

  const viewer = viewerFor(req);
  if (!viewer) return send(res, 401, { message: 'Not signed in.' });

  /* --------------------------------------------------------------- dashboard */
  if (path === '/api/dashboard' && method === 'GET') return send(res, 200, dashboardSummary(viewer));

  /* ---------------------------------------------------------------- requests */
  if (path === '/api/requests' && method === 'POST') {
    const input = await body(req);
    const applicationId = Number(input.applicationId);
    const target = application(applicationId);
    if (!target) return send(res, 400, { message: 'Choose an application.' });
    if (!input.justification || String(input.justification).trim().length < 10) {
      return send(res, 400, { message: 'Give a justification of at least 10 characters.' });
    }
    const conflicting = sodRules.some(
      (rule) =>
        rule.isActive &&
        rule.isBlocking &&
        ((rule.firstApplicationId === applicationId && rule.firstLevel === input.requestedLevel) ||
          (rule.secondApplicationId === applicationId && rule.secondLevel === input.requestedLevel)) &&
        requests.some(
          (r) =>
            r.requesterId === viewer.id &&
            r.status === 'Approved' &&
            ((r.applicationId === rule.firstApplicationId && r.requestedLevel === rule.firstLevel) ||
              (r.applicationId === rule.secondApplicationId && r.requestedLevel === rule.secondLevel)),
        ),
    );
    const created = addRequest({
      requesterId: viewer.id,
      applicationId,
      requestedLevel: input.requestedLevel ?? 'Read',
      justification: String(input.justification).trim(),
      durationDays: Number(input.durationDays ?? 30),
      status: conflicting ? 'FlaggedForReview' : 'PendingManager',
      hasSodConflict: conflicting,
      createdAt: iso(now()),
    });
    appendAudit({ actorName: viewer.fullName, action: 'Access Request · Submitted', entityType: 'AccessRequest', entityId: created.id });
    return send(res, 201, { requestId: created.id, hasSodConflict: conflicting });
  }

  if (path === '/api/requests/my' && method === 'GET') {
    const p = Number(query.get('page') ?? 1);
    const size = Number(query.get('pageSize') ?? 20);
    const status = query.get('status');
    const search = (query.get('search') ?? '').toLowerCase();
    let rows = requests.filter((r) => r.requesterId === viewer.id);
    if (status) rows = rows.filter((r) => r.status === status);
    if (search) rows = rows.filter((r) => `${r.justification} ${application(r.applicationId)?.name}`.toLowerCase().includes(search));
    rows = [...rows].sort((a, b) => new Date(b.createdAt) - new Date(a.createdAt));
    return send(res, 200, page(rows.slice((p - 1) * size, p * size).map(requestDto), p, size));
  }

  if (path === '/api/requests/my-access' && method === 'GET') {
    const rows = activeGrants().filter((r) => r.requesterId === viewer.id).map(requestDto);
    return send(res, 200, page(rows, 1, 50));
  }

  if (path === '/api/requests/pending' && method === 'GET') {
    const rows = pendingFor(viewer).sort((a, b) => new Date(a.createdAt) - new Date(b.createdAt)).map(requestDto);
    return send(res, 200, page(rows, 1, Number(query.get('pageSize') ?? 50)));
  }

  if (path === '/api/requests/flagged' && method === 'GET') {
    const rows = requests
      .filter((r) => r.status === 'FlaggedForReview')
      .sort((a, b) => new Date(a.createdAt) - new Date(b.createdAt))
      .map((r) => ({ ...requestDto(r), status: r.status }));
    return send(res, 200, rows);
  }

  const requestMatch = path.match(/^\/api\/requests\/(\d+)$/);
  if (requestMatch && method === 'GET') {
    const row = requests.find((r) => r.id === Number(requestMatch[1]));
    return row ? send(res, 200, requestDto(row)) : send(res, 404, { message: 'Request not found.' });
  }

  const decisionMatch = path.match(/^\/api\/requests\/(\d+)\/(approve|reject|cancel|sod-resolve)$/);
  if (decisionMatch && method === 'POST') {
    const row = requests.find((r) => r.id === Number(decisionMatch[1]));
    if (!row) return send(res, 404, { message: 'Request not found.' });
    const input = await body(req);
    const kind = decisionMatch[2];
    if (kind === 'approve') {
      if (row.status === 'PendingManager') {
        row.status = row.hasSodConflict ? 'FlaggedForReview' : 'PendingOwner';
        row.managerApproverName = viewer.fullName;
        row.managerDecisionAt = iso(now());
        appendAudit({ actorName: viewer.fullName, action: 'Access Request · Approved By Manager', entityType: 'AccessRequest', entityId: row.id });
      } else if (row.status === 'PendingOwner') {
        row.status = 'Approved';
        row.ownerApproverName = viewer.fullName;
        row.ownerDecisionAt = iso(now());
        row.accessGrantedAt = iso(now());
        row.expiresAt = iso(now() + row.durationDays * DAY);
        appendAudit({ actorName: viewer.fullName, action: 'Access Request · Approved By Owner', entityType: 'AccessRequest', entityId: row.id });
      } else {
        return send(res, 409, { message: 'This request is not waiting on an approval.' });
      }
      return send(res, 200, requestDto(row));
    }
    if (kind === 'reject') {
      row.status = 'Rejected';
      row.rejectionReason = input.reason ?? null;
      appendAudit({ actorName: viewer.fullName, action: 'Access Request · Rejected', entityType: 'AccessRequest', entityId: row.id, details: input.reason ?? null });
      return send(res, 200, requestDto(row));
    }
    if (kind === 'cancel') {
      row.status = 'Cancelled';
      appendAudit({ actorName: viewer.fullName, action: 'Access Request · Cancelled', entityType: 'AccessRequest', entityId: row.id });
      return send(res, 200, requestDto(row));
    }
    // sod-resolve
    row.hasSodConflict = false;
    row.status = input.allow ? 'PendingOwner' : 'Rejected';
    if (!input.allow) row.rejectionReason = input.note ?? 'Rejected on separation-of-duties review.';
    appendAudit({
      actorName: viewer.fullName,
      action: input.allow ? 'Sod Conflict · Exception Granted' : 'Sod Conflict · Request Rejected',
      entityType: 'AccessRequest',
      entityId: row.id,
      details: input.note ?? null,
    });
    return send(res, 200, requestDto(row));
  }

  /* ------------------------------------------------------------ applications */
  if (path === '/api/applications' && method === 'GET') return send(res, 200, applications.map(applicationDto));
  if (path === '/api/applications' && method === 'POST') {
    const input = await body(req);
    if (!input.name) return send(res, 400, { message: 'Give the application a name.' });
    const created = { id: Math.max(...applications.map((a) => a.id)) + 1, name: input.name, description: input.description ?? '', ownerId: Number(input.ownerId ?? 3), createdAt: iso(now()) };
    applications.push(created);
    appendAudit({ actorName: viewer.fullName, action: 'Application · Created', entityType: 'Application', entityId: created.id });
    return send(res, 201, applicationDto(created));
  }
  const applicationMatch = path.match(/^\/api\/applications\/(\d+)$/);
  if (applicationMatch && method === 'DELETE') {
    const index = applications.findIndex((a) => a.id === Number(applicationMatch[1]));
    if (index < 0) return send(res, 404, { message: 'Application not found.' });
    const [removed] = applications.splice(index, 1);
    appendAudit({ actorName: viewer.fullName, action: 'Application · Deleted', entityType: 'Application', entityId: removed.id });
    return send(res, 204);
  }

  /* ------------------------------------------------------------------- sod */
  if (path === '/api/sod-conflicts' && method === 'GET') return send(res, 200, sodRules.map(sodDto));
  if (path === '/api/sod-conflicts' && method === 'POST') {
    const input = await body(req);
    const created = {
      id: Math.max(...sodRules.map((r) => r.id)) + 1,
      firstApplicationId: Number(input.firstApplicationId),
      firstLevel: input.firstLevel,
      secondApplicationId: Number(input.secondApplicationId),
      secondLevel: input.secondLevel,
      description: input.description ?? '',
      isBlocking: !!input.isBlocking,
      isActive: true,
    };
    sodRules.push(created);
    appendAudit({ actorName: viewer.fullName, action: 'Sod Rule · Created', entityType: 'SodRule', entityId: created.id });
    return send(res, 201, sodDto(created));
  }
  const sodMatch = path.match(/^\/api\/sod-conflicts\/(\d+)$/);
  if (sodMatch && method === 'DELETE') {
    const index = sodRules.findIndex((r) => r.id === Number(sodMatch[1]));
    if (index < 0) return send(res, 404, { message: 'Rule not found.' });
    const [removed] = sodRules.splice(index, 1);
    appendAudit({ actorName: viewer.fullName, action: 'Sod Rule · Deleted', entityType: 'SodRule', entityId: removed.id });
    return send(res, 204);
  }

  /* ----------------------------------------------------------------- reviews */
  if (path === '/api/reviews' && method === 'GET') return send(res, 200, campaigns);
  if (path === '/api/reviews' && method === 'POST') {
    const input = await body(req);
    const created = {
      id: Math.max(...campaigns.map((c) => c.id)) + 1,
      name: input.name ?? 'Access certification',
      initiatedByName: viewer.fullName,
      startDate: iso(now()),
      dueDate: iso(now() + Number(input.dueInDays ?? 14) * DAY),
      completedAt: null,
      isCompleted: false,
      isOverdue: false,
      totalItems: activeGrants().length,
      pendingItems: activeGrants().length,
      confirmedItems: 0,
      revokedItems: 0,
    };
    campaigns.push(created);
    appendAudit({ actorName: viewer.fullName, action: 'Access Review · Campaign Started', entityType: 'AccessReview', entityId: created.id });
    return send(res, 201, created);
  }
  if (path === '/api/reviews/my-pending' && method === 'GET') {
    return send(res, 200, reviewItems.filter((i) => !i.decided).map(reviewItemDto));
  }
  const reviewDecide = path.match(/^\/api\/reviews\/items\/(\d+)\/decide$/);
  if (reviewDecide && method === 'POST') {
    const item = reviewItems.find((i) => i.id === Number(reviewDecide[1]));
    if (!item) return send(res, 404, { message: 'Review item not found.' });
    const input = await body(req);
    item.decided = true;
    item.confirmed = !!input.confirm;
    const campaign = campaigns.find((c) => c.id === item.accessReviewId);
    if (campaign) {
      campaign.pendingItems = Math.max(0, campaign.pendingItems - 1);
      if (input.confirm) campaign.confirmedItems += 1;
      else {
        campaign.revokedItems += 1;
        const grant = requests.find((r) => r.id === item.accessRequestId);
        if (grant) {
          grant.status = 'Expired';
          grant.expiresAt = iso(now());
        }
      }
    }
    appendAudit({
      actorName: viewer.fullName,
      action: input.confirm ? 'Access Review · Item Confirmed' : 'Access Review · Item Revoked',
      entityType: 'AccessReview',
      entityId: item.accessReviewId,
      details: item.employeeName,
    });
    return send(res, 200, reviewItemDto(item));
  }

  /* ------------------------------------------------------- security queue */
  if (path === '/api/security/queue' && method === 'GET') {
    const limit = Math.max(1, Math.min(500, Number(query.get('limit') ?? 50)));
    const band = query.get('band');
    const kind = query.get('kind');
    const all = securityQueue();
    let matched = all;
    if (band) {
      const wanted = band.split(',').map((v) => v.trim().toLowerCase()).filter(Boolean);
      matched = matched.filter((i) => wanted.includes(i.band.toLowerCase()));
    }
    if (kind) {
      const wanted = kind.split(',').map((v) => v.trim().toLowerCase()).filter(Boolean);
      matched = matched.filter((i) => wanted.includes(i.kind.toLowerCase()));
    }
    return send(res, 200, {
      generatedAt: iso(now()),
      considered: all.length,
      matched: matched.length,
      returned: Math.min(matched.length, limit),
      thresholds: { critical: 70, high: 45, moderate: 25, totalWeight: RISK_TOTAL },
      items: matched.slice(0, limit),
    });
  }

  /* --------------------------------------------------------- provisioning */
  if (path === '/api/provisioning/targets' && method === 'GET') {
    return send(res, 200, provisioningTargets.map(provisioningTargetDto));
  }

  const identityMatch = path.match(/^\/api\/provisioning\/targets\/(\d+)\/identities$/);
  if (identityMatch && method === 'GET') {
    const targetId = Number(identityMatch[1]);
    const target = provisioningTargets.find((t) => t.id === targetId);
    if (!target) return send(res, 404, { message: 'No such target.' });
    const driftOnly = query.get('driftOnly') === 'true';
    const rows = (provisionedIdentities[targetId] ?? [])
      .filter((row) => !driftOnly || row.lastError !== null || row.externalId === null)
      .map(provisionedIdentityDto);
    return send(res, 200, {
      id: target.id,
      name: target.name,
      groupDisplayName: target.groupDisplayName,
      lastReconciledAt: target.lastReconciledAt,
      lastDriftCount: target.lastDriftCount,
      page: 1,
      pageSize: rows.length,
      totalCount: rows.length,
      items: rows,
    });
  }

  /* ------------------------------------------------------------------- audit */
  if (path === '/api/audit-logs/verify' && method === 'GET') {
    let valid = true;
    let previous = '0000000000000000000000000000000000000000000000000000000000000000';
    for (const entry of audit) {
      const expected = createHash('sha256')
        .update(`${entry.sequenceNumber}|${entry.timestamp}|${entry.action}|${entry.entityType}|${entry.entityId}|${previous}`)
        .digest('hex');
      if (expected !== entry.recordHash || entry.previousHash !== previous) {
        valid = false;
        return send(res, 200, { isValid: false, totalRecords: audit.length, brokenAtSequenceNumber: entry.sequenceNumber, reason: 'The stored hash does not match the record.' });
      }
      previous = entry.recordHash;
    }
    return send(res, 200, { isValid: valid, totalRecords: audit.length, brokenAtSequenceNumber: null, reason: null });
  }

  if (path === '/api/audit-logs' && method === 'GET') {
    const p = Number(query.get('page') ?? 1);
    const size = Number(query.get('pageSize') ?? 25);
    const action = query.get('action');
    const entityType = query.get('entityType');
    let rows = [...audit].sort((a, b) => b.sequenceNumber - a.sequenceNumber);
    if (action) rows = rows.filter((r) => r.action.toLowerCase().includes(action.toLowerCase()));
    if (entityType) rows = rows.filter((r) => r.entityType === entityType);
    return send(res, 200, page(rows.slice((p - 1) * size, p * size), p, size));
  }

  /* ----------------------------------------------------------- notifications */
  if (path === '/api/notifications' && method === 'GET') {
    const rows = [...notifications].sort((a, b) => new Date(b.createdAt) - new Date(a.createdAt));
    return send(res, 200, { unreadCount: rows.filter((n) => !n.isRead).length, totalCount: rows.length, page: 1, pageSize: 50, items: rows });
  }
  if (path === '/api/notifications/unread-count' && method === 'GET') {
    return send(res, 200, { unreadCount: notifications.filter((n) => !n.isRead).length });
  }
  if (path === '/api/notifications/read-all' && method === 'POST') {
    for (const n of notifications) {
      n.isRead = true;
      n.readAt = iso(now());
    }
    return send(res, 204);
  }
  const readMatch = path.match(/^\/api\/notifications\/(\d+)\/read$/);
  if (readMatch && method === 'POST') {
    const row = notifications.find((n) => n.id === Number(readMatch[1]));
    if (row) {
      row.isRead = true;
      row.readAt = iso(now());
    }
    return send(res, 204);
  }

  /* --------------------------------------------------------------------- jml */
  if (path === '/api/jml/users' && method === 'GET') {
    return send(
      res,
      200,
      people.map((p) => ({
        id: p.id,
        fullName: p.fullName,
        email: p.email,
        managerId: p.managerId,
        managerName: p.managerId ? person(p.managerId)?.fullName ?? null : null,
        isActive: p.isActive,
        deactivatedAt: p.isActive ? null : ago(6),
        roles: p.roles,
      })),
    );
  }
  if (path === '/api/jml/joiner' && method === 'POST') {
    const input = await body(req);
    const created = {
      id: Math.max(...people.map((p) => p.id)) + 1,
      fullName: `${input.firstName ?? 'New'} ${input.lastName ?? 'Starter'}`.trim(),
      email: input.email ?? 'new.starter@accessdesk.dev',
      password: input.initialPassword ?? 'Employee@123!',
      roles: [input.role ?? 'Employee'],
      managerId: input.managerId ? Number(input.managerId) : null,
      isActive: true,
    };
    people.push(created);
    appendAudit({ actorName: viewer.fullName, action: 'JML · Joiner Processed', entityType: 'User', entityId: created.id });
    return send(res, 201, { userId: created.id });
  }
  if (path === '/api/jml/mover' && method === 'POST') {
    const input = await body(req);
    const target = person(Number(input.userId));
    if (!target) return send(res, 404, { message: 'User not found.' });
    target.managerId = Number(input.newManagerId);
    appendAudit({ actorName: viewer.fullName, action: 'JML · Mover Processed', entityType: 'User', entityId: target.id });
    return send(res, 204);
  }
  if (path === '/api/jml/leaver' && method === 'POST') {
    const input = await body(req);
    const target = person(Number(input.userId));
    if (!target) return send(res, 404, { message: 'User not found.' });
    target.isActive = false;
    for (const r of requests) {
      if (r.requesterId === target.id && r.status === 'Approved') {
        r.status = 'Expired';
        r.expiresAt = iso(now());
      }
    }
    appendAudit({ actorName: viewer.fullName, action: 'JML · Leaver Processed', entityType: 'User', entityId: target.id });
    return send(res, 204);
  }

  return send(res, 404, { message: `No route for ${method} ${path}` });
});

server.listen(PORT, '127.0.0.1', () => {
  console.log(`mock api on http://127.0.0.1:${PORT} · ${requests.length} requests · ${audit.length} audit records`);
});
