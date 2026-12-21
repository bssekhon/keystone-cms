import { useEffect, useState } from 'react';
import { api } from '../api';
import { useApp } from '../ui';

// Mirrors Keystone.Core.Analytics.PersonalizationReport
export interface VariantStats {
  ruleId: string | null; name: string; action: string; current: boolean; visitors: number; views: number; converted: number;
  conversionRate: number; changeVsDefault: number | null; fewVisitors: boolean;
}
export interface PersonalizedRenderingStats { itemId: string; page: string; route: string | null; renderingUid: string; rendering: string; current: boolean; variants: VariantStats[] }
export interface PersonalizationReportData { from: string; to: string; goal: string; renderings: PersonalizedRenderingStats[] }

const num = (n: number) => n.toLocaleString();

/** Variant report: for the whole site, or one page (itemId). */
export function VariantReport({ from, to, tick, itemId }: { from: string; to: string; tick: number; itemId?: string }) {
  const { select } = useApp();
  const [goal, setGoal] = useState('');
  const [goals, setGoals] = useState<{ id: string; name: string }[]>([]);
  const [data, setData] = useState<PersonalizationReportData | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => { api.byTemplate('Goal').then(setGoals).catch(() => setGoals([])); }, []);
  useEffect(() => {
    let live = true;
    setError(null);
    api.analyticsPersonalization(from, to, itemId, goal || undefined).then(d => live && setData(d)).catch(e => live && setError(e.message));
    return () => { live = false; };
  }, [from, to, tick, itemId, goal]);

  if (error) return <div className="banner red">{error}</div>;
  if (!data) return <p className="muted">Loading…</p>;
  if (itemId && data.renderings.length === 0) return null;

  return (
    <section className="an-card an-pages" aria-label="Personalization variants">
      <div className="an-pages-bar">
        <h3 style={{ margin: 0 }}>Personalization</h3>
        <span className="muted small">Who saw each variant, and how many then completed</span>
        <select aria-label="Goal to measure" value={goal} onChange={e => setGoal(e.target.value)} style={{ width: 'auto' }}>
          <option value="">any active goal</option>{goals.map(g => <option key={g.id} value={g.id}>{g.name}</option>)}
        </select>
      </div>
      {data.renderings.length === 0 && <p className="muted">No personalized renderings yet. Open a page's Presentation tab and click Personalize on a rendering.</p>}
      {data.renderings.map(r => {
        const max = Math.max(1, ...r.variants.map(v => v.visitors));
        return (
          <div className="vr" key={r.itemId + r.renderingUid}>
            <div className="vr-h">
              <b>{r.rendering}</b> on{' '}
              {r.route !== null ? <button className="linkish" onClick={() => select(r.itemId)}>{r.page}</button> : <span>{r.page}</span>}
              {r.route && <small className="muted"> {r.route}</small>}
              {!r.current && <span className="chip">No rules now</span>}
            </div>
            <div className="scroll">
              <table className="an-bars an-all">
                <thead><tr><th>Variant</th><th>What it does</th><th className="num">Visitors</th><th className="num">Views</th><th className="num">Converted</th><th className="num">Conversion</th><th className="num">vs default</th></tr></thead>
                <tbody>
                  {r.variants.map(v => (
                    <tr key={v.ruleId ?? 'default'} className={v.current ? '' : 'quiet'}>
                      <td><span className="bar" style={{ width: `${(v.visitors / max) * 100}%` }} aria-hidden="true" /><span className="pg"><span>{v.ruleId ? v.name : <i>{v.name}</i>}</span></span></td>
                      <td className="trig">{v.action}</td>
                      <td className="num">{num(v.visitors)}</td>
                      <td className="num">{num(v.views)}</td>
                      <td className="num">{num(v.converted)}</td>
                      <td className="num">{v.visitors ? v.conversionRate.toFixed(1) + '%' : <span className="muted">–</span>}</td>
                      <td className="num">{v.ruleId === null ? <span className="muted">baseline</span>
                        : v.changeVsDefault === null ? <span className="muted" title={`Needs at least 30 visitors on this variant and the default, and some conversions on the default`}>too few visitors</span>
                        : <span className={'delta ' + (v.changeVsDefault > 0 ? 'up' : v.changeVsDefault < 0 ? 'down' : '')}>
                            <span aria-hidden="true">{v.changeVsDefault > 0 ? '▲ ' : v.changeVsDefault < 0 ? '▼ ' : ''}</span>{v.changeVsDefault > 0 ? '+' : ''}{v.changeVsDefault.toFixed(1)}%</span>}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </div>
        );
      })}
      <p className="muted small">Converted = visitors who completed {data.goal} after seeing the variant, the same day (visitor IDs change daily).
        "vs default" is the relative change in conversion rate; small differences on a few hundred visitors are often chance.
        Variants aren't assigned at random: they reach different kinds of visitors, so compare with care.</p>
    </section>
  );
}
