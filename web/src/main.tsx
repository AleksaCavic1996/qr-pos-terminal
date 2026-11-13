import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { CashierPage } from './CashierPage';
import { PayPage } from './PayPage';
import './styles.css';

// Two pages, so the address decides which one to show and no router library is needed:
//   /p/<token>  the customer's page, opened from the QR code
//   anything else  the cashier
const payMatch = /^\/p\/([^/]+)\/?$/.exec(window.location.pathname);

createRoot(document.getElementById('root')!).render(
  <StrictMode>{payMatch ? <PayPage payToken={payMatch[1]} /> : <CashierPage />}</StrictMode>,
);
