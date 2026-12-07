import React from 'react';
import { Link, Navigate, useLocation } from 'react-router-dom';
import { useAuth } from '../auth/AuthContext';
import s from '../styles/ui.module.css';

/** Not signed in: send to the sign-in screen and come back to where they were. */
export const RequireAuth: React.FC<{ children: React.ReactNode }> = ({ children }) => {
  const { user } = useAuth();
  const location = useLocation();
  if (!user) return <Navigate to="/login" replace state={{ from: location.pathname }} />;
  return <>{children}</>;
};

/**
 * Signed in but outside the role for this area. This is a normal dead end in a
 * governance tool, so it stays inside the shell: the navigation is still there
 * and nothing about the user's access has changed.
 */
export const RequireRole: React.FC<{ roles?: string[]; children: React.ReactNode }> = ({ roles, children }) => {
  const { user, hasRole } = useAuth();

  if (roles && roles.length > 0 && !hasRole(...roles)) {
    const roleLabels = roles.map((role) =>
      role === 'AppOwner' ? 'application owners' : role === 'SecurityAdmin' ? 'security admins' : 'managers',
    );
    return (
      <div className={s.page} data-testid="access-restricted">
        <div className={s.pageHead}>
          <div>
            <p className={s.docket}>
              <span>Access restricted</span>
            </p>
            <h1 className={s.title}>This area is for {roleLabels.join(' or ')}</h1>
            <p className={s.standfirst}>
              You are signed in as {user?.fullName}. Your roles are{' '}
              {user?.roles.map((role) => (role === 'AppOwner' ? 'App owner' : role)).join(', ')}. Nothing about your access has
              changed. If you need this area, ask a security admin for the role.
            </p>
          </div>
        </div>
        <div className={s.actions} style={{ marginTop: 'var(--s5)' }}>
          <Link to="/" className={`${s.btn} ${s.btnPrimary}`}>
            Go to your home
          </Link>
          <Link to="/requests/new" className={s.btn}>
            Request access
          </Link>
        </div>
      </div>
    );
  }

  return <>{children}</>;
};
