import React from 'react';
import { Link, Navigate, useLocation } from 'react-router-dom';
import { LockKeyhole } from 'lucide-react';
import { useAuth } from '../auth/AuthContext';
import { btnPrimary, btnSecondary } from './ui';

/** Not signed in: send to the sign-in screen and come back to where they were. */
export const RequireAuth: React.FC<{ children: React.ReactNode }> = ({ children }) => {
  const { user } = useAuth();
  const location = useLocation();
  if (!user) return <Navigate to="/login" replace state={{ from: location.pathname }} />;
  return <>{children}</>;
};

/**
 * Signed in but outside the role for this area. This is a normal dead end in a
 * governance tool, so it stays inside the product shell: the rail is still there
 * and nothing about the user's access has changed.
 */
export const RequireRole: React.FC<{ roles?: string[]; children: React.ReactNode }> = ({ roles, children }) => {
  const { user, hasRole } = useAuth();

  if (roles && roles.length > 0 && !hasRole(...roles)) {
    const roleLabels = roles.map((role) =>
      role === 'AppOwner' ? 'application owners' : role === 'SecurityAdmin' ? 'security admins' : 'managers',
    );
    return (
      <div className="mx-auto max-w-lg py-10">
        <div className="card px-6 py-8 text-center">
          <span className="mx-auto flex h-10 w-10 items-center justify-center rounded-full border border-warn/25 bg-warn-soft text-warn">
            <LockKeyhole className="h-4 w-4" aria-hidden="true" />
          </span>
          <p className="eyebrow mt-4">Access restricted</p>
          <h1 className="mt-1.5 font-serif text-[23px] leading-tight text-ink">This area is for {roleLabels.join(' or ')}</h1>
          <p className="mx-auto mt-2 max-w-sm text-[12.5px] leading-relaxed text-muted">
            You are signed in as {user?.fullName}. Your roles are{' '}
            {user?.roles.map((role) => (role === 'AppOwner' ? 'App owner' : role)).join(', ')}. Nothing about your access has
            changed. If you need this area, ask a security admin for the role.
          </p>
          <div className="mt-5 flex flex-wrap items-center justify-center gap-2">
            <Link to="/" className={btnPrimary}>
              Go to your home
            </Link>
            <Link to="/requests/new" className={btnSecondary}>
              Request access
            </Link>
          </div>
        </div>
      </div>
    );
  }

  return <>{children}</>;
};

/** Backwards-compatible wrapper used by App. */
export const ProtectedRoute: React.FC<{ roles?: string[]; children: React.ReactNode }> = ({ roles, children }) => (
  <RequireAuth>
    <RequireRole roles={roles}>{children}</RequireRole>
  </RequireAuth>
);
