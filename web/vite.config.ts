import { defineConfig } from 'vite'
export default defineConfig({
  base: '/wardogs-markers/',
  server: { fs: { allow: ['.', '../src'] } },
  build: { target: 'es2022' },
})
