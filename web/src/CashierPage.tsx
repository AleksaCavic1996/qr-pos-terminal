import { type FormEvent, useCallback, useEffect, useRef, useState } from 'react';
import { api, ApiError, newKey, type Payment, type Terminal } from './api';
import { formatAmount, normalizeAmount } from './money';
import { clock, SimulationNote, StatusBadge, useCountdown } from './ui';

const SESSION_KEY = 'qrpos.cashier';

interface Session {
  token: string;
  expiresAt: string;
}

function loadSession(): Session | null {
  try {
    // sessionStorage: the token lives as long as the tab and is never written to disk for later.
    const session = JSON.parse(sessionStorage.getItem(SESSION_KEY) ?? 'null') as Session | null;
    return session && new Date(session.expiresAt).getTime() > Date.now() ? session : null;
  } catch {
    return null;
  }
}

const CREATE_ERRORS: Record<string, string> = {
  terminal_busy: 'Terminal još prikazuje prethodno plaćanje. Sačekajte ili ga otkažite.',
  invalid_amount: 'Iznos nije ispravan.',
  unknown_terminal: 'Terminal ne postoji.',
};

export function CashierPage() {
  const [session, setSession] = useState<Session | null>(loadSession);

  function signedIn(next: Session) {
    sessionStorage.setItem(SESSION_KEY, JSON.stringify(next));
    setSession(next);
  }

  const signOut = useCallback(() => {
    sessionStorage.removeItem(SESSION_KEY);
    setSession(null);
  }, []);

  return session ? <Till token={session.token} onSignOut={signOut} /> : <SignIn onSignedIn={signedIn} />;
}

function SignIn({ onSignedIn }: { onSignedIn: (session: Session) => void }) {
  const [password, setPassword] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      onSignedIn(await api.login(password));
    } catch (e) {
      const status = e instanceof ApiError ? e.status : 0;
      setError(
        status === 401 ? 'Pogrešna lozinka.'
          : status === 429 ? 'Previše pokušaja. Sačekajte minut.'
            : 'Nema veze sa serverom.',
      );
    } finally {
      setBusy(false);
    }
  }

  return (
    <main className="till narrow">
      <h1>Kasa</h1>
      <form className="card" onSubmit={submit}>
        <label htmlFor="password">Lozinka</label>
        <input
          id="password" type="password" autoFocus autoComplete="current-password"
          value={password} onChange={(e) => setPassword(e.target.value)}
        />
        <button className="primary" disabled={busy || password.length === 0}>Prijavi se</button>
        {error && <p className="error">{error}</p>}
      </form>
      <SimulationNote />
    </main>
  );
}

function Till({ token, onSignOut }: { token: string; onSignOut: () => void }) {
  const [terminals, setTerminals] = useState<Terminal[]>([]);
  const [terminalId, setTerminalId] = useState('');
  const [amount, setAmount] = useState('');
  const [active, setActive] = useState<Payment | null>(null);
  const [recent, setRecent] = useState<Payment[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  // One key per charge attempt. It is kept when a request gets no answer, so pressing
  // "Naplati" again after a network failure cannot create a second payment.
  const idempotencyKey = useRef<string | null>(null);

  /** Runs an API call; an expired or rejected token sends the cashier back to sign-in. */
  const call = useCallback(
    async <T,>(action: () => Promise<T>): Promise<T> => {
      try {
        return await action();
      } catch (e) {
        if (e instanceof ApiError && e.status === 401) onSignOut();
        throw e;
      }
    },
    [onSignOut],
  );

  const refreshRecent = useCallback(
    async (terminal: string) => {
      if (!terminal) return;
      try {
        const payments = await call(() => api.recentPayments(token, terminal));
        setRecent(payments);
        // After a reload, pick up a payment the terminal is still showing.
        setActive((current) => current ?? payments.find((p) => p.status === 'Pending') ?? null);
      } catch {
        /* the list is a convenience; the next refresh tries again */
      }
    },
    [call, token],
  );

  useEffect(() => {
    call(() => api.terminals(token))
      .then((list) => {
        setTerminals(list);
        setTerminalId((current) => current || (list[0]?.id ?? ''));
      })
      .catch(() => setError('Spisak terminala nije dostupan.'));
  }, [call, token]);

  useEffect(() => {
    void refreshRecent(terminalId);
  }, [refreshRecent, terminalId]);

  // Follow the shown payment once a second until it is finished.
  const activeId = active?.id;
  const activePending = active?.status === 'Pending';
  useEffect(() => {
    if (!activeId || !activePending) return;
    const timer = setInterval(async () => {
      try {
        const fresh = await call(() => api.payment(token, activeId));
        setActive(fresh);
        if (fresh.status !== 'Pending') void refreshRecent(fresh.terminalId);
      } catch {
        /* a missed poll is fine; the next one catches up */
      }
    }, 1000);
    return () => clearInterval(timer);
  }, [activeId, activePending, call, token, refreshRecent]);

  const left = useCountdown(active?.secondsLeft ?? 0, activePending);
  const normalized = normalizeAmount(amount);

  async function charge(event: FormEvent) {
    event.preventDefault();
    if (!normalized || !terminalId) return;
    setBusy(true);
    setError(null);
    idempotencyKey.current ??= newKey();
    try {
      const payment = await call(() => api.createPayment(token, terminalId, normalized, idempotencyKey.current!));
      idempotencyKey.current = null;
      setActive(payment);
      setAmount('');
      void refreshRecent(terminalId);
    } catch (e) {
      if (e instanceof ApiError && e.status === 0) {
        setError('Nema veze sa serverom. Pritisnite „Naplati“ ponovo; plaćanje se neće duplirati.');
      } else {
        idempotencyKey.current = null;      // the server answered: this attempt is over
        const code = e instanceof ApiError ? e.code : null;
        setError((code && CREATE_ERRORS[code]) || 'Plaćanje nije napravljeno.');
      }
    } finally {
      setBusy(false);
    }
  }

  async function cancel() {
    if (!active) return;
    setBusy(true);
    setError(null);
    try {
      setActive(await call(() => api.cancelPayment(token, active.id)));
    } catch (e) {
      // "Already paid" and the like: show what the payment really is now.
      if (e instanceof ApiError && e.status === 409) {
        setActive(await call(() => api.payment(token, active.id)));
      } else {
        setError('Otkazivanje nije uspelo. Pokušajte ponovo.');
      }
    } finally {
      setBusy(false);
      void refreshRecent(active.terminalId);
    }
  }

  function press(key: string) {
    setAmount((current) => (key === '⌫' ? current.slice(0, -1) : current + key));
  }

  return (
    <main className="till">
      <header className="till-head">
        <h1>Kasa</h1>
        {terminals.length > 1 && (
          <select value={terminalId} onChange={(e) => { setTerminalId(e.target.value); setActive(null); }}>
            {terminals.map((t) => <option key={t.id} value={t.id}>{t.name}</option>)}
          </select>
        )}
        {terminals.length === 1 && <span className="muted">{terminals[0].name}</span>}
        <button className="link" onClick={onSignOut}>Odjavi se</button>
      </header>

      <div className="till-grid">
        <form className="card" onSubmit={charge}>
          <label htmlFor="amount">Iznos (RSD)</label>
          <input
            id="amount" inputMode="decimal" placeholder="0,00" autoComplete="off"
            value={amount} onChange={(e) => setAmount(e.target.value)} disabled={activePending}
          />
          <div className="keypad">
            {['1', '2', '3', '4', '5', '6', '7', '8', '9', ',', '0', '⌫'].map((key) => (
              <button type="button" key={key} onClick={() => press(key)} disabled={activePending}>{key}</button>
            ))}
          </div>
          <button className="primary big" disabled={busy || !normalized || activePending || !terminalId}>
            {normalized ? `Naplati ${formatAmount(normalized)} RSD` : 'Naplati'}
          </button>
          {error && <p className="error">{error}</p>}
        </form>

        <section className="card">
          <h2>Na terminalu</h2>
          {!active && <p className="muted">Nema aktivnog plaćanja. Unesite iznos i pritisnite „Naplati“.</p>}
          {active && (
            <div className={`active active-${active.status.toLowerCase()}`}>
              <div className="pay-amount">
                <span className="amount">{formatAmount(active.amount)}</span>
                <span className="currency">{active.currency}</span>
              </div>
              <p><StatusBadge status={active.status} /> <span className="muted">Ref {active.reference}</span></p>
              {active.status === 'Pending' ? (
                <>
                  <p className="muted">Kupac skenira QR kod na terminalu ili pokazuje svoj kod kameri. Preostalo {clock(left)}.</p>
                  <button className="danger" onClick={cancel} disabled={busy}>Otkaži plaćanje</button>
                </>
              ) : (
                <button className="link" onClick={() => setActive(null)}>Novo plaćanje</button>
              )}
            </div>
          )}

          <h2>Poslednja plaćanja</h2>
          {recent.length === 0 && <p className="muted">Još nema plaćanja.</p>}
          <ul className="recent">
            {recent.map((p) => (
              <li key={p.id}>
                <span className="time">{new Date(p.createdAt).toLocaleTimeString('sr-Latn-RS', { hour: '2-digit', minute: '2-digit' })}</span>
                <span className="recent-amount">{formatAmount(p.amount)} {p.currency}</span>
                <span className="muted">{p.reference}</span>
                <span className="status-cell">
                  {p.paidWith === 'code' && <span className="muted small">kodom</span>}
                  <StatusBadge status={p.status} />
                </span>
              </li>
            ))}
          </ul>
        </section>
      </div>
      <SimulationNote />
    </main>
  );
}
