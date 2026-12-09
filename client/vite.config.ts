import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

export default defineConfig({
  plugins: [react()],
  server: {
    port: 5173,
    proxy: {
      // In local development the Platform API runs on :5000.
      '/api': 'http://localhost:5000',
      '/health': 'http://localhost:5000',
      // Published apps are served by the Platform API at /apps/<slug>.
      '/apps': 'http://localhost:5000',
    },
  },
})
