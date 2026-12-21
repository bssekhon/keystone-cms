import { useEffect, useMemo, useState } from 'react';
import { api, LayoutDefinition, LayoutTarget, PersonalizationRule, routeLabel, RuleCondition } from '../api';
import { Modal, useAction, useApp } from '../ui';
import type { VariantStats } from './VariantReport';

type Opt = { id: string; label: string };
const num = (n: number) => n.toLocaleString();
const DEVICES = ['Desktop', 'Mobile', 'Tablet'];
const DAYS = ['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun'];

/** Condition types in the order the picker shows them, with the sentence each reads as. */
const TYPES: { type: string; label: string; hint?: string }[] = [
  { type: 'campaign', label: 'arrived from campaign', hint: 'Its utm_campaign tag on this visit, or earlier today.' },
  { type: 'goal', label: 'completed goal today' },
  { type: 'pageVisited', label: 'viewed page today' },
  { type: 'referrer', label: 'came from site', hint: 'e.g. google.com, linkedin.com (subdomains count).' },
  { type: 'device', label: 'uses device' },
  { type: 'country', label: 'is in country', hint: 'Two-letter codes, e.g. CA, US. Needs the CDN country header (Keystone:Analytics:CountryHeader).' },
  { type: 'queryString', label: 'page URL has query', hint: 'name or name=value, e.g. promo=spring' },
  { type: 'dateRange', label: 'date is between' },
  { type: 'dayOfWeek', label: 'day of week is' },
  { type: 'timeOfDay', label: 'time of day is between', hint: '22:00 to 06:00 spans midnight.' },
];
const label = (t: string) => TYPES.find(x => x.type === t)?.label ?? t;

function Checks({ values, all, onChange }: { values: string[]; all: string[]; onChange: (v: string[]) => void }) {
  return <span className="pz-checks">{all.map(d => <label key={d} className="inline-check"><input type="checkbox" checked={values.includes(d)}
    onChange={e => onChange(e.target.checked ? all.filter(x => x === d || values.includes(x)) : values.filter(x => x !== d))} /> {d}</label>)}</span>;
}

function ValueEditor({ c, set, opts }: { c: RuleCondition; set: (v: string) => void; opts: Record<string, Opt[]> }) {
  const list = c.value.split(',').map(s => s.trim()).filter(Boolean);
  switch (c.type) {
    case 'device': return <Checks values={list} all={DEVICES} onChange={v => set(v.join(','))} />;
    case 'dayOfWeek': return <Checks values={list} all={DAYS} onChange={v => set(v.join(','))} />;
    case 'campaign': case 'goal': case 'pageVisited': {
      const o = opts[c.type] ?? [];
      return <select aria-label="Value" value={c.value} onChange={e => set(e.target.value)}>
        <option value="">Choose…</option>{o.map(x => <option key={x.id} value={x.id}>{x.label}</option>)}
      </select>;
    }
    case 'dateRange': {
      const [a = '', b = ''] = c.value.split('..');
      return <span className="pz-pair"><input type="date" aria-label="From" value={a} onChange={e => set(e.target.value + '..' + b)} /> and
        <input type="date" aria-label="To" value={b} onChange={e => set(a + '..' + e.target.value)} /></span>;
    }
    case 'timeOfDay': {
      const [a = '09:00', b = '17:00'] = c.value.split('-');
      return <span className="pz-pair"><input type="time" aria-label="From" value={a} onChange={e => set(e.target.value + '-' + b)} /> and
        <input type="time" aria-label="To" value={b} onChange={e => set(a + '-' + e.target.value)} /></span>;
    }
    default:
      return <input aria-label="Value" value={c.value} onChange={e => set(e.target.value)}
        placeholder={c.type === 'country' ? 'CA, US' : c.type === 'referrer' ? 'google.com' : 'promo=spring'} />;
  }
}

const defaultValue = (type: string) => type === 'device' ? 'Mobile' : type === 'dayOfWeek' ? 'Sat,Sun' : type === 'timeOfDay' ? '09:00-17:00' : '';

interface TestResult { winner: number | null; timeZone: string; rules: { matched: boolean; conditions: boolean[] }[] }

export function PersonalizeDialog({ itemId, layout, index, datasourceTemplate, readOnly, target, onClose, onSaved }: {
  itemId: string; layout: LayoutDefinition; index: number; datasourceTemplate: string | null; readOnly: boolean; target: LayoutTarget; onClose: () => void; onSaved: (version?: number | null) => void;
}) {
  const ren = layout.renderings[index];
  const [rules, setRules] = useState<PersonalizationRule[]>(() => JSON.parse(JSON.stringify(ren.personalization ?? [])));
  const [opts, setOpts] = useState<Record<string, Opt[]>>({});
  const [datasources, setDatasources] = useState<Opt[]>([]);
  const [tryOpen, setTryOpen] = useState(false);
  const [visitor, setVisitor] = useState({ device: 'Desktop', country: '', referrer: '', query: '', localTime: '', goals: [] as string[], pages: [] as string[], campaigns: [] as string[] });
  const [result, setResult] = useState<TestResult | null>(null);
  const { run, busy } = useAction();
  const { toast } = useApp();

  useEffect(() => {
    const items = (t: string) => api.byTemplate(t).then(l => l.map(i => ({ id: i.id, label: i.name }))).catch(() => [] as Opt[]);
    const today = new Date().toISOString().slice(0, 10);
    Promise.all([items('Campaign'), items('Goal'),
      api.analyticsPages(today, today).then(r => r.pages.filter(p => p.published && p.itemId).map(p => ({ id: p.itemId!, label: `${p.name} (${routeLabel(p.route)})` }))).catch(() => [] as Opt[])])
      .then(([campaign, goal, pageVisited]) => setOpts({ campaign, goal, pageVisited }));
    if (datasourceTemplate) api.byTemplate(datasourceTemplate).then(l => setDatasources(l.map(i => ({ id: i.id, label: i.path.replace(/^\/keystone\/content/, '') })))).catch(() => setDatasources([]));
  }, [datasourceTemplate]);
  useEffect(() => setResult(null), [rules]);
  // Last 30 days for each saved rule, so authors can see what a rule is doing before they change it.
  const [seen, setSeen] = useState<Record<string, VariantStats>>({});
  useEffect(() => {
    const to = new Date().toISOString().slice(0, 10);
    const from = new Date(Date.now() - 29 * 864e5).toISOString().slice(0, 10);
    api.analyticsPersonalization(from, to, itemId).then(r => {
      const mine = r.renderings.find(x => x.renderingUid.toLowerCase() === ren.uid.toLowerCase());
      setSeen(Object.fromEntries((mine?.variants ?? []).map(v => [(v.ruleId ?? 'default').toLowerCase(), v])));
    }).catch(() => setSeen({}));
  }, [itemId, ren.uid]);
  const stat = (key: string) => { const v = seen[key.toLowerCase()]; return v && v.views > 0
    ? <span className="muted small pz-stat" title="Last 30 days; converted = completed any active goal afterwards">{num(v.visitors)} visitor{v.visitors === 1 ? "" : "s"} · {v.conversionRate.toFixed(1)}% converted</span> : null; };

  const update = (i: number, f: (r: PersonalizationRule) => void) => setRules(rs => rs.map((r, k) => { if (k !== i) return r; const c = JSON.parse(JSON.stringify(r)); f(c); return c; }));
  const move = (i: number, d: -1 | 1) => setRules(rs => { const n = [...rs]; const k = i + d; if (k < 0 || k >= n.length) return rs; [n[i], n[k]] = [n[k], n[i]]; return n; });
  const addRule = () => setRules(rs => [...rs, {
    id: crypto.randomUUID(), name: `Rule ${rs.length + 1}`, match: 'all',
    conditions: [{ type: 'campaign', value: '', not: false }], action: datasourceTemplate ? 'datasource' : 'hide', dataSource: null,
  }]);
  const dsName = (id: string | null) => datasources.find(d => d.id.toLowerCase() === (id ?? '').toLowerCase())?.label ?? (id ? 'Unknown content' : 'none');
  const dirty = useMemo(() => JSON.stringify(rules) !== JSON.stringify(ren.personalization ?? []), [rules, ren.personalization]);

  let saved: number | null = null;
  const save = () => run(async () => {
    const next: LayoutDefinition = JSON.parse(JSON.stringify(layout));
    next.renderings[index].personalization = rules;
    saved = (await api.saveLayout(itemId, next, target)).version;
  }, rules.length ? `Personalization saved. Publish the page to put it live.` : 'Personalization removed. Publish the page to put it live.').then(ok => { if (ok) { onSaved(saved); onClose(); } });

  const test = () => run(async () => {
    setResult(await api.testPersonalization({ rendering: ren.rendering, rules, visitor: { ...visitor, localTime: visitor.localTime || null } }));
  });

  const toggle = (k: 'goals' | 'pages' | 'campaigns', id: string, on: boolean) => setVisitor(v => ({ ...v, [k]: on ? [...v[k], id] : v[k].filter(x => x !== id) }));

  return (
    <Modal title={`Personalize: ${ren.rendering}`} onClose={onClose}>
      <div className="pz">
        <p className="muted">Rules are tried from the top; the first that matches decides what this {ren.rendering} shows. Visitors who match none see the default.
          Visitors aren't identified: "today" conditions use the same anonymous daily ID as analytics and never match visitors who send Do Not Track.</p>
        {rules.map((r, i) => (
          <section className={'pz-rule' + (result ? (result.winner === i ? ' win' : '') : '')} key={r.id} aria-label={`Rule ${i + 1}`}>
            <div className="pz-head">
              <span className="pz-n">{i + 1}</span>
              <input aria-label="Rule name" value={r.name} disabled={readOnly} onChange={e => update(i, x => { x.name = e.target.value; })} />
              {stat(r.id)}
              {result && <span className={'chip ' + (result.rules[i]?.matched ? 'ok' : '')}>{result.winner === i ? '✓ Wins' : result.rules[i]?.matched ? '✓ Matches (an earlier rule wins)' : '✗ No match'}</span>}
              <span className="grow" />
              {!readOnly && <><button aria-label="Move rule up" disabled={i === 0} onClick={() => move(i, -1)}>↑</button>
                <button aria-label="Move rule down" disabled={i === rules.length - 1} onClick={() => move(i, 1)}>↓</button>
                <button onClick={() => setRules(rs => rs.filter((_, k) => k !== i))}>Delete</button></>}
            </div>
            <div className="pz-when">
              <b>When</b>
              <select aria-label="Match" disabled={readOnly} value={r.match} onChange={e => update(i, x => { x.match = e.target.value as 'all' | 'any'; })}>
                <option value="all">all of these are true</option><option value="any">any of these is true</option>
              </select>
            </div>
            {r.conditions.map((c, ci) => (
              <div className="pz-cond" key={ci}>
                {result && <span aria-label={result.rules[i]?.conditions[ci] ? 'true' : 'false'} className={'pz-mark ' + (result.rules[i]?.conditions[ci] ? 'ok' : 'no')}>{result.rules[i]?.conditions[ci] ? '✓' : '✗'}</span>}
                <span>the visitor</span>
                <select aria-label="Is or is not" disabled={readOnly} value={c.not ? 'not' : 'is'} onChange={e => update(i, x => { x.conditions[ci].not = e.target.value === 'not'; })}>
                  <option value="is">—</option><option value="not">NOT</option>
                </select>
                <select aria-label="Condition" disabled={readOnly} value={c.type} onChange={e => update(i, x => { x.conditions[ci] = { type: e.target.value, value: defaultValue(e.target.value), not: c.not }; })}>
                  {TYPES.map(t => <option key={t.type} value={t.type}>{t.label}</option>)}
                </select>
                <fieldset disabled={readOnly} className="pz-val"><ValueEditor c={c} opts={opts} set={v => update(i, x => { x.conditions[ci].value = v; })} /></fieldset>
                {!readOnly && <button aria-label="Remove condition" disabled={r.conditions.length === 1} onClick={() => update(i, x => { x.conditions.splice(ci, 1); })}>✕</button>}
                {TYPES.find(t => t.type === c.type)?.hint && <small className="muted pz-hint">{TYPES.find(t => t.type === c.type)!.hint}</small>}
              </div>
            ))}
            {!readOnly && r.conditions.length < 10 && <button className="linkish" onClick={() => update(i, x => { x.conditions.push({ type: 'device', value: 'Mobile', not: false }); })}>+ Add condition</button>}
            <div className="pz-then">
              <b>Then</b>
              {datasourceTemplate && <label className="inline-check"><input type="radio" name={'act' + r.id} disabled={readOnly} checked={r.action === 'datasource'} onChange={() => update(i, x => { x.action = 'datasource'; })} /> show</label>}
              {datasourceTemplate && r.action === 'datasource' && <select aria-label="Content to show" disabled={readOnly} value={r.dataSource ?? ''} onChange={e => update(i, x => { x.dataSource = e.target.value || null; })}>
                <option value="">Choose {datasourceTemplate} content…</option>{datasources.map(d => <option key={d.id} value={d.id}>{d.label}</option>)}
              </select>}
              <label className="inline-check"><input type="radio" name={'act' + r.id} disabled={readOnly} checked={r.action === 'hide'} onChange={() => update(i, x => { x.action = 'hide'; x.dataSource = null; })} /> hide this component</label>
            </div>
          </section>
        ))}
        {!readOnly && rules.length < 20 && <button onClick={addRule}>+ Add rule</button>}
        <p className={'pz-default' + (result && result.winner === null ? ' win' : '')}><b>Otherwise</b> show the default{datasourceTemplate ? `: ${dsName(ren.dataSource)}` : ''}.
          {result && result.winner === null && <span className="chip ok">✓ Shown</span>}{stat('default')}</p>

        {rules.length > 0 && <details className="pz-try" open={tryOpen} onToggle={e => setTryOpen((e.target as HTMLDetailsElement).open)}>
          <summary><b>Try it</b> <span className="muted">· see which rule a made-up visitor gets (uses the rules above, saved or not)</span></summary>
          <div className="pz-try-grid">
            <label>Device<select value={visitor.device} onChange={e => setVisitor(v => ({ ...v, device: e.target.value }))}>{DEVICES.map(d => <option key={d}>{d}</option>)}</select></label>
            <label>Country<input value={visitor.country} maxLength={2} placeholder="CA" onChange={e => setVisitor(v => ({ ...v, country: e.target.value }))} /></label>
            <label>Came from site<input value={visitor.referrer} placeholder="google.com" onChange={e => setVisitor(v => ({ ...v, referrer: e.target.value }))} /></label>
            <label>Page URL query<input value={visitor.query} placeholder="utm_campaign=winter" onChange={e => setVisitor(v => ({ ...v, query: e.target.value }))} /></label>
            <label>Date and time<input type="datetime-local" value={visitor.localTime} onChange={e => setVisitor(v => ({ ...v, localTime: e.target.value }))} /><small className="muted">Empty = now{result ? ` (${result.timeZone})` : ''}</small></label>
          </div>
          <div className="pz-try-grid">
            {([['campaigns', 'Arrived from campaign earlier today', 'campaign'], ['goals', 'Completed goals today', 'goal'], ['pages', 'Viewed pages today', 'pageVisited']] as const).map(([k, l, o]) => (
              <fieldset key={k}><legend>{l}</legend>
                {(opts[o] ?? []).map(x => <label key={x.id} className="inline-check"><input type="checkbox" checked={visitor[k].includes(x.id)} onChange={e => toggle(k, x.id, e.target.checked)} /> {x.label}</label>)}
                {(opts[o] ?? []).length === 0 && <span className="muted small">None defined</span>}
              </fieldset>))}
          </div>
          <button className="pri" disabled={busy} onClick={test}>Try it</button>
        </details>}

        <div className="acts">
          <button onClick={() => { if (!dirty || confirm('Discard your changes to these rules?')) onClose(); }}>{readOnly ? 'Close' : 'Cancel'}</button>
          {!readOnly && <button className="pri" disabled={busy || !dirty} onClick={() => { if (rules.some(r => r.action === 'datasource' && !r.dataSource)) { toast('Pick the content each rule shows, or choose Hide.'); return; } save(); }}>Save rules</button>}
        </div>
      </div>
    </Modal>
  );
}

/** Short summary for the Presentation list. */
export function personalizationSummary(rules: PersonalizationRule[] | undefined) {
  if (!rules?.length) return null;
  return `${rules.length} rule${rules.length === 1 ? '' : 's'}: ` + rules.map(r => r.name).join(', ');
}
export { label as conditionLabel };
