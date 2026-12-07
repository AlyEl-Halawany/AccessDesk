import React, { useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import { useMarkAllNotificationsRead, useMarkNotificationRead, useNotifications } from '../api/hooks';
import type { Notification } from '../api/types';
import { Empty, Notice, PageHead, SectionHead, Skeleton } from '../components/kit';
import { formatRelative, formatTime, humanize } from '../lib/format';
import s from '../styles/ui.module.css';

function dayKey(iso: string): string {
  const date = new Date(iso);
  const today = new Date();
  const yesterday = new Date(Date.now() - 86_400_000);
  if (date.toDateString() === today.toDateString()) return 'Today';
  if (date.toDateString() === yesterday.toDateString()) return 'Yesterday';
  return new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'long', year: 'numeric' }).format(date);
}

const routeFor = (notification: Notification): string | null =>
  notification.link && notification.link.startsWith('/') ? notification.link : null;

/** Informational, not actionable: decisions, expiries and review requests addressed to you. */
export const NotificationsPage: React.FC = () => {
  const { data, isLoading } = useNotifications();
  const markRead = useMarkNotificationRead();
  const markAll = useMarkAllNotificationsRead();
  const [result, setResult] = useState('');

  const groups = useMemo(() => {
    const map = new Map<string, Notification[]>();
    for (const notification of data?.items ?? []) {
      const key = dayKey(notification.createdAt);
      map.set(key, [...(map.get(key) ?? []), notification]);
    }
    return Array.from(map.entries());
  }, [data]);

  const unread = data?.unreadCount ?? 0;

  return (
    <div className={s.page}>
      <PageHead
        docket={['My work', 'Notifications']}
        title="Notifications"
        standfirst="What happened while you were away. Nothing here needs a reply."
        aside={
          <>
            <b>{unread} unread</b>
            <span>{data?.totalCount ?? 0} in total</span>
          </>
        }
      />

      <div className={s.inline} style={{ padding: 'var(--s4) 0' }}>
        <button
          type="button"
          className={`${s.btn} ${s.btnSmall}`}
          onClick={async () => {
            await markAll.mutateAsync();
            setResult('Every notification is marked read.');
          }}
          disabled={unread === 0 || markAll.isPending}
          data-testid="mark-all-read"
        >
          Mark all read
        </button>
        <span className={s.spacer} />
        <span className={s.labelText}>{unread > 0 ? 'Unread first' : 'All read'}</span>
      </div>

      {result && (
        <div style={{ marginBottom: 'var(--s4)' }}>
          <Notice tone="ok" title="Done">
            {result}
          </Notice>
        </div>
      )}

      {isLoading ? (
        <Skeleton lines={5} />
      ) : groups.length === 0 ? (
        <Empty title="Nothing yet.">Decisions on your requests, expiries and review requests arrive here.</Empty>
      ) : (
        groups.map(([day, items]) => (
          <section key={day} className={s.section}>
            <SectionHead title={day} count={items.length} />
            <div className={s.list}>
              {items.map((notification) => {
                const to = routeFor(notification);
                const body = (
                  <>
                    <span className={s.gut}>{notification.isRead ? '' : '●'}</span>
                    <span className={s.rowMain}>
                      <span className={s.rowName}>
                        <b style={{ fontWeight: notification.isRead ? 400 : 500 }}>{humanize(notification.type)}</b>
                      </span>
                      <span className={s.rowSub} style={{ whiteSpace: 'normal' }}>
                        {notification.message}
                      </span>
                    </span>
                    <span className={s.rowMeta}>{formatTime(notification.createdAt)}</span>
                    <span className={s.rowFig}>{formatRelative(notification.createdAt)}</span>
                    <span className={s.rowKey}>{to ? '⏎' : ''}</span>
                  </>
                );
                return to ? (
                  <Link
                    key={notification.id}
                    to={to}
                    className={s.row}
                    onClick={() => !notification.isRead && markRead.mutate(notification.id)}
                    data-testid={`notification-${notification.id}`}
                  >
                    {body}
                  </Link>
                ) : (
                  <button
                    key={notification.id}
                    type="button"
                    className={s.row}
                    onClick={() => !notification.isRead && markRead.mutate(notification.id)}
                    data-testid={`notification-${notification.id}`}
                  >
                    {body}
                  </button>
                );
              })}
            </div>
          </section>
        ))
      )}
    </div>
  );
};
