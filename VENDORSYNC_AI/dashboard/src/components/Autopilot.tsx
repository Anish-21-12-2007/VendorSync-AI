import { useEffect, useState } from 'react';
import { Activity, CheckCircle2, Mic, Play, Send, Square, WandSparkles } from 'lucide-react';
import './Autopilot.css';

const portals = ['Apex', 'NovaTech', 'Vertex'];
const steps = [
  ['opening_chrome', 'Chrome'], ['scraping_dom', 'DOM'], ['recalling_hindsight', 'Recall'],
  ['filling_fields', 'Fill'], ['submitting', 'Submit'], ['completed', 'Complete'],
];
type Question = { id: string; question: string; key: string; hint: string | boolean | null };
type Run = {
  active: boolean; status: string; mode: string; portal: string | null; step: string;
  voice: boolean; scrape_ms: number | null; pending: Question | null; error: string | null;
  rejection: { message: string; recovered: boolean; portal: string } | null;
  history: { portal: string; step: string }[];
  results: { portal_name: string; questions_asked: number; rejections_recovered: number }[];
};

function portalLabel(id: string | null) {
  return id ? portals[Number(id.slice(-1)) - 1] : 'Ready';
}

export function Autopilot({ api, enabled, onActive }: {
  api: string; enabled: boolean; onActive: (active: boolean) => void;
}) {
  const [run, setRun] = useState<Run>();
  const [connected, setConnected] = useState(false);
  const [voice, setVoice] = useState(false);
  const [answer, setAnswer] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const q = run?.pending;
  const active = !!run?.active;
  const disabled = active || busy || !connected || !enabled;

  useEffect(() => {
    const stream = new EventSource(api + '/api/runs/stream');
    stream.onmessage = event => {
      const snapshot: Run = JSON.parse(event.data);
      setRun(snapshot);
      onActive(snapshot.active);
      setConnected(true);
    };
    stream.onerror = () => setConnected(false);
    return () => stream.close();
  }, [api, onActive]);

  useEffect(() => { setAnswer(''); setError(''); }, [q?.id]);

  async function send(action: string, payload: object) {
    setError('');
    setBusy(true);
    try {
      const res = await fetch(api + '/api/runs/' + action, {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload), signal: AbortSignal.timeout(15000),
      });
      if (!res.ok) {
        const detail = (await res.json()).detail;
        throw new Error(typeof detail === 'string' ? detail : 'Check the submitted value.');
      }
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Request failed');
    } finally { setBusy(false); }
  }

  const submit = (value: string) => send('answer', { question_id: q?.id, answer: value.trim() });
  const history = run?.history.filter(item => item.portal === run.portal).map(item => item.step) ?? [];
  const step = run?.step ?? 'idle';
  const recovery = run?.rejection;

  return (
    <section className="panel autopilot" aria-label="Live Autopilot">
      <div className="panel-header">
        <div className="panel-title-wrap">
          <div className="panel-icon"><Activity size={17} /></div>
          <h2 className="panel-title">Live Autopilot</h2>
          <span className="pilot-state">{connected ? run?.status.replaceAll('_', ' ') : 'Connecting…'}</span>
        </div>
        <label className="voice-switch">
          <Mic size={15} /> Voice Mode <span>Kokoro af_heart + Whisper</span>
          <input type="checkbox" role="switch" checked={active ? run?.voice : voice} disabled={disabled}
            onChange={event => setVoice(event.target.checked)} />
        </label>
      </div>
      <div className="pilot-buttons">
        {portals.map((name, i) => (
          <button key={name} disabled={disabled} onClick={() => send('start', { mode: 'portal-' + (i + 1), voice })}>
            <Play size={13} /> Run Portal {i + 1} ({name})
          </button>
        ))}
        <button className="pilot-primary" disabled={disabled} onClick={() => send('start', { mode: 'full_demo', voice })}>
          <Play size={14} fill="currentColor" /> Run Full 3-Portal Demo
        </button>
        <button className="pilot-stop" disabled={!active || busy || run?.status === 'stopping'}
          onClick={() => send('stop', {})}><Square size={12} fill="currentColor" /> Stop</button>
      </div>
      <div className="pipeline">
        <strong role="status">{portalLabel(run?.portal ?? null)} · {step.replaceAll('_', ' ')}</strong>
        <ol aria-label="Execution pipeline">
          {steps.map(([id, label]) => (
            <li key={id} className={step === id && active ? 'now' : history.includes(id) ? 'seen' : ''}>
              {history.includes(id) && <CheckCircle2 size={13} />} {label}
            </li>
          ))}
        </ol>
        <span className="mono">DOM {run?.scrape_ms == null ? '—' : run.scrape_ms + ' ms'}</span>
      </div>
      <div className="pilot-notes">
        {run?.results.map(result => <span key={result.portal_name}>
          {portalLabel(result.portal_name)} · {result.questions_asked} questions · {result.rejections_recovered} recovered
        </span>)}
        {(!active || run?.mode === 'full_demo') && <span>Full demo tests NovaTech recovery with a spaced GSTIN.</span>}
      </div>
      {recovery && <div className={'pilot-message' + (recovery.recovered ? ' recovered' : '')}>
        <strong>{portalLabel(recovery.portal)} · {recovery.recovered ? 'Recovered on retry' : active ? 'Auto-recovery' : 'Unresolved'}</strong>
        {' · '}{recovery.message}
      </div>}
      {q && run?.status === 'waiting_for_human' && (
        <form className="pilot-question" key={q.id} onSubmit={event => { event.preventDefault(); void submit(answer); }}>
          <label htmlFor="hil-answer">{q.question}</label>
          <input autoFocus id="hil-answer" maxLength={4096} required autoComplete="off" placeholder="Type your answer"
            value={answer} onChange={e => setAnswer(e.target.value)} />
          {q.hint != null && <button type="button" disabled={busy || !connected} title={String(q.hint)}
            onClick={() => submit(String(q.hint))}><WandSparkles size={14} /> Use Dossier Hint</button>}
          <button className="pilot-primary" disabled={!answer.trim() || busy || !connected}><Send size={14} /> Submit answer</button>
        </form>
      )}
      {(error || run?.error) && <div className="pilot-message" role="alert">{error || run?.error}</div>}
    </section>
  );
}
