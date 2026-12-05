import { useCallback, useEffect, useRef, useState } from 'react';
import { ApiError, api, post, type ChatContact, type ChatThread, type Page } from '../api';

/**
 * WhatsApp Inbox: every message people send to the business number, and
 * replies typed here. WhatsApp allows a free-text reply only within 24 hours
 * of the customer's last message; after that the composer is closed.
 */
export function InboxPage({ onUnreadChanged }: { onUnreadChanged: () => void }) {
  const [search, setSearch] = useState('');
  const [chats, setChats] = useState<Page<ChatContact> | null>(null);
  const [selected, setSelected] = useState<string | null>(null);
  const [thread, setThread] = useState<ChatThread | null>(null);
  const [text, setText] = useState('');
  const [sending, setSending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const bottom = useRef<HTMLDivElement>(null);
  const lastCount = useRef(0);

  const loadChats = useCallback(() => {
    const q = new URLSearchParams({ page: '1', pageSize: '50' });
    if (search.trim()) q.set('search', search.trim());
    api<Page<ChatContact>>(`/api/admin/inbox?${q}`).then(setChats).catch((e) => setError(e.message));
  }, [search]);

  const loadThread = useCallback((id: string) => {
    api<ChatThread>(`/api/admin/inbox/${id}`).then((t) => {
      setThread(t);
      if (t.contact.unread > 0) {
        post(`/api/admin/inbox/${id}/read`).then(() => { loadChats(); onUnreadChanged(); }).catch(() => undefined);
      }
    }).catch((e) => setError(e.message));
  }, [loadChats, onUnreadChanged]);

  // The list every 10 s, the open chat every 5 s: new messages appear without a refresh.
  useEffect(() => {
    loadChats();
    const t = window.setInterval(loadChats, 10_000);
    return () => window.clearInterval(t);
  }, [loadChats]);

  useEffect(() => {
    if (!selected) return;
    loadThread(selected);
    const t = window.setInterval(() => loadThread(selected), 5_000);
    return () => window.clearInterval(t);
  }, [selected, loadThread]);

  // Scroll to the newest message when one arrives or the chat changes.
  useEffect(() => {
    const count = thread?.messages.length ?? 0;
    if (count !== lastCount.current) bottom.current?.scrollIntoView({ block: 'end' });
    lastCount.current = count;
  }, [thread]);

  const open = (id: string) => {
    setSelected(id);
    setThread(null);
    setText('');
    setError(null);
    lastCount.current = -1;
  };

  const send = async () => {
    if (!selected || !text.trim() || sending) return;
    setSending(true);
    setError(null);
    try {
      await post(`/api/admin/inbox/${selected}/reply`, { text });
      setText('');
    } catch (e) {
      // 502: WhatsApp refused it; the failed bubble already shows why.
      if (!(e instanceof ApiError && e.status === 502)) setError(e instanceof ApiError ? e.message : 'Could not send.');
    } finally {
      setSending(false);
      loadThread(selected);
      loadChats();
    }
  };

  const c = thread?.contact;

  return (
    <section className={`card inbox ${selected ? 'has-chat' : ''}`}>
      <aside className="chat-list">
        <input
          type="search"
          placeholder="Search name or number"
          value={search}
          onChange={(e) => setSearch(e.target.value)}
        />
        <ul>
          {chats?.items.map((x) => (
            <li key={x.id} className={x.id === selected ? 'active' : ''} onClick={() => open(x.id)}>
              <div className="chat-top">
                <strong>{x.name ?? x.phone}</strong>
                <span className="muted">{shortTime(x.lastMessageAt)}</span>
              </div>
              <div className="chat-bottom">
                <span className="preview">
                  {x.previewDirection === 'out' && <span className="muted">You: </span>}
                  {x.preview ?? ''}
                </span>
                {x.unread > 0 && <span className="unread">{x.unread}</span>}
              </div>
            </li>
          ))}
          {chats?.items.length === 0 && (
            <li className="muted empty">{search ? 'No chats match.' : 'No WhatsApp messages yet.'}</li>
          )}
        </ul>
        {chats && chats.total > chats.items.length && (
          <p className="muted small">Showing the newest {chats.items.length} of {chats.total}. Search to find older chats.</p>
        )}
      </aside>

      <div className="chat">
        {!selected && <p className="muted placeholder">Choose a chat on the left.</p>}
        {selected && c && (
          <>
            <header className="chat-head">
              <button className="ghost back" onClick={() => setSelected(null)}>←</button>
              <div>
                <strong>{c.name ?? c.phone}</strong>
                <div className="muted phone">{c.name ? c.phone : ''}</div>
              </div>
              <span className={`window ${c.windowOpen ? 'open' : 'closed'}`}>
                {c.windowOpen
                  ? `Reply window open until ${shortTime(c.windowClosesAt!)}`
                  : 'Reply window closed'}
              </span>
            </header>

            <div className="messages">
              {thread!.messages.map((m) => (
                <div key={m.id} className={`bubble ${m.direction} ${m.status}`}>
                  <div className="text">{m.text}</div>
                  <div className="meta">
                    {m.direction === 'out' && m.sentBy && <span>{m.sentBy} · </span>}
                    {shortTime(m.at)}
                    {m.direction === 'out' && <span className="ticks" title={m.status}>{ticks(m.status)}</span>}
                  </div>
                  {m.error && <div className="bubble-error">{m.error}</div>}
                </div>
              ))}
              <div ref={bottom} />
            </div>

            {error && <p className="error">{error}</p>}

            {c.windowOpen ? (
              <div className="composer">
                <textarea
                  rows={2}
                  maxLength={4096}
                  placeholder="Type a reply — Enter to send, Shift+Enter for a new line"
                  value={text}
                  onChange={(e) => setText(e.target.value)}
                  onKeyDown={(e) => {
                    if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); void send(); }
                  }}
                />
                <button className="primary" disabled={sending || !text.trim()} onClick={() => void send()}>
                  {sending ? 'Sending…' : 'Send'}
                </button>
              </div>
            ) : (
              <p className="closed-note">
                More than 24 hours since their last message, so WhatsApp only allows an approved
                <strong> template</strong> now (for example from the application that sends reminders).
                When they message again, you can reply here.
              </p>
            )}
          </>
        )}
      </div>
    </section>
  );
}

function ticks(status: string) {
  switch (status) {
    case 'sending': return ' ⏳';
    case 'sent': return ' ✓';
    case 'delivered': return ' ✓✓';
    case 'read': return ' ✓✓';
    case 'failed': return ' ✕';
    default: return '';
  }
}

/** Time today, otherwise date and time. */
function shortTime(iso: string) {
  const d = new Date(iso);
  const today = new Date();
  return d.toDateString() === today.toDateString()
    ? d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
    : d.toLocaleString([], { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });
}
