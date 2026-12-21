import { useEffect, useRef, useState } from 'react';
import { api, ItemDetail, LayoutDefinition, LayoutMeta, RenderingRef, WF } from '../api';
import { choose, Modal, useAction, useApp } from '../ui';
import type { ItemCtx } from './ItemView';
import { RichTextEditor, toHtml } from './RichTextEditor';
import { canAdd, DeviceSwitch, placeholdersOf, ruleFor, SiteComponent, useDevice, useLayoutMeta } from './Presentation';


/**
 * Click-to-edit text bound to one field of one item. On leaving it, onSave asks whether to save; when it returns false
 * the text goes back to what it was. Enter ends single-line fields.
 */
function Editable({ value, single, locked, tag: Tag, onSave }: { value: string; single?: boolean; locked: boolean; tag: 'h1' | 'h2' | 'p' | 'span' | 'div'; onSave: (v: string) => Promise<boolean> }) {
  const ref = useRef<HTMLElement>(null);
  const [rev, setRev] = useState(0);   // a new key remounts the element, restoring the original text
  if (locked) return single ? <Tag>{value}</Tag> : <Tag>{value.split(/\n\s*\n/).map((p, i) => <p key={i}>{p}</p>)}</Tag>;
  return (
    <Tag key={rev} ref={ref as never} className="ef" contentEditable suppressContentEditableWarning spellCheck
      onKeyDown={(e: React.KeyboardEvent) => { if (single && e.key === 'Enter') { e.preventDefault(); ref.current?.blur(); } }}
      onPaste={(e: React.ClipboardEvent) => { e.preventDefault(); document.execCommand('insertText', false, e.clipboardData.getData('text/plain')); }}
      onBlur={() => {
        let text = (ref.current?.innerText ?? '').replace(/\u00a0/g, ' ');
        text = single ? text.replace(/\s*\n\s*/g, ' ').trim() : text.replace(/\n{3,}/g, '\n\n').trim();
        if (text !== value) onSave(text).then(saved => { if (!saved) setRev(n => n + 1); });
      }}>
      {single ? value : value.split(/\n\s*\n/).map((p, i) => <p key={i}>{p}</p>)}
    </Tag>
  );
}

/** Inline rich text: the formatting toolbar shows while editing; leaving the text saves it (after the usual prompt), Esc cancels. */
function RichEditable({ value, locked, onSave }: { value: string; locked: boolean; onSave: (v: string) => Promise<boolean> }) {
  const [rev, setRev] = useState(0);
  if (locked) return <div dangerouslySetInnerHTML={{ __html: toHtml(value) }} />;
  return <RichTextEditor key={rev} inline label="Body" value={value} onCommit={v => onSave(v).then(saved => { if (!saved) setRev(n => n + 1); })} />;
}

export function ExperienceEditor({ item, reload }: ItemCtx) {
  const { lang, db, me, toast, modal } = useApp();
  const meta = useLayoutMeta();
  const [json, setJson] = useState<any>(null);
  const [tick, setTick] = useState(0);
  const [sel, setSel] = useState<string | null>(null);
  const [device, setDevice] = useDevice();
  const [undo, setUndo] = useState<LayoutDefinition[]>([]);
  const [dragging, setDragging] = useState<{ ren: string; from: number } | null>(null);
  const [over, setOver] = useState<string | null>(null);
  // Component content (datasource items) has its own versions and workflow, separate from the page.
  const [pending, setPending] = useState<ItemDetail[]>([]);
  const { run } = useAction();

  useEffect(() => {
    if (db === 'web' || !item.layout) { setPending([]); return; }
    const ids = [...new Set(item.layout.renderings.map(r => r.dataSource).filter((d): d is string => !!d))];
    let live = true;
    Promise.all(ids.map(id => api.item(id, lang).catch(() => null)))
      .then(list => { if (live) setPending(list.filter((d): d is ItemDetail => !!d && d.workflow && d.version !== null
        && d.versions.find(v => v.number === d.version)?.state !== 'Approved')); });
    return () => { live = false; };
  }, [item, lang, db, tick]);

  useEffect(() => {
    if (db === 'web') return;
    api.render(item.id, lang, 'master', item.version).then(setJson).catch(e => toast(e.message));
  }, [item, lang, db, tick, toast]);

  if (db === 'web') return <div className="banner">The web database is read only. Switch to Master to edit.</div>;
  if (!item.layout || !meta || !json) return <p className="muted">Loading…</p>;
  if (item.versions.length === 0) return <div className="banner warn">This page has no version in this language. Add one on the Content tab.</div>;

  const layout = item.layout;
  const route = json.keystone.route;
  const current = item.versions.find(v => v.number === item.version)!;
  const layoutLocked = !item.rights.write;
  const fieldsLocked = layoutLocked || (item.workflow && current.state === 'AwaitingApproval' && me.role === 'Author');
  const clone = (): LayoutDefinition => JSON.parse(JSON.stringify(layout));

  const saveLayout = async (next: LayoutDefinition, ok?: string, pushUndo = true) => {
    const before = clone();
    if (await run(() => api.saveLayout(item.id, next), ok)) {
      if (pushUndo) setUndo(u => [...u.slice(-29), before]);
      reload(); setTick(t => t + 1);
      return true;
    }
    return false;
  };
  /**
   * Asks before saving an inline edit. Non-Admins editing approved (workflow) or live (no workflow) content are asked to
   * create a new version, and the change goes into it. Returns false when the edit was not saved.
   */
  const confirmAndSave = async (target: ItemDetail, name: string, value: string): Promise<number | null> => {
    const cur = target.versions.find(v => v.number === target.version);
    if (!cur || target.version === null) { toast(`${target.name} has no version in this language.`); return null; }
    const latest = target.versions[target.versions.length - 1].number;
    const prot = me.role !== 'Admin' && (target.workflow ? cur.state === 'Approved' : cur.number === target.publish.liveVersion);
    const ok = await choose(prot ? 'Create a new version?' : 'Save this change?',
      prot ? `Version ${cur.number} of ${target.name} is ${target.workflow ? 'approved' : 'live on the site'}, so it isn't changed directly. ` +
             `Save your change to ${name} in a new version ${latest + 1}${target.workflow ? ' (a draft)' : ''}?`
           : `Save your change to ${name} on ${target.name}?`,
      [{ label: prot ? 'Create version and save' : 'Save', value: true, primary: true }]);
    if (!ok) return null;
    let nv: number | null = null;
    await run(async () => {
      let into = target.version!;
      if (prot) {
        into = (await api.addVersion(target.id, lang, false)).version;
        if (cur.number !== latest) await api.restoreVersion(target.id, lang, cur.number);
      }
      nv = (await api.saveFields(target.id, lang, into, { [name]: value })).version;
    });
    return nv;
  };
  const savePageField = async (name: string, value: string) => {
    const nv = await confirmAndSave(item, name, value);
    if (nv === null) return false;
    if (nv !== item.version) toast(`Version ${nv} of ${item.name} created as a draft. The approved version stays live until this one is approved.`);
    reload(nv);
    return true;
  };
  const saveDsField = async (dsId: string, name: string, value: string) => {
    let ds: ItemDetail | null = null;
    await run(async () => { ds = await api.item(dsId, lang); });
    if (!ds) return false;
    const before = (ds as ItemDetail).version;
    const nv = await confirmAndSave(ds, name, value);
    if (nv === null) return false;
    if (nv !== before) toast(`${(ds as ItemDetail).name}: version ${nv} created as a draft.`);
    setTick(t => t + 1);
    return true;
  };

  const addRendering = async (ph: string, at: number, ren: string) => {
    const no = canAdd(meta, layout, ph, ren);
    if (no) { toast(no); return; }
    const next = clone();
    const r: RenderingRef = { uid: crypto.randomUUID(), placeholder: ph, rendering: ren, dataSource: null, parameters: {} };
    next.renderings.splice(at, 0, r);
    if (await saveLayout(next, `${ren} added to ${ph}.`)) {
      setSel(r.uid);
      if (meta.renderings.find(d => d.name === ren)?.datasourceTemplate) modal(<DatasourceDialog item={item} layout={next} index={at} onClose={() => modal(null)} onSaved={() => { modal(null); reload(); setTick(t => t + 1); }} />);
    }
  };
  const moveTo = (from: number, ph: string, at: number) => {
    const next = clone(); const r = next.renderings;
    if (r[from].placeholder !== ph) { const no = canAdd(meta, layout, ph, r[from].rendering, from); if (no) { toast(no); return; } }
    const [x] = r.splice(from, 1);
    if (from < at) at--;
    x.placeholder = ph;
    r.splice(at, 0, x);
    setSel(x.uid);
    saveLayout(next, `${x.rendering} moved to ${ph}.`);
  };
  const step = (i: number, dir: -1 | 1) => {
    const r = layout.renderings, ph = r[i].placeholder;
    let k = i + dir;
    while (k >= 0 && k < r.length && r[k].placeholder !== ph) k += dir;
    if (k >= 0 && k < r.length) {
      const next = clone(); [next.renderings[i], next.renderings[k]] = [next.renderings[k], next.renderings[i]]; saveLayout(next); return;
    }
    const phs = placeholdersOf(meta, layout), np = phs[phs.indexOf(ph) + dir];
    if (!np) return;
    const idx = r.map((y, j) => y.placeholder === np ? j : -1).filter(j => j >= 0);
    moveTo(i, np, dir < 0 ? (idx.length ? idx[idx.length - 1] + 1 : r.length) : (idx.length ? idx[0] : r.length));
  };

  const dropZone = (ph: string, at: number) => {
    const key = ph + '|' + at;
    const bad = dragging && (dragging.from < 0 || layout.renderings[dragging.from]?.placeholder !== ph) && !!canAdd(meta, layout, ph, dragging.ren, dragging.from);
    if (layoutLocked || !ruleFor(meta, ph).editable || bad) return null;
    return <div key={'d' + key} className={'drop' + (over === key ? ' over' : '')}
      onDragOver={e => { e.preventDefault(); setOver(key); }} onDragLeave={() => setOver(o => o === key ? null : o)}
      onDrop={e => {
        e.preventDefault(); setOver(null); setDragging(null);
        const data = e.dataTransfer.getData('text/plain');
        if (data.startsWith('n:')) addRendering(ph, at, data.slice(2)); else if (data.startsWith('m:')) moveTo(Number(data.slice(2)), ph, at);
      }} />;
  };

  const component = (r: RenderingRef, i: number) => {
    const c = (route.placeholders[r.placeholder] as any[] | undefined)?.find(x => x.uid === r.uid) ?? { componentName: r.rendering.replace(/ /g, ''), uid: r.uid };
    const allowed = ruleFor(meta, r.placeholder).allowed.includes(r.rendering);
    const canEditLayout = !layoutLocked && ruleFor(meta, r.placeholder).editable;
    const page = route.fields;
    let body: React.ReactNode;
    if (c.componentName === 'RichText') body = <article className="rt">
      <Editable tag="h1" single value={page.Title?.value ?? ''} locked={fieldsLocked} onSave={v => savePageField('Title', v)} />
      <RichEditable value={page.Body?.value ?? ''} locked={fieldsLocked} onSave={v => savePageField('Body', v)} /></article>;
    else if (c.componentName === 'ArticleMeta') body = <p className="meta">By <Editable tag="span" single value={page.Author?.value ?? ''} locked={fieldsLocked} onSave={v => savePageField('Author', v)} />
      {page.PublishDate?.value ? ' · ' + page.PublishDate.value : ''}</p>;
    else if (c.componentName === 'Hero' && c.fields && r.dataSource) {
      const f = c.fields, ds = r.dataSource;
      body = <section className="hero">{page.HeroImage?.value?.src && <img src={page.HeroImage.value.src.replace(/^https?:\/\/[^/]+/, '').replace('/-/media/', '/api/cm/media/')} alt="" />}
        <Editable tag="h2" single value={f.Heading?.value ?? ''} locked={layoutLocked} onSave={v => saveDsField(ds, 'Heading', v)} />
        <Editable tag="p" single value={f.Subheading?.value ?? ''} locked={layoutLocked} onSave={v => saveDsField(ds, 'Subheading', v)} />
        <span className="cta"><Editable tag="span" single value={f.CtaText?.value ?? ''} locked={layoutLocked} onSave={v => saveDsField(ds, 'CtaText', v)} /></span></section>;
    } else body = <SiteComponent c={c} route={route} />;
    return (
      <div key={r.uid} className={'chrome' + (sel === r.uid ? ' on' : '')} onClick={() => setSel(r.uid)}>
        <div className="ctb">
          <b draggable={canEditLayout} title={canEditLayout ? 'Drag to move' : undefined}
            onDragStart={e => { e.dataTransfer.setData('text/plain', 'm:' + i); e.dataTransfer.effectAllowed = 'move'; setDragging({ ren: r.rendering, from: i }); }}
            onDragEnd={() => setDragging(null)}>{canEditLayout ? '⠿ ' : ''}{r.rendering}</b>
          {!allowed && <span className="warnchip">Not allowed in {r.placeholder}</span>}
          <span className="gap" />
          {canEditLayout && <>
            <button aria-label="Move up" onClick={e => { e.stopPropagation(); step(i, -1); }}>↑</button>
            <button aria-label="Move down" onClick={e => { e.stopPropagation(); step(i, 1); }}>↓</button>
            {meta.renderings.find(d => d.name === r.rendering)?.datasourceTemplate && <button onClick={e => { e.stopPropagation();
              modal(<DatasourceDialog item={item} layout={layout} index={i} onClose={() => modal(null)} onSaved={() => { modal(null); reload(); setTick(t => t + 1); }} />); }}>Content</button>}
            <button onClick={e => { e.stopPropagation(); const n = clone(); n.renderings.splice(i, 1); saveLayout(n, `${r.rendering} removed.`); }}>Remove</button>
          </>}
        </div>
        {body}
      </div>
    );
  };

  const placeholder = (ph: string) => {
    const rule = ruleFor(meta, ph);
    const list = layout.renderings.map((r, i) => [r, i] as const).filter(([r]) => r.placeholder === ph);
    const end = list.length ? list[list.length - 1][1] + 1 : layout.renderings.length;
    const can = !layoutLocked && rule.editable;
    const full = rule.max > 0 && list.length >= rule.max;
    return (
      <div key={ph} className={'eph' + (rule.editable ? '' : ' locked')}>
        <span className="phl">{ph}{rule.max ? ` · ${list.length}/${rule.max}` : ''}{rule.editable ? '' : ' · locked'}</span>
        {list.flatMap(([r, i]) => [dropZone(ph, i), component(r, i)])}
        {dropZone(ph, end)}
        {can && !full && <button className="addph" onClick={() => modal(<AddDialog meta={meta} ph={ph} onClose={() => modal(null)} onPick={ren => { modal(null); addRendering(ph, end, ren); }} />)}>+ Add component to {ph}</button>}
        {can && full && <p className="phmsg">{ph} is full ({rule.max} max)</p>}
        {!rule.editable && <p className="phmsg">Locked by placeholder settings</p>}
      </div>
    );
  };

  return (
    <div className={dragging ? 'dragging' : ''}>
      <div className={'banner' + (fieldsLocked ? ' warn' : '')}>
        <span>{layoutLocked ? (item.readOnlyReason ?? 'Read only.') : fieldsLocked ? 'Text is locked while this version awaits approval; you can still change components.'
          : `Editing v${item.version} in place. Click text to edit it, select a component for its toolbar, and drag components by ⠿ or drag new ones in.`}</span>
      </div>
      {pending.length > 0 && <div className="banner warn">
        <span>Component content waiting for approval. It isn't published until it's approved, even when the page is.</span>
        <ul className="pending">
          {pending.map(d => {
            const state = d.versions.find(v => v.number === d.version)!.state;
            const act = (action: string) => run(() => api.workflow(d.id, lang, d.version!, action),
              `${d.name} v${d.version}: ${action === 'submit' ? 'submitted for approval' : action === 'approve' ? 'approved. Publish the page with "Include related items" to make it live' : 'rejected'}.`)
              .then(ok => { if (ok) setTick(t => t + 1); });
            return <li key={d.id}>
              <b>{d.name}</b> v{d.version} · <span className={'chip ' + state}>{WF[state]}</span>
              {state === 'Draft' && me.role !== 'Approver' && d.rights.write && <button onClick={() => act('submit')}>Submit for approval</button>}
              {state === 'AwaitingApproval' && me.role !== 'Author' && <><button className="pri" onClick={() => act('approve')}>Approve</button><button onClick={() => act('reject')}>Reject</button></>}
            </li>;
          })}
        </ul>
      </div>}
      <div className="eetools">
        {!layoutLocked && <><span className="muted">Components</span>
          {meta.renderings.map(r => <span key={r.name} className="tool" draggable role="button" tabIndex={0} title="Drag onto the page, or click to add where it's allowed"
            onDragStart={e => { e.dataTransfer.setData('text/plain', 'n:' + r.name); setDragging({ ren: r.name, from: -1 }); }} onDragEnd={() => setDragging(null)}
            onClick={() => {
              const ph = placeholdersOf(meta, layout).slice().reverse().find(p => !canAdd(meta, layout, p, r.name));
              if (!ph) { toast(`No placeholder on this page accepts ${r.name} right now.`); return; }
              const idx = layout.renderings.map((x, j) => x.placeholder === ph ? j + 1 : 0).filter(Boolean);
              addRendering(ph, idx.length ? idx[idx.length - 1] : layout.renderings.length, r.name);
            }}
            onKeyDown={e => { if (e.key === 'Enter') (e.target as HTMLElement).click(); }}>{r.name}</span>)}</>}
        <span className="gap" />
        <DeviceSwitch device={device} onChange={setDevice} />
        {!layoutLocked && <button disabled={undo.length === 0} onClick={async () => {
          const prev = undo[undo.length - 1];
          if (await saveLayout(prev, 'Layout change undone.', false)) setUndo(u => u.slice(0, -1));
        }}>Undo</button>}
      </div>
      <div className="eeframe" style={{ width: device }}>
        <div className="site ee">{placeholdersOf(meta, layout).map(placeholder)}<footer>© {new Date().getFullYear()} · {lang}</footer></div>
      </div>
    </div>
  );
}

function AddDialog({ meta, ph, onPick, onClose }: { meta: LayoutMeta; ph: string; onPick: (r: string) => void; onClose: () => void }) {
  const allowed = ruleFor(meta, ph).allowed;
  const [ren, setRen] = useState(allowed[0] ?? '');
  return (
    <Modal title="Add component" onClose={onClose}>
      <p className="muted">Placeholder: {ph}</p>
      <form onSubmit={e => { e.preventDefault(); if (ren) onPick(ren); }}>
        <fieldset><legend>Renderings allowed here</legend>
          {allowed.map(r => <label key={r}><input type="radio" name="ren" checked={ren === r} onChange={() => setRen(r)} /> {r}
            {meta.renderings.find(d => d.name === r)?.datasourceTemplate && <span className="muted">· needs content</span>}</label>)}
          {allowed.length === 0 && <p className="muted">Nothing is allowed here.</p>}
        </fieldset>
        <div className="acts"><button type="button" onClick={onClose}>Cancel</button><button className="pri" disabled={!ren}>Add</button></div>
      </form>
    </Modal>
  );
}

function DatasourceDialog({ item, layout, index, onSaved, onClose }: { item: ItemCtx['item']; layout: LayoutDefinition; index: number; onSaved: () => void; onClose: () => void }) {
  const { lang, config } = useApp();
  const meta = useLayoutMeta();
  const r = layout.renderings[index];
  // The rendering's datasource template decides what can be picked and where new content goes.
  const template = meta?.renderings.find(d => d.name === r?.rendering)?.datasourceTemplate ?? 'Hero';
  const isForm = template === 'Form';
  const [options, setOptions] = useState<{ id: string; name: string; path: string }[]>([]);
  const [choice, setChoice] = useState<string>(r?.dataSource ?? 'new');
  const [name, setName] = useState('');
  const { run, busy } = useAction();
  useEffect(() => {
    setName(isForm ? `${item.name} form` : `${item.name} ${template}`);
    api.byTemplate(template).then(setOptions).catch(() => setOptions([]));
  }, [template, isForm, item.name]);
  if (!r) return null;
  return (
    <Modal title={`Content for ${r.rendering}`} onClose={onClose}>
      <form onSubmit={e => {
        e.preventDefault();
        run(async () => {
          let id = choice;
          if (choice === 'new') {
            let parentId: string;
            if (isForm) {
              if (!config.formsRootId) throw new Error('There is no /keystone/forms folder.');
              parentId = config.formsRootId;
            } else {
              const folders = await api.byTemplate('Folder');
              const data = folders.find(f => f.path.toLowerCase() === (config.siteRoot + '/Data').toLowerCase());
              if (!data) throw new Error(`Create a Data folder under ${config.siteRoot} first.`);
              parentId = data.id;
            }
            const folder = await api.item(parentId, lang);
            const opt = folder.insertOptions.find(o => o.name === template);
            if (!opt) throw new Error(`${folder.name} has no ${template} insert option.`);
            id = (await api.create(parentId, opt.id, name, lang)).id;
          }
          const next: LayoutDefinition = JSON.parse(JSON.stringify(layout));
          next.renderings[index].dataSource = id;
          await api.saveLayout(item.id, next);
          onSaved();
        }, choice === 'new' ? (isForm ? `${name} created. Open it in the tree to design it on the Form Designer tab, then publish it.` : `${name} created. Click its heading to edit it.`) : 'Content updated.');
      }}>
        <fieldset><legend>Use existing content</legend>
          {options.map(o => <label key={o.id}><input type="radio" name="ds" checked={choice === o.id} onChange={() => setChoice(o.id)} /> {o.path.replace('/keystone/content', '').replace('/keystone/forms/', '')}</label>)}
          <label><input type="radio" name="ds" checked={choice === 'new'} onChange={() => setChoice('new')} /> {isForm ? 'Create a new form' : 'Create new content'}</label>
        </fieldset>
        {choice === 'new' && <><label className="muted" htmlFor="ds-name">Name for new content</label><input id="ds-name" value={name} onChange={e => setName(e.target.value)} required /></>}
        <div className="acts"><button type="button" onClick={onClose}>Cancel</button><button className="pri" disabled={busy}>Save</button></div>
      </form>
    </Modal>
  );
}
