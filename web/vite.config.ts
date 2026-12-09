import type { ClientRequest, IncomingMessage } from 'node:http'
import { fileURLToPath, URL } from 'node:url'
import tailwindcss from '@tailwindcss/vite'
import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

const APP_ORIGIN = 'http://127.0.0.1:7878'
const DEV_ORIGINS = ['http://localhost:5173', 'http://127.0.0.1:5173']

export default defineConfig({
  plugins: [react(), tailwindcss()],
  resolve: {
    alias: {
      '@': fileURLToPath(new URL('./src', import.meta.url)),
    },
  },
  build: {
    outDir: '../api-dotnet/wwwroot',
    emptyOutDir: true,
    chunkSizeWarningLimit: 1000,
  },
  server: {
    port: 5173,
    strictPort: true,
    proxy: {
      '/api': {
        target: APP_ORIGIN,
        changeOrigin: true,
        // The app rejects non-GET requests from foreign origins. Rewrite only the dev server's
        // own origin, so other websites still get rejected while developing.
        configure: (proxy) => {
          proxy.on('proxyReq', (proxyReq: ClientRequest, req: IncomingMessage) => {
            const origin = req.headers.origin
            if (origin && DEV_ORIGINS.includes(origin)) proxyReq.setHeader('origin', APP_ORIGIN)
          })
        },
      },
    },
  },
})
