import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { api, routeLabel, SiteView } from '../api';
import { useApp } from '../ui';
import { CampaignsSection, GoalsSection } from './Marketing';
import { VariantReport } from './VariantReport';

export type Section = 'overview' | 'pages' | 'goals' | 'campaigns' | 'personalization';

// ---------------------------------------------------------------------------------------------- types (mirror Keystone.Core.Analytics)
interface Totals { visitors: number; pageViews: number; goals: number; converted: number; viewsPerVisitor: number; conversionRate: number }
interface DayPoint { day: string; visitors: number; pageViews: number; goals: number }
interface Breakdown { key: string; visitors: number; count: number; itemId?: string | null }
export interface AnalyticsReportData {
  from: string; to: string; route: string | null; totals: Totals; previous: Totals; series: DayPoint[];
  pages: Breakdown[]; referrers: Breakdown[]; campaigns: Breakdown[]; goals: Breakdown[];
  devices: Breakdown[]; browsers: Breakdown[]; operatingSystems: Breakdown[]; languages: Breakdown[]; countries: Breakdown[];
}
export interface PageRow {
  itemId: string | null; name: string; route: string; path: string | null; languages: string[]; published: boolean;
  visitors: number; pageViews: number; previousPageViews: number; goals: number; converted: number; conversionRate: number;
}
export interface PagesReportData { from: string; to: string; pages: PageRow[] }
type Metric = 'visitors' | 'pageViews' | 'goals';
const METRIC_LABEL: Record<Metric, string> = { visitors: 'Visitors', pageViews: 'Page views', goals: 'Goals completed' };

const iso = (d: Date) => d.toISOString().slice(0, 10);
const addDays = (s: string, n: number) => { const d = new Date(s + 'T00:00:00Z'); d.setUTCDate(d.getUTCDate() + n); return iso(d); };
const fmtDay = (s: string, long = false) => new Date(s + 'T00:00:00Z').toLocaleDateString([], { month: 'short', day: 'numeric', ...(long ? { weekday: 'short', year: 'numeric' } : {}), timeZone: 'UTC' });
const num = (n: number) => n.toLocaleString();

const PRESETS: [string, number][] = [['Today', 1], ['7 days', 7], ['30 days', 30], ['90 days', 90], ['12 months', 365]];

// ---------------------------------------------------------------------------------------------- top-level view
export function AnalyticsView({ section = 'overview' }: { section?: Section }) {
  return (
    <div className="panel analytics">
      <h1>Analytics</h1>
      <p className="muted">Published site traffic, without cookies. Visitors are counted per day (a person who comes back on another day counts again). Days are UTC.</p>
      <div className="tabs an-tabs" role="tablist" aria-label="Analytics sections">
        {([['overview', 'Overview', 'analytics'], ['pages', 'All pages', 'analytics/pages'], ['goals', 'Goals', 'analytics/goals'], ['campaigns', 'Campaigns', 'analytics/campaigns'], ['personalization', 'Personalization', 'analytics/personalization']] as const).map(([k, l, h]) =>
          <button key={k} role="tab" aria-selected={section === k} className={section === k ? 'on' : ''} onClick={() => { location.hash = h; }}>{l}</button>)}
      </div>
      <AnalyticsReport section={section} />
    </div>
  );
}

/** The report, for the whole site or (with itemId) one page. Section "pages" lists every page instead of the overview. */
export function AnalyticsReport({ itemId, section = 'overview' }: { itemId?: string; section?: Section }) {
  const { select } = useApp();
  const today = iso(new Date());
  const [range, setRange] = useState<{ from: string; to: string; preset: number | null }>({ from: addDays(today, -29), to: today, preset: 30 });
  const [data, setData] = useState<AnalyticsReportData | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [metric, setMetric] = useState<Metric>('visitors');
  const [tick, setTick] = useState(0);
  // Multi-site: limit the reports to one site ('' = all sites). Not on a page's own tab.
  const [sites, setSites] = useState<SiteView[]>([]);
  const [site, setSite] = useState('');
  useEffect(() => { if (!itemId) api.sites().then(setSites).catch(() => setSites([])); }, [itemId]);
  const siteArg = site || undefined;

  useEffect(() => {
    if (section !== 'overview') return;
    let live = true;
    setError(null);
    api.analytics(range.from, range.to, itemId, siteArg).then(d => live && setData(d)).catch(e => live && setError(e.message));
    return () => { live = false; };
  }, [range.from, range.to, itemId, tick, section, site]); // eslint-disable-line react-hooks/exhaustive-deps

  const preset = (days: number) => setRange({ from: addDays(today, -(days - 1)), to: today, preset: days });

  return (
    <div className="an">
      <div className="an-filters" role="group" aria-label="Date range">
        <div className="seg light">
          {PRESETS.map(([l, d]) => <button key={d} className={range.preset === d ? 'on' : ''} aria-pressed={range.preset === d} onClick={() => preset(d)}>{l}</button>)}
        </div>
        <label>From <input type="date" value={range.from} max={range.to} onChange={e => e.target.value && setRange(r => ({ ...r, from: e.target.value, preset: null }))} /></label>
        <label>To <input type="date" value={range.to} min={range.from} max={today} onChange={e => e.target.value && setRange(r => ({ ...r, to: e.target.value, preset: null }))} /></label>
        {sites.length > 1 && section !== 'personalization' && <label>Site <select value={site} onChange={e => setSite(e.target.value)}>
          <option value="">All sites</option>{sites.map(s => <option key={s.siteId} value={s.siteId}>{s.name}</option>)}</select></label>}
        <span className="grow" />
        <button onClick={() => setTick(t => t + 1)}>Refresh</button>
      </div>
      {section === 'pages' && <AllPages from={range.from} to={range.to} tick={tick} site={siteArg} />}
      {section === 'goals' && <GoalsSection from={range.from} to={range.to} tick={tick} site={siteArg} />}
      {section === 'campaigns' && <CampaignsSection from={range.from} to={range.to} tick={tick} site={siteArg} />}
      {section === 'personalization' && <VariantReport from={range.from} to={range.to} tick={tick} />}
      {section === 'overview' && error && <div className="banner red">{error}</div>}
      {section === 'overview' && !data && !error && <p className="muted">Loading…</p>}
      {section === 'overview' && data && <>
        {data.totals.pageViews === 0 && data.totals.goals === 0 && <div className="banner"><span>No visits in this range yet.
          {itemId ? ' Visits are counted once this page is published and viewed on the live site.' : ' Visits are counted on published pages of the live site (CD).'}</span></div>}
        <div className="an-kpis">
          <Kpi label="Visitors" value={data.totals.visitors} prev={data.previous.visitors} active={metric === 'visitors'} onClick={() => setMetric('visitors')} />
          <Kpi label="Page views" value={data.totals.pageViews} prev={data.previous.pageViews} active={metric === 'pageViews'} onClick={() => setMetric('pageViews')} />
          <Kpi label="Views per visitor" value={data.totals.viewsPerVisitor} prev={data.previous.viewsPerVisitor} decimals={2} />
          <Kpi label="Goals completed" value={data.totals.goals} prev={data.previous.goals} active={metric === 'goals'} onClick={() => setMetric('goals')} />
          <Kpi label="Conversion rate" value={data.totals.conversionRate} prev={data.previous.conversionRate} decimals={1} suffix="%" />
        </div>
        <TimeChart series={data.series} metric={metric} />
        <div className="an-grid">
          {!itemId && <BarTable title="Top pages" rows={data.pages.map(p => ({ ...p, key: routeLabel(p.key, siteArg) }))} keyLabel="Page" onPick={r => r.itemId && select(r.itemId)} />}
          <BarTable title="Goals" rows={data.goals} keyLabel="Goal" valueLabel="Completions" empty="No goals completed. Form submissions count automatically; add data-ks-goal to a link or call keystone.track() for others." />
          <BarTable title="Referring sites" rows={data.referrers} keyLabel="Site" empty="No referrals: visits came direct, from bookmarks, or from your own pages." />
          <BarTable title="Campaigns" rows={data.campaigns} keyLabel="Source / medium / campaign" empty="No visits with utm_ tags." />
          <BarTable title="Devices" rows={data.devices} keyLabel="Device" />
          <BarTable title="Browsers" rows={data.browsers} keyLabel="Browser" />
          <BarTable title="Operating systems" rows={data.operatingSystems} keyLabel="OS" />
          <BarTable title="Languages" rows={data.languages} keyLabel="Language" />
          {data.countries.length > 0 && <BarTable title="Countries" rows={data.countries} keyLabel="Country" />}
        </div>
        {itemId && <VariantReport from={range.from} to={range.to} tick={tick} itemId={itemId} />}
      </>}
    </div>
  );
}

// ---------------------------------------------------------------------------------------------- all pages
type SortKey = 'name' | 'visitors' | 'pageViews' | 'change' | 'goals' | 'conversionRate';
const COLS: [SortKey, string][] = [['name', 'Page'], ['visitors', 'Visitors'], ['pageViews', 'Page views'], ['change', 'Change'], ['goals', 'Goals'], ['conversionRate', 'Conversion']];
const changeOf = (r: PageRow) => (r.previousPageViews === 0 ? (r.pageViews > 0 ? Infinity : 0) : ((r.pageViews - r.previousPageViews) / r.previousPageViews) * 100);

function AllPages({ from, to, tick, site }: { from: string; to: string; tick: number; site?: string }) {
  const { select } = useApp();
  const [data, setData] = useState<PagesReportData | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [query, setQuery] = useState('');
  const [hideEmpty, setHideEmpty] = useState(false);
  const [sort, setSort] = useState<{ key: SortKey; desc: boolean }>({ key: 'pageViews', desc: true });

  useEffect(() => {
    let live = true;
    setError(null);
    api.analyticsPages(from, to, site).then(d => live && setData(d)).catch(e => live && setError(e.message));
    return () => { live = false; };
  }, [from, to, tick, site]);

  const rows = useMemo(() => {
    if (!data) return [];
    const q = query.trim().toLowerCase();
    const list = data.pages.filter(r => (!hideEmpty || r.pageViews > 0 || r.goals > 0)
      && (!q || r.name.toLowerCase().includes(q) || r.route.toLowerCase().includes(q)));
    const val = (r: PageRow) => sort.key === 'name' ? r.route : sort.key === 'change' ? changeOf(r) : r[sort.key];
    return [...list].sort((a, b) => {
      const x = val(a), y = val(b);
      const c = typeof x === 'string' ? x.localeCompare(y as string) : (x as number) - (y as number);
      return (sort.desc ? -c : c) || a.route.localeCompare(b.route);
    });
  }, [data, query, hideEmpty, sort]);

  if (error) return <div className="banner red">{error}</div>;
  if (!data) return <p className="muted">Loading…</p>;
  const max = Math.max(1, ...data.pages.map(r => r.pageViews));
  const visited = data.pages.filter(r => r.pageViews > 0).length;
  const live = data.pages.filter(r => r.published).length;

  const exportCsv = () => {
    const cell = (v: string | number) => { let s = String(v); if (/^[=+\-@\t\r]/.test(s)) s = "'" + s; return /[",\n\r]/.test(s) ? '"' + s.replace(/"/g, '""') + '"' : s; };
    const lines = [['Page', 'Route', 'Path', 'Live', 'Languages', 'Visitors', 'Page views', 'Previous page views', 'Goals', 'Conversion %'].map(cell).join(',')];
    for (const r of rows) lines.push([r.name, r.route, r.path ?? '', r.published ? 'yes' : 'no', r.languages.join(' '), r.visitors, r.pageViews, r.previousPageViews, r.goals, r.conversionRate].map(cell).join(','));
    const url = URL.createObjectURL(new Blob(['\ufeff' + lines.join('\r\n')], { type: 'text/csv;charset=utf-8' }));
    const a = Object.assign(document.createElement('a'), { href: url, download: `pages-${from}-to-${to}.csv` });
    a.click(); setTimeout(() => URL.revokeObjectURL(url), 1000);
  };

  return (
    <section className="an-card an-pages" aria-label="All pages">
      <div className="an-pages-bar">
        <span><b>{live}</b> live pages · <b>{visited}</b> visited in this range</span>
        <span className="grow" />
        <input type="search" placeholder="Filter by name or URL" aria-label="Filter pages" value={query} onChange={e => setQuery(e.target.value)} />
        <label className="row"><input type="checkbox" checked={hideEmpty} onChange={e => setHideEmpty(e.target.checked)} /> Hide pages with no visits</label>
        <button onClick={exportCsv} disabled={rows.length === 0}>Export CSV</button>
      </div>
      <div className="scroll">
        <table className="an-bars an-all">
          <thead><tr>{COLS.map(([k, l]) => (
            <th key={k} className={k === 'name' ? '' : 'num'} aria-sort={sort.key === k ? (sort.desc ? 'descending' : 'ascending') : 'none'}>
              <button className="sorter" onClick={() => setSort(s => ({ key: k, desc: s.key === k ? !s.desc : k !== 'name' }))}>
                {l}<span aria-hidden="true">{sort.key === k ? (sort.desc ? ' ▼' : ' ▲') : ''}</span>
              </button>
            </th>))}</tr></thead>
          <tbody>
            {rows.map(r => {
              const ch = changeOf(r);
              return (
                <tr key={(r.itemId ?? '') + r.route} className={r.pageViews === 0 && r.goals === 0 ? 'quiet' : ''}>
                  <td>
                    <span className="bar" style={{ width: `${(r.pageViews / max) * 100}%` }} aria-hidden="true" />
                    <span className="pg">
                      {r.itemId && r.published ? <button className="linkish" onClick={() => select(r.itemId!)} title="Open in the editor">{r.name}</button> : <span>{r.name}</span>}
                      <small className="muted">{routeLabel(r.route, site)}{r.languages.length > 1 ? ' · ' + r.languages.join(', ') : ''}</small>
                      {!r.published && <span className="chip warn">Not live</span>}
                    </span>
                  </td>
                  <td className="num">{num(r.visitors)}</td>
                  <td className="num">{num(r.pageViews)}</td>
                  <td className="num">{r.pageViews === 0 && r.previousPageViews === 0 ? <span className="muted">–</span>
                    : ch === Infinity ? <span className="delta up">New</span>
                    : <span className={'delta ' + (ch > 0 ? 'up' : ch < 0 ? 'down' : '')}><span aria-hidden="true">{ch > 0 ? '▲ ' : ch < 0 ? '▼ ' : ''}</span>{Math.abs(ch).toFixed(0)}%</span>}</td>
                  <td className="num">{num(r.goals)}</td>
                  <td className="num">{r.visitors ? r.conversionRate.toFixed(1) + '%' : <span className="muted">–</span>}</td>
                </tr>
              );
            })}
            {rows.length === 0 && <tr><td colSpan={6} className="muted">No pages match.</td></tr>}
          </tbody>
        </table>
      </div>
      <p className="muted small">Change compares page views with the same number of days just before this range. Click a column to sort.</p>
    </section>
  );
}

// ---------------------------------------------------------------------------------------------- KPI tile
function Kpi({ label, value, prev, decimals = 0, suffix = '', active, onClick }: {
  label: string; value: number; prev: number; decimals?: number; suffix?: string; active?: boolean; onClick?: () => void;
}) {
  const fmt = (n: number) => n.toLocaleString(undefined, { minimumFractionDigits: decimals, maximumFractionDigits: decimals }) + suffix;
  const change = prev === 0 ? null : ((value - prev) / prev) * 100;
  const delta = change === null
    ? <span className="muted">{value === 0 ? 'No data before' : 'New this period'}</span>
    : <span className={'delta ' + (change > 0 ? 'up' : change < 0 ? 'down' : '')}>
        <span aria-hidden="true">{change > 0 ? '▲' : change < 0 ? '▼' : '–'}</span> {Math.abs(change).toFixed(0)}% <span className="muted">vs previous {fmt(prev)}</span>
      </span>;
  const body = <><span className="kl">{label}</span><span className="kv">{fmt(value)}</span>{delta}</>;
  return onClick
    ? <button className={'kpi' + (active ? ' on' : '')} aria-pressed={active} onClick={onClick} title={`Chart ${label.toLowerCase()} by day`}>{body}</button>
    : <div className="kpi">{body}</div>;
}

// ---------------------------------------------------------------------------------------------- daily chart (one series, crosshair tooltip, table view)
function niceMax(v: number) {
  if (v <= 4) return 4;
  const p = Math.pow(10, Math.floor(Math.log10(v)));
  for (const m of [1, 2, 2.5, 5, 10]) if (m * p >= v) return m * p;
  return 10 * p;
}

function TimeChart({ series, metric }: { series: DayPoint[]; metric: Metric }) {
  const wrap = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(800);
  const [hover, setHover] = useState<number | null>(null);
  const [asTable, setAsTable] = useState(false);
  useLayoutEffect(() => {
    const el = wrap.current;
    if (!el) return;
    const ro = new ResizeObserver(([e]) => setWidth(Math.max(280, e.contentRect.width)));
    ro.observe(el);
    return () => ro.disconnect();
  }, [asTable]);

  const H = 220, L = 44, R = 12, T = 12, B = 26;
  const values = series.map(p => p[metric]);
  const max = niceMax(Math.max(...values, 0));
  const innerW = width - L - R, innerH = H - T - B;
  const x = (i: number) => L + (series.length === 1 ? innerW / 2 : (i * innerW) / (series.length - 1));
  const y = (v: number) => T + innerH - (v / max) * innerH;
  const pts = values.map((v, i) => [x(i), y(v)] as const);
  const line = pts.map(([px, py], i) => `${i ? 'L' : 'M'}${px.toFixed(1)},${py.toFixed(1)}`).join('');
  const area = series.length > 1 ? `${line}L${x(series.length - 1)},${T + innerH}L${x(0)},${T + innerH}Z` : '';
  const ticks = [0, max / 2, max];
  const labelEvery = Math.max(1, Math.ceil(series.length / Math.max(2, Math.floor(innerW / 80))));
  const showDots = series.length <= 31;

  const pick = (clientX: number) => {
    const rect = wrap.current!.getBoundingClientRect();
    const rel = clientX - rect.left - L;
    const i = series.length === 1 ? 0 : Math.round((rel / innerW) * (series.length - 1));
    setHover(Math.min(series.length - 1, Math.max(0, i)));
  };
  const total = useMemo(() => values.reduce((a, b) => a + b, 0), [values]);

  return (
    <section className="an-chart" aria-label={`${METRIC_LABEL[metric]} by day`}>
      <div className="an-chart-head">
        <h3>{METRIC_LABEL[metric]} by day</h3>
        <button className="mini" onClick={() => setAsTable(t => !t)} aria-pressed={asTable}>{asTable ? 'Show chart' : 'Show table'}</button>
      </div>
      {asTable ? (
        <div className="scroll"><table><thead><tr><th>Day (UTC)</th><th className="num">Visitors</th><th className="num">Page views</th><th className="num">Goals</th></tr></thead>
          <tbody>{[...series].reverse().map(p => <tr key={p.day}><td>{fmtDay(p.day, true)}</td><td className="num">{num(p.visitors)}</td><td className="num">{num(p.pageViews)}</td><td className="num">{num(p.goals)}</td></tr>)}</tbody></table></div>
      ) : (
        <div className="an-plot" ref={wrap} tabIndex={0} role="img"
          aria-label={`${METRIC_LABEL[metric]} by day: ${num(total)} in total. Use the arrow keys to read each day.`}
          onPointerMove={e => pick(e.clientX)} onPointerLeave={() => setHover(null)} onBlur={() => setHover(null)}
          onKeyDown={e => {
            if (e.key === 'ArrowRight' || e.key === 'ArrowLeft') {
              e.preventDefault();
              setHover(h => Math.min(series.length - 1, Math.max(0, (h ?? (e.key === 'ArrowRight' ? -1 : series.length)) + (e.key === 'ArrowRight' ? 1 : -1))));
            }
          }}>
          <svg width={width} height={H} aria-hidden="true">
            {ticks.map(t => <g key={t}>
              <line x1={L} x2={width - R} y1={y(t)} y2={y(t)} className="grid" />
              <text x={L - 8} y={y(t)} className="axis" textAnchor="end" dominantBaseline="middle">{num(Math.round(t))}</text>
            </g>)}
            {series.map((p, i) => i % labelEvery === 0 || i === series.length - 1
              ? <text key={p.day} x={x(i)} y={H - 6} className="axis" textAnchor={i === 0 ? 'start' : i === series.length - 1 ? 'end' : 'middle'}>{fmtDay(p.day)}</text> : null)}
            {area && <path d={area} className="area" />}
            <path d={line} className="line" />
            {showDots && pts.map(([px, py], i) => <circle key={i} cx={px} cy={py} r={hover === i ? 5 : 3} className="dot" />)}
            {hover !== null && <line x1={x(hover)} x2={x(hover)} y1={T} y2={T + innerH} className="cross" />}
            {hover !== null && !showDots && <circle cx={pts[hover][0]} cy={pts[hover][1]} r={5} className="dot" />}
          </svg>
          {hover !== null && <div className="an-tip" style={{ left: Math.min(Math.max(x(hover), 90), width - 90), top: 0 }} role="status">
            <b>{num(values[hover])}</b> <span className="muted">{METRIC_LABEL[metric].toLowerCase()}</span>
            <div className="muted">{fmtDay(series[hover].day, true)}</div>
          </div>}
        </div>
      )}
    </section>
  );
}

// ---------------------------------------------------------------------------------------------- breakdown table with inline bars
function BarTable({ title, rows, keyLabel, valueLabel = 'Views', empty, onPick }: {
  title: string; rows: Breakdown[]; keyLabel: string; valueLabel?: string; empty?: string; onPick?: (r: Breakdown) => void;
}) {
  const max = Math.max(1, ...rows.map(r => r.count));
  return (
    <section className="an-card">
      <h3>{title}</h3>
      {rows.length === 0 ? <p className="muted">{empty ?? 'No data in this range.'}</p> : (
        <table className="an-bars">
          <thead><tr><th>{keyLabel}</th><th className="num">Visitors</th><th className="num">{valueLabel}</th></tr></thead>
          <tbody>{rows.map(r => (
            <tr key={r.key + (r.itemId ?? '')}>
              <td>
                <span className="bar" style={{ width: `${(r.count / max) * 100}%` }} aria-hidden="true" />
                {onPick && r.itemId ? <button className="linkish" onClick={() => onPick(r)} title="Open this page in the editor">{r.key}</button> : <span className="k">{r.key}</span>}
              </td>
              <td className="num">{num(r.visitors)}</td>
              <td className="num">{num(r.count)}</td>
            </tr>
          ))}</tbody>
        </table>
      )}
    </section>
  );
}
