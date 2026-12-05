import { StrictMode, useCallback, useEffect, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { api, post } from './api';
import { LoginPage } from './pages/LoginPage';
import { OverviewPage } from './pages/OverviewPage';
import { MessagesPage } from './pages/MessagesPage';
import { ApplicationsPage } from './pages/ApplicationsPage';
import { InboxPage } from './pages/InboxPage';
import './styles.css';

type Tab = 'overview' | 'inbox' | 'messages' | 'applications';

function App() {
  const [user, setUser] = useState<string | null | undefined>(undefined);
  const [tab, setTab] = useState<Tab>('overview');
  const [unread, setUnread] = useState(0);

  // The Inbox tab shows how many WhatsApp messages are waiting, on every tab.
  const refreshUnread = useCallback(() => {
    api<{ messages: number }>('/api/admin/inbox/unread').then((u) => setUnread(u.messages)).catch(() => undefined);
  }, []);
  useEffect(() => {
    if (!user) return;
    refreshUnread();
    const t = window.setInterval(refreshUnread, 15_000);
    return () => window.clearInterval(t);
  }, [user, refreshUnread]);

  useEffect(() => {
    api<{ username: string }>('/api/admin/auth/me')
      .then((me) => setUser(me.username))
      .catch(() => setUser(null));

    const signedOut = () => setUser(null);
    window.addEventListener('sivacom:signed-out', signedOut);
    return () => window.removeEventListener('sivacom:signed-out', signedOut);
  }, []);

  if (user === undefined) return null;
  if (user === null) return <LoginPage onSignedIn={setUser} />;

  const signOut = async () => {
    await post('/api/admin/auth/logout').catch(() => undefined);
    setUser(null);
  };

  return (
    <div className="shell">
      <header>
        <strong>SivaCom</strong>
        <nav>
          {(['overview', 'inbox', 'messages', 'applications'] as Tab[]).map((t) => (
            <button key={t} className={tab === t ? 'active' : ''} onClick={() => setTab(t)}>
              {t === 'inbox' ? 'WhatsApp Inbox' : t[0].toUpperCase() + t.slice(1)}
              {t === 'inbox' && unread > 0 && <span className="unread nav">{unread}</span>}
            </button>
          ))}
        </nav>
        <span className="who">
          {user} <button className="ghost" onClick={signOut}>Sign out</button>
        </span>
      </header>
      <main>
        {tab === 'overview' && <OverviewPage />}
        {tab === 'inbox' && <InboxPage onUnreadChanged={refreshUnread} />}
        {tab === 'messages' && <MessagesPage />}
        {tab === 'applications' && <ApplicationsPage />}
      </main>
    </div>
  );
}

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
