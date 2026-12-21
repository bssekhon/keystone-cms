import { FormPreview } from './FormDesigner';
import { ReactNode, useEffect, useState } from 'react';
import { api, DatasourceOptions, LayoutDefinition, LayoutMeta, LayoutOrigin, LayoutTarget, ParameterField, RenderingRef } from '../api';
import { Modal, useAction, useApp } from '../ui';
import type { ItemCtx } from './ItemView';
import { PersonalizeDialog, personalizationSummary } from './Personalize';
import { toHtml } from './RichTextEditor';
import { AliasesPanel } from './Aliases';

// ---------------------------------------------------------------- layout metadata + rules
let metaPromise: Promise<LayoutMeta> | null = null;
export const loadLayoutMeta = (refresh = false) => (refresh || !metaPromise ? (metaPromise = api.layoutMeta()) : metaPromise);

export function useLayoutMeta() {
  const [meta, setMeta] = useState<LayoutMeta | null>(null);
  useEffect(() => { loadLayoutMeta(true).then(setMeta).catch(() => setMeta({ renderings: [], placeholders: [], layouts: ['Main Layout'], parameters: {} })); }, []);
  return meta;
}

// Placeholders inside a component (containers) are keyed "name-{owner uid}" on the page; rules are set per name.
const NESTED = /^(.+)-\{([0-9a-fA-F-]{36})\}$/;
export const parseKey = (key: string): { name: string; owner: string | null } => {
  const m = NESTED.exec(key);
  return m ? { name: m[1], owner: m[2].toLowerCase() } : { name: key, owner: null };
};
export const nestedKey = (name: string, owner: string) => `${name}-{${owner.toLowerCase()}}`;
export const defOf = (meta: LayoutMeta, rendering: string) => meta.renderings.find(d => d.name.toLowerCase() === rendering.toLowerCase());
/** The placeholders a container component holds, as keys on this page. */
export const innerPlaceholders = (meta: LayoutMeta, r: RenderingRef) => (defOf(meta, r.rendering)?.placeholders ?? []).map(n => nestedKey(n, r.uid));

export function ruleFor(meta: LayoutMeta, key: string) {
  const name = parseKey(key).name;
  const rule = meta.placeholders.find(p => p.key.toLowerCase() === name.toLowerCase());
  return rule ? { ...rule, key } : { itemId: null, key, allowed: meta.renderings.map(r => r.name), max: 0, editable: true };
}

/** Same checks the server makes, so the UI can explain a refusal before sending it. */
export function canAdd(meta: LayoutMeta, layout: LayoutDefinition, ph: string, rendering: string, movingIndex = -1): string {
  const r = ruleFor(meta, ph);
  const label = phLabel(layout, ph);
  if (!r.editable) return `The ${label} placeholder is locked by its placeholder settings.`;
  if (!r.allowed.some(a => a.toLowerCase() === rendering.toLowerCase())) return `${rendering} isn't allowed in ${label}. Allowed: ${r.allowed.join(', ') || 'nothing'}.`;
  const n = layout.renderings.filter((x, i) => x.placeholder === ph && i !== movingIndex).length;
  if (r.max && n >= r.max) return `${label} holds at most ${r.max} component${r.max === 1 ? '' : 's'}.`;
  const owner = parseKey(ph).owner;
  if (owner && movingIndex >= 0) {
    // A container can't go inside itself (or inside something it holds).
    const moving = layout.renderings[movingIndex].uid.toLowerCase();
    for (let at: string | null = owner, i = 0; at && i < 10; i++) {
      if (at === moving) return `A component can't be put inside itself.`;
      at = parseKey(layout.renderings.find(x => x.uid.toLowerCase() === at)?.placeholder ?? '').owner;
    }
  }
  return '';
}

/** Top-level placeholders: the configured ones that aren't a container's, plus any the page uses. */
export const placeholdersOf = (meta: LayoutMeta, layout: LayoutDefinition) => {
  const nested = new Set(meta.renderings.flatMap(r => r.placeholders ?? []).map(n => n.toLowerCase()));
  return [...new Set([...meta.placeholders.map(p => p.key).filter(k => !nested.has(k.toLowerCase())),
    ...layout.renderings.map(r => r.placeholder).filter(k => !parseKey(k).owner)])];
};
/** Every placeholder in page order, a container's own placeholders right after it. */
export const allPlaceholders = (meta: LayoutMeta, layout: LayoutDefinition) => {
  const out: string[] = [];
  const walk = (key: string, depth: number) => {
    out.push(key);
    if (depth < 8) for (const r of layout.renderings.filter(x => x.placeholder === key)) for (const k of innerPlaceholders(meta, r)) walk(k, depth + 1);
  };
  placeholdersOf(meta, layout).forEach(k => walk(k, 0));
  return out;
};
/** "column-left in Columns" for nested keys. */
export const phLabel = (layout: LayoutDefinition, key: string) => {
  const { name, owner } = parseKey(key);
  if (!owner) return key;
  const o = layout.renderings.find(x => x.uid.toLowerCase() === owner);
  return `${name} in ${o?.rendering ?? 'a removed component'}`;
};
/** A component's JSON anywhere in the route (nested placeholders included). */
export function findComponent(placeholders: Record<string, any[]> | undefined, uid: string): any {
  for (const list of Object.values(placeholders ?? {}))
    for (const c of list ?? []) {
      if (String(c.uid).toLowerCase() === uid.toLowerCase()) return c;
      const inner = findComponent(c.placeholders, uid);
      if (inner) return inner;
    }
  return null;
}

/** Saves a page layout to the target (shared, or this version's final layout). Returns the version changed. */
export const saveLayoutTo = async (itemId: string, layout: LayoutDefinition, target: LayoutTarget) =>
  (await api.saveLayout(itemId, layout, target)).version;

// ---------------------------------------------------------------- the rendered site (preview)

export function SiteComponent({ c, route, onGo, renderPlaceholder }: { c: any; route: any; onGo?: (url: string) => void;
  /** The Experience Editor draws a container's placeholders itself (drop zones, toolbars). */
  renderPlaceholder?: (name: string) => ReactNode }): ReactNode {
  const f = c.fields;
  const page = route.fields;
  // A container's own placeholders come inside the component.
  const inner = (name: string) => renderPlaceholder ? renderPlaceholder(name)
    : ((c.placeholders?.[name] ?? []) as any[]).map(x => <SiteComponent key={x.uid} c={x} route={route} onGo={onGo} />);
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
    case 'TextBlock':
      if (!f) return <div className="miss">Text Block: no content selected{c.dataSourceMissing ? ' (the item was deleted or isn\'t in this language)' : ''}.</div>;
      return <div className="tb">{f.Heading?.value && <h3>{f.Heading.value}</h3>}<div dangerouslySetInnerHTML={{ __html: toHtml(f.Text?.value ?? '') }} /></div>;
    case 'Columns':
      return <div className={`cols s${['33-67', '67-33'].includes(c.params?.Split) ? c.params.Split : '50-50'}`}>
        {['column-left', 'column-right'].map(n => <div key={n}>{inner(n)}</div>)}</div>;
    case 'Section':
      return <section className={'sec ' + (['dark', 'accent'].includes(c.params?.Theme) ? c.params.Theme : 'light')}>
        {c.params?.Heading && <h2>{c.params.Heading}</h2>}{inner('section-content')}</section>;
    default:
      return c.placeholders ? <div>{Object.keys(c.placeholders).map(n => <div key={n}>{inner(n)}</div>)}</div> : <div className="miss">No preview for {c.componentName}.</div>;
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
const ORIGIN: Record<LayoutOrigin, [string, string]> = {
  template: ['From template', 'Comes from the template\'s layout. Changing it here stores a change on this page.'],
  shared: ['Shared', 'Part of this page\'s shared layout (every language and version).'],
  version: ['This version', 'Only in this version\'s final layout.'],
};

const nameCache = new Map<string, Promise<string>>();
/** A datasource's path for showing it (cached per page load). */
function DatasourceName({ id }: { id: string }) {
  const { lang } = useApp();
  const [name, setName] = useState('…');
  useEffect(() => {
    const key = id + '|' + lang;
    if (!nameCache.has(key)) nameCache.set(key, api.item(id, lang).then(d => d.path.replace(/^\/keystone\/(content|forms)\//, '')).catch(() => 'missing item'));
    nameCache.get(key)!.then(setName);
  }, [id, lang]);
  return <>{name}</>;
}

/** Typed rendering parameters: one control per field of the rendering's parameters template. */
function ParamsEditor({ fields, values, ro, onChange }: { fields: ParameterField[]; values: Record<string, string>; ro: boolean; onChange: (name: string, v: string | undefined) => void }) {
  const get = (n: string) => Object.entries(values).find(([k]) => k.toLowerCase() === n.toLowerCase())?.[1];
  return <div className="params">{fields.map(f => {
    const v = get(f.name), std = f.standardValue ?? '';
    const id = 'p-' + f.name + Math.random().toString(36).slice(2, 7);
    return <label key={f.name} htmlFor={id}><span className="muted">{f.name}</span>
      {f.type === 'checkbox'
        ? <select id={id} disabled={ro} value={v === undefined ? '' : v === '1' ? '1' : '0'} onChange={e => onChange(f.name, e.target.value === '' ? undefined : e.target.value === '1' ? '1' : '')}>
            <option value="">Default ({std === '1' ? 'yes' : 'no'})</option><option value="1">Yes</option><option value="0">No</option></select>
        : f.type === 'droplist'
        ? <select id={id} disabled={ro} value={v ?? ''} onChange={e => onChange(f.name, e.target.value || undefined)}>
            <option value="">Default{std ? ` (${std})` : ''}</option>{(f.source ?? '').split('|').filter(Boolean).map(o => <option key={o}>{o}</option>)}</select>
        : <input id={id} disabled={ro} type={f.type === 'number' ? 'number' : 'text'} defaultValue={v ?? ''} placeholder={std}
            onBlur={e => { const nv = e.target.value.trim(); if (nv !== (v ?? '')) onChange(f.name, nv || undefined); }} />}
    </label>;
  })}</div>;
}

/**
 * Edits a layout as placeholders holding renderings, containers' own placeholders nested inside them. Used for a page's
 * layout (with datasources and personalization) and a template's layout (no item: no datasources or personalization).
 */
export function LayoutEditor({ meta, layout, ro, save, origins, item, target, reload }: {
  meta: LayoutMeta; layout: LayoutDefinition; ro: boolean; save: (next: LayoutDefinition, ok?: string) => Promise<unknown>;
  origins?: Record<string, LayoutOrigin> | null; item?: ItemCtx['item']; target?: LayoutTarget; reload?: (v?: number | null) => void;
}) {
  const { toast, modal } = useApp();
  const [add, setAdd] = useState({ ren: '', ph: '' });
  const all = allPlaceholders(meta, layout);
  const clone = (): LayoutDefinition => JSON.parse(JSON.stringify(layout));
  const move = (i: number, dir: -1 | 1) => {
    const next = clone(); const r = next.renderings;
    let k = i + dir;
    while (k >= 0 && k < r.length && r[k].placeholder !== r[i].placeholder) k += dir;
    if (k < 0 || k >= r.length) return;
    [r[i], r[k]] = [r[k], r[i]];
    save(next);
  };
  const setParam = (i: number, name: string, v: string | undefined) => {
    const next = clone(); const p = next.renderings[i].parameters ?? (next.renderings[i].parameters = {});
    for (const k of Object.keys(p)) if (k.toLowerCase() === name.toLowerCase()) delete p[k];
    if (v !== undefined) p[name] = v;
    save(next, 'Parameters saved.');
  };

  const section = (ph: string, depth: number): ReactNode => {
    const rule = ruleFor(meta, ph);
    return (
      <div className={'ph' + (depth ? ' nested' : '')} key={ph}>
        <p>{depth ? '↳ ' : 'Placeholder: '}{phLabel(layout, ph)}{rule.max ? ` · max ${rule.max}` : ''}{rule.editable ? '' : ' · locked'} · allows {rule.allowed.join(', ') || 'nothing'}</p>
        {layout.renderings.map((r, i) => r.placeholder !== ph ? null : renderingRow(r, i, depth))}
      </div>
    );
  };
  const renderingRow = (r: RenderingRef, i: number, depth: number) => {
    const def = defOf(meta, r.rendering);
    const params = meta.parameters?.[def?.name ?? r.rendering];
    const origin = origins?.[r.uid.toLowerCase()] ?? origins?.[r.uid];
    const allowed = ruleFor(meta, r.placeholder).allowed.some(a => a.toLowerCase() === r.rendering.toLowerCase());
    return (
      <div className="ren" key={r.uid}>
        <b>{r.rendering} {!allowed && <span className="warnchip">Not allowed in {phLabel(layout, r.placeholder)}</span>}
          {origin && <span className={'ochip ' + origin} title={ORIGIN[origin][1]}>{ORIGIN[origin][0]}</span>}</b>
        {item && (def?.datasourceTemplate || def?.datasourceLocation)
          ? <button disabled={ro} title={def?.datasourceLocation ? `New content goes in ${def.datasourceLocation}` : undefined}
              onClick={() => modal(<DatasourceDialog item={item} layout={layout} index={i} target={target ?? { shared: true }}
                onClose={() => modal(null)} onSaved={v => { modal(null); reload?.(v); }} />)}>
              Content: {r.dataSource ? <DatasourceName id={r.dataSource} /> : 'none'}</button>
          : !def?.placeholders?.length && <span className="muted">Uses page fields</span>}
        {item && <button className={r.personalization?.length ? 'pz-on' : ''} title={personalizationSummary(r.personalization) ?? 'Show different content to different visitors'}
          onClick={() => modal(<PersonalizeDialog itemId={item.id} layout={layout} index={i} readOnly={ro} target={target ?? { shared: true }}
            datasourceTemplate={def?.datasourceTemplate ?? null} onClose={() => modal(null)} onSaved={v => reload?.(v)} />)}>
          {r.personalization?.length ? `Personalized (${r.personalization.length})` : 'Personalize'}</button>}
        {!ro && <><button aria-label="Move up" onClick={() => move(i, -1)}>↑</button><button aria-label="Move down" onClick={() => move(i, 1)}>↓</button>
          <button onClick={() => { const n = clone(); n.renderings.splice(i, 1); save(n, def?.placeholders?.length ? `${r.rendering} and what it held removed.` : `${r.rendering} removed.`); }}>Remove</button></>}
        {params && params.length > 0 && <ParamsEditor fields={params} values={r.parameters ?? {}} ro={ro} onChange={(n, v) => setParam(i, n, v)} />}
        {innerPlaceholders(meta, r).length > 0 && <div className="inner">{innerPlaceholders(meta, r).map(k => section(k, depth + 1))}</div>}
      </div>
    );
  };

  return (
    <>
      <div className="row" style={{ marginBottom: 12 }}>
        <label className="muted" htmlFor="layout-select" style={{ flex: '0 0 auto' }}>Layout</label>
        <select id="layout-select" disabled={ro} value={layout.layout} onChange={e => { const n = clone(); n.layout = e.target.value; save(n, 'Layout changed.'); }}>
          {meta.layouts.map(l => <option key={l}>{l}</option>)}
        </select>
      </div>
      {placeholdersOf(meta, layout).map(ph => section(ph, 0))}
      {!ro && <form className="row" onSubmit={e => {
        e.preventDefault();
        const ren = add.ren || meta.renderings[0]?.name, ph = add.ph && all.includes(add.ph) ? add.ph : all[0];
        const no = canAdd(meta, layout, ph, ren);
        if (no) { toast(no); return; }
        const n = clone(); n.renderings.push({ uid: crypto.randomUUID(), placeholder: ph, rendering: ren, dataSource: null, parameters: {} });
        save(n, `${ren} added to ${phLabel(layout, ph)}.`);
      }}>
        <select aria-label="Rendering" value={add.ren} onChange={e => setAdd(a => ({ ...a, ren: e.target.value }))}>{meta.renderings.map(r => <option key={r.name}>{r.name}</option>)}</select>
        <select aria-label="Placeholder" value={add.ph} onChange={e => setAdd(a => ({ ...a, ph: e.target.value }))}>{all.map(p => <option key={p} value={p}>{phLabel(layout, p)}</option>)}</select>
        <button>Add rendering</button>
      </form>}
    </>
  );
}

export function PresentationTab({ item, reload }: ItemCtx) {
  const { db, lang, toast } = useApp();
  const meta = useLayoutMeta();
  const [mode, setMode] = useState<'version' | 'shared'>('version');
  const { run } = useAction();
  if (!meta || !item.layout) return <p className="muted">Loading…</p>;
  const shared = mode === 'shared' || item.version === null || db === 'web';
  const layout = shared ? (item.sharedLayout ?? item.layout) : item.layout;
  const ro = db === 'web' || !item.rights.write;
  const target: LayoutTarget = shared ? { shared: true } : { shared: false, lang, version: item.version };

  const save = async (next: LayoutDefinition, ok?: string) => {
    let v: number | null = null;
    if (await run(async () => { v = await saveLayoutTo(item.id, next, target); }, ok)) {
      if (!shared && v !== null && v !== item.version) toast(`Version ${v} created as a draft for this change. The approved version stays live until it's approved.`);
      reload(shared ? undefined : v);
    }
  };

  return (
    <>
      {ro && db === 'master' && <div className="banner warn">{item.readOnlyReason ?? 'Read only.'}</div>}
      {db === 'master' && <div className="row" style={{ marginBottom: 10 }}>
        <div className="seg" role="group" aria-label="Which layout">
          <button className={!shared ? 'on' : ''} aria-pressed={!shared} disabled={item.version === null} onClick={() => setMode('version')}>This version (v{item.version ?? '–'})</button>
          <button className={shared ? 'on' : ''} aria-pressed={shared} onClick={() => setMode('shared')}>Shared layout</button>
        </div>
        <span className="muted">{shared
          ? 'Changes every language and version. It skips workflow and goes live with the next publish of this page.'
          : `Changes only ${lang} v${item.version}, like a field change: an approved version gets a new draft first.`}</span>
      </div>}
      <LayoutEditor meta={meta} layout={layout} ro={ro} save={save} origins={shared ? item.sharedOrigins : item.layoutOrigins} item={item} target={target} reload={reload} />
      <p className="muted">The page starts from its template's layout; only what you change here is stored on the page, so template changes still reach it.</p>
      {db === 'master' && item.route && <AliasesPanel item={item} />}
    </>
  );
}

/** Picks a rendering's datasource: items of its datasource template (its location first), or new content made in its location. */
export function DatasourceDialog({ item, layout, index, target, onSaved, onClose }: {
  item: ItemCtx['item']; layout: LayoutDefinition; index: number; target: LayoutTarget; onSaved: (version?: number | null) => void; onClose: () => void;
}) {
  const { lang } = useApp();
  const r = layout.renderings[index];
  const [opts, setOpts] = useState<DatasourceOptions | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [choice, setChoice] = useState<string>(r?.dataSource ?? '');
  const [name, setName] = useState('');
  const [filter, setFilter] = useState('');
  const { run, busy } = useAction();
  useEffect(() => {
    if (!r) return;
    api.datasources(item.id, r.rendering).then(o => {
      setOpts(o);
      setName(`${item.name} ${o.template ?? r.rendering}`);
      if (!r.dataSource && o.canCreate) setChoice('new');
    }).catch(e => setError(e.message));
  }, [item.id, item.name, r]);
  if (!r) return null;
  const shown = (opts?.items ?? []).filter(i => !filter || i.path.toLowerCase().includes(filter.toLowerCase()));
  const label = (p: string) => p.replace(/^\/keystone\/(content|forms)\//, '');
  return (
    <Modal title={`Content for ${r.rendering}`} onClose={onClose}>
      {error && <div className="banner red">{error}</div>}
      {opts && <form onSubmit={e => {
        e.preventDefault();
        let v: number | null = null;
        run(async () => {
          let id: string | null = choice || null;
          if (choice === 'new') id = (await api.createDatasource(item.id, r.rendering, name, lang)).id;
          const next: LayoutDefinition = JSON.parse(JSON.stringify(layout));
          next.renderings[index].dataSource = id;
          v = await saveLayoutTo(item.id, next, target);
        }, choice === 'new' ? `${name} created in ${label(opts.location ?? '')}. Edit its fields from the tree or the Experience Editor.` : 'Content updated.')
          .then(ok => { if (ok) onSaved(v); });
      }}>
        <p className="muted">{opts.template ? <>Uses <b>{opts.template}</b> items. </> : null}
          {opts.location ? <>Its content lives in <code>{label(opts.location)}</code>{opts.locationExists ? '' : ' (created with the first item)'}.</> : 'No datasource location is set for this rendering.'}</p>
        {opts.items.length > 8 && <input aria-label="Filter" placeholder="Filter by path" value={filter} onChange={e => setFilter(e.target.value)} />}
        <fieldset className="dslist"><legend>Use existing content</legend>
          <label><input type="radio" name="ds" checked={choice === ''} onChange={() => setChoice('')} /> None</label>
          {shown.map(o => <label key={o.id}><input type="radio" name="ds" checked={choice.toLowerCase() === o.id.toLowerCase()} onChange={() => setChoice(o.id)} /> {label(o.path)}
            {o.inLocation && <span className="ochip shared">here</span>}</label>)}
          {opts.canCreate && <label><input type="radio" name="ds" checked={choice === 'new'} onChange={() => setChoice('new')} /> Create new {opts.template} in {label(opts.location!)}</label>}
        </fieldset>
        {choice === 'new' && <><label className="muted" htmlFor="ds-name">Name for new content</label><input id="ds-name" value={name} onChange={e => setName(e.target.value)} required /></>}
        <div className="acts"><button type="button" onClick={onClose}>Cancel</button><button className="pri" disabled={busy}>Save</button></div>
      </form>}
    </Modal>
  );
}
