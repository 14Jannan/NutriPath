/// <reference types="vitest/config" />
import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import tailwindcss from '@tailwindcss/vite';
import path from 'node:path';

// In development the portal and the API share one origin through this proxy, so the admin
// refresh cookie stays same-site (SameSite=Strict) and no CORS is needed. In production, serve
// the built files from the same origin as the API (see docs/admin-portal.md).
const apiTarget = process.env.NUTRIPATH_API_URL ?? 'http://localhost:5092';

// Library chunks for production builds only. Vite 8 also applies build chunking to dev dependency
// pre-bundling, where it split React into two copies ("Invalid hook call"), so the dev server
// (command "serve") gets no chunking options at all.
const vendorChunks = (id: string) => {
  if (!id.includes('node_modules')) return undefined;
  if (/node_modules\/(recharts|d3-|victory-vendor)/.test(id)) return 'charts';
  if (/node_modules\/(react|react-dom|react-router|scheduler)\//.test(id)) return 'react';
  if (/node_modules\/(@tanstack|@radix-ui|react-hook-form|@hookform|zod|sonner|date-fns|qrcode\.react)\//.test(id)) return 'libs';
  return undefined;
};

export default defineConfig(({ command }) => ({
  plugins: [react(), tailwindcss()],
  resolve: { alias: { '@': path.resolve(import.meta.dirname, 'src') } },
  server: {
    port: 5173,
    proxy: { '/api': { target: apiTarget, changeOrigin: false } },
  },
  build: command === 'build'
    ? { sourcemap: false, rollupOptions: { output: { manualChunks: vendorChunks } } }
    : { sourcemap: false },
  test: {
    environment: 'jsdom',
    include: ['src/**/*.test.{ts,tsx}'],
    setupFiles: ['./src/test/setup.ts'],
    css: false,
    // Pages are lazy chunks and dialogs animate; the first test to load a page can take a few seconds.
    testTimeout: 20000,
  },
}));
