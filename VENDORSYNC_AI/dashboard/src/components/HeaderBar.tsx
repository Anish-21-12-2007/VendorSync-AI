import {
  Activity,
  Brain,
  Cloud,
  Cpu,
  HardDrive,
  RefreshCw,
  ShieldCheck,
} from 'lucide-react';
import type { HealthResponse } from '../types';

interface HeaderBarProps {
  health: HealthResponse | null;
  backendOnline: boolean;
  lastUpdated: Date | null;
  resetting: boolean;
  running: boolean;
  onResetDemo: () => void;
}

export function HeaderBar({
  health,
  backendOnline,
  lastUpdated,
  resetting,
  running,
  onResetDemo,
}: HeaderBarProps) {
  const isLiveCloud = health?.hindsight_mode === 'live_cloud';
  const hindsightLabel = isLiveCloud ? 'LIVE CLOUD' : 'LOCAL MIRROR';
  const bankId = health?.hindsight_bank_id ?? '—';
  const llmProvider = health?.llm_provider ?? 'chatgpt_login';
  const llmModel = health?.chatgpt_model ?? '6 Luna';
  const sessionActive = health?.chatgpt_session_active ?? false;

  return (
    <header className="header-bar" data-testid="header-status-bar">
      <div className="brand-group">
        <div className="brand-logo" aria-hidden="true">
          <Brain size={20} />
        </div>
        <div>
          <h1 className="brand-title">
            VendorSync AI
            <span className="brand-tag">Ops Console</span>
          </h1>
          <p className="brand-subtitle">
            Autonomous B2B Vendor Onboarding &middot; 3-Layer Hindsight Telemetry
            {lastUpdated
              ? ` · Polled ${lastUpdated.toLocaleTimeString([], {
                  hour: '2-digit',
                  minute: '2-digit',
                  second: '2-digit',
                })}`
              : ''}
          </p>
        </div>
      </div>

      <div className="status-cluster">
        {/* Backend Connection + Bank ID */}
        <div
          className={`status-pill ${
            backendOnline ? 'status-pill-online' : 'status-pill-offline'
          }`}
          data-testid="backend-status-badge"
        >
          <span
            className={`pulse-dot ${backendOnline ? 'online' : 'offline'}`}
            aria-hidden="true"
          />
          <div>
            <span className="pill-label">Backend</span>
            <span className="pill-value">
              <Activity size={13} />
              {backendOnline ? 'Online' : 'Offline'}
              <span className="mono" style={{ color: '#94a3b8', fontWeight: 500 }}>
                [{bankId}]
              </span>
            </span>
          </div>
        </div>

        {/* Hindsight Mode Badge */}
        <div
          className={`status-pill ${
            isLiveCloud ? 'status-pill-cloud' : 'status-pill-mirror'
          }`}
          data-testid="hindsight-mode-badge"
        >
          {isLiveCloud ? <Cloud size={15} /> : <HardDrive size={15} />}
          <div>
            <span className="pill-label">Hindsight Mode</span>
            <span className="pill-value mono">{hindsightLabel}</span>
          </div>
        </div>

        {/* Active LLM Provider + Model Badge */}
        <div className="status-pill status-pill-llm" data-testid="llm-model-badge">
          <Cpu size={15} style={{ color: '#a5b4fc' }} />
          <div>
            <span className="pill-label">
              LLM ({llmProvider})
            </span>
            <span className="pill-value">
              <span>{llmModel}</span>
              <span
                className={`sub-badge ${sessionActive ? 'active' : 'fallback'}`}
              >
                {sessionActive ? 'Session Active' : 'Fallback'}
              </span>
            </span>
          </div>
        </div>

        {/* Cold Start Indicator if active */}
        {health && (
          <div className="status-pill" title="Backend cold start mode">
            <ShieldCheck
              size={15}
              style={{ color: health.cold_start_mode ? '#38bdf8' : '#34d399' }}
            />
            <div>
              <span className="pill-label">Memory Seed</span>
              <span className="pill-value">
                {health.cold_start_mode ? 'Cold Start' : 'Full Dossier'}
              </span>
            </div>
          </div>
        )}

        {/* Reset Demo Button */}
        <button
          type="button"
          className="reset-btn"
          onClick={onResetDemo}
          disabled={resetting || running || !backendOnline}
          data-testid="reset-demo-btn"
        >
          <RefreshCw size={14} className={resetting ? 'spin' : ''} />
          {resetting ? 'Resetting…' : 'Reset Demo'}
        </button>
      </div>
    </header>
  );
}
