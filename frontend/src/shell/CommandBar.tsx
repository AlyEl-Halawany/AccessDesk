import React, { useEffect, useMemo, useRef, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { useApplications, useFlaggedRequests, usePendingApprovals, useReviewCampaigns } from '../api/hooks';
import { useAuth } from '../auth/AuthContext';
import styles from './shell.module.css';

export interface CommandTarget {
  id: string;
  kind: string;
  label: string;
  meta?: string;
  to: string;
}

interface Props {
  scope: string;
  destinations: { label: string; to: string; group: string }[];
}

/**
 * The command bar is the product's only chrome. It is a real input: typing
 * searches destinations and the records this account can act on, and the
 * keyboard never has to leave it.
 */
export const CommandBar: React.FC<Props> = ({ scope, destinations }) => {
  const navigate = useNavigate();
  const { hasRole } = useAuth();
  const [value, setValue] = useState('');
  const [open, setOpen] = useState(false);
  const [active, setActive] = useState(0);
  const wrapRef = useRef<HTMLDivElement>(null);
  const inputRef = useRef<HTMLInputElement>(null);

  const isApprover = hasRole('Manager', 'AppOwner');
  const isReviewer = hasRole('Manager', 'SecurityAdmin');
  const isAdmin = hasRole('SecurityAdmin');

  const { data: flagged } = useFlaggedRequests(isAdmin);
  const { data: pending } = usePendingApprovals(isApprover);
  const { data: applications } = useApplications();
  const { data: campaigns } = useReviewCampaigns(isReviewer);

  const items = useMemo<CommandTarget[]>(() => {
    const go: CommandTarget[] = destinations.map((d) => ({
      id: `go:${d.to}`,
      kind: 'go',
      label: d.label,
      meta: d.group,
      to: d.to,
    }));

    const records: CommandTarget[] = [];
    for (const request of flagged ?? []) {
      records.push({
        id: `flag:${request.id}`,
        kind: 'request',
        label: `${request.requesterName} · ${request.applicationName} · ${request.requestedLevel}`,
        meta: 'conflict',
        to: '/',
      });
    }
    for (const request of pending?.items ?? []) {
      records.push({
        id: `req:${request.id}`,
        kind: 'request',
        label: `${request.requesterName} · ${request.applicationName} · ${request.requestedLevel}`,
        meta: 'waiting',
        to: '/approvals',
      });
    }
    for (const campaign of campaigns ?? []) {
      records.push({
        id: `camp:${campaign.id}`,
        kind: 'campaign',
        label: campaign.name,
        meta: campaign.isCompleted ? 'complete' : `${campaign.pendingItems} left`,
        to: '/reviews',
      });
    }
    for (const application of applications ?? []) {
      records.push({
        id: `app:${application.id}`,
        kind: 'application',
        label: application.name,
        meta: application.ownerName,
        to: '/applications',
      });
    }
    return [...go, ...records];
  }, [destinations, flagged, pending, campaigns, applications]);

  const query = value.trim().toLowerCase();
  const matches = useMemo(() => {
    if (!query) return items.filter((item) => item.kind === 'go').slice(0, 8);
    return items
      .filter((item) => `${item.label} ${item.meta ?? ''} ${item.kind}`.toLowerCase().includes(query))
      .slice(0, 12);
  }, [items, query]);

  useEffect(() => {
    setActive(0);
  }, [query]);

  // Slash and Cmd/Ctrl-K reach the bar from anywhere on the page.
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      const target = event.target as HTMLElement | null;
      const typing = target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA' || target.isContentEditable);
      if ((event.key === 'k' && (event.metaKey || event.ctrlKey)) || (event.key === '/' && !typing)) {
        event.preventDefault();
        inputRef.current?.focus();
        setOpen(true);
      }
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, []);

  useEffect(() => {
    if (!open) return;
    const onPointerDown = (event: PointerEvent) => {
      if (!wrapRef.current?.contains(event.target as Node)) setOpen(false);
    };
    document.addEventListener('pointerdown', onPointerDown);
    return () => document.removeEventListener('pointerdown', onPointerDown);
  }, [open]);

  const choose = (item: CommandTarget) => {
    setOpen(false);
    setValue('');
    inputRef.current?.blur();
    navigate(item.to);
  };

  const onKeyDown = (event: React.KeyboardEvent<HTMLInputElement>) => {
    if (event.key === 'ArrowDown') {
      event.preventDefault();
      setOpen(true);
      setActive((current) => Math.min(matches.length - 1, current + 1));
    } else if (event.key === 'ArrowUp') {
      event.preventDefault();
      setActive((current) => Math.max(0, current - 1));
    } else if (event.key === 'Enter') {
      if (open && matches[active]) {
        event.preventDefault();
        choose(matches[active]);
      }
    } else if (event.key === 'Escape') {
      event.preventDefault();
      setOpen(false);
      setValue('');
      inputRef.current?.blur();
    }
  };

  const visible = open;

  return (
    <div className={styles.commandWrap} ref={wrapRef}>
      <div className={`${styles.commandField} ${visible ? styles.commandFieldOpen : ''}`}>
        <span className={styles.commandGlyph} aria-hidden="true">
          ⌘K
        </span>
        <input
          ref={inputRef}
          className={styles.commandInput}
          type="text"
          role="combobox"
          aria-expanded={visible}
          aria-controls="command-results"
          aria-autocomplete="list"
          aria-activedescendant={visible && matches[active] ? `command-${matches[active].id}` : undefined}
          aria-label="Search or run a command"
          placeholder="Search people, applications, requests"
          value={value}
          onChange={(event) => {
            setValue(event.target.value);
            setOpen(true);
          }}
          onFocus={() => setOpen(true)}
          onKeyDown={onKeyDown}
          data-testid="command-input"
        />
        <span className={styles.commandScope}>{scope}</span>
      </div>

      {visible && (
        <div className={styles.results} id="command-results" role="listbox" aria-label="Commands and records">
          {matches.length === 0 && <p className={styles.resultsEmpty}>Nothing matches “{value}”.</p>}
          {matches.map((item, index) => (
            <button
              key={item.id}
              id={`command-${item.id}`}
              type="button"
              role="option"
              data-testid={`command-option-${index}`}
              aria-selected={index === active}
              className={`${styles.result} ${index === active ? styles.resultActive : ''}`}
              onPointerEnter={() => setActive(index)}
              onClick={() => choose(item)}
            >
              <span className={styles.resultKind}>{item.kind === 'go' ? '→' : '·'}</span>
              <span className={styles.resultLabel}>{item.label}</span>
              <span className={styles.resultMeta}>{item.meta}</span>
            </button>
          ))}
        </div>
      )}
    </div>
  );
};
