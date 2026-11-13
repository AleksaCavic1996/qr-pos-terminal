import { useCallback, useEffect, useState } from 'react';
import { api, ApiError, type PayPage as PayData } from './api';
import { formatAmount } from './money';
import { clock, SimulationNote, useCountdown } from './ui';

type View =
  | { kind: 'loading' }
  | { kind: 'unknown' }                       // forged, damaged or unknown link
  | { kind: 'offline' }
  | { kind: 'ready'; data: PayData };

const REJECTED: Record<string, string> = {
  already_paid: 'Ovo plaćanje je već izvršeno.',
  expired: 'Vreme za plaćanje je isteklo.',
  cancelled: 'Prodavac je otkazao plaćanje.',
};

/** The customer's page, opened on a phone from the QR code. */
export function PayPage({ payToken }: { payToken: string }) {
  const [view, setView] = useState<View>({ kind: 'loading' });
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<string | null>(null);

  const load = useCallback(async () => {
    try {
      setView({ kind: 'ready', data: await api.payPage(payToken) });
    } catch (error) {
      const status = error instanceof ApiError ? error.status : 0;
      // Keep showing what we have during a short outage; only an empty page needs a message.
      setView((current) => (status === 404 ? { kind: 'unknown' } : current.kind === 'ready' ? current : { kind: 'offline' }));
    }
  }, [payToken]);

  const pending = view.kind === 'ready' && view.data.status === 'Pending';

  // While the payment is pending, ask again every two seconds: the seller may cancel it,
  // or it may expire, and the page should say so without a reload.
  useEffect(() => {
    void load();
  }, [load]);
  useEffect(() => {
    if (!pending && view.kind !== 'offline') return;
    const timer = setInterval(() => void load(), 2000);
    return () => clearInterval(timer);
  }, [pending, view.kind, load]);

  const left = useCountdown(view.kind === 'ready' ? view.data.secondsLeft : 0, pending);

  async function pay() {
    setBusy(true);
    setMessage(null);
    try {
      await api.confirm(payToken);
    } catch (error) {
      if (error instanceof ApiError && error.status === 0) {
        setMessage('Nema veze sa serverom. Pokušajte ponovo.');
      } else if (error instanceof ApiError && error.status === 429) {
        setMessage('Previše pokušaja. Sačekajte malo.');
      } else if (error instanceof ApiError && error.code && !(error.code in REJECTED)) {
        setMessage('Plaćanje nije uspelo.');
      }
      // A refusal such as "expired" needs no message here: the reload below shows the new state.
    } finally {
      await load();
      setBusy(false);
    }
  }

  if (view.kind === 'loading') {
    return <main className="pay"><p className="muted">Učitavanje…</p></main>;
  }
  if (view.kind === 'unknown') {
    return (
      <main className="pay">
        <div className="result result-bad">
          <h1>Link nije ispravan</h1>
          <p>Skenirajte QR kod sa terminala ponovo.</p>
        </div>
      </main>
    );
  }
  if (view.kind === 'offline') {
    return <main className="pay"><p className="muted">Nema veze sa serverom. Pokušavam ponovo…</p></main>;
  }

  const { data } = view;
  return (
    <main className="pay">
      <header className="pay-head">
        <span className="muted">Plaćate prodavcu</span>
        <strong>{data.merchant}</strong>
      </header>

      <section className="pay-amount">
        <span className="amount">{formatAmount(data.amount)}</span>
        <span className="currency">{data.currency}</span>
      </section>

      <p className="reference">
        Referenca <strong>{data.reference}</strong>
        <span className="muted"> — proverite da je ista na terminalu</span>
      </p>

      {data.status === 'Pending' && (
        <>
          <button className="primary big" onClick={pay} disabled={busy || left === 0}>
            {busy ? 'Plaćanje…' : 'Plati'}
          </button>
          <p className="muted center">Preostalo vreme {clock(left)}</p>
          {message && <p className="error center">{message}</p>}
        </>
      )}
      {data.status === 'Paid' && (
        <div className="result result-good">
          <h1>Plaćeno</h1>
          <p>Hvala. Potvrda je prikazana i na terminalu.</p>
        </div>
      )}
      {data.status === 'Expired' && (
        <div className="result result-warn">
          <h1>Isteklo</h1>
          <p>{REJECTED.expired} Zamolite prodavca za novi kod.</p>
        </div>
      )}
      {data.status === 'Cancelled' && (
        <div className="result result-bad">
          <h1>Otkazano</h1>
          <p>{REJECTED.cancelled}</p>
        </div>
      )}

      <SimulationNote />
    </main>
  );
}
