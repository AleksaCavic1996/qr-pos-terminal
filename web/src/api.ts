// Typed calls to the payment API. In development the base is empty and Vite proxies /api;
// in production VITE_API_BASE points at the API's own address.
const BASE: string = import.meta.env.VITE_API_BASE ?? '';

export type PaymentStatus = 'Pending' | 'Paid' | 'Expired' | 'Cancelled';

export interface Payment {
  id: string;
  terminalId: string;
  amount: string;
  currency: string;
  status: PaymentStatus;
  reference: string;
  createdAt: string;
  expiresAt: string;
  completedAt: string | null;
  secondsLeft: number;
  payUrl: string;
  /** How a paid payment was paid: the customer scanned the terminal, or the terminal scanned the customer. */
  paidWith?: 'link' | 'code' | null;
}

export interface PayPage {
  merchant: string;
  amount: string;
  currency: string;
  reference: string;
  status: PaymentStatus;
  expiresAt: string;
  secondsLeft: number;
}

export interface Terminal {
  id: string;
  name: string;
}

export interface Login {
  token: string;
  expiresAt: string;
}

/** A customer's one-time code; `code` is the text for the QR code. */
export interface CustomerCode {
  code: string;
  expiresAt: string;
  secondsLeft: number;
}

/** What became of a customer's code. The payment fields are set once it was used. */
export interface CodeStatus {
  status: 'Unused' | 'Used' | 'Expired';
  merchant?: string | null;
  amount?: string | null;
  currency?: string | null;
  reference?: string | null;
}

/** `status` 0 means the request never got an answer (no network, API down). */
export class ApiError extends Error {
  constructor(
    readonly status: number,
    readonly code: string | null,
    message: string,
  ) {
    super(message);
  }
}

async function request<T>(path: string, init: RequestInit = {}, token?: string): Promise<T> {
  const headers = new Headers(init.headers);
  if (init.body) headers.set('Content-Type', 'application/json');
  if (token) headers.set('Authorization', `Bearer ${token}`);

  let response: Response;
  try {
    response = await fetch(BASE + path, { ...init, headers });
  } catch {
    throw new ApiError(0, 'network', 'Nema veze sa serverom.');
  }

  if (!response.ok) {
    // The API answers errors as RFC 9457 problem details with a stable "code".
    const problem = await response.json().catch(() => null);
    throw new ApiError(response.status, problem?.code ?? null, problem?.detail ?? `HTTP ${response.status}`);
  }
  return (await response.json()) as T;
}

export const api = {
  login: (password: string) =>
    request<Login>('/api/auth/login', { method: 'POST', body: JSON.stringify({ password }) }),

  terminals: (token: string) => request<Terminal[]>('/api/terminals', {}, token),

  recentPayments: (token: string, terminalId: string) =>
    request<Payment[]>(`/api/payments?terminalId=${encodeURIComponent(terminalId)}&limit=8`, {}, token),

  /** The same idempotency key must be sent again when a request is retried. */
  createPayment: (token: string, terminalId: string, amount: string, idempotencyKey: string) =>
    request<Payment>(
      '/api/payments',
      {
        method: 'POST',
        headers: { 'Idempotency-Key': idempotencyKey },
        body: JSON.stringify({ terminalId, amount, currency: 'RSD' }),
      },
      token,
    ),

  payment: (token: string, id: string) => request<Payment>(`/api/payments/${id}`, {}, token),

  cancelPayment: (token: string, id: string) =>
    request<Payment>(`/api/payments/${id}/cancel`, { method: 'POST' }, token),

  payPage: (payToken: string) => request<PayPage>(`/api/pay/${encodeURIComponent(payToken)}`),

  issueCode: () => request<CustomerCode>('/api/customer/codes', { method: 'POST' }),

  codeStatus: (token: string) => request<CodeStatus>(`/api/customer/codes/${encodeURIComponent(token)}`),

  confirm: (payToken: string) =>
    request<{ status: PaymentStatus }>(`/api/pay/${encodeURIComponent(payToken)}/confirm`, { method: 'POST' }),
};

/** crypto.randomUUID() needs a secure context; this also works over plain http on the local network. */
export function newKey(): string {
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  return Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
}
