import QRCode from 'qrcode';
import { useCallback, useEffect, useState } from 'react';
import { api, type CodeStatus, type CustomerCode } from './api';
import { formatAmount } from './money';
import { clock, SimulationNote, useCountdown } from './ui';

type View =
  | { kind: 'loading' }
  | { kind: 'offline' }
  | { kind: 'ready'; code: CustomerCode; image: string; status: CodeStatus };

/**
 * The customer's own code ("customer-presented" payment): a one-time QR code that the terminal's
 * camera reads, instead of the customer scanning the terminal. Opened at /kod.
 * In this simulation the code stands for the customer's wallet, so there is nothing to sign in to.
 */
export function CodePage() {
  const [view, setView] = useState<View>({ kind: 'loading' });

  const issue = useCallback(async () => {
    setView({ kind: 'loading' });
    try {
      const code = await api.issueCode();
      // Margin of four modules and high contrast: the terminal's camera is not a phone camera.
      const image = await QRCode.toDataURL(code.code, { errorCorrectionLevel: 'M', margin: 4, width: 320 });
      setView({ kind: 'ready', code, image, status: { status: 'Unused' } });
    } catch {
      setView({ kind: 'offline' });
    }
  }, []);

  useEffect(() => {
    void issue();
  }, [issue]);

  const unused = view.kind === 'ready' && view.status.status === 'Unused';
  const left = useCountdown(view.kind === 'ready' ? view.code.secondsLeft : 0, unused);

  // While the code can still be used, ask every two seconds whether a terminal used it.
  useEffect(() => {
    if (view.kind !== 'ready' || !unused) return;
    const token = view.code.code.slice(view.code.code.indexOf(':') + 1);
    const timer = setInterval(async () => {
      try {
        const status = await api.codeStatus(token);
        setView((current) => (current.kind === 'ready' ? { ...current, status } : current));
      } catch {
        // A short outage or a busy server: keep showing the code and ask again.
      }
    }, 2000);
    return () => clearInterval(timer);
  }, [view, unused]);

  const expired = view.kind === 'ready' && (view.status.status === 'Expired' || (unused && left === 0));

  return (
    <main className="pay">
      <header className="pay-head">
        <span className="muted">Plaćanje kodom</span>
        <strong>Moj kod</strong>
      </header>

      {view.kind === 'loading' && <p className="muted">Pravim kod…</p>}
      {view.kind === 'offline' && (
        <>
          <p className="error">Nema veze sa serverom.</p>
          <button className="primary big" onClick={issue}>Pokušaj ponovo</button>
        </>
      )}

      {view.kind === 'ready' && view.status.status === 'Used' && (
        <div className="result result-good">
          <h1>Plaćeno</h1>
          <p>
            {formatAmount(view.status.amount ?? '')} {view.status.currency} prodavcu {view.status.merchant},
            referenca {view.status.reference}.
          </p>
        </div>
      )}

      {view.kind === 'ready' && unused && !expired && (
        <>
          <img className="customer-code" src={view.image} alt="Vaš jednokratni kod za plaćanje" />
          <p className="muted center">
            Pokažite kod kameri terminala, sa 10 do 20 cm. Kod važi još {clock(left)} i može se iskoristiti jednom.
          </p>
        </>
      )}

      {expired && (
        <div className="result result-warn">
          <h1>Kod je istekao</h1>
          <p>Napravite novi kod.</p>
        </div>
      )}

      {((view.kind === 'ready' && !unused) || expired) && (
        <button className="primary big" onClick={issue}>Novi kod</button>
      )}

      <SimulationNote />
    </main>
  );
}
