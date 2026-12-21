import { useCallback, useEffect, useState } from 'react';
import { api, TemplateView } from '../api';
import { Badge, useAction, useApp } from '../ui';

const TYPES = ['text', 'multiline', 'rich', 'checkbox', 'date', 'image', 'number', 'multilist', 'droplink'];

/** Checkbox list of templates (sorted by name), used for base templates, insert options and "allowed under". */
function TemplateChecks({ list, value, onChange, exclude, label, hint }: {
  list: TemplateView[]; value: string[]; onChange: (v: string[]) => void; exclude?: string; label: string; hint: string;
}) {
  return (
    <fieldset>
      <legend>{label}</legend>
      <p className="muted small" style={{ margin: '0 0 6px' }}>{hint}</p>
      <div className="checks">
        {[...list].filter(t => t.id !== exclude).sort((a, b) => a.name.localeCompare(b.name)).map(t => (
          <label key={t.id}><input type="checkbox" checked={value.includes(t.id)}
            onChange={e => onChange(e.target.checked ? [...value, t.id] : value.filter(x => x !== t.id))} /> {t.name}</label>
        ))}
      </div>
    </fieldset>
  );
}

function NewTemplate({ list, onCreated, onCancel }: { list: TemplateView[]; onCreated: (id: string) => void; onCancel: () => void }) {
  const page = list.find(t => t.name === 'Page');
  const [name, setName] = useState('');
  const [bases, setBases] = useState<string[]>(page ? [page.id] : []);
  const [under, setUnder] = useState<string[]>(page ? [page.id] : []);
  const [inserts, setInserts] = useState<string[]>([]);
  const [workflow, setWorkflow] = useState(true);
  const { run, busy } = useAction();
  return (
    <form className="panel" onSubmit={async e => {
      e.preventDefault();
      let id = '';
      if (await run(async () => { id = (await api.createTemplate({ name, baseTemplates: bases, workflow, insertOptions: inserts, allowedUnder: under })).id; }, `Template ${name.trim()} created. Add its fields below.`)) onCreated(id);
    }}>
      <h2 style={{ marginTop: 0 }}>New template</h2>
      <div className="row">
        <label className="grow">Name <input required autoFocus value={name} onChange={e => setName(e.target.value)} placeholder="e.g. Landing Page, Event, Team Member" /></label>
        <label className="inline-check" style={{ alignSelf: 'flex-end' }}><input type="checkbox" checked={workflow} onChange={e => setWorkflow(e.target.checked)} style={{ width: 'auto' }} /> Use workflow (Draft → Approval)</label>
      </div>
      <div className="tpl-grid">
        <TemplateChecks list={list} value={bases} onChange={setBases} label="Inherits from (base templates)"
          hint="Gets their fields, standard values and layout. Pick Page for a new kind of page; leave empty for data items (e.g. a datasource)." />
        <TemplateChecks list={list} value={under} onChange={setUnder} label="Can be created under"
          hint="Adds this template to their insert options, so authors see it in + Insert on those items." />
        <TemplateChecks list={list} value={inserts} onChange={setInserts} label="Children it allows (insert options)"
          hint="What authors can insert under items made from this template." />
      </div>
      <div className="row"><button className="pri" disabled={busy || !name.trim()}>Create template</button><button type="button" onClick={onCancel}>Cancel</button></div>
    </form>
  );
}

function Settings({ t, list, onSaved }: { t: TemplateView; list: TemplateView[]; onSaved: () => void }) {
  const [bases, setBases] = useState(t.baseTemplates);
  const [inserts, setInserts] = useState(t.insertOptions);
  const [workflow, setWorkflow] = useState(t.workflow);
  const { run, busy } = useAction();
  useEffect(() => { setBases(t.baseTemplates); setInserts(t.insertOptions); setWorkflow(t.workflow); }, [t]);
  const same = (a: string[], b: string[]) => a.length === b.length && a.every(x => b.includes(x));
  const dirty = !same(bases, t.baseTemplates) || !same(inserts, t.insertOptions) || workflow !== t.workflow;
  return (
    <details className="tpl-settings" open={false}>
      <summary><b>Settings</b> <span className="muted">· base templates, insert options, workflow</span></summary>
      <div className="tpl-grid">
        <TemplateChecks list={list} value={bases} onChange={setBases} exclude={t.id} label="Inherits from (base templates)" hint="Fields, standard values and layout come from these too." />
        <TemplateChecks list={list} value={inserts} onChange={setInserts} label="Children it allows (insert options)" hint="What authors can insert under items made from this template." />
      </div>
      <div className="row">
        <label className="inline-check"><input type="checkbox" checked={workflow} onChange={e => setWorkflow(e.target.checked)} style={{ width: 'auto' }} /> Use workflow</label>
        <span className="grow" />
        <button className="pri" disabled={busy || !dirty} onClick={() => run(() => api.templateSettings(t.id, { baseTemplates: bases, workflow, insertOptions: inserts }), 'Template settings saved.').then(ok => ok && onSaved())}>Save settings</button>
      </div>
    </details>
  );
}

export function TemplatesView() {
  const { toast } = useApp();
  const [list, setList] = useState<TemplateView[]>([]);
  const [sel, setSel] = useState<string | null>(null);
  const [creating, setCreating] = useState(false);
  const [form, setForm] = useState({ section: 'Content', name: '', type: 'text', standardValue: '', source: '' });
  const { run, busy } = useAction();
  const load = useCallback(async () => {
    const l = await api.templates();
    setList(l);
    setSel(s => s ?? l.find(t => t.name === 'Page')?.id ?? l[0]?.id ?? null);
  }, []);
  useEffect(() => { load().catch(e => toast(e.message)); }, [load, toast]);
  const t = list.find(x => x.id === sel);
  const name = (id: string) => list.find(x => x.id === id)?.name ?? id;
  const usedAsChildOf = t ? list.filter(x => x.insertOptions.includes(t.id)).map(x => x.name) : [];

  return (
    <>
      <div className="crumb">Templates</div>
      <div className="title"><h1>Templates</h1></div>
      <div className="row" style={{ marginBottom: 12 }}>
        <select aria-label="Template" value={sel ?? ''} onChange={e => { setSel(e.target.value); setCreating(false); }}>
          {[...list].sort((a, b) => a.name.localeCompare(b.name)).map(x => <option key={x.id} value={x.id}>{x.name}</option>)}
        </select>
        <button className="pri" onClick={() => setCreating(c => !c)} aria-expanded={creating}>+ New template</button>
        <span className="grow" />
        <button onClick={() => run(async () => { const r = await api.rebuild(); toast(`Rebuilt ${r.routes} routes and the web search index.`); })}>Rebuild web routes</button>
      </div>
      {creating && <NewTemplate list={list} onCancel={() => setCreating(false)} onCreated={id => { setCreating(false); setSel(id); load(); }} />}
      {t && !creating && <div className="panel">
        <h2 className="tpl-h"><Badge template={t.name} /> {t.name}</h2>
        <p className="muted">Inherits from: {t.baseTemplates.length ? t.baseTemplates.map(name).join(', ') : 'nothing'} · Workflow: {t.workflow ? 'yes' : 'no'} ·
          Children allowed: {t.insertOptions.map(name).join(', ') || 'none'} · Can be created under: {usedAsChildOf.join(', ') || 'nothing yet'} · Used by {t.usedBy} item{t.usedBy === 1 ? '' : 's'}</p>
        <Settings t={t} list={list} onSaved={load} />
        <div className="scroll"><table><thead><tr><th>Section</th><th>Field</th><th>Type</th><th>Standard value</th><th>Defined on</th></tr></thead><tbody>
          {t.fields.map(f => <tr key={f.name}><td>{f.section}</td><td><b>{f.name}</b></td><td>{f.type}{f.source ? <small className="muted"> ({f.source})</small> : null}</td><td>{list.find(x => x.id === f.definedOn)?.standardValues[f.name] ?? ''}</td><td>{f.definedOnName}</td></tr>)}
          {t.fields.length === 0 && <tr><td colSpan={5}>No fields yet. Add the first one below.</td></tr>}
        </tbody></table></div>
        <h3>Add a field</h3>
        <form className="row" onSubmit={async e => {
          e.preventDefault();
          const source = form.type === 'multilist' ? (form.source.trim() ? 'template:' + form.source.trim() : 'renderings')
            : form.type === 'droplink' ? (form.source.trim() ? 'template:' + form.source.trim() : 'pages') : undefined;
          if (await run(() => api.addField(t.id, { section: form.section, name: form.name, type: form.type, standardValue: form.standardValue, source }), `${form.name} added to ${t.name}.`)) {
            setForm(f => ({ ...f, name: '', standardValue: '' })); load();
          }
        }}>
          <input aria-label="Section" placeholder="Section" value={form.section} onChange={e => setForm(f => ({ ...f, section: e.target.value }))} />
          <input aria-label="Field name" placeholder="Field name" required value={form.name} onChange={e => setForm(f => ({ ...f, name: e.target.value }))} />
          <select aria-label="Field type" value={form.type} onChange={e => setForm(f => ({ ...f, type: e.target.value }))}>{TYPES.map(x => <option key={x}>{x}</option>)}</select>
          {form.type === 'multilist' && <select aria-label="Multilist lists" value={form.source} onChange={e => setForm(f => ({ ...f, source: e.target.value }))}>
            <option value="">Lists: renderings</option>
            {[...list].sort((a, b) => a.name.localeCompare(b.name)).map(x => <option key={x.id} value={x.name}>Lists: {x.name} items</option>)}
          </select>}
          <input aria-label="Standard value" placeholder="Standard value (optional)" value={form.standardValue} onChange={e => setForm(f => ({ ...f, standardValue: e.target.value }))} />
          <button className="pri" disabled={busy}>Add field</button>
        </form>
        <p className="muted">Every item based on this template, or on a template that inherits from it, gets the new field. Run “Rebuild web routes” after template changes so the live JSON includes them.</p>
      </div>}
    </>
  );
}
