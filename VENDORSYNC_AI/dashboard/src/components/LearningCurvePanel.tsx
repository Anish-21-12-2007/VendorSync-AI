import { TrendingDown, Zap } from 'lucide-react';
import type { MetricsResponse, PortalMetricItem } from '../types';

interface LearningCurvePanelProps {
  metrics: MetricsResponse | null;
}

interface StageSlot {
  key: string;
  label: string;
  subtitle: string;
  previewQuestions: number;
  previewRejections: number;
  actual?: PortalMetricItem;
}

const DEFAULT_STAGES: Omit<StageSlot, 'actual'>[] = [
  {
    key: 'portal-1',
    label: 'Portal 1 · Apex Corp',
    subtitle: 'Cold start acquisition',
    previewQuestions: 6,
    previewRejections: 0,
  },
  {
    key: 'portal-2',
    label: 'Portal 2 · NovaTech',
    subtitle: 'Rule synthesis + strict check',
    previewQuestions: 1,
    previewRejections: 1,
  },
  {
    key: 'portal-3',
    label: 'Portal 3 · Vertex Global',
    subtitle: 'Zero-touch autonomous pass',
    previewQuestions: 0,
    previewRejections: 0,
  },
];

function mapBreakdownToStages(breakdown: PortalMetricItem[]): StageSlot[] {
  const remaining = [...breakdown];
  const slots: StageSlot[] = DEFAULT_STAGES.map((stage) => ({ ...stage }));

  const matchers: RegExp[] = [
    /portal[-_\s]?1|apex/i,
    /portal[-_\s]?2|nova/i,
    /portal[-_\s]?3|vertex/i,
  ];

  slots.forEach((slot, idx) => {
    const foundIdx = remaining.findIndex((item) =>
      matchers[idx].test(item.portal_name)
    );
    if (foundIdx !== -1) {
      slot.actual = remaining.splice(foundIdx, 1)[0];
    }
  });

  // Fallback by positional order for custom portal names
  slots.forEach((slot) => {
    if (!slot.actual && remaining.length > 0) {
      slot.actual = remaining.shift();
    }
  });

  return slots;
}

export function LearningCurvePanel({ metrics }: LearningCurvePanelProps) {
  const breakdown = metrics?.portal_breakdown ?? [];
  const hasLiveRuns = breakdown.length > 0;
  const stages = mapBreakdownToStages(breakdown);

  const qTrajectory = hasLiveRuns
    ? stages
        .filter((s) => s.actual)
        .map((s) => s.actual!.human_questions)
        .join(' → ')
    : '6 → 1 → 0';

  const rejTrajectory = hasLiveRuns
    ? stages
        .filter((s) => s.actual)
        .map((s) => s.actual!.rejections)
        .join(' → ')
    : '0 → 1 → 0';

  // Build SVG points for Human Questions & Rejections curve
  const qValues = stages.map((s) =>
    s.actual ? s.actual.human_questions : s.previewQuestions
  );
  const rValues = stages.map((s) =>
    s.actual ? s.actual.rejections : s.previewRejections
  );
  const maxY = Math.max(6, ...qValues, ...rValues);
  const xCoords = [46, 180, 314];
  const toY = (val: number) => 86 - (val / maxY) * 66;

  const qPoints = qValues.map((v, i) => `${xCoords[i]},${toY(v)}`).join(' ');
  const rPoints = rValues.map((v, i) => `${xCoords[i]},${toY(v)}`).join(' ');

  return (
    <section className="panel" data-testid="learning-curve-panel">
      <div className="panel-header">
        <div className="panel-title-wrap">
          <div
            className="panel-icon"
            style={{
              background: 'rgba(52, 211, 153, 0.12)',
              borderColor: 'rgba(52, 211, 153, 0.28)',
              color: '#34d399',
            }}
          >
            <TrendingDown size={16} />
          </div>
          <div>
            <h2 className="panel-title">Before vs. After Learning Curve</h2>
            <p className="panel-subtitle">
              Cross-portal compounding memory efficiency (Portal 1 &rarr; Portal 2 &rarr; Portal 3)
            </p>
          </div>
        </div>

        <span
          className="sub-badge active mono"
          style={{
            background: hasLiveRuns
              ? 'rgba(16, 185, 129, 0.14)'
              : 'rgba(56, 189, 248, 0.12)',
            color: hasLiveRuns ? '#6ee7b7' : '#7dd3fc',
            borderColor: hasLiveRuns
              ? 'rgba(16, 185, 129, 0.32)'
              : 'rgba(56, 189, 248, 0.28)',
          }}
        >
          {hasLiveRuns
            ? `${metrics?.portals_completed ?? 0}/3 Portals Live`
            : 'Target Preview'}
        </span>
      </div>

      <div className="panel-body">
        {/* Top KPIs */}
        <div className="kpi-grid">
          <div className="kpi-card">
            <span className="kpi-label">Human Qs</span>
            <div className="kpi-value" style={{ color: '#38bdf8' }}>
              {metrics?.total_human_questions ?? 0}
            </div>
            <div className="kpi-sub">
              {metrics ? `${metrics.human_questions_per_portal}/portal` : 'Target 6→1→0'}
            </div>
          </div>

          <div className="kpi-card">
            <span className="kpi-label">Rejections</span>
            <div className="kpi-value" style={{ color: '#f59e0b' }}>
              {metrics?.total_rejections ?? 0}
            </div>
            <div className="kpi-sub">
              {metrics ? `${metrics.rejections_per_portal}/portal` : 'Target 1→0'}
            </div>
          </div>

          <div className="kpi-card">
            <span className="kpi-label">Avg Saved</span>
            <div className="kpi-value" style={{ color: '#34d399' }}>
              {metrics ? `${metrics.avg_seconds_saved}s` : '0.0s'}
            </div>
            <div className="kpi-sub">per portal run</div>
          </div>

          <div className="kpi-card">
            <span className="kpi-label">Fields Mapped</span>
            <div className="kpi-value" style={{ color: '#a78bfa' }}>
              {metrics?.total_fields_mapped ?? 0}
            </div>
            <div className="kpi-sub">
              {metrics?.portals_completed ?? 0} portals done
            </div>
          </div>
        </div>

        {/* SVG Trajectory Curve */}
        <div className="trajectory-box">
          <div className="trajectory-head">
            <span className="trajectory-title">
              Friction Drop Trajectory {hasLiveRuns ? '(Live)' : '(Baseline vs. Learned Preview)'}
            </span>
            <div className="trajectory-pills">
              <span className="traj-chip">
                Human Qs: <strong>{qTrajectory}</strong>
              </span>
              <span className="traj-chip rej">
                Rejections: <strong>{rejTrajectory}</strong>
              </span>
            </div>
          </div>

          <svg
            viewBox="0 0 360 110"
            width="100%"
            height="104"
            role="img"
            aria-label="Portal 1 to Portal 3 learning curve chart"
          >
            {/* Grid lines */}
            <line x1="24" y1="20" x2="336" y2="20" stroke="rgba(148,163,184,0.12)" strokeDasharray="3 3" />
            <line x1="24" y1="53" x2="336" y2="53" stroke="rgba(148,163,184,0.12)" strokeDasharray="3 3" />
            <line x1="24" y1="86" x2="336" y2="86" stroke="rgba(148,163,184,0.22)" />

            {/* Human Questions Curve */}
            <polyline
              fill="none"
              stroke="#38bdf8"
              strokeWidth="2.5"
              strokeDasharray={hasLiveRuns ? undefined : '5 4'}
              points={qPoints}
            />

            {/* Rejections Curve */}
            <polyline
              fill="none"
              stroke="#34d399"
              strokeWidth="2.2"
              strokeDasharray={hasLiveRuns ? undefined : '4 4'}
              points={rPoints}
            />

            {/* Nodes */}
            {stages.map((stage, idx) => {
              const cx = xCoords[idx];
              const qVal = qValues[idx];
              const rVal = rValues[idx];
              const active = Boolean(stage.actual);
              return (
                <g key={stage.key} opacity={active || !hasLiveRuns ? 1 : 0.4}>
                  <circle
                    cx={cx}
                    cy={toY(qVal)}
                    r="4.5"
                    fill="#0b111e"
                    stroke="#38bdf8"
                    strokeWidth="2.2"
                  />
                  <text
                    x={cx}
                    y={toY(qVal) - 8}
                    textAnchor="middle"
                    fill="#7dd3fc"
                    fontSize="10"
                    fontFamily="monospace"
                  >
                    {qVal}Q
                  </text>

                  <circle
                    cx={cx}
                    cy={toY(rVal)}
                    r="3.8"
                    fill="#0b111e"
                    stroke="#34d399"
                    strokeWidth="2"
                  />
                  <text
                    x={cx}
                    y="102"
                    textAnchor="middle"
                    fill="#94a3b8"
                    fontSize="10"
                  >
                    Portal {idx + 1}
                  </text>
                </g>
              );
            })}
          </svg>
        </div>

        {/* Portal Breakdown Cards */}
        <div className="portal-stage-grid">
          {stages.map((stage) => {
            const actual = stage.actual;
            return (
              <div
                key={stage.key}
                className={`stage-card ${actual ? 'completed' : 'preview'}`}
              >
                <div className="stage-top">
                  <span className="stage-name">{stage.label}</span>
                  <span className={`stage-status ${actual ? 'live' : 'pending'}`}>
                    {actual ? 'Done' : 'Pending'}
                  </span>
                </div>
                <div className="stage-metrics">
                  <div className="stage-row">
                    <span>Questions</span>
                    <span style={{ color: '#38bdf8' }}>
                      {actual ? actual.human_questions : `~${stage.previewQuestions}`}
                    </span>
                  </div>
                  <div className="stage-row">
                    <span>Rejections</span>
                    <span style={{ color: '#f59e0b' }}>
                      {actual ? actual.rejections : `~${stage.previewRejections}`}
                    </span>
                  </div>
                  <div className="stage-row">
                    <span>Time Saved</span>
                    <span style={{ color: '#34d399' }}>
                      {actual ? `${actual.seconds_saved}s` : '—'}
                    </span>
                  </div>
                  <div className="stage-row">
                    <span>Mapped</span>
                    <span>{actual ? actual.fields_mapped : '—'}</span>
                  </div>
                </div>
              </div>
            );
          })}
        </div>

        {/* Monthly Ops Savings */}
        <div className="roi-banner" data-testid="monthly-ops-savings">
          <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
            <Zap size={16} style={{ color: '#34d399' }} />
            <div>
              <div style={{ fontSize: '0.78rem', fontWeight: 600 }}>
                Estimated Monthly Ops Savings
              </div>
              <div style={{ fontSize: '0.7rem', color: '#94a3b8' }}>
                Manual ops analyst baseline vs. autonomous Hindsight agent
              </div>
            </div>
          </div>

          <div className="roi-comparison">
            <span className="roi-human">₹35,000/mo</span>
            <span style={{ color: '#64748b' }}>&rarr;</span>
            <span className="roi-ai">$200/mo VendorSync AI</span>
          </div>
        </div>
      </div>
    </section>
  );
}
