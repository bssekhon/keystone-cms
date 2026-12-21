import { useEffect, useMemo, useState } from 'react';
import { api } from '../api';
import { useAction, useApp } from '../ui';

// ---------------------------------------------------------------------------------------------- types (mirror Keystone.Core.Analytics)
export interface GoalStats {
  id: string; name: string; description: string | null; active: boolean; points: number; triggers: string;
  completions: number; converted: number; conversionRate: number; value: number;
}
export interface GoalsReportData {
  from: string; to: string; visitors: number; completions: number; converted: number; conversionRate: number; value: number;
  goals: GoalStats[]; undefined: { name: string; completions: number }[];
}
export interface CampaignStats {
  id: string; name: string; description: string | null; tag: string; channel: string | null; start: string | null; end: string | null;
  status: 'Running' | 'Scheduled' | 'Ended' | 'Inactive';
  visitors: number; pageViews: number; goalCompletions: number; converted: number; conversionRate: number; value: number;
}
export interface CampaignsReportData { from: string; to: string; campaigns: CampaignStats[]; untracked: { tag: string; visitors: number; pageViews: number }[] }

const num = (n: number) => n.toLocaleString();
const pct = (n: number, base: number) => (base ? n.toFixed(1) + '%' : '–');

function useReport<T>(load: () => Promise<T>, deps: unknown[]) {
  const [data, setData] = useState<T | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    let live = true;
    setError(null);
    load().then(d => live && setData(d)).catch(e => live && setError(e.message));
    return () => { live = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, deps);
  return { data, error };
}

/** "New goal" / "New campaign": creates the definition item under its folder and opens it in the editor. */
function NewDefinition({ kind }: { kind: 'goal' | 'campaign' }) {
  const { config, select, lang, refreshTree } = useApp();
  const { run, busy } = useAction();
  const parent = kind === 'goal' ? config.goalsRootId : config.campaignsRootId;
  if (!parent) return null;
  const add = () => {
    const name = prompt(kind === 'goal' ? 'Name of the new goal (e.g. "Requested a quote")' : 'Name of the new campaign (e.g. "Spring launch")');
    if (!name?.trim()) return;
    run(async () => {
      const r = await api.create(parent, kind === 'goal' ? config.goalTemplateId : config.campaignTemplateId, name.trim(), lang);
      refreshTree(); select(r.id);
    }, kind === 'goal' ? 'Goal created: set its triggers and points.' : 'Campaign created: set its utm_campaign tag and dates.');
  };
  return <button className="primary" disabled={busy} onClick={add}>{kind === 'goal' ? '+ New goal' : '+ New campaign'}</button>;
}

function Stat({ label, value, note }: { label: string; value: string; note?: string }) {
  return <div className="kpi"><span className="kl">{label}</span><span className="kv">{value}</span>{note && <span className="muted small">{note}</span>}</div>;
}

// ---------------------------------------------------------------------------------------------- goals
export function GoalsSection({ from, to, tick, site }: { from: string; to: string; tick: number; site?: string }) {
  const { select } = useApp();
  const { data, error } = useReport(() => api.analyticsGoals(from, to, site), [from, to, tick, site]);
  if (error) return <div className="banner red">{error}</div>;
  if (!data) return <p className="muted">Loading…</p>;
  const max = Math.max(1, ...data.goals.map(g => g.completions));
  return (
    <>
      <div className="an-kpis">
        <Stat label="Goals completed" value={num(data.completions)} note="Active goals" />
        <Stat label="Visitors who converted" value={num(data.converted)} note={`of ${num(data.visitors)} visitors`} />
        <Stat label="Conversion rate" value={pct(data.conversionRate, data.visitors)} />
        <Stat label="Engagement value" value={num(data.value)} note="Completions × points" />
      </div>
      <section className="an-card an-pages" aria-label="Goals">
        <div className="an-pages-bar">
          <span>Goals are items under <code>/keystone/marketing/Goals</code>. A goal counts when any of its triggers happens; changes apply to past traffic too.</span>
          <span className="grow" />
          <NewDefinition kind="goal" />
        </div>
        <div className="scroll">
          <table className="an-bars an-all">
            <thead><tr><th>Goal</th><th>Triggered by</th><th className="num">Points</th><th className="num">Completions</th><th className="num">Converted</th><th className="num">Conversion</th><th className="num">Value</th></tr></thead>
            <tbody>
              {data.goals.map(g => (
                <tr key={g.id} className={g.active ? '' : 'quiet'}>
                  <td>
                    <span className="bar" style={{ width: `${(g.completions / max) * 100}%` }} aria-hidden="true" />
                    <span className="pg">
                      <button className="linkish" onClick={() => select(g.id)} title="Edit this goal">{g.name}</button>
                      {!g.active && <span className="chip">Inactive</span>}
                      {g.description && <small className="muted">{g.description}</small>}
                    </span>
                  </td>
                  <td className={'trig' + (g.triggers === 'No triggers yet' ? ' muted' : '')}>{g.triggers}</td>
                  <td className="num">{g.points}</td>
                  <td className="num">{num(g.completions)}</td>
                  <td className="num">{num(g.converted)}</td>
                  <td className="num">{pct(g.conversionRate, data.visitors)}</td>
                  <td className="num">{num(g.value)}</td>
                </tr>
              ))}
              {data.goals.length === 0 && <tr><td colSpan={7} className="muted">No goals defined yet.</td></tr>}
            </tbody>
          </table>
        </div>
        <p className="muted small">Inactive goals are shown but left out of the totals. Conversion = visitors who completed the goal ÷ all visitors.</p>
      </section>
      {data.undefined.length > 0 && (
        <section className="an-card" aria-label="Goal events without a definition">
          <h3>Goal events without a definition</h3>
          <p className="muted small">The site sent these goal names (from <code>data-ks-goal</code>, <code>keystone.track()</code> or a form no goal lists). Create a goal with the same event name to count and score them.</p>
          <table className="an-bars"><thead><tr><th>Event name</th><th className="num">Times</th></tr></thead>
            <tbody>{data.undefined.map(u => <tr key={u.name}><td><code>{u.name}</code></td><td className="num">{num(u.completions)}</td></tr>)}</tbody></table>
        </section>
      )}
    </>
  );
}

// ---------------------------------------------------------------------------------------------- campaigns
export function CampaignsSection({ from, to, tick, site }: { from: string; to: string; tick: number; site?: string }) {
  const { select } = useApp();
  const { data, error } = useReport(() => api.analyticsCampaigns(from, to, site), [from, to, tick, site]);
  const [linkFor, setLinkFor] = useState<CampaignStats | null>(null);
  if (error) return <div className="banner red">{error}</div>;
  if (!data) return <p className="muted">Loading…</p>;
  const max = Math.max(1, ...data.campaigns.map(c => c.visitors));
  return (
    <>
      <section className="an-card an-pages" aria-label="Campaigns">
        <div className="an-pages-bar">
          <span>Campaigns are items under <code>/keystone/marketing/Campaigns</code>, matched by the <code>utm_campaign</code> tag on the link a visitor arrives by.</span>
          <span className="grow" />
          <NewDefinition kind="campaign" />
        </div>
        <div className="scroll">
          <table className="an-bars an-all">
            <thead><tr><th>Campaign</th><th>Tag · channel</th><th>Status</th><th className="num">Visitors</th><th className="num">Page views</th><th className="num">Goals</th><th className="num">Conversion</th><th className="num">Value</th><th><span className="sr-only">Link</span></th></tr></thead>
            <tbody>
              {data.campaigns.map(c => (
                <tr key={c.id} className={c.status === 'Inactive' ? 'quiet' : ''}>
                  <td>
                    <span className="bar" style={{ width: `${(c.visitors / max) * 100}%` }} aria-hidden="true" />
                    <span className="pg">
                      <button className="linkish" onClick={() => select(c.id)} title="Edit this campaign">{c.name}</button>
                      {(c.start || c.end) && <small className="muted">{c.start ?? '…'} – {c.end ?? '…'}</small>}
                    </span>
                  </td>
                  <td><code>{c.tag}</code>{c.channel && <span className="muted"> · {c.channel}</span>}</td>
                  <td><span className={'chip ' + (c.status === 'Running' ? 'ok' : '')}>{c.status}</span></td>
                  <td className="num">{num(c.visitors)}</td>
                  <td className="num">{num(c.pageViews)}</td>
                  <td className="num">{num(c.goalCompletions)}</td>
                  <td className="num">{pct(c.conversionRate, c.visitors)}</td>
                  <td className="num">{num(c.value)}</td>
                  <td><button onClick={() => setLinkFor(c)}>Build link</button></td>
                </tr>
              ))}
              {data.campaigns.length === 0 && <tr><td colSpan={9} className="muted">No campaigns defined yet.</td></tr>}
            </tbody>
          </table>
        </div>
        <p className="muted small">A campaign's visitors are those who arrived with its tag; their goals count for it when completed the same day (visitor IDs change daily). Goals and value use active goals only.</p>
      </section>
      {linkFor && <LinkBuilder campaign={linkFor} onClose={() => setLinkFor(null)} />}
      {data.untracked.length > 0 && (
        <section className="an-card" aria-label="Campaign tags without a definition">
          <h3>Campaign tags without a definition</h3>
          <p className="muted small">Visitors arrived with these <code>utm_campaign</code> values, but no campaign uses them. Create a campaign with that tag to report goals and value for it.</p>
          <table className="an-bars"><thead><tr><th>utm_campaign</th><th className="num">Visitors</th><th className="num">Page views</th></tr></thead>
            <tbody>{data.untracked.map(u => <tr key={u.tag}><td><code>{u.tag}</code></td><td className="num">{num(u.visitors)}</td><td className="num">{num(u.pageViews)}</td></tr>)}</tbody></table>
        </section>
      )}
    </>
  );
}

/** Builds a tagged link to a live page for a campaign, ready to paste into an email, ad or post. */
function LinkBuilder({ campaign, onClose }: { campaign: CampaignStats; onClose: () => void }) {
  const { config, toast } = useApp();
  const [pages, setPages] = useState<{ route: string; name: string }[]>([]);
  const [route, setRoute] = useState('/');
  const [source, setSource] = useState('');
  const [medium, setMedium] = useState(campaign.channel ?? '');
  useEffect(() => {
    api.analyticsPages(campaign.end ?? new Date().toISOString().slice(0, 10), campaign.end ?? new Date().toISOString().slice(0, 10))
      .then(r => setPages(r.pages.filter(p => p.published).map(p => ({ route: p.route, name: p.name })).sort((a, b) => a.route.localeCompare(b.route))))
      .catch(() => setPages([]));
  }, [campaign.end]);
  const url = useMemo(() => {
    const u = new URL(route, config.deliveryBaseUrl.replace(/\/?$/, '/'));
    const clean = (s: string) => s.trim().toLowerCase().replace(/\s+/g, '-');
    if (clean(source)) u.searchParams.set('utm_source', clean(source));
    if (clean(medium)) u.searchParams.set('utm_medium', clean(medium));
    u.searchParams.set('utm_campaign', campaign.tag);
    return u.toString();
  }, [route, source, medium, campaign.tag, config.deliveryBaseUrl]);
  return (
    <section className="an-card linkb" aria-label={`Link builder for ${campaign.name}`}>
      <div className="an-pages-bar"><h3>Tagged link for “{campaign.name}”</h3><span className="grow" /><button onClick={onClose}>Close</button></div>
      <div className="linkb-grid">
        <label>Page<select value={route} onChange={e => setRoute(e.target.value)}>
          {pages.length === 0 && <option value="/">/</option>}
          {pages.map(p => <option key={p.route} value={p.route}>{p.name} ({p.route})</option>)}</select></label>
        <label>Source <small className="muted">utm_source: who sends it</small><input value={source} onChange={e => setSource(e.target.value)} placeholder="newsletter, linkedin, google" /></label>
        <label>Medium <small className="muted">utm_medium: what kind of channel</small><input value={medium} onChange={e => setMedium(e.target.value)} placeholder="email, social, cpc" /></label>
      </div>
      <div className="linkb-out">
        <code>{url}</code>
        <button className="primary" onClick={() => navigator.clipboard.writeText(url).then(() => toast('Link copied.'), () => toast('Copy failed: select the link and copy it.'))}>Copy link</button>
      </div>
    </section>
  );
}
