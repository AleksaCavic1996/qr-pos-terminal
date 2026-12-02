import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { CashierPage } from './CashierPage';
import { CodePage } from './CodePage';
import { PayPage } from './PayPage';
import './styles.css';

// Three pages, so the address decides which one to show and no router library is needed:
//   /p/<token>  the customer's page, opened from the QR code on the terminal
//   /kod        the customer's own code, shown to the terminal's camera
//   anything else  the cashier
const path = window.location.pathname;
const payMatch = /^\/p\/([^/]+)\/?$/.exec(path);
const page = payMatch ? <PayPage payToken={payMatch[1]} /> : /^\/kod\/?$/.test(path) ? <CodePage /> : <CashierPage />;

createRoot(document.getElementById('root')!).render(<StrictMode>{page}</StrictMode>);
