import { useEffect, useState } from 'react';
import { api, FieldValue, fmtDate, ItemDetail, langName, WF } from '../api';
import { choose, Modal, setUnsaved, useAction, useApp } from '../ui';
import type { ItemCtx } from './ItemView';
import { MediaGrid, MediaPreview, Thumb } from './MediaPreview';
import { RichTextEditor } from './RichTextEditor';

let renderingNames: Promise<string[]> | null = null;
const loadRenderingNames = () => (renderingNames ??= api.layoutMeta().then(m => m.renderings.map(r => r.name)).catch(() => { renderingNames = null; return []; }));
let images: Promise<{ id: string; name: string; path: string }[]> | null = null;
export const loadImages = (refresh = false) => (refresh || !images ? (images = api.byTemplate('Image').catch(() => { images = null; return []; })) : images);

let aiOn: Promise<boolean> | null = null;
const loadAi = () => (aiOn ??= api.aiStatus().then(s => s.enabled).catch(() => { aiOn = null; return false; }));

export function ContentTab({ item, reload }: ItemCtx) {
  const { db, lang, me, refreshTree, toast } = useApp();
  const { run } = useAction();
  const [ai, setAi] = useState(false);
  // Field edits wait here until the user clicks Save (null = reset to the standard value).
  const [changes, setChanges] = useState<Record<string, string | null>>({});
  useEffect(() => { loadAi().then(setAi); }, []);
  useEffect(() => { setChanges({}); }, [item.id, item.version, lang]);
  const dirty = Object.keys(changes).length;

  const saveAll = async () => {
    let nv = 0;
    if (!await run(async () => { nv = (await api.saveFields(item.id, lang, item.version!, changes)).version; })) return false;
    setChanges({}); setUnsaved(null);
    if (nv !== item.version) { refreshTree(); toast(`Saved as version ${nv}, a draft.`); reload(nv); }
    else { toast('Changes saved.'); reload(); }
    return true;
  };
  // Lets tab, item, version and language changes ask "Save your changes?" first.
  useEffect(() => {
    setUnsaved(dirty ? { label: `${item.name} has ${dirty} unsaved change${dirty === 1 ? '' : 's'}.`, save: saveAll, discard: () => setChanges({}) } : null);
    return () => setUnsaved(null);
  }); // eslint-disable-line react-hooks/exhaustive-deps

  if (item.versions.length === 0) {
    return <div className="banner warn"><span>This item has no version in <b>{langName(lang)}</b>.</span>
      {db === 'master' && item.rights.write && <button className="pri" onClick={async () => {
        let v = 0;
        if (await run(async () => { v = (await api.addVersion(item.id, lang, true)).version; }, 'Version added.')) reload(v);
      }}>Add a version</button>}</div>;
  }
  const current = item.versions.find(v => v.number === item.version)!;
  const latest = item.versions[item.versions.length - 1];
  const locked = db === 'web' || !item.rights.write || (item.workflow && current.state === 'AwaitingApproval' && me.role === 'Author');
  // Approved (workflow) or live (no workflow) content isn't edited in place by non-Admins: they're asked to make a version.
  const protectedVersion = item.workflow ? current.state === 'Approved' : current.number === item.publish.liveVersion;
  const needsVersion = !locked && me.role !== 'Admin' && protectedVersion;
  const createVersion = async () => {
    const what = item.workflow ? 'approved' : 'live on the site';
    const ok = await choose('Create a new version?',
      `Version ${current.number} is ${what}, so it isn't changed directly. Keystone will create version ${latest.number + 1}` +
      `${item.workflow ? ' (a draft)' : ''} with the same content for you to edit. Version ${current.number} stays as it is.`,
      [{ label: 'Create new version', value: true, primary: true }]);
    if (!ok) return;
    let nv = 0;
    if (await run(async () => {
      nv = (await api.addVersion(item.id, lang, false)).version;                                  // copies the latest
      if (current.number !== latest.number) await api.restoreVersion(item.id, lang, current.number); // then this one's content
    }, `Version ${latest.number + 1} created. Make your changes and click Save.`)) { refreshTree(); reload(nv); }
  };
  const setField = (f: FieldValue, v: string | null) => setChanges(c => {
    const n = { ...c };
    if (v === f.value || (v === null && f.isStandardValue)) delete n[f.name]; else n[f.name] = v;
    return n;
  });

  const groups: { key: string; section: string; from: string; inherited: boolean; fields: FieldValue[] }[] = [];
  for (const f of item.fields) {
    const key = f.definedOn + '|' + f.section;
    let g = groups.find(x => x.key === key);
    if (!g) groups.push(g = { key, section: f.section, from: f.definedOnName, inherited: f.definedOnName !== item.templateName, fields: [] });
    g.fields.push(f);
  }

  return (
    <>
      {db === 'web' && <div className="banner">You're viewing the web database. Content is edited in master; use Preview or Layout JSON to see what's live.</div>}
      {db === 'master' && item.readOnlyReason && <div className={'banner ' + (item.rights.write ? 'red' : 'warn')}>{item.readOnlyReason}</div>}
      {needsVersion && <div className="banner warn"><span>Version {current.number} is {item.workflow ? 'approved' : 'live'}. To make changes, create a new version.</span>
        <button className="pri" onClick={createVersion}>Create new version</button></div>}
      {db === 'master' && !locked && !needsVersion && item.workflow && current.state === 'Approved' && <div className="banner">This version is approved. Saving changes creates a new draft version; the approved one stays live.</div>}
      {dirty > 0 && <div className="savebar" role="status">
        <span>{dirty} unsaved change{dirty === 1 ? '' : 's'}{item.workflow && current.state === 'Approved' ? ' · saving creates a new draft version' : ''}</span>
        <button onClick={() => setChanges({})}>Discard</button><button className="pri" onClick={saveAll}>Save</button></div>}
      {item.templateName === 'Image' && <MediaPreview id={item.id} />}
      {item.templateName === 'Media Folder' && <MediaGrid folderId={item.id} stamp={item} />}
      {(item.templateName === 'Goal' || item.templateName === 'Campaign') && <div className="banner"><span>
        {item.templateName === 'Goal'
          ? <>A goal counts when any trigger happens: a visit to one of its <b>Pages</b>, a submission of one of its <b>Forms</b>, or the goal event named in <b>EventName</b> (<code>data-ks-goal</code> or <code>keystone.track()</code>). Reports use the latest version straight away, for past traffic too; no publishing needed.</>
          : <>Visitors who arrive with <code>utm_campaign=</code><b>UtmCampaign</b> (case doesn't matter; the item name if empty) belong to this campaign. Build tagged links on <b>Analytics → Campaigns</b>. Reports use the latest version straight away; no publishing needed.</>}
        {' '}<a href={item.templateName === 'Goal' ? '#analytics/goals' : '#analytics/campaigns'}>See the report</a></span></div>}
      {item.templateName === 'Form' && <div className="banner"><span>Design this form on the <b>Form Designer</b> tab. The Definition field below holds the same form as JSON.</span></div>}
      {groups.map(g => (
        <details className="sec" open key={g.key}>
          <summary>{g.section}{g.inherited && <small>inherited from {g.from}</small>}</summary>
          {g.fields.map(f => {
            const pending = f.name in changes;
            const value = pending ? changes[f.name] ?? (f.standardValue ?? '') : f.value;
            // Shared and unversioned values live on the item, not in a version: no new version is needed to change them.
            const guarded = needsVersion && (f.sharing ?? 'versioned') === 'versioned';
            return <Field key={f.name} field={f} value={value} dirty={pending} standard={pending ? changes[f.name] === null : f.isStandardValue}
              disabled={locked || guarded} guard={guarded ? createVersion : undefined}
              onChange={v => setField(f, v)} assist={ai && !locked && !guarded ? item : null} />;
          })}
        </details>
      ))}
      {groups.length === 0 && item.templateName !== 'Media Folder' && <p className="muted">This template has no fields.</p>}
    </>
  );
}

/** Versions of the item in the current language. Clicking a row opens that version. */
export function VersionsTab({ item, reload }: ItemCtx) {
  const { lang } = useApp();
  if (item.versions.length === 0) return <p className="muted">This item has no version in {langName(lang)}.</p>;
  return (
    <div className="scroll"><table className="pick"><thead><tr><th>Version</th><th>State</th><th>Publishable</th><th>Live</th><th>Updated by</th><th>Updated</th></tr></thead>
      <tbody>{[...item.versions].reverse().map(v => <tr key={v.number} className={v.number === item.version ? 'on' : ''}
        tabIndex={0} title="Open this version" onClick={() => reload(v.number)} onKeyDown={e => { if (e.key === 'Enter') reload(v.number); }}>
        <td>v{v.number}</td><td>{WF[v.state] || '—'}</td><td>{v.publishable ? 'Yes' : 'No'}</td>
        <td>{v.number === item.publish.liveVersion ? '● Live' : ''}</td><td>{v.updatedBy}</td><td>{fmtDate(v.updatedUtc)}</td></tr>)}</tbody></table></div>
  );
}

/** Workflow and version history of the item in the current language, newest first. */
export function HistoryTab({ item }: ItemCtx) {
  if (item.history.length === 0) return <p className="muted">No history yet in this language.</p>;
  return (
    <div className="scroll"><table><thead><tr><th>Version</th><th>Action</th><th>By</th><th>When</th></tr></thead>
      <tbody>{[...item.history].reverse().map((h, i) => <tr key={i}><td>v{h.version}</td><td>{h.action}</td><td>{h.user}</td><td>{fmtDate(h.utc)}</td></tr>)}</tbody></table></div>
  );
}

function Field({ field: f, value, dirty, standard, disabled, guard, onChange, assist }: {
  field: FieldValue; value: string; dirty: boolean; standard: boolean; disabled: boolean; guard?: () => void;
  onChange: (v: string | null) => void; assist?: ItemDetail | null;
}) {
  const { modal } = useApp();
  const id = 'f-' + f.name;
  const cls = standard ? 'isstd' : '';
  const commit = onChange;

  let input: JSX.Element;
  switch (f.type) {
    case 'checkbox':
      input = <input id={id} type="checkbox" disabled={disabled} checked={value === '1'} onChange={e => commit(e.target.checked ? '1' : '')} />;
      break;
    case 'rich':
      input = <RichTextEditor id={id} label={f.name} value={value} disabled={disabled} onChange={commit} />;
      break;
    case 'multiline':
      input = <textarea id={id} className={cls} rows={2} disabled={disabled} value={value} onChange={e => commit(e.target.value)} />;
      break;
    case 'date':
      input = <input id={id} type="date" className={cls} disabled={disabled} value={value} onChange={e => commit(e.target.value)} />;
      break;
    case 'number':
      input = <input id={id} type="number" className={cls} disabled={disabled} value={value} onChange={e => commit(e.target.value)} />;
      break;
    case 'image':
      input = <ImagePicker id={id} value={value} disabled={disabled} onPick={commit} />;
      break;
    case 'droplist':
      input = <select id={id} className={cls} disabled={disabled} value={value} onChange={e => commit(e.target.value)}>
        <option value="">(none)</option>{(f.source ?? '').split('|').map(o => o.trim()).filter(Boolean).map(o => <option key={o}>{o}</option>)}
        {value && !(f.source ?? '').split('|').map(o => o.trim()).includes(value) && <option>{value}</option>}</select>;
      break;
    case 'droplink':
      input = <Droplink id={id} value={value} source={f.source} disabled={disabled} onChange={commit} />;
      break;
    case 'multilist':
      input = <Multilist id={id} value={value} source={f.source} disabled={disabled} onChange={commit} />;
      break;
    default:
      input = <input id={id} className={cls} disabled={disabled} value={value} onChange={e => commit(e.target.value)} />;
  }
  return (
    <div className="fld">
      <label htmlFor={id}>{f.name} <em>{f.type}</em>
        {f.sharing === 'shared' && <em className="shared" title="One value for every language and version. Saving changes it everywhere at once (no new version, no workflow); it goes live with the next publish.">shared</em>}
        {f.sharing === 'unversioned' && <em className="shared" title="One value per language, the same in every version. No new version or workflow; it goes live with the next publish.">unversioned</em>}
        {standard && <em>standard value</em>}{dirty && <em className="unsaved">unsaved</em>}
        {!standard && !disabled && f.standardValue !== null && <button type="button" onClick={() => onChange(null)}>Reset to standard value</button>}
        {assist && ['text', 'multiline', 'rich'].includes(f.type) && <button type="button" className="ai-btn" onClick={() =>
          modal(<AssistDialog item={assist} field={f} current={value} onClose={() => modal(null)} onUse={commit} />)}>✨ Write with AI</button>}
      </label>
      {input}
      {guard && <button type="button" className="fld-guard" aria-label={`Create a new version to edit ${f.name}`} onClick={guard} />}
    </div>
  );
}

function ImagePicker({ id, value, disabled, onPick }: { id: string; value: string; disabled: boolean; onPick: (v: string) => void }) {
  const { config } = useApp();
  const [list, setList] = useState<{ id: string; name: string; path: string }[]>([]);
  const { run } = useAction();
  useEffect(() => { loadImages().then(setList); }, []);
  return (
    <div className="row">
      {value && <Thumb id={value} size={40} />}
      <select id={id} disabled={disabled} value={value} onChange={e => onPick(e.target.value)}>
        <option value="">(none)</option>
        {list.map(m => <option key={m.id} value={m.id}>{m.path.replace('/keystone/media library/', '')}</option>)}
      </select>
      {!disabled && config.mediaLibraryId && <label className="muted" style={{ flex: '0 0 auto' }}>
        <input type="file" accept=".png,.jpg,.jpeg,.gif,.webp,.svg" style={{ display: 'none' }} onChange={async e => {
          const file = e.target.files?.[0];
          if (!file) return;
          let created = '';
          if (await run(async () => { created = (await api.upload(config.mediaLibraryId!, file, file.name.replace(/\.[^.]+$/, ''))).id; }, `${file.name} uploaded.`)) {
            setList(await loadImages(true));
            onPick(created);
          }
          e.target.value = '';
        }} />
        <span className="chip" style={{ cursor: 'pointer' }}>Upload…</span>
      </label>}
    </div>
  );
}

/** Droplink: one item, stored as its ID. Source "pages" (or none) lists the site's pages; "template:A,B" lists items of those templates. */
function Droplink({ id, value, source, disabled, onChange }: { id: string; value: string; source: string | null; disabled: boolean; onChange: (v: string) => void }) {
  const [options, setOptions] = useState<{ value: string; label: string }[] | null>(null);
  useEffect(() => {
    const tpl = source?.startsWith('template:') ? source.slice(9).split(',').map(s => s.trim()).filter(Boolean) : null;
    (tpl ? Promise.all(tpl.map(t => api.byTemplate(t).catch(() => []))).then(l => l.flat().map(i => ({ value: i.id, label: i.path.replace(/^\/keystone\/content/, '') })))
      : api.pages().then(l => l.map(p => ({ value: p.id, label: `${p.name}  (${p.route ?? p.path})` }))))
      .then(o => setOptions(o.sort((a, b) => a.label.localeCompare(b.label))), () => setOptions([]));
  }, [source]);
  if (!options) return <p className="muted">Loading…</p>;
  const known = !value || options.some(o => o.value.toLowerCase() === value.toLowerCase());
  return (
    <select id={id} disabled={disabled} value={value.toLowerCase()} onChange={e => onChange(e.target.value)}>
      <option value="">(none)</option>
      {options.map(o => <option key={o.value} value={o.value.toLowerCase()}>{o.label}</option>)}
      {!known && <option value={value.toLowerCase()}>Missing item {value.slice(0, 8)}…</option>}
    </select>
  );
}

/** Multilist. Source "template:Page,Article" lists those items (stores IDs); no source lists renderings (stores names). */
function Multilist({ id, value, source, disabled, onChange }: { id: string; value: string; source: string | null; disabled: boolean; onChange: (v: string) => void }) {
  const [options, setOptions] = useState<{ value: string; label: string; hint?: string }[] | null>(null);
  useEffect(() => {
    const tpl = source?.startsWith('template:') ? source.slice(9).split(',').map(s => s.trim()).filter(Boolean) : null;
    if (!tpl) { loadRenderingNames().then(n => setOptions(n.map(x => ({ value: x, label: x })))); return; }
    Promise.all(tpl.map(t => api.byTemplate(t).catch(() => [])))
      .then(lists => setOptions(lists.flat().sort((a, b) => a.path.localeCompare(b.path)).map(i => ({ value: i.id, label: i.name, hint: i.path }))));
  }, [source]);
  const selected = value.split('|').filter(Boolean);
  const valueOf = (v: string) => v.toLowerCase();
  const isOn = (v: string) => selected.some(s => valueOf(s) === valueOf(v));
  if (!options) return <p className="muted">Loading…</p>;
  const missing = selected.filter(s => !options.some(o => valueOf(o.value) === valueOf(s)));
  return (
    <div className="checks" id={id}>
      {options.length === 0 && <span className="muted">Nothing to choose from yet.</span>}
      {options.map(o => <label key={o.value} title={o.hint}><input type="checkbox" disabled={disabled} checked={isOn(o.value)}
        onChange={e => onChange((e.target.checked ? [...selected, o.value] : selected.filter(s => valueOf(s) !== valueOf(o.value))).join('|'))} /> {o.label}
        {o.hint && <small className="muted"> {o.hint.replace(/^\/keystone\/content/, '')}</small>}</label>)}
      {missing.map(m => <label key={m} className="muted"><input type="checkbox" disabled={disabled} checked
        onChange={() => onChange(selected.filter(s => s !== m).join('|'))} /> Missing item {m.slice(0, 8)}…</label>)}
    </div>
  );
}

const TASKS: [string, string][] = [['draft', 'Write a draft'], ['improve', 'Improve the current text'], ['shorten', 'Shorten it'], ['summarize', 'Summarize the page'],
  ['seo', 'SEO title or description'], ['translate', 'Translate from another language'], ['alt', 'Alt text for the image']];

/** Suggests text for one field. Nothing changes until the editor picks "Use this"; then the field saves as usual. */
function AssistDialog({ item, field, current, onUse, onClose }: { item: ItemDetail; field: FieldValue; current: string; onUse: (v: string) => void; onClose: () => void }) {
  const { lang, config, toast } = useApp();
  const others = item.languagesWithVersions.filter(l => l !== lang);
  const guess = /^meta(title|description)$/i.test(field.name) ? 'seo' : /^alt$/i.test(field.name) ? 'alt' : current ? 'improve' : others.length && lang !== config.defaultLanguage ? 'translate' : 'draft';
  const [task, setTask] = useState(guess);
  const [instruction, setInstruction] = useState('');
  const [from, setFrom] = useState(others.includes(config.defaultLanguage) ? config.defaultLanguage : others[0] ?? '');
  const [text, setText] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const tasks = TASKS.filter(([k]) => (k !== 'translate' || others.length > 0) && (k !== 'improve' && k !== 'shorten' || current.length > 0));

  const suggest = async () => {
    setBusy(true);
    try {
      setText((await api.aiAssist({ itemId: item.id, language: lang, field: field.name, task, instruction: instruction || undefined, current, sourceLanguage: task === 'translate' ? from : undefined })).text);
    } catch (e) { toast(e instanceof Error ? e.message : String(e)); }
    finally { setBusy(false); }
  };

  return (
    <Modal title={`Write with AI: ${field.name}`} onClose={onClose}>
      <div className="ai-dlg">
        <label>What to do<select value={task} onChange={e => { setTask(e.target.value); setText(null); }}>{tasks.map(([k, l]) => <option key={k} value={k}>{l}</option>)}</select></label>
        {task === 'translate' && <label>From<select value={from} onChange={e => setFrom(e.target.value)}>{others.map(l => <option key={l} value={l}>{langName(l)}</option>)}</select></label>}
        <label>Anything to add? <span className="muted">(optional)</span>
          <textarea rows={2} maxLength={2000} placeholder="Friendly tone, mention free delivery…" value={instruction} onChange={e => setInstruction(e.target.value)} /></label>
        {text !== null && <label>Suggestion <span className="muted">(you can edit it)</span>
          <textarea rows={field.type === 'text' ? 2 : 8} value={text} onChange={e => setText(e.target.value)} /></label>}
        <p className="muted">The page's text is sent to Anthropic's API to write this. Check facts before using it.</p>
        <div className="acts">
          <button type="button" onClick={onClose}>Cancel</button>
          <button type="button" disabled={busy} onClick={suggest}>{busy ? 'Writing…' : text === null ? 'Suggest' : 'Try again'}</button>
          {text !== null && <button type="button" className="pri" disabled={busy || !text.trim()} onClick={() => {
            onUse(text.trim());
            api.aiApplied({ itemId: item.id, language: lang, field: field.name, task }).catch(() => undefined);
            onClose();
          }}>Use this</button>}
        </div>
      </div>
    </Modal>
  );
}
