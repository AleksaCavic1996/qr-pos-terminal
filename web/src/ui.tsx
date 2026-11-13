import { useEffect, useState } from 'react';
import type { PaymentStatus } from './api';

export const STATUS_LABEL: Record<PaymentStatus, string> = {
  Pending: 'Čeka uplatu',
  Paid: 'Plaćeno',
  Expired: 'Isteklo',
  Cancelled: 'Otkazano',
};

export function StatusBadge({ status }: { status: PaymentStatus }) {
  return <span className={`badge badge-${status.toLowerCase()}`}>{STATUS_LABEL[status]}</span>;
}

export function SimulationNote() {
  return <p className="note">Simulacija. Ovo nije pravo plaćanje i novac se ne prenosi.</p>;
}

/**
 * Counts down locally between answers from the server. The server's number wins whenever a new
 * one arrives, and the server alone decides when a payment has expired.
 */
export function useCountdown(secondsLeft: number, running: boolean): number {
  const [left, setLeft] = useState(secondsLeft);
  useEffect(() => setLeft(secondsLeft), [secondsLeft]);
  useEffect(() => {
    if (!running) return;
    const timer = setInterval(() => setLeft((value) => Math.max(0, value - 1)), 1000);
    return () => clearInterval(timer);
  }, [running]);
  return left;
}

export function clock(seconds: number): string {
  return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`;
}
