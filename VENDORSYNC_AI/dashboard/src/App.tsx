import { useCallback, useEffect, useRef, useState } from 'react';
import { AlertTriangle, CheckCircle2, X } from 'lucide-react';
import { CompanyDossierPanel } from './components/CompanyDossierPanel';
import { HeaderBar } from './components/HeaderBar';
import { Autopilot } from './components/Autopilot';
import { LearningCurvePanel } from './components/LearningCurvePanel';
import { MemoryStreamPanel } from './components/MemoryStreamPanel';
import type {
  HealthResponse,
  MemoriesLogResponse,
  MetricsResponse,
  ResetDemoResponse,
} from './types';

import { API_BASE } from './services';
const POLL_INTERVAL_MS = 1500;
const REQUEST_TIMEOUT_MS = 1200;

interface FeedbackState {
  kind: 'success' | 'error';
  message: string;
}

async function fetchJson<T>(url: string, signal?: AbortSignal): Promise<T> {
  const controller = new AbortController();
  const timeout = window.setTimeout(() => controller.abort(), REQUEST_TIMEOUT_MS);

  const onParentAbort = () => controller.abort();
  signal?.addEventListener('abort', onParentAbort, { once: true });

  try {
    const res = await fetch(url, {
      method: 'GET',
      signal: controller.signal,
      headers: { Accept: 'application/json' },
    });
    if (!res.ok) {
      throw new Error(`HTTP ${res.status}`);
    }
    return (await res.json()) as T;
  } finally {
    window.clearTimeout(timeout);
    signal?.removeEventListener('abort', onParentAbort);
  }
}

export function App() {
  const [health, setHealth] = useState<HealthResponse | null>(null);
  const [memories, setMemories] = useState<MemoriesLogResponse | null>(null);
  const [metrics, setMetrics] = useState<MetricsResponse | null>(null);
  const [backendOnline, setBackendOnline] = useState<boolean>(false);
  const [lastUpdated, setLastUpdated] = useState<Date | null>(null);
  const [resetting, setResetting] = useState<boolean>(false);
  const [running, setRunning] = useState(false);
  const [feedback, setFeedback] = useState<FeedbackState | null>(null);
  const mountedRef = useRef<boolean>(true);

  const pollAll = useCallback(async (signal?: AbortSignal) => {
    const [healthRes, memRes, metricsRes] = await Promise.allSettled([
      fetchJson<HealthResponse>(`${API_BASE}/api/health`, signal),
      fetchJson<MemoriesLogResponse>(`${API_BASE}/api/memories`, signal),
      fetchJson<MetricsResponse>(`${API_BASE}/api/metrics`, signal),
    ]);

    if (!mountedRef.current || signal?.aborted) return;

    const anySucceeded =
      healthRes.status === 'fulfilled' ||
      memRes.status === 'fulfilled' ||
      metricsRes.status === 'fulfilled';

    if (healthRes.status === 'fulfilled') {
      setHealth(healthRes.value);
    }
    if (memRes.status === 'fulfilled') {
      setMemories(memRes.value);
    }
    if (metricsRes.status === 'fulfilled') {
      setMetrics(metricsRes.value);
    }

    setBackendOnline(healthRes.status === 'fulfilled');
    if (anySucceeded) {
      setLastUpdated(new Date());
    }
  }, []);

  useEffect(() => {
    mountedRef.current = true;
    const controller = new AbortController();

    void pollAll(controller.signal);

    const timer = window.setInterval(() => {
      void pollAll(controller.signal);
    }, POLL_INTERVAL_MS);

    return () => {
      mountedRef.current = false;
      controller.abort();
      window.clearInterval(timer);
    };
  }, [pollAll]);

  const handleResetDemo = useCallback(async () => {
    if (resetting) return;
    setResetting(true);
    setFeedback(null);

    const controller = new AbortController();
    const timeout = window.setTimeout(() => controller.abort(), 35000);

    try {
      const res = await fetch(`${API_BASE}/api/reset-demo`, {
        method: 'POST',
        signal: controller.signal,
        headers: {
          'Content-Type': 'application/json',
          Accept: 'application/json',
        },
        body: JSON.stringify({}),
      });

      if (!res.ok) {
        throw new Error(`Reset failed (HTTP ${res.status})`);
      }

      const data = (await res.json()) as ResetDemoResponse;
      await pollAll();

      if (mountedRef.current) {
        setFeedback({
          kind: 'success',
          message: `Demo reset complete — seeded ${data.seeded_memories} memories (${data.hindsight_mode === 'live_cloud' ? 'LIVE CLOUD' : 'LOCAL MIRROR'}, ${data.cold_start_mode ? 'Cold Start' : 'Full Dossier'}).`,
        });
      }
    } catch (err) {
      if (mountedRef.current) {
        const msg =
          err instanceof Error && err.name === 'AbortError'
            ? 'Reset request timed out — verify the backend.'
            : 'Unable to reset demo — the backend is unreachable.';
        setFeedback({ kind: 'error', message: msg });
      }
    } finally {
      window.clearTimeout(timeout);
      if (mountedRef.current) {
        setResetting(false);
      }
    }
  }, [pollAll, resetting]);

  return (
    <div className="app-shell">
      <HeaderBar
        health={health}
        backendOnline={backendOnline}
        lastUpdated={lastUpdated}
        resetting={resetting}
        running={running}
        onResetDemo={handleResetDemo}
      />

      {feedback && (
        <div
          className={`feedback-banner ${feedback.kind}`}
          role="status"
          data-testid="reset-feedback-banner"
        >
          <span style={{ display: 'inline-flex', alignItems: 'center', gap: 8 }}>
            {feedback.kind === 'success' ? (
              <CheckCircle2 size={16} />
            ) : (
              <AlertTriangle size={16} />
            )}
            {feedback.message}
          </span>
          <button
            type="button"
            onClick={() => setFeedback(null)}
            aria-label="Dismiss notification"
            style={{
              background: 'transparent',
              border: 'none',
              color: 'inherit',
              cursor: 'pointer',
              padding: 2,
              display: 'inline-flex',
            }}
          >
            <X size={15} />
          </button>
        </div>
      )}

      {!backendOnline && lastUpdated === null && (
        <div className="feedback-banner offline-warn" role="status">
          <span style={{ display: 'inline-flex', alignItems: 'center', gap: 8 }}>
            <AlertTriangle size={16} />
            Backend at {API_BASE} is currently offline. Polling every 1.5s — telemetry will appear automatically once online.
          </span>
        </div>
      )}

      <Autopilot api={API_BASE} enabled={backendOnline && !resetting} onActive={setRunning} />
      <main className="dashboard-grid">
        <MemoryStreamPanel memories={memories} backendOnline={backendOnline} />

        <div className="right-column">
          <LearningCurvePanel metrics={metrics} />
          <CompanyDossierPanel />
        </div>
      </main>
    </div>
  );
}

export default App;
