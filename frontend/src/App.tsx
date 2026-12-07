import React, { Suspense, lazy } from 'react';
import { BrowserRouter, Routes, Route, Navigate } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { AuthProvider } from './auth/AuthContext';
import { RequireAuth, RequireRole } from './components/ProtectedRoute';
import { Skeleton } from './components/kit';
import { Shell } from './shell/Shell';
import { LoginPage } from './pages/LoginPage';
import s from './styles/ui.module.css';

// The sign-in screen is the first paint for a signed-out visitor, so it ships in the entry
// chunk. Every signed-in screen is its own chunk: the home screen never carries the audit log,
// the catalogue or the lifecycle console.
const DashboardPage = lazy(() => import('./pages/DashboardPage').then((m) => ({ default: m.DashboardPage })));
const NewRequestPage = lazy(() => import('./pages/NewRequestPage').then((m) => ({ default: m.NewRequestPage })));
const MyRequestsPage = lazy(() => import('./pages/MyRequestsPage').then((m) => ({ default: m.MyRequestsPage })));
const RequestDetailPage = lazy(() => import('./pages/RequestDetailPage').then((m) => ({ default: m.RequestDetailPage })));
const MyAccessPage = lazy(() => import('./pages/MyAccessPage').then((m) => ({ default: m.MyAccessPage })));
const ApprovalInboxPage = lazy(() => import('./pages/ApprovalInboxPage').then((m) => ({ default: m.ApprovalInboxPage })));
const ApplicationsPage = lazy(() => import('./pages/ApplicationsPage').then((m) => ({ default: m.ApplicationsPage })));
const AccessReviewsPage = lazy(() => import('./pages/AccessReviewsPage').then((m) => ({ default: m.AccessReviewsPage })));
const AuditLogPage = lazy(() => import('./pages/AuditLogPage').then((m) => ({ default: m.AuditLogPage })));
const NotificationsPage = lazy(() => import('./pages/NotificationsPage').then((m) => ({ default: m.NotificationsPage })));
const JmlPage = lazy(() => import('./pages/JmlPage').then((m) => ({ default: m.JmlPage })));
const SecurityQueuePage = lazy(() => import('./pages/SecurityQueuePage').then((m) => ({ default: m.SecurityQueuePage })));
const ProvisioningPage = lazy(() => import('./pages/ProvisioningPage').then((m) => ({ default: m.ProvisioningPage })));

const queryClient = new QueryClient({
  defaultOptions: {
    queries: {
      retry: 1,
      refetchOnWindowFocus: false,
      staleTime: 15_000,
    },
  },
});

/**
 * The frame a route chunk lands in: the same docket, the same hairlines, no spinner. It holds
 * the page's rhythm so the real content does not jump when it arrives.
 */
const RouteFallback: React.FC = () => (
  <div className={s.page} data-testid="route-loading" aria-busy="true">
    <p className={s.docket}>
      <span>Loading</span>
    </p>
    <div style={{ paddingTop: 'var(--s5)' }}>
      <Skeleton lines={7} />
    </div>
  </div>
);

/**
 * The shell stays mounted for every signed-in route, so a role that cannot open
 * a page still sees the command bar and the navigation instead of a bare error.
 */
const GuardedPage: React.FC<{ roles?: string[]; children: React.ReactNode }> = ({ roles, children }) => (
  <RequireAuth>
    <Shell>
      <RequireRole roles={roles}>
        <Suspense fallback={<RouteFallback />}>{children}</Suspense>
      </RequireRole>
    </Shell>
  </RequireAuth>
);

export function App() {
  return (
    <QueryClientProvider client={queryClient}>
      <AuthProvider>
        <BrowserRouter>
          <Routes>
            <Route path="/login" element={<LoginPage />} />
            <Route path="/" element={<GuardedPage><DashboardPage /></GuardedPage>} />
            <Route path="/requests/new" element={<GuardedPage><NewRequestPage /></GuardedPage>} />
            <Route path="/requests" element={<GuardedPage><MyRequestsPage /></GuardedPage>} />
            <Route path="/requests/:id" element={<GuardedPage><RequestDetailPage /></GuardedPage>} />
            <Route path="/my-access" element={<GuardedPage><MyAccessPage /></GuardedPage>} />
            <Route
              path="/approvals"
              element={
                <GuardedPage roles={['Manager', 'AppOwner']}>
                  <ApprovalInboxPage />
                </GuardedPage>
              }
            />
            <Route
              path="/reviews"
              element={
                <GuardedPage roles={['Manager', 'SecurityAdmin']}>
                  <AccessReviewsPage />
                </GuardedPage>
              }
            />
            <Route
              path="/applications"
              element={
                <GuardedPage roles={['SecurityAdmin']}>
                  <ApplicationsPage />
                </GuardedPage>
              }
            />
            <Route
              path="/jml"
              element={
                <GuardedPage roles={['SecurityAdmin']}>
                  <JmlPage />
                </GuardedPage>
              }
            />
            <Route
              path="/security"
              element={
                <GuardedPage roles={['SecurityAdmin']}>
                  <SecurityQueuePage />
                </GuardedPage>
              }
            />
            <Route
              path="/provisioning"
              element={
                <GuardedPage roles={['SecurityAdmin']}>
                  <ProvisioningPage />
                </GuardedPage>
              }
            />
            <Route
              path="/audit-logs"
              element={
                <GuardedPage roles={['SecurityAdmin']}>
                  <AuditLogPage />
                </GuardedPage>
              }
            />
            <Route path="/notifications" element={<GuardedPage><NotificationsPage /></GuardedPage>} />
            <Route path="*" element={<Navigate to="/" replace />} />
          </Routes>
        </BrowserRouter>
      </AuthProvider>
    </QueryClientProvider>
  );
}

export default App;
