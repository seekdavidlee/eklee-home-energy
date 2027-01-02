import { Component, lazy, Suspense, useEffect, useState, type ReactNode } from 'react';
import { Alert, AppBar, Box, Button, CircularProgress, Container, IconButton, List, ListItemButton, ListItemIcon, ListItemText, Stack, Toolbar, Tooltip, Typography } from '@mui/material';
import HomeOutlined from '@mui/icons-material/HomeOutlined';
import Login from '@mui/icons-material/Login';
import Logout from '@mui/icons-material/Logout';
import SettingsOutlined from '@mui/icons-material/SettingsOutlined';
import ThermostatOutlined from '@mui/icons-material/ThermostatOutlined';
import VpnKeyOutlined from '@mui/icons-material/VpnKeyOutlined';
import { Navigate, NavLink, Outlet, Route, Routes, useLocation, useMatch } from 'react-router-dom';
import { version } from '../package.json';
import { loadBrowserAuth } from './auth';
import { Dashboard } from './Dashboard';

const HvacReport = lazy(async () => ({ default: (await import('./HvacReport')).HvacReport }));
const Integrations = lazy(async () => ({ default: (await import('./Integrations')).Integrations }));
const Thermostats = lazy(async () => ({ default: (await import('./Thermostats')).Thermostats }));
const integrationsPath = '/settings/integrations';
const thermostatsPath = '/settings/thermostats';
const hvacReportPath = '/hvac-runtime-reports';
const hvacReportAccessMessage = 'Administrator sign-in is required to view HVAC runtime reports.';
const adminRequired = 'Administrator sign-in is required to view integrations.';
const selected = { '&.active': { bgcolor: 'action.selected' } };

class SettingsBoundary extends Component<{ children: ReactNode; section: string }> {
  state = { failed: false };

  static getDerivedStateFromError() {
    return { failed: true };
  }

  render() {
    return this.state.failed
      ? <Alert severity="error">{this.props.section} could not be displayed. Reload to try again.</Alert>
      : this.props.children;
  }
}

function AppLayout({ isAdmin, signingOut, signOut, sessionError }: {
  isAdmin: boolean;
  signingOut: boolean;
  signOut: () => void;
  sessionError: string;
}) {
  return <>
    <AppBar position="static" color="inherit" elevation={1} sx={{ borderBottom: 1, borderColor: 'divider' }}>
      <Toolbar sx={{ gap: 1.5, flexWrap: 'wrap', py: 1 }}>
        <HomeOutlined color="primary" />
        <Typography variant="h3" component="span" sx={{ flex: 1, minWidth: 0 }}>Home Energy</Typography>
        <Tooltip title="Sign out"><span>
          <IconButton aria-label="Sign out" disabled={signingOut} onClick={signOut}><Logout /></IconButton>
        </span></Tooltip>
      </Toolbar>
    </AppBar>
    <Stack component="nav" aria-label="Main navigation" direction="row"
      sx={{ px: { xs: 2, sm: 3 }, py: 1, borderBottom: 1, borderColor: 'divider', flexWrap: 'wrap', gap: 1 }}>
      <Button component={NavLink} to="/" end startIcon={<HomeOutlined />} sx={selected}>Dashboard</Button>
      {isAdmin && <>
        <Button component={NavLink} to={hvacReportPath} end startIcon={<ThermostatOutlined />} sx={selected}>HVAC runtime reports</Button>
        <Button component={NavLink} to="/settings" startIcon={<SettingsOutlined />} sx={selected}>Settings</Button>
      </>}
    </Stack>
    <Container component="main" maxWidth="lg" sx={{ p: { xs: 2, sm: 3 }, flex: 1, minWidth: 0 }}>
      {sessionError && <Alert severity="error" sx={{ mb: 2 }}>{sessionError}</Alert>}
      <Outlet />
    </Container>
  </>;
}

function SettingsLayout() {
  return <Stack spacing={2}>
    <Typography variant="h1">Settings</Typography>
    <Box sx={{ display: 'grid', gridTemplateColumns: { xs: 'minmax(0, 1fr)', sm: '180px minmax(0, 1fr)' }, gap: { xs: 2, sm: 3 } }}>
      <List component="nav" aria-label="Settings sections" disablePadding sx={{
        borderRight: { sm: 1 }, borderBottom: { xs: 1, sm: 0 }, borderColor: 'divider',
        pr: { sm: 2 }, pb: { xs: 1, sm: 0 },
      }}>
        <ListItemButton component={NavLink} to={integrationsPath} end sx={{ borderRadius: 1, ...selected }}>
          <ListItemIcon sx={{ minWidth: 36, color: 'inherit' }}><VpnKeyOutlined fontSize="small" /></ListItemIcon>
          <ListItemText primary="Integrations" />
        </ListItemButton>
        <ListItemButton component={NavLink} to={thermostatsPath} end sx={{ borderRadius: 1, ...selected }}>
          <ListItemIcon sx={{ minWidth: 36, color: 'inherit' }}><ThermostatOutlined fontSize="small" /></ListItemIcon>
          <ListItemText primary="Thermostats" />
        </ListItemButton>
      </List>
      <Outlet />
    </Box>
  </Stack>;
}

export function App() {
  const [status, setStatus] = useState<'checking' | 'connected' | 'unavailable'>('checking');
  const [session, setSession] = useState<Awaited<ReturnType<typeof loadBrowserAuth>>>();
  const [isAdmin, setIsAdmin] = useState<boolean>();
  const [sessionError, setSessionError] = useState('');
  const [interaction, setInteraction] = useState<'signIn' | 'signOut'>();
  const { pathname, search } = useLocation();
  const settingsIndex = useMatch('/settings');
  const integrations = useMatch(integrationsPath);
  const thermostats = useMatch(thermostatsPath);
  const viewingHvacReport = useMatch(hvacReportPath);
  const viewingSettings = settingsIndex || integrations || thermostats;
  const settingsAccessMessage = thermostats ? 'Administrator sign-in is required to view thermostats.' : adminRequired;
  const signedOutAccessMessage = viewingHvacReport ? hvacReportAccessMessage : viewingSettings ? settingsAccessMessage : '';
  const showSignedOutHealth = (session !== undefined || !!sessionError) && !session?.signedIn;

  useEffect(() => {
    if (!showSignedOutHealth) return;
    const lifetime = new AbortController();
    async function checkHealth() {
      try {
        const response = await fetch('/api/health', {
          signal: AbortSignal.any([lifetime.signal, AbortSignal.timeout(5000)]),
        });
        if (!response.ok || (await response.json())?.status !== 'ok') {
          throw new Error(`Unexpected health response (HTTP ${response.status})`);
        }
        if (!lifetime.signal.aborted) setStatus('connected');
      } catch (error) {
        if (lifetime.signal.aborted) return;
        console.error('Health check failed', error);
        setStatus('unavailable');
      }
    }
    void checkHealth();
    return () => lifetime.abort();
  }, [showSignedOutHealth]);

  useEffect(() => {
    async function checkSession() {
      try {
        const current = await loadBrowserAuth();
        setSession(current);
        if (current?.signedIn) {
          const response = await current.adminFetch('/api/auth/session', { signal: AbortSignal.timeout(5000) });
          if (response.status !== 204 && response.status !== 403) {
            throw new Error(`Session request returned HTTP ${response.status}.`);
          }
          setIsAdmin(response.status === 204);
        }
      } catch {
        setIsAdmin(false);
        setSessionError('Sign-in status is unavailable. Sign out and sign in again, or reload to retry.');
      }
    }
    void checkSession();
  }, []);

  async function interact(current: NonNullable<typeof session>, action: 'signIn' | 'signOut') {
    setSessionError('');
    setInteraction(action);
    try {
      await current[action]();
      if (action === 'signOut') {
        location.assign('/');
        return;
      }
    } catch {
      setSessionError(`${action === 'signIn' ? 'Sign-in' : 'Sign-out'} failed. Reload and try again.`);
    }
    setInteraction(undefined);
  }

  const health = <Alert severity={status === 'connected' ? 'success' : status === 'unavailable' ? 'error' : 'info'}
    role="status">{status === 'connected' ? 'API connected' : status === 'unavailable'
      ? 'API unavailable. Reload to try again.' : 'Checking API connection...'}</Alert>;
  const error = sessionError && <Alert severity="error">{sessionError}</Alert>;
  // Let MSAL finish reading the redirect before changing the URL of an old bookmark.
  if ((session !== undefined || sessionError) && pathname === '/' && new URLSearchParams(search).get('settings') === 'integrations') {
    return <Navigate to={integrationsPath} replace />;
  }

  return <Box sx={{ minHeight: '100svh', display: 'flex', flexDirection: 'column' }}>
    {session?.signedIn ? <Routes>
      <Route element={<AppLayout isAdmin={isAdmin === true} signingOut={interaction === 'signOut'} sessionError={sessionError}
        signOut={() => { void interact(session, 'signOut'); }} />}>
        <Route index element={<Dashboard adminFetch={session.adminFetch} isAdmin={isAdmin} />} />
        <Route path={hvacReportPath} element={isAdmin ? <SettingsBoundary section="HVAC runtime reports" key="hvac-report">
          <Suspense fallback={<CircularProgress size={24} aria-label="Loading HVAC runtime report" />}>
            <HvacReport adminFetch={session.adminFetch} />
          </Suspense>
        </SettingsBoundary> : <Stack spacing={2}>
          <Typography variant="h1">HVAC runtime reports</Typography>
          {isAdmin === undefined ? <CircularProgress size={24} aria-label="Checking administrator access" />
            : <Alert severity="warning">{hvacReportAccessMessage}</Alert>}
        </Stack>} />
        <Route path="settings" element={isAdmin ? <SettingsLayout /> : <Stack spacing={2}>
          <Typography variant="h1">Settings</Typography>
          {isAdmin === undefined ? <CircularProgress size={24} aria-label="Checking administrator access" />
            : <Alert severity="warning">{settingsAccessMessage}</Alert>}
        </Stack>}>
          <Route index element={<Navigate to="integrations" replace />} />
          <Route path="integrations" element={<SettingsBoundary section="Integrations" key="integrations">
            <Suspense fallback={<CircularProgress size={24} aria-label="Loading integrations" />}>
              <Integrations adminFetch={session.adminFetch} />
            </Suspense>
          </SettingsBoundary>} />
          <Route path="thermostats" element={<SettingsBoundary section="Thermostats" key="thermostats">
            <Suspense fallback={<CircularProgress size={24} aria-label="Loading thermostats" />}>
              <Thermostats adminFetch={session.adminFetch} />
            </Suspense>
          </SettingsBoundary>} />
        </Route>
      </Route>
    </Routes> : <Container component="main" maxWidth="sm"
      sx={{ flex: 1, display: 'grid', placeItems: 'center', p: { xs: 2, sm: 3 } }}>
      <Stack spacing={2} sx={{ alignItems: 'center', textAlign: 'center' }}>
        <Typography variant="h1">Home Energy</Typography>
        {showSignedOutHealth && health}
        {error}
        {signedOutAccessMessage && session !== undefined && <Alert severity="warning">{signedOutAccessMessage}</Alert>}
        {session && <Button variant="contained" startIcon={<Login />} disabled={!!interaction}
          onClick={() => { void interact(session, 'signIn'); }}>
          {interaction === 'signIn' ? 'Opening sign-in...' : 'Sign in with Microsoft'}
        </Button>}
        {session === undefined && !sessionError && <CircularProgress size={24} aria-label="Loading sign-in" />}
        {signedOutAccessMessage && <Button component={NavLink} to="/">Back to Home Energy</Button>}
      </Stack>
    </Container>}
    <Box component="footer" sx={{ mt: 'auto', p: 2, textAlign: 'center' }}>
      <Typography variant="body2" color="text.secondary">Version {version}</Typography>
    </Box>
  </Box>;
}
