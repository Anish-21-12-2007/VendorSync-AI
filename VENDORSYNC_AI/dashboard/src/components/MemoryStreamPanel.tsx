import { useMemo, useState } from 'react';
import { Database, Layers, Radio, Sparkles } from 'lucide-react';
import type { MemoriesLogResponse, MemoryEvent } from '../types';

interface MemoryStreamPanelProps {
  memories: MemoriesLogResponse | null;
  backendOnline: boolean;
}

type OpFilter = 'ALL' | 'RECALL' | 'REFLECT' | 'RETAIN';

function formatTimestamp(iso: string): string {
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) {
    return iso;
  }
  return date.toLocaleTimeString([], {
    hour12: false,
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit',
  });
}

function getOpClass(op: string): string {
  const upper = op.toUpperCase();
  if (upper === 'RECALL') return 'RECALL';
  if (upper === 'REFLECT') return 'REFLECT';
  if (upper === 'RETAIN') return 'RETAIN';
  return 'RECALL';
}

export function MemoryStreamPanel({
  memories,
  backendOnline,
}: MemoryStreamPanelProps) {
  const [filter, setFilter] = useState<OpFilter>('ALL');

  const counts = memories?.counts_by_operation ?? {
    RECALL: 0,
    REFLECT: 0,
    RETAIN: 0,
  };
  const recallCount = counts.RECALL ?? 0;
  const reflectCount = counts.REFLECT ?? 0;
  const retainCount = counts.RETAIN ?? 0;
  const totalCount = memories?.total_events ?? 0;

  const orderedEvents = useMemo(() => {
    const raw = memories?.events ?? [];
    const newestFirst = [...raw].reverse();
    if (filter === 'ALL') return newestFirst;
    return newestFirst.filter((ev) => ev.operation.toUpperCase() === filter);
  }, [memories?.events, filter]);

  return (
    <section className="panel stream-panel" data-testid="memory-stream-panel">
      <div className="panel-header">
        <div className="panel-title-wrap">
          <div className="panel-icon">
            <Radio size={16} />
          </div>
          <div>
            <h2 className="panel-title">Live Hindsight Memory Stream</h2>
            <p className="panel-subtitle">
              Real-time RECALL, REFLECT, and RETAIN operations across semantic layers
            </p>
          </div>
        </div>

        <div className="op-pills-row" role="group" aria-label="Memory operation counts">
          <button
            type="button"
            className={`op-pill ${filter === 'ALL' ? 'active-all' : ''}`}
            onClick={() => setFilter('ALL')}
          >
            <span>ALL</span>
            <span className="op-pill-count">{totalCount}</span>
          </button>

          <button
            type="button"
            className="op-pill recall"
            onClick={() => setFilter(filter === 'RECALL' ? 'ALL' : 'RECALL')}
            aria-pressed={filter === 'RECALL'}
            data-testid="count-pill-recall"
          >
            <span>RECALL</span>
            <span className="op-pill-count">{recallCount}</span>
          </button>

          <button
            type="button"
            className="op-pill reflect"
            onClick={() => setFilter(filter === 'REFLECT' ? 'ALL' : 'REFLECT')}
            aria-pressed={filter === 'REFLECT'}
            data-testid="count-pill-reflect"
          >
            <span>REFLECT</span>
            <span className="op-pill-count">{reflectCount}</span>
          </button>

          <button
            type="button"
            className="op-pill retain"
            onClick={() => setFilter(filter === 'RETAIN' ? 'ALL' : 'RETAIN')}
            aria-pressed={filter === 'RETAIN'}
            data-testid="count-pill-retain"
          >
            <span>RETAIN</span>
            <span className="op-pill-count">{retainCount}</span>
          </button>
        </div>
      </div>

      <div className="stream-meta-strip">
        <span className="mono">
          Bank: {memories?.bank_id ?? 'awaiting-connection'} &middot; Mode:{' '}
          {memories?.hindsight_mode ?? 'offline'}
        </span>
        <span>
          Showing {orderedEvents.length} of {totalCount} events (newest first)
        </span>
      </div>

      <div className="stream-feed">
        {orderedEvents.length === 0 ? (
          <div className="empty-state">
            {backendOnline ? <Sparkles size={24} /> : <Database size={24} />}
            <strong>
              {backendOnline
                ? 'No Hindsight memory events recorded yet'
                : 'Waiting for VendorSync backend'}
            </strong>
            <span style={{ fontSize: '0.78rem', maxWidth: 420 }}>
              {backendOnline
                ? 'Run an onboarding portal workflow or click Reset Demo to seed Hindsight events.'
                : 'Start the FastAPI backend to stream live RECALL, REFLECT, and RETAIN telemetry every 1.5s.'}
            </span>
          </div>
        ) : (
          orderedEvents.map((ev: MemoryEvent) => {
            const opClass = getOpClass(ev.operation);
            return (
              <article
                key={ev.id}
                className={`memory-card op-${opClass}`}
                data-testid="memory-event-card"
              >
                <div className="memory-card-top">
                  <div className="memory-badges">
                    <span className={`op-badge ${opClass}`}>{ev.operation}</span>
                    <span className="layer-badge">
                      <Layers
                        size={10}
                        style={{ display: 'inline', marginRight: 4, verticalAlign: '-1px' }}
                      />
                      {ev.layer}
                    </span>
                    {ev.portal_name && (
                      <span className="portal-badge">{ev.portal_name}</span>
                    )}
                    {ev.source && <span className="portal-badge">{ev.source}</span>}
                    <span className="mode-tag">
                      {ev.mode === 'live_cloud' ? 'live_cloud' : 'local_mirror'}
                    </span>
                  </div>
                  <time
                    className="memory-time"
                    dateTime={ev.timestamp}
                    title={ev.timestamp}
                  >
                    {formatTimestamp(ev.timestamp)}
                  </time>
                </div>

                <p className="memory-summary">{ev.result_summary}</p>
                <p className="memory-query">{ev.query_or_content}</p>
              </article>
            );
          })
        )}
      </div>
    </section>
  );
}
