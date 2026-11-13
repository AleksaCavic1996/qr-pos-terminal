import react from '@vitejs/plugin-react';
import { defineConfig } from 'vitest/config';

// In development the pages and the API share one origin: Vite serves the pages and passes
// /api on to the API. "host: true" also listens on the local network, so a phone can open
// the payment link from the QR code.
export default defineConfig({
  plugins: [react()],
  server: {
    host: true,
    port: 5173,
    strictPort: true,
    proxy: {
      '/api': { target: process.env.API_PROXY_TARGET ?? 'http://localhost:5080' },
    },
  },
  test: { environment: 'node' },
});
