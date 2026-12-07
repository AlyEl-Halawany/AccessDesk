import React, { useEffect, useMemo, useRef, useState } from 'react';
import { Link, NavLink, useLocation, useNavigate } from 'react-router-dom';
import { useMyReviewItems, usePendingApprovals, useUnreadCount } from '../api/hooks';
import { useAuth } from '../auth/AuthContext';
import { Dialog } from '../components/Dialog';
import { CommandBar } from './CommandBar';
import { formatLongDate, initials } from '../lib/format';
import styles from './shell.module.css';
import ui from '../styles/ui.module.css';

interface NavItem {
  to: string;
  label: string;
  count?: number;
  group: string;
}

const SHORTCUTS: [string, string][] = [
  ['j / k', 'Move down and up a list'],
  ['⏎', 'Open the selected record'],
  ['/', 'Jump to the command bar'],
  ['⌘K / Ctrl K', 'Jump to the command bar'],
  ['Esc', 'Close the bar, a menu or a dialog'],
  ['?', 'Show this list'],
];

/**
 * The shell is the command surface: a bar, a scope rail, the page, and a hint
 * row. There is no sidebar and there are no cards.
 */
/** A section owns its own path and its detail routes, but not its neighbours. */
function isNavActive(to: string, pathname: string): boolean {
  if (to === '/requests/new') return pathname === '/requests/new';
  if (to === '/requests') return pathname === '/requests' || (pathname.startsWith('/requests/') && pathname !== '/requests/new');
  return pathname === to || pathname.startsWith(`${to}/`);
}

export const Shell: React.FC<{ children: React.ReactNode }> = ({ children }) => {
  const { user, logout, hasRole } = useAuth();
  const location = useLocation();
  const navigate = useNavigate();
  const [menuOpen, setMenuOpen] = useState(false);
  const [keysOpen, setKeysOpen] = useState(false);
  const menuRef = useRef<HTMLDivElement>(null);
  const menuButtonRef = useRef<HTMLButtonElement>(null);

  const isApprover = hasRole('Manager', 'AppOwner');
  const isReviewer = hasRole('Manager', 'SecurityAdmin');
  const isAdmin = hasRole('SecurityAdmin');

  const { data: unread } = useUnreadCount(!!user);
  const { data: pending } = usePendingApprovals(isApprover);
  const { data: reviewItems } = useMyReviewItems(isReviewer);

  const groups = useMemo(() => {
    const myWork: NavItem[] = [
      { to: '/', label: 'Home', group: 'My work' },
      { to: '/requests/new', label: 'Request access', group: 'My work' },
      { to: '/requests', label: 'My requests', group: 'My work' },
      { to: '/my-access', label: 'My access', group: 'My work' },
      { to: '/notifications', label: 'Notifications', group: 'My work', count: unread?.unreadCount },
    ];
    const governance: NavItem[] = [
      ...(isApprover ? [{ to: '/approvals', label: 'Approvals', group: 'Governance', count: pending?.totalCount }] : []),
      ...(isReviewer ? [{ to: '/reviews', label: 'Access reviews', group: 'Governance', count: reviewItems?.length }] : []),
      ...(isAdmin ? [{ to: '/security', label: 'Security queue', group: 'Governance' }] : []),
    ];
    const admin: NavItem[] = isAdmin
      ? [
          { to: '/applications', label: 'Applications', group: 'Administration' },
          { to: '/jml', label: 'Lifecycle', group: 'Administration' },
          { to: '/provisioning', label: 'Provisioning', group: 'Administration' },
          { to: '/audit-logs', label: 'Audit log', group: 'Administration' },
        ]
      : [];
    return [
      { label: 'My work', items: myWork },
      { label: 'Governance', items: governance },
      { label: 'Administration', items: admin },
    ].filter((group) => group.items.length > 0);
  }, [isApprover, isReviewer, isAdmin, unread?.unreadCount, pending?.totalCount, reviewItems?.length]);

  const flat = groups.flatMap((group) => group.items);
  const current = flat.find((item) => (item.to === '/' ? location.pathname === '/' : location.pathname.startsWith(item.to)));
  const scope = current ? current.group : 'Access governance';

  useEffect(() => {
    setMenuOpen(false);
  }, [location.pathname]);

  useEffect(() => {
    if (!menuOpen) return;
    const onPointerDown = (event: PointerEvent) => {
      if (!menuRef.current?.contains(event.target as Node) && !menuButtonRef.current?.contains(event.target as Node)) {
        setMenuOpen(false);
      }
    };
    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'Escape') setMenuOpen(false);
    };
    document.addEventListener('pointerdown', onPointerDown);
    document.addEventListener('keydown', onKey);
    return () => {
      document.removeEventListener('pointerdown', onPointerDown);
      document.removeEventListener('keydown', onKey);
    };
  }, [menuOpen]);

  // "?" opens the key list, unless the user is typing.
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      const target = event.target as HTMLElement | null;
      const typing = target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA' || target.isContentEditable);
      if (event.key === '?' && !typing) {
        event.preventDefault();
        setKeysOpen(true);
      }
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, []);

  const signOut = async () => {
    await logout();
    navigate('/login');
  };

  return (
    <div className={styles.app}>
      <a href="#main-content" className={ui.skipLink}>
        Skip to main content
      </a>

      <header className={styles.bar}>
        <Link to="/" className={styles.brand} aria-label="AccessDesk home">
          AccessDesk
          <span className={styles.brandTag}>IGA</span>
        </Link>

        <CommandBar scope={scope} destinations={flat.map((item) => ({ label: item.label, to: item.to, group: item.group }))} />

        <div className={styles.barRight}>
          <Link
            to="/notifications"
            className={styles.bell}
            aria-label={unread?.unreadCount ? `Notifications, ${unread.unreadCount} unread` : 'Notifications, none unread'}
          >
            Unread
            <span className={unread?.unreadCount ? styles.bellCount : undefined}>{unread?.unreadCount ?? 0}</span>
          </Link>
          <button
            ref={menuButtonRef}
            type="button"
            className={styles.userButton}
            aria-haspopup="menu"
            aria-expanded={menuOpen}
            onClick={() => setMenuOpen((open) => !open)}
            data-testid="user-menu"
          >
            <span className={styles.avatar}>{initials(user?.fullName)}</span>
            {user?.fullName?.split(' ')[0] ?? 'Account'}
          </button>

          {menuOpen && (
            <div ref={menuRef} className={styles.userMenu} role="menu" aria-label="Account">
              <p className={styles.userMenuName}>{user?.fullName}</p>
              <p className={styles.userMenuEmail}>{user?.email}</p>
              <div className={styles.roleList}>
                {user?.roles.map((role) => (
                  <span key={role} className={ui.badge}>
                    {role === 'AppOwner' ? 'App owner' : role === 'SecurityAdmin' ? 'Security admin' : role}
                  </span>
                ))}
              </div>
              <div className={ui.divider} />
              <button
                type="button"
                role="menuitem"
                className={`${ui.btn} ${ui.btnQuiet} ${ui.btnSmall}`}
                onClick={signOut}
                data-testid="sign-out"
              >
                Sign out
              </button>
            </div>
          )}
        </div>
      </header>

      <nav className={styles.nav} aria-label="Sections">
        {flat.map((item) => (
          <NavLink
            key={item.to}
            to={item.to}
            end={item.to === '/'}
            aria-current={isNavActive(item.to, location.pathname) ? 'page' : undefined}
            className={`${styles.navItem} ${isNavActive(item.to, location.pathname) ? styles.navActive : ''}`}
            data-testid={`nav-${item.label.toLowerCase().replace(/\s+/g, '-')}`}
          >
            {item.label}
            {item.count !== undefined && item.count > 0 && <span className={styles.navCount}>{item.count}</span>}
          </NavLink>
        ))}
      </nav>

      <main id="main-content" className={styles.main} tabIndex={-1}>
        {children}
      </main>

      <div className={styles.hints} aria-hidden="true">
        <span className={styles.hintItem}>
          <span className={styles.hintKey}>j</span>
          <span className={styles.hintKey}>k</span> move
        </span>
        <span className={styles.hintItem}>
          <span className={styles.hintKey}>⏎</span> open
        </span>
        <span className={styles.hintItem}>
          <span className={styles.hintKey}>/</span> filter
        </span>
        <span className={styles.hintItem}>
          <span className={styles.hintKey}>?</span> keys
        </span>
        <span className={styles.hintRight}>
          <span>{formatLongDate(new Date())}</span>
        </span>
      </div>

      <Dialog open={keysOpen} onClose={() => setKeysOpen(false)} title="Keys" eyebrow="Command surface" testId="keys-dialog">
        <dl className={ui.stackTight}>
          {SHORTCUTS.map(([keys, meaning]) => (
            <div key={keys} className={ui.between}>
              <dt className={ui.mono}>{keys}</dt>
              <dd className={ui.muted}>{meaning}</dd>
            </div>
          ))}
        </dl>
      </Dialog>
    </div>
  );
};
