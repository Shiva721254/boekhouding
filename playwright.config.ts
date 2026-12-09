import { defineConfig } from '@playwright/test';

export default defineConfig({
  testDir: 'e2e',
  timeout: 60_000,
  workers: 1,
  reporter: [['list'], ['html', { open: 'never' }]],
  use: { baseURL: 'http://127.0.0.1:5199', channel: process.env.PW_CHANNEL ?? 'chrome', locale: 'nl-NL', timezoneId: 'Europe/Amsterdam', trace: 'retain-on-failure', screenshot: 'only-on-failure' },
  webServer: { command: 'npm run build:web && ./scripts/e2e-server.sh', url: 'http://127.0.0.1:5199/api/v1/health', timeout: 240_000, reuseExistingServer: false },
});
