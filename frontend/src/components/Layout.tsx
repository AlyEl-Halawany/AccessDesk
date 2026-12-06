import React, { useEffect, useRef, useState } from 'react';
import { Link, NavLink, useLocation, useNavigate } from 'react-router-dom';
import {
  ArrowRightLeft,
  AppWindow,
  Bell,
  ClipboardCheck,
  FileText,
  Inbox,
  KeyRound,
  LayoutDashboard,
  LogOut,
  Menu,
  Plus,
  ShieldAlert,
  X,
} from 'lucide-react';
import type { LucideIcon } from 'lucide-react';
import { useAuth } from '../auth/AuthContext';
import { useMyReviewItems, usePendingApprovals, useUnreadCount } from '../api/hooks';
import { initials } from '../lib/format';

type NavItem = {
  to: string;
  label: string;
  icon: LucideIcon;
  count?: number;
  countLabel?: string;
};

const FOCUSABLE = 'a[href], button:not([disabled]), input:not([disabled]), [tabindex]:not([tabindex="-1"])';

export const Layout: React.FC<{ children: React.ReactNode }> = ({ children }) => {
  const { user, logout, hasRole } = useAuth();
  const location = useLocation();
  const navigate = useNavigate();
  const [mobileOpen, setMobileOpen] = useState(false);
  const sheetRef = useRef<HTMLDivElement>(null);
  const triggerRef = useRef<HTMLButtonElement>(null);

  const isApprover = hasRole('Manager', 'AppOwner');
  const isReviewer = hasRole('Manager', 'SecurityAdmin');
  const isAdmin = hasRole('SecurityAdmin');

  const { data: unread } = useUnreadCount(!!user);
  const { data: pending } = usePendingApprovals(isApprover);
  const { data: reviewItems } = useMyReviewItems(isReviewer);

  useEffect(() => {
    setMobileOpen(false);
  }, [location.pathname]);

  // Mobile navigation sheet: trap focus, close on Escape, return focus to the trigger.
  useEffect(() => {
    if (!mobileOpen) return;
    const panel = sheetRef.current;
    const items = panel ? Array.from(panel.querySelectorAll<HTMLElement>(FOCUSABLE)) : [];
    items[0]?.focus();
    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault();
        setMobileOpen(false);
        return;
      }
      if (event.key !== 'Tab' || items.length === 0) return;
      const first = items[0];
      const last = items[items.length - 1];
      if (!event.shiftKey && document.activeElement === last) {
        event.preventDefault();
        first.focus();
      } else if (event.shiftKey && document.activeElement === first) {
        event.preventDefault();
        last.focus();
      }
    };
    document.addEventListener('keydown', onKey, true);
    const overflow = document.body.style.overflow;
    document.body.style.overflow = 'hidden';
    return () => {
      document.removeEventListener('keydown', onKey, true);
      document.body.style.overflow = overflow;
      triggerRef.current?.focus();
    };
  }, [mobileOpen]);

  const groups: { label: string; items: NavItem[] }[] = [
    {
      label: 'My work',
      items: [
        { to: '/', label: 'Home', icon: LayoutDashboard },
        { to: '/requests/new', label: 'Request access', icon: Plus },
        { to: '/requests', label: 'My requests', icon: FileText },
        { to: '/my-access', label: 'My access', icon: KeyRound },
        { to: '/notifications', label: 'Notifications', icon: Bell, count: unread?.unreadCount },
      ],
    },
    {
      label: 'Governance',
      items: [
        ...(isApprover ? [{ to: '/approvals', label: 'Approvals', icon: Inbox, count: pending?.totalCount }] : []),
        ...(isReviewer ? [{ to: '/reviews', label: 'Access reviews', icon: ClipboardCheck, count: reviewItems?.length }] : []),
      ],
    },
    {
      label: 'Administration',
      items: isAdmin
        ? [
            { to: '/applications', label: 'Applications', icon: AppWindow },
            { to: '/jml', label: 'Lifecycle', icon: ArrowRightLeft },
            { to: '/audit-logs', label: 'Audit log', icon: ShieldAlert },
          ]
        : [],
    },
  ]
    .map((group) => ({ ...group, items: group.items.filter(Boolean) as NavItem[] }))
    .filter((group) => group.items.length > 0);

  const current = groups.flatMap((group) => group.items.map((item) => ({ ...item, group: group.label })))
    .filter((item) => item.to === location.pathname)[0];

  const handleLogout = async () => {
    await logout();
    navigate('/login');
  };

  const rail = (
    <>
      <div className="flex h-14 items-center justify-between border-b border-rail-line px-4">
        <Link to="/" className="flex items-baseline gap-2" aria-label="AccessDesk home">
          <span className="font-serif text-[19px] leading-none text-white">AccessDesk</span>
          <span className="text-[9px] font-medium uppercase tracking-[0.18em] text-rail-dim">IGA</span>
        </Link>
        <button
          type="button"
          className="rounded-md p-1.5 text-rail-text hover:bg-rail-raised lg:hidden"
          onClick={() => setMobileOpen(false)}
          aria-label="Close navigation"
        >
          <X className="h-4 w-4" aria-hidden="true" />
        </button>
      </div>

      <nav aria-label="Primary" className="flex-1 overflow-y-auto px-2.5 py-4">
        {groups.map((group) => (
          <div key={group.label} className="mb-4 last:mb-0">
            <p className="px-2.5 pb-1.5 text-[9.5px] font-semibold uppercase tracking-[0.14em] text-rail-dim">{group.label}</p>
            <ul className="space-y-0.5">
              {group.items.map((item) => {
                const Icon = item.icon;
                const showCount = item.count !== undefined && item.count > 0;
                return (
                  <li key={item.to}>
                    <NavLink
                      to={item.to}
                      end={item.to === '/'}
                      className={({ isActive }) =>
                        `group relative flex items-center gap-2.5 rounded-md px-2.5 py-1.5 text-[13px] transition-colors ${
                          isActive
                            ? 'bg-rail-raised text-white'
                            : 'text-rail-text hover:bg-rail-raised/70 hover:text-white'
                        }`
                      }
                    >
                      {({ isActive }) => (
                        <>
                          <span
                            className={`absolute left-0 top-1/2 h-4 w-[2px] -translate-y-1/2 rounded-r-full ${
                              isActive ? 'bg-[#63c7bb]' : 'bg-transparent'
                            }`}
                            aria-hidden="true"
                          />
                          <Icon
                            className={`h-4 w-4 shrink-0 ${isActive ? 'text-[#7dd3c7]' : 'text-rail-dim group-hover:text-rail-text'}`}
                            aria-hidden="true"
                          />
                          <span className="truncate">{item.label}</span>
                          {showCount && (
                            <span
                              className={`ml-auto min-w-[1.15rem] rounded px-1 text-center text-[10.5px] font-semibold tabular ${
                                isActive ? 'bg-[#63c7bb] text-[#0b1f1c]' : 'bg-rail-raised text-rail-text'
                              }`}
                            >
                              {item.count}
                              <span className="sr-only"> items needing your attention</span>
                            </span>
                          )}
                        </>
                      )}
                    </NavLink>
                  </li>
                );
              })}
            </ul>
          </div>
        ))}
      </nav>

      <div className="border-t border-rail-line p-3">
        <div className="flex items-center gap-2.5">
          <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-full bg-rail-raised text-[11px] font-semibold text-[#9fded4]">
            {initials(user?.fullName)}
          </span>
          <div className="min-w-0">
            <p className="truncate text-[12.5px] font-medium text-white">{user?.fullName}</p>
            <p className="truncate text-[11px] text-rail-dim">{user?.email}</p>
          </div>
        </div>
        <div className="mt-2 flex flex-wrap gap-1">
          {user?.roles.map((role) => (
            <span
              key={role}
              className="rounded bg-rail-raised px-1.5 py-px text-[10px] font-medium tracking-wide text-rail-text"
            >
              {role === 'AppOwner' ? 'App owner' : role === 'SecurityAdmin' ? 'Security admin' : role}
            </span>
          ))}
        </div>
        <button
          type="button"
          onClick={handleLogout}
          className="mt-2.5 flex h-8 w-full items-center justify-center gap-1.5 rounded-md text-[12px] font-medium text-rail-text transition-colors hover:bg-rail-raised hover:text-white"
        >
          <LogOut className="h-3.5 w-3.5" aria-hidden="true" />
          Sign out
        </button>
      </div>
    </>
  );

  return (
    <div className="min-h-screen bg-canvas">
      <a
        href="#main-content"
        className="sr-only focus:not-sr-only focus:fixed focus:left-4 focus:top-4 focus:z-[60] focus:rounded-md focus:bg-surface focus:px-4 focus:py-2 focus:text-[13px] focus:font-medium focus:text-ink focus:shadow-pop"
      >
        Skip to main content
      </a>

      {/* Desktop rail */}
      <aside className="fixed inset-y-0 left-0 z-30 hidden w-[15rem] flex-col bg-rail lg:flex">{rail}</aside>

      {/* Mobile sheet */}
      {mobileOpen && (
        <div className="fixed inset-0 z-50 lg:hidden">
          <div
            className="absolute inset-0 bg-ink/50"
            onMouseDown={(event) => {
              if (event.target === event.currentTarget) setMobileOpen(false);
            }}
            aria-hidden="true"
          />
          <div
            ref={sheetRef}
            role="dialog"
            aria-modal="true"
            aria-label="Navigation"
            className="absolute inset-y-0 left-0 flex w-[16.5rem] flex-col bg-rail shadow-pop"
          >
            {rail}
          </div>
        </div>
      )}

      <div className="lg:pl-[15rem]">
        <header className="sticky top-0 z-20 border-b border-line bg-canvas/90 backdrop-blur">
          <div className="mx-auto flex h-14 max-w-[1200px] items-center gap-3 px-4 sm:px-6 lg:px-8">
            <button
              ref={triggerRef}
              type="button"
              className="rounded-md p-1.5 text-ink-soft hover:bg-sunken lg:hidden"
              onClick={() => setMobileOpen(true)}
              aria-label="Open navigation"
              aria-expanded={mobileOpen}
            >
              <Menu className="h-5 w-5" aria-hidden="true" />
            </button>

            <div className="min-w-0 flex-1">
              <p className="truncate text-[11.5px] text-muted">
                <span className="hidden sm:inline">{current?.group ?? 'Access governance'}</span>
                {current && <span className="hidden sm:inline text-line-strong"> / </span>}
                <span className="text-ink-soft">{current?.label ?? 'Access governance'}</span>
              </p>
            </div>

            <Link
              to="/notifications"
              className="relative inline-flex h-8 w-8 items-center justify-center rounded-md text-ink-soft transition-colors hover:bg-sunken"
              aria-label={
                (unread?.unreadCount ?? 0) > 0
                  ? `Notifications, ${unread?.unreadCount} unread`
                  : 'Notifications, none unread'
              }
            >
              <Bell className="h-4 w-4" aria-hidden="true" />
              {(unread?.unreadCount ?? 0) > 0 && (
                <span className="absolute right-1 top-1 h-1.5 w-1.5 rounded-full bg-accent ring-2 ring-canvas" aria-hidden="true" />
              )}
            </Link>
          </div>
        </header>

        <main id="main-content" tabIndex={-1} className="mx-auto max-w-[1200px] px-4 py-6 sm:px-6 lg:px-8 lg:py-8">
          {children}
        </main>
      </div>
    </div>
  );
};
