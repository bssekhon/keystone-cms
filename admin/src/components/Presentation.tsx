import { FormPreview } from './FormDesigner';
import { ReactNode, useEffect, useState } from 'react';
import { api, LayoutDefinition, LayoutMeta } from '../api';
import { useAction, useApp } from '../ui';
import type { ItemCtx } from './ItemView';
import { PersonalizeDialog, personalizationSummary } from './Personalize';
import { toHtml } from './RichTextEditor';
import { AliasesPanel } from './Aliases';

// ---------------------------------------------------------------- layout metadata + rules
let metaPromise: Promise<LayoutMeta> | null = null;
export const loadLayoutMeta = (refresh = false) => (refresh || !metaPromise ? (metaPromise = api.layoutMeta()) : metaPromise);

export function useLayoutMeta() {
  const [meta, setMeta] = useState<LayoutMeta | null>(null);
  useEffect(() => { loadLayoutMeta(true).then(setMeta).catch(() => setMeta({ renderings: [], placeholders: [], layouts: ['Main Layout'] })); }, []);
  return meta;
}

export function ruleFor(meta: LayoutMeta, key: string) {
  return meta.placeholders.find(p => p.key.toLowerCase() === key.toLowerCase())
    ?? { itemId: null, key, allowed: meta.renderings.map(r => r.name), max: 0, editable: true };
}

/** Same checks the server makes, so the UI can explain a refusal before sending it. */
export function canAdd(meta: LayoutMeta, layout: LayoutDefinition, ph: string, rendering: string, movingIndex = -1): string {
  const r = ruleFor(meta, ph);
  if (!r.editable) return `The ${ph} placeholder is locked by its placeholder settings.`;
  if (!r.allowed.some(a => a.toLowerCase() === rendering.toLowerCase())) return `${rendering} isn't allowed in ${ph}. Allowed: ${r.allowed.join(', ') || 'nothing'}.`;
  const n = layout.renderings.filter((x, i) => x.placeholder === ph && i !== movingIndex).length;
  if (r.max && n >= r.max) return `${ph} holds at most ${r.max} component${r.max === 1 ? '' : 's'}.`;
  return '';
}

export const placeholdersOf = (meta: LayoutMeta, layout: LayoutDefinition) =>
  [...new Set([...meta.placeholders.map(p => p.key), ...layout.renderings.map(r => r.placeholder)])];

// ---------------------------------------------------------------- the rendered site (preview)

export function SiteComponent({ c, route, onGo }: { c: any; route: any; onGo?: (url: string) => void }): ReactNode {
  const f = c.fields;
  const page = route.fields;
  switch (c.componentName) {
    case 'Navigation':
      return <div className="nav"><b>{f?.siteName}</b>{(f?.items ?? []).filter((i: any) => !i.isHome).map((i: any) =>
        <a key={i.url} onClick={() => onGo?.(i.url)}>{i.title}</a>)}</div>;
    case 'Hero':
      if (!f) return <div className="miss">Hero: no content selected{c.dataSourceMissing ? ' (the item was deleted or isn\'t in this language)' : ''}.</div>;
      return <section className="hero">{page.HeroImage?.value?.src && <img src={page.HeroImage.value.src.replace(/^https?:\/\/[^/]+/, '') .replace('/-/media/', '/api/cm/media/')} alt="" />}
        <h2>{f.Heading?.value}</h2><p>{f.Subheading?.value}</p>{f.CtaText?.value && <span className="cta">{f.CtaText.value}</span>}</section>;
    case 'RichText':
      // Links in the preview: site pages open in the preview, other addresses in a new tab (never inside the admin).
      return <article className="rt"><h1>{page.Title?.value}</h1><div dangerouslySetInnerHTML={{ __html: toHtml(page.Body?.value ?? '') }} onClick={e => {
        const a = (e.target as Element).closest('a');
        if (!a) return;
        e.preventDefault();
        const href = a.getAttribute('href') ?? '';
        if (href.startsWith('/') && !href.startsWith('//')) onGo?.(href.split('#')[0]);
        else if (!href.startsWith('#')) window.open(href, '_blank', 'noopener');
      }} /></article>;
    case 'CardList':
      return (f?.cards?.length ?? 0) === 0 ? null : <div className="cards">{f.cards.map((k: any) =>
        <div className="card" key={k.itemId} onClick={() => onGo?.(k.url)}><h4>{k.title}</h4><small>{k.description}</small></div>)}</div>;
    case 'Form':
      if (!f) return <div className="miss">Form: no form selected{c.dataSourceMissing ? ' (the form was deleted or isn\'t in this language)' : ''}.</div>;
      return <FormPreview fields={f.fields ?? []} submitText={f.submitText} />;
    case 'ArticleMeta':
      return <p className="meta">By {page.Author?.value}{page.PublishDate?.value ? ' · ' + page.PublishDate.value : ''}</p>;
    default:
      return <div className="miss">No preview for {c.componentName}.</div>;
  }
}

function useRender(id: string, version: number | null) {
  const { lang, db } = useApp();
  const [json, setJson] = useState<any>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    let live = true;
    setJson(null); setError(null);
    api.render(id, lang, db, db === 'master' ? version : null).then(j => live && setJson(j)).catch(e => live && setError(e.message));
    return () => { live = false; };
  }, [id, lang, db, version]);
  return { json, error };
}

// ---------------------------------------------------------------- device width (shared by Preview and the Experience Editor)
export const DEVICES: [string, string][] = [['100%', 'Desktop'], ['768px', 'Tablet'], ['390px', 'Phone']];
/** The chosen device width, remembered in this browser and shared between Preview and the Experience Editor. */
export function useDevice(): [string, (w: string) => void] {
  const [device, setDevice] = useState(() => {
    const saved = localStorage.getItem('keystone:device');
    return DEVICES.some(([w]) => w === saved) ? saved! : '100%';
  });
  return [device, (w: string) => { setDevice(w); localStorage.setItem('keystone:device', w); }];
}
export function DeviceSwitch({ device, onChange }: { device: string; onChange: (w: string) => void }) {
  return <div className="seg dev" role="group" aria-label="Device">{DEVICES.map(([w, l]) =>
    <button key={w} className={device === w ? 'on' : ''} aria-pressed={device === w} onClick={() => onChange(w)}>{l}</button>)}</div>;
}

export function PreviewTab({ item }: ItemCtx) {
  const { db } = useApp();
  const { json, error } = useRender(item.id, item.version);
  const [device, setDevice] = useDevice();
  const route = json?.keystone?.route;
  return (
    <>
      <div className="row" style={{ marginBottom: 10, justifyContent: 'flex-end' }}><DeviceSwitch device={device} onChange={setDevice} /></div>
      <div className="banner"><span>{db === 'web' ? <>The live page, rendered from the <b>web</b> database.</> : <>Preview of version {item.version} from <b>master</b>, including unapproved changes.</>}</span>
        <span className="muted">Switch Master/Web in the top bar.</span></div>
      {error && <div className="banner red">{error}</div>}
      {route && <div className="eeframe" style={{ width: device }}><div className="site">
        {Object.entries(route.placeholders as Record<string, any[]>).map(([ph, list]) => <div key={ph}>{list.map(c => <SiteComponent key={c.uid} c={c} route={route} />)}</div>)}
        <footer>© {new Date().getFullYear()} · {json.keystone.context.language}</footer>
      </div></div>}
    </>
  );
}

export function JsonTab({ item }: ItemCtx) {
  const { lang, db, config, toast } = useApp();
  const { json, error } = useRender(item.id, item.version);
  const text = json ? JSON.stringify(json, null, 2) : '';
  return (
    <>
      <div className="row" style={{ marginBottom: 10 }}>
        <span className="muted">{db === 'web'
          ? <>Delivery: <code>GET {config.deliveryBaseUrl}/api/layout/render?item={item.route}&amp;lang={lang}</code></>
          : <>Master preview of version {item.version}. Delivery serves the web version.</>}</span>
        <button disabled={!json} onClick={() => navigator.clipboard.writeText(text).then(() => toast('Layout JSON copied.'), () => toast('Copy was blocked. Select the text instead.'))}>Copy JSON</button>
      </div>
      {error && <div className="banner red">{error}</div>}
      {json && <pre className="json">{text}</pre>}
    </>
  );
}

// ---------------------------------------------------------------- presentation details
export function PresentationTab({ item, reload }: ItemCtx) {
  const { db, toast } = useApp();
  const meta = useLayoutMeta();
  const [sources, setSources] = useState<Record<string, { id: string; name: string; path: string }[]>>({});
  const { modal } = useApp();
  const [add, setAdd] = useState({ ren: '', ph: '' });
  const { run } = useAction();
  const dsTemplates = [...new Set((meta?.renderings ?? []).map(r => r.datasourceTemplate).filter((t): t is string => !!t))].join('|');
  useEffect(() => {
    for (const t of dsTemplates.split('|').filter(Boolean))
      api.byTemplate(t).then(l => setSources(s => ({ ...s, [t]: l }))).catch(() => undefined);
  }, [dsTemplates]);
  if (!meta || !item.layout) return <p className="muted">Loading…</p>;
  const layout = item.layout;
  const ro = db === 'web' || !item.rights.write;
  const phs = placeholdersOf(meta, layout);

  const save = async (next: LayoutDefinition, ok?: string) => { if (await run(() => api.saveLayout(item.id, next), ok)) reload(); };
  const clone = (): LayoutDefinition => JSON.parse(JSON.stringify(layout));
  const move = (i: number, dir: -1 | 1) => {
    const next = clone(); const r = next.renderings;
    let k = i + dir;
    while (k >= 0 && k < r.length && r[k].placeholder !== r[i].placeholder) k += dir;
    if (k < 0 || k >= r.length) return;
    [r[i], r[k]] = [r[k], r[i]];
    save(next);
  };

  return (
    <>
      {ro && db === 'master' && <div className="banner warn">{item.readOnlyReason ?? 'Read only.'}</div>}
      <div className="row" style={{ marginBottom: 12 }}>
        <label className="muted" htmlFor="layout-select" style={{ flex: '0 0 auto' }}>Layout</label>
        <select id="layout-select" disabled={ro} value={layout.layout} onChange={e => { const n = clone(); n.layout = e.target.value; save(n, 'Layout changed.'); }}>
          {meta.layouts.map(l => <option key={l}>{l}</option>)}
        </select>
      </div>
      {phs.map(ph => {
        const rule = ruleFor(meta, ph);
        return (
          <div className="ph" key={ph}>
            <p>Placeholder: {ph}{rule.max ? ` · max ${rule.max}` : ''}{rule.editable ? '' : ' · locked'} · allows {rule.allowed.join(', ') || 'nothing'}</p>
            {layout.renderings.map((r, i) => r.placeholder !== ph ? null : (
              <div className="ren" key={r.uid}>
                <b>{r.rendering} {!rule.allowed.includes(r.rendering) && <span className="warnchip">Not allowed in {ph}</span>}</b>
                {(() => { const dst = meta.renderings.find(d => d.name === r.rendering)?.datasourceTemplate; return dst
                  ? <select disabled={ro} aria-label="Datasource" value={r.dataSource ?? ''} onChange={e => { const n = clone(); n.renderings[i].dataSource = e.target.value || null; save(n); }}>
                      <option value="">Datasource: none</option>
                      {(sources[dst] ?? []).map(h => <option key={h.id} value={h.id}>{h.path.replace('/keystone/content', '')}</option>)}
                    </select>
                  : <span className="muted">Uses page fields</span>; })()}
                <button className={r.personalization?.length ? 'pz-on' : ''} title={personalizationSummary(r.personalization) ?? 'Show different content to different visitors'}
                  onClick={() => modal(<PersonalizeDialog itemId={item.id} layout={layout} index={i} readOnly={ro}
                    datasourceTemplate={meta.renderings.find(d => d.name === r.rendering)?.datasourceTemplate ?? null}
                    onClose={() => modal(null)} onSaved={reload} />)}>
                  {r.personalization?.length ? `Personalized (${r.personalization.length})` : 'Personalize'}
                </button>
                {!ro && <><button aria-label="Move up" onClick={() => move(i, -1)}>↑</button><button aria-label="Move down" onClick={() => move(i, 1)}>↓</button>
                  <button onClick={() => { const n = clone(); n.renderings.splice(i, 1); save(n); }}>Remove</button></>}
              </div>
            ))}
          </div>
        );
      })}
      {!ro && <form className="row" onSubmit={e => {
        e.preventDefault();
        const ren = add.ren || meta.renderings[0]?.name, ph = add.ph || phs[0];
        const no = canAdd(meta, layout, ph, ren);
        if (no) { toast(no); return; }
        const n = clone(); n.renderings.push({ uid: crypto.randomUUID(), placeholder: ph, rendering: ren, dataSource: null, parameters: {} });
        save(n, `${ren} added to ${ph}.`);
      }}>
        <select aria-label="Rendering" value={add.ren} onChange={e => setAdd(a => ({ ...a, ren: e.target.value }))}>{meta.renderings.map(r => <option key={r.name}>{r.name}</option>)}</select>
        <select aria-label="Placeholder" value={add.ph} onChange={e => setAdd(a => ({ ...a, ph: e.target.value }))}>{phs.map(p => <option key={p}>{p}</option>)}</select>
        <button>Add rendering</button>
      </form>}
      <p className="muted">Layout details are shared by every language and version.</p>
      {db === 'master' && item.route && <AliasesPanel item={item} />}
    </>
  );
}
