import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// The admin is served by Keystone.Cm from wwwroot. "npm run dev" proxies the API to a CM running on :5070.
export default defineConfig({
  plugins: [react()],
  build: { outDir: '../src/Keystone.Cm/wwwroot', emptyOutDir: true },
  server: { port: 5173, proxy: { '/api': 'http://localhost:5070' } },
});
