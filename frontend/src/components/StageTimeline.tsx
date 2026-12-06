import React from 'react';
import { Check, CircleDot, X } from 'lucide-react';
import type { AccessRequest } from '../api/types';
import { formatDate, formatDateTime } from '../lib/format';

type StageState = 'done' | 'current' | 'pending' | 'failed' | 'skipped';

interface Stage {
  key: string;
  label: string;
  state: StageState;
  detail?: string;
  timestamp?: string | null;
}

/**
 * Where the request actually is. Built from the record itself (status, approver
 * names, decision timestamps) rather than from the viewer's roles, so a manager
 * and an owner read the same story.
 */
export function buildStages(request: AccessRequest): Stage[] {
  const managerDecided = Boolean(request.managerDecisionAt);
  const ownerDecided = Boolean(request.ownerDecisionAt);
  const flagged = request.status === 'FlaggedForReview';
  const rejected = request.status === 'Rejected';
  const cancelled = request.status === 'Cancelled';
  const expired = request.status === 'Expired';
  const granted = request.status === 'Approved';

  const stages: Stage[] = [
    {
      key: 'submitted',
      label: 'Submitted',
      state: 'done',
      detail: request.requesterName,
      timestamp: request.createdAt,
    },
    {
      key: 'manager',
      label: 'Manager review',
      state: managerDecided ? 'done' : cancelled ? 'skipped' : rejected ? 'failed' : 'current',
      detail: managerDecided
        ? `${request.managerApproverName ?? 'Manager'} approved`
        : cancelled
          ? 'Withdrawn before review'
          : 'Waiting for the requester’s manager',
      timestamp: request.managerDecisionAt,
    },
  ];

  if (flagged) {
    stages.push({
      key: 'sod',
      label: 'SoD review',
      state: 'current',
      detail: 'Separation-of-duties rule matched; a security admin must resolve it',
      timestamp: null,
    });
  } else if (rejected && !ownerDecided) {
    stages.push({
      key: 'owner',
      label: 'Owner review',
      state: 'skipped',
      detail: 'Not reached',
      timestamp: null,
    });
  } else {
    stages.push({
      key: 'owner',
      label: 'Owner review',
      state: ownerDecided ? 'done' : rejected ? 'failed' : 'current',
      detail: ownerDecided
        ? `${request.ownerApproverName ?? 'Owner'} approved`
        : rejected
          ? 'Declined by the application owner'
          : 'Waiting for the application owner',
      timestamp: request.ownerDecisionAt,
    });
  }

  stages.push({
    key: 'grant',
    label: expired ? 'Expired' : granted ? 'Granted' : 'Grant',
    state: granted ? 'done' : expired ? 'failed' : rejected || cancelled ? 'skipped' : 'pending',
    detail: granted
      ? `Valid until ${formatDate(request.expiresAt)}`
      : expired
        ? `Expired ${formatDate(request.expiresAt)}`
        : rejected
          ? 'No access was granted'
          : cancelled
            ? 'No access was granted'
            : `Grants ${request.durationDays} days of ${request.requestedLevel.toLowerCase()} access`,
    timestamp: request.accessGrantedAt,
  });

  return stages;
}

const marker: Record<StageState, string> = {
  done: 'border-ok bg-ok text-white',
  current: 'border-accent bg-accent-soft text-accent',
  pending: 'border-line bg-surface text-faint',
  failed: 'border-danger bg-danger-soft text-danger',
  skipped: 'border-line bg-sunken text-faint',
};

const connector: Record<StageState, string> = {
  done: 'bg-ok/40',
  current: 'bg-accent/30',
  pending: 'bg-line',
  failed: 'bg-danger/30',
  skipped: 'bg-line',
};

export const StageTimeline: React.FC<{
  request: AccessRequest;
  className?: string;
  layout?: 'horizontal' | 'vertical';
}> = ({ request, className = '', layout = 'horizontal' }) => {
  const stages = buildStages(request);
  const horizontal = layout === 'horizontal';

  return (
    <ol className={`flex flex-col gap-0 ${horizontal ? 'sm:flex-row sm:items-start' : ''} ${className}`}>
      {stages.map((stage, index) => (
        <li key={stage.key} className={`flex flex-1 gap-3 ${horizontal ? 'sm:flex-col sm:gap-0' : ''}`}>
          <div className={`flex flex-col items-center ${horizontal ? 'sm:w-full sm:flex-row' : ''}`}>
            <span
              className={`flex h-6 w-6 shrink-0 items-center justify-center rounded-full border text-[11px] ${marker[stage.state]}`}
              aria-hidden="true"
            >
              {stage.state === 'done' ? (
                <Check className="h-3.5 w-3.5" />
              ) : stage.state === 'failed' ? (
                <X className="h-3.5 w-3.5" />
              ) : stage.state === 'current' ? (
                <CircleDot className="h-3.5 w-3.5" />
              ) : (
                <span className="h-1.5 w-1.5 rounded-full bg-current opacity-40" />
              )}
            </span>
            {index < stages.length - 1 && horizontal && (
              <span className={`ml-0.5 hidden h-px flex-1 sm:block ${connector[stage.state]}`} aria-hidden="true" />
            )}
            {index < stages.length - 1 && (
              <span className={`my-1 h-4 w-px ${horizontal ? 'sm:hidden' : ''} ${connector[stage.state]}`} aria-hidden="true" />
            )}
          </div>
          <div className={`min-w-0 pb-4 ${horizontal ? 'sm:pb-0 sm:pr-4 sm:pt-2' : ''}`}>
            <p
              className={`text-[12.5px] font-medium ${
                stage.state === 'pending' || stage.state === 'skipped' ? 'text-muted' : 'text-ink'
              }`}
            >
              {stage.label}
              <span className="sr-only">
                {stage.state === 'done'
                  ? ' — complete'
                  : stage.state === 'current'
                    ? ' — in progress'
                    : stage.state === 'failed'
                      ? ' — stopped here'
                      : ' — not reached'}
              </span>
            </p>
            {stage.detail && <p className="mt-0.5 text-[11.5px] leading-snug text-muted">{stage.detail}</p>}
            {stage.timestamp && <p className="mt-1 text-[11px] text-faint">{formatDateTime(stage.timestamp)}</p>}
          </div>
        </li>
      ))}
    </ol>
  );
};
