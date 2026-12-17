import { Building2, ExternalLink } from 'lucide-react';
import { useEffect, useState } from 'react';
import { API_BASE, PORTALS_URL } from '../services';

const PORTAL_LINKS = [
  {
    name: 'Portal 1',
    subtitle: 'Apex Corp',
    url: PORTALS_URL + '/portal-1',
  },
  {
    name: 'Portal 2',
    subtitle: 'NovaTech Hub',
    url: PORTALS_URL + '/portal-2',
  },
  {
    name: 'Portal 3',
    subtitle: 'Vertex Global',
    url: PORTALS_URL + '/portal-3',
  },
];

export function CompanyDossierPanel() {
  const [profile, setProfile] = useState<Record<string, unknown>>({});
  useEffect(() => {
    const controller = new AbortController();
    const update = async () => {
      try {
        const res = await fetch(API_BASE + '/api/dossier', {signal: controller.signal});
        if (res.ok) setProfile((await res.json()).facts);
      } catch { /* The parent displays the connection status. */ }
    };
    void update();
    const timer = window.setInterval(update, 2000);
    return () => { window.clearInterval(timer); controller.abort(); };
  }, []);
  const fields = Object.entries(profile).map(([key, value]) => ({
    label: key.replaceAll('_', ' '), value: String(value), mono: false
  }));

  return (
    <section className="panel" data-testid="company-dossier-panel">
      <div className="panel-header">
        <div className="panel-title-wrap">
          <div
            className="panel-icon"
            style={{
              background: 'rgba(167, 139, 250, 0.12)',
              borderColor: 'rgba(167, 139, 250, 0.28)',
              color: '#a78bfa',
            }}
          >
            <Building2 size={16} />
          </div>
          <div>
            <h2 className="panel-title">Company Dossier Snapshot</h2>
            <p className="panel-subtitle">
              Active supplier facts
            </p>
          </div>
        </div>
      </div>

      <div className="panel-body">
        <div className="dossier-grid">
          {fields.map((item) => (
            <div key={item.label} className="dossier-item" title={item.value}>
              <span className="dossier-label">{item.label}</span>
              <span className={`dossier-val ${item.mono ? 'mono' : ''}`}>
                {item.value}
              </span>
            </div>
          ))}
        </div>

        <div className="portal-links-row" aria-label="Target procurement portals">
          {PORTAL_LINKS.map((portal) => (
            <a
              key={portal.url}
              href={portal.url}
              target="_blank"
              rel="noopener noreferrer"
              className="portal-link-card"
            >
              <div>
                <span>{portal.name}</span>
                <span className="portal-link-sub">{portal.subtitle}</span>
              </div>
              <ExternalLink size={14} />
            </a>
          ))}
        </div>
      </div>
    </section>
  );
}
