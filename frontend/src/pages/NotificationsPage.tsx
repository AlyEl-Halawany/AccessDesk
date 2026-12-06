import React, { useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import { Bell, BellRing, CheckCheck } from 'lucide-react';
import { useMarkAllNotificationsRead, useMarkNotificationRead, useNotifications } from '../api/hooks';
import type { Notification } from '../api/types';
import { PageHeader } from '../components/PageHeader';
import { Panel } from '../components/Panel';
import { Notice } from '../components/StatusBadge';
import { EmptyState, ErrorState } from '../components/EmptyState';
import { ListSkeleton } from '../components/Skeleton';
import { btnSecondary } from '../components/ui';
import { formatDateTime, formatTime, humanize, plural } from '../lib/format';

function dayKey(iso: string): string {
  const date = new Date(iso);
  const today = new Date();
  const yesterday = new Date(Date.now() - 86_400_000);
  if (date.toDateString() === today.toDateString()) return 'Today';
  if (date.toDateString() === yesterday.toDateString()) return 'Yesterday';
  return new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'long', year: 'numeric' }).format(date);
}

/** Where a notification points, when it points anywhere we can route to. */
function notificationLink(notification: Notification): string | null {
  if (!notification.link) return null;
  return notification.link.startsWith('/') ? notification.link : null;
}

export const NotificationsPage: React.FC = () => {
  const { data, isLoading, isError, refetch, isFetching } = useNotifications();
  const markRead = useMarkNotificationRead();
  const markAll = useMarkAllNotificationsRead();
  const [result, setResult] = useState('');

  const grouped = useMemo(() => {
    const groups = new Map<string, Notification[]>();
    for (const notification of data?.items ?? []) {
      const key = dayKey(notification.createdAt);
      const bucket = groups.get(key) ?? [];
      bucket.push(notification);
      groups.set(key, bucket);
    }
    return Array.from(groups.entries());
  }, [data]);

  const unread = data?.unreadCount ?? 0;

  return (
    <div className="space-y-5">
      <PageHeader
        eyebrow="My work"
        title="Notifications"
        description="Decisions, expiries and review requests addressed to you. Notifications are informational; nothing here needs a reply."
        actions={
          unread > 0 ? (
            <button
              type="button"
              className={btnSecondary}
              onClick={async () => {
                await markAll.mutateAsync();
                setResult('Marked every notification as read.');
              }}
              disabled={markAll.isPending}
            >
              <CheckCheck className="h-3.5 w-3.5" aria-hidden="true" />
              Mark all read
            </button>
          ) : undefined
        }
        meta={
          data ? (
            <>
              <span className={unread > 0 ? 'font-medium text-ink' : undefined}>
                {unread > 0 ? `${unread} unread` : 'All read'}
              </span>
              <span aria-hidden="true" className="text-line-strong">·</span>
              <span>
                {data.totalCount} {plural(data.totalCount, 'notification')}
              </span>
            </>
          ) : undefined
        }
      />

      <div role="status" aria-live="polite" className="empty:hidden">
        {result && <Notice tone="ok" live>{result}</Notice>}
      </div>

      {isLoading ? (
        <Panel>
          <ListSkeleton rows={4} label="Loading notifications" />
        </Panel>
      ) : isError ? (
        <Panel>
          <ErrorState
            title="Notifications could not load"
            description="The governance service did not respond. Your notification history is unchanged."
            onRetry={() => void refetch()}
            retrying={isFetching}
          />
        </Panel>
      ) : (data?.items ?? []).length === 0 ? (
        <Panel>
          <EmptyState
            icon={Bell}
            title="Nothing has happened yet"
            description="You get a notification when an approver decides on your request, when access is about to expire, and when a review needs your decision. An empty list means none of those have occurred."
            action={
              <Link to="/requests/new" className={btnSecondary}>
                Request access
              </Link>
            }
          />
        </Panel>
      ) : (
        <div className="space-y-5">
          {grouped.map(([day, items]) => (
            <section key={day} aria-labelledby={`day-${day}`}>
              <h2 id={`day-${day}`} className="eyebrow mb-2">
                {day}
              </h2>
              <Panel flush>
                <ul>
                  {items.map((notification) => {
                    const link = notificationLink(notification);
                    return (
                      <li
                        key={notification.id}
                        className={`flex items-start gap-3 border-b border-line px-4 py-3.5 last:border-0 sm:px-5 ${
                          notification.isRead ? '' : 'bg-accent-soft/40'
                        }`}
                      >
                        <span
                          className={`mt-0.5 flex h-7 w-7 shrink-0 items-center justify-center rounded-full border ${
                            notification.isRead
                              ? 'border-line bg-sunken text-faint'
                              : 'border-accent-line bg-accent-soft text-accent'
                          }`}
                        >
                          {notification.isRead ? (
                            <Bell className="h-3.5 w-3.5" aria-hidden="true" />
                          ) : (
                            <BellRing className="h-3.5 w-3.5" aria-hidden="true" />
                          )}
                        </span>
                        <div className="min-w-0 flex-1">
                          <div className="flex flex-wrap items-baseline gap-x-2">
                            <p className="text-[12.5px] leading-relaxed text-ink">{notification.message}</p>
                            {!notification.isRead && (
                              <span className="text-[10.5px] font-semibold uppercase tracking-[0.08em] text-accent">New</span>
                            )}
                          </div>
                          <p className="mt-1 text-[11px] text-muted">
                            {humanize(notification.type)} · {formatTime(notification.createdAt)}
                            {link && (
                              <>
                                {' · '}
                                <Link to={link} className="font-medium text-accent hover:underline">
                                  Open
                                </Link>
                              </>
                            )}
                          </p>
                        </div>
                        {!notification.isRead && (
                          <button
                            type="button"
                            onClick={() => void markRead.mutateAsync(notification.id)}
                            disabled={markRead.isPending}
                            className="shrink-0 text-[12px] font-medium text-muted hover:text-ink hover:underline"
                          >
                            Mark read
                          </button>
                        )}
                      </li>
                    );
                  })}
                </ul>
              </Panel>
            </section>
          ))}
          <p className="text-[11.5px] text-muted">
            Showing the {data?.items.length} most recent notifications. Older ones stay in the audit log.
          </p>
        </div>
      )}
    </div>
  );
};
