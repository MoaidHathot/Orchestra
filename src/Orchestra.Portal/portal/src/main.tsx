import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import App from './App'
import CompanionWindow from './components/CompanionWindow'

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <CompanionWindow><App /></CompanionWindow>
  </StrictMode>,
)

if (import.meta.env.PROD && 'serviceWorker' in navigator) {
  void navigator.serviceWorker.register('/sw.js').catch(() => { /* The regular web UI also works without installation. */ });
}
