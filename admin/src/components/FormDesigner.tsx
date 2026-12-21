import { useEffect, useMemo, useState } from 'react';
import { api, fmtDate } from '../api';
import { Confirm, useAction, useApp } from '../ui';
import type { ItemCtx } from './ItemView';

// ---------------------------------------------------------------------------------------------- model (mirrors Keystone.Core.Forms)
export type FieldType = 'text' | 'email' | 'tel' | 'number' | 'date' | 'textarea' | 'select' | 'radio' | 'checkbox' | 'checkboxes' | 'paragraph';
export interface FormOption { value: string; label: string }
export interface FormField {
  name: string; type: FieldType; label: string; placeholder?: string; help?: string; required?: boolean; defaultValue?: string;
  options?: FormOption[]; minLength?: number | null; maxLength?: number | null; min?: number | null; max?: number | null;
  pattern?: string; patternMessage?: string; width?: 'full' | 'half';
}
export type ActionType = 'saveData' | 'sendEmail' | 'webhook' | 'redirect';
export interface FormAction { type: ActionType; to?: string; subject?: string; replyToField?: string; url?: string; itemId?: string | null }
export interface FormDef { fields: FormField[]; submitText: string; successMessage: string; actions: FormAction[] }

export const FIELD_TYPES: [FieldType, string][] = [
  ['text', 'Single-line text'], ['email', 'Email'], ['tel', 'Phone'], ['number', 'Number'], ['date', 'Date'], ['textarea', 'Multi-line text'],
  ['select', 'Dropdown list'], ['radio', 'Radio buttons'], ['checkbox', 'Checkbox'], ['checkboxes', 'Checkbox list'], ['paragraph', 'Text (no input)'],
];
const ACTIONS: [ActionType, string, string][] = [
  ['saveData', 'Save data', 'Store the submission so it shows on the Submissions tab.'],
  ['sendEmail', 'Send email', 'Email the submitted values. Needs Keystone:Forms:Smtp on the CD servers.'],
  ['webhook', 'Call webhook', 'POST the submission as JSON to an https:// address (a CRM, Zapier, Power Automate…).'],
  ['redirect', 'Redirect to page', 'Send the visitor to a thank-you page instead of showing the success message.'],
];
const hasOptions = (t: FieldType) => t === 'select' || t === 'radio' || t === 'checkboxes';
const typeLabel = (t: FieldType) => FIELD_TYPES.find(x => x[0] === t)?.[1] ?? t;
const toName = (label: string) => {
  const n = label.replace(/[^A-Za-z0-9 ]+/g, ' ').trim().split(/\s+/).filter(Boolean).map(w => w[0].toUpperCase() + w.slice(1)).join('');
  return (/^[A-Za-z]/.test(n) ? n : 'Field' + n).slice(0, 50);
};

function parse(json: string | undefined): FormDef {
  let d: Partial<FormDef> = {};
  try { d = json ? JSON.parse(json) : {}; } catch { /* shown as empty */ }
  return {
    fields: (d.fields ?? []).map(f => ({ width: 'full', ...f, type: (f.type ?? 'text') as FieldType })),
    submitText: d.submitText ?? 'Submit', successMessage: d.successMessage ?? "Thank you. We've received your submission.",
    actions: d.actions ?? [{ type: 'saveData' }],
  };
}

/** Client-side checks that match the server's, so authors see problems before saving. */
function problems(d: FormDef): string[] {
  const out: string[] = [];
  const seen = new Set<string>();
  for (const f of d.fields) {
    if (f.type === 'paragraph') continue;
    const l = f.label || f.name || 'A field';
    if (!/^[A-Za-z][A-Za-z0-9_]{0,49}$/.test(f.name)) out.push(`${l}: the name must start with a letter and use only letters, digits and _.`);
    else if (seen.has(f.name.toLowerCase())) out.push(`The name '${f.name}' is used by more than one field.`);
    seen.add(f.name.toLowerCase());
    if (hasOptions(f.type) && !(f.options?.length)) out.push(`${l}: add at least one option.`);
  }
  for (const a of d.actions) {
    if (a.type === 'sendEmail' && !a.to?.trim()) out.push('Send email: enter who receives it.');
    if (a.type === 'webhook' && !/^https:\/\//i.test(a.url ?? '')) out.push('Webhook: enter an https:// address.');
    if (a.type === 'redirect' && !a.itemId) out.push('Redirect: pick the page to go to.');
  }
  return out;
}

// ---------------------------------------------------------------------------------------------- preview (also used by the Experience Editor and Preview tabs)
export function FormPreview({ fields, submitText, successMessage, showSuccess }: { fields: any[]; submitText: string; successMessage?: string; showSuccess?: boolean }) {
  if (showSuccess) return <div className="kform"><div className="fmsg ok">{successMessage}</div></div>;
  return (
    <form className="kform" onSubmit={e => e.preventDefault()}>
      <div className="fgrid">
        {fields.length === 0 && <p className="muted">This form has no fields yet.</p>}
        {fields.map((f: any, i: number) => {
          const label = <>{f.label || f.name}{f.required && <span className="req"> *</span>}</>;
          if (f.type === 'paragraph') return <p key={i} className="fpara">{f.label}</p>;
          let input;
          switch (f.type) {
            case 'textarea': input = <textarea rows={4} placeholder={f.placeholder} defaultValue={f.defaultValue} />; break;
            case 'select': input = <select defaultValue={f.defaultValue ?? ''}><option value="">Choose…</option>{(f.options ?? []).map((o: any) => <option key={o.value} value={o.value}>{o.label}</option>)}</select>; break;
            case 'radio': case 'checkboxes':
              input = <div className="opts">{(f.options ?? []).map((o: any) => <label key={o.value} className="opt"><input type={f.type === 'radio' ? 'radio' : 'checkbox'} name={'pv-' + i} /> {o.label}</label>)}</div>;
              break;
            case 'checkbox': return <div key={i} className={'ff ' + (f.width === 'half' ? 'half' : 'full')}><label className="opt"><input type="checkbox" /> <span>{label}</span></label>{f.help && <small className="help">{f.help}</small>}</div>;
            default: input = <input type={['email', 'tel', 'number', 'date'].includes(f.type) ? f.type : 'text'} placeholder={f.placeholder} defaultValue={f.defaultValue} />;
          }
          return <div key={i} className={'ff ' + (f.width === 'half' ? 'half' : 'full')}><label>{label}</label>{input}{f.help && <small className="help">{f.help}</small>}</div>;
        })}
      </div>
      <button type="submit" className="cta">{submitText || 'Submit'}</button>
    </form>
  );
}

// ---------------------------------------------------------------------------------------------- designer
export function FormDesignerTab({ item, reload }: ItemCtx) {
  const { db, lang, toast } = useApp();
  const raw = item.fields.find(f => f.name === 'Definition')?.value;
  const [def, setDef] = useState<FormDef>(() => parse(raw));
  const [sel, setSel] = useState<number | null>(def.fields.length ? 0 : null);
  const [dirty, setDirty] = useState(false);
  const [showSuccess, setShowSuccess] = useState(false);
  const [pages, setPages] = useState<{ id: string; name: string; path: string }[]>([]);
  const { run, busy } = useAction();
  const locked = db === 'web' || !item.rights.write || item.versions.length === 0;

  useEffect(() => { setDef(parse(raw)); setDirty(false); }, [raw, item.id]);
  useEffect(() => { api.byTemplate('Page').then(setPages).catch(() => setPages([])); }, []);
  useEffect(() => {
    if (!dirty) return;
    const warn = (e: BeforeUnloadEvent) => { e.preventDefault(); };
    window.addEventListener('beforeunload', warn);
    return () => window.removeEventListener('beforeunload', warn);
  }, [dirty]);

  const update = (f: (d: FormDef) => FormDef) => { setDef(d => f(structuredClone(d))); setDirty(true); };
  const setField = (i: number, patch: Partial<FormField>) => update(d => { d.fields[i] = { ...d.fields[i], ...patch }; return d; });
  const issues = useMemo(() => problems(def), [def]);

  const add = (type: FieldType) => {
    const base = typeLabel(type);
    let n = 1; while (def.fields.some(f => f.name === toName(base) + (n > 1 ? n : ''))) n++;
    const field: FormField = { type, label: type === 'paragraph' ? 'Some text for visitors.' : base, name: toName(base) + (n > 1 ? n : ''), width: 'full',
      ...(hasOptions(type) ? { options: [{ value: 'option1', label: 'Option 1' }, { value: 'option2', label: 'Option 2' }] } : {}) };
    const at = sel === null ? def.fields.length : sel + 1;
    update(d => { d.fields.splice(at, 0, field); return d; });
    setSel(at);
  };
  const move = (i: number, by: number) => {
    const j = i + by;
    if (j < 0 || j >= def.fields.length) return;
    update(d => { [d.fields[i], d.fields[j]] = [d.fields[j], d.fields[i]]; return d; });
    setSel(j);
  };
  const remove = (i: number) => { update(d => { d.fields.splice(i, 1); return d; }); setSel(def.fields.length > 1 ? Math.max(0, i - 1) : null); };

  const save = async () => {
    if (issues.length) { toast(issues[0]); return; }
    const clean: FormDef = { ...def, fields: def.fields.map(f => Object.fromEntries(Object.entries(f).filter(([, v]) => v !== '' && v !== null && v !== undefined && !(Array.isArray(v) && v.length === 0))) as unknown as FormField) };
    if (await run(() => api.saveFields(item.id, lang, item.version!, { Definition: JSON.stringify(clean) }), 'Form saved. Publish it to make the change live.')) {
      setDirty(false); reload();
    }
  };

  const f = sel !== null ? def.fields[sel] : null;
  const emailFields = def.fields.filter(x => x.type === 'email');

  return (
    <div className="fdesign">
      {db === 'web' && <div className="banner">The web database is read only. This is the live form.</div>}
      {db === 'master' && !item.rights.write && <div className="banner warn">{item.readOnlyReason ?? 'Read only.'}</div>}
      {db === 'master' && item.publish.liveVersion == null && <div className="banner warn"><span>This form isn't live yet. Save it, then <b>Publish</b> it (and the pages that use it).</span></div>}
      <div className="fd-bar">
        {!locked && <>
          <label className="muted" htmlFor="fd-add">Add field</label>
          <select id="fd-add" value="" onChange={e => { if (e.target.value) add(e.target.value as FieldType); }}>
            <option value="">Choose a type…</option>
            {FIELD_TYPES.map(([t, l]) => <option key={t} value={t}>{l}</option>)}
          </select>
          <span className="grow" />
          {dirty && <span className="chip warn">Unsaved changes</span>}
          <button disabled={!dirty || busy} onClick={() => { setDef(parse(raw)); setDirty(false); }}>Undo changes</button>
          <button className="pri" disabled={!dirty || busy} onClick={save}>Save form</button>
        </>}
      </div>
      {issues.length > 0 && !locked && <div className="banner red"><ul className="pending">{issues.map((x, i) => <li key={i}>{x}</li>)}</ul></div>}

      <div className="fd-cols">
        <section className="fd-list" aria-label="Fields">
          <h3>Fields</h3>
          {def.fields.length === 0 && <p className="muted">No fields yet. Use <b>Add field</b> above.</p>}
          <ol>
            {def.fields.map((x, i) => (
              <li key={i} className={sel === i ? 'on' : ''}>
                <button className="fd-pick" onClick={() => setSel(i)}>
                  <b>{x.type === 'paragraph' ? 'Text' : (x.label || x.name)}</b>
                  <small>{typeLabel(x.type)}{x.required ? ' · required' : ''}{x.type !== 'paragraph' ? ' · ' + x.name : ''}</small>
                </button>
                {!locked && <span className="fd-acts">
                  <button title="Move up" aria-label={`Move ${x.label} up`} disabled={i === 0} onClick={() => move(i, -1)}>↑</button>
                  <button title="Move down" aria-label={`Move ${x.label} down`} disabled={i === def.fields.length - 1} onClick={() => move(i, 1)}>↓</button>
                  <button title="Remove" aria-label={`Remove ${x.label}`} onClick={() => remove(i)}>✕</button>
                </span>}
              </li>
            ))}
          </ol>

          <h3>Form settings</h3>
          <label htmlFor="fd-submit">Submit button text</label>
          <input id="fd-submit" disabled={locked} value={def.submitText} onChange={e => update(d => ({ ...d, submitText: e.target.value }))} />
          <label htmlFor="fd-success">Success message</label>
          <textarea id="fd-success" rows={2} disabled={locked} value={def.successMessage} onChange={e => update(d => ({ ...d, successMessage: e.target.value }))} />

          <h3>Submit actions</h3>
          <p className="muted small">Run in order when a visitor submits valid values.</p>
          {def.actions.map((a, i) => (
            <fieldset key={i} className="fd-action">
              <legend>{ACTIONS.find(x => x[0] === a.type)?.[1]}</legend>
              <small className="muted">{ACTIONS.find(x => x[0] === a.type)?.[2]}</small>
              {a.type === 'sendEmail' && <>
                <label>To (comma-separated)</label>
                <input disabled={locked} value={a.to ?? ''} placeholder="sales@example.com" onChange={e => update(d => { d.actions[i].to = e.target.value; return d; })} />
                <label>Subject</label>
                <input disabled={locked} value={a.subject ?? ''} placeholder={`New ${item.name} submission`} onChange={e => update(d => { d.actions[i].subject = e.target.value; return d; })} />
                <label>Reply to</label>
                <select disabled={locked} value={a.replyToField ?? ''} onChange={e => update(d => { d.actions[i].replyToField = e.target.value || undefined; return d; })}>
                  <option value="">No reply-to</option>
                  {emailFields.map(x => <option key={x.name} value={x.name}>The visitor's {x.label || x.name}</option>)}
                </select>
              </>}
              {a.type === 'webhook' && <>
                <label>URL</label>
                <input disabled={locked} value={a.url ?? ''} placeholder="https://hooks.example.com/forms" onChange={e => update(d => { d.actions[i].url = e.target.value; return d; })} />
              </>}
              {a.type === 'redirect' && <>
                <label>Page</label>
                <select disabled={locked} value={a.itemId ?? ''} onChange={e => update(d => { d.actions[i].itemId = e.target.value || null; return d; })}>
                  <option value="">Choose a page…</option>
                  {pages.map(p => <option key={p.id} value={p.id}>{p.path.replace('/keystone/content', '')}</option>)}
                </select>
              </>}
              {!locked && <div className="fd-acts">
                <button disabled={i === 0} onClick={() => update(d => { [d.actions[i - 1], d.actions[i]] = [d.actions[i], d.actions[i - 1]]; return d; })} aria-label="Move action up">↑</button>
                <button onClick={() => update(d => { d.actions.splice(i, 1); return d; })} aria-label="Remove action">✕</button>
              </div>}
            </fieldset>
          ))}
          {def.actions.length === 0 && <div className="banner warn">With no actions, submissions are checked and then thrown away.</div>}
          {!locked && <select value="" aria-label="Add action" onChange={e => { const t = e.target.value as ActionType; if (t) update(d => { d.actions.push({ type: t }); return d; }); }}>
            <option value="">Add an action…</option>
            {ACTIONS.filter(([t]) => !(t === 'redirect' && def.actions.some(a => a.type === 'redirect')) && !(t === 'saveData' && def.actions.some(a => a.type === 'saveData')))
              .map(([t, l]) => <option key={t} value={t}>{l}</option>)}
          </select>}
        </section>

        <section className="fd-props" aria-label="Field properties">
          <h3>{f ? 'Field properties' : 'Select a field'}</h3>
          {f && sel !== null && <FieldProps key={sel} f={f} locked={locked} onChange={p => setField(sel, p)} />}
        </section>

        <section className="fd-preview" aria-label="Preview">
          <h3>Preview <label className="muted small"><input type="checkbox" checked={showSuccess} onChange={e => setShowSuccess(e.target.checked)} /> after submit</label></h3>
          <div className="fd-canvas"><FormPreview fields={def.fields} submitText={def.submitText} successMessage={def.successMessage} showSuccess={showSuccess} /></div>
        </section>
      </div>
    </div>
  );
}

function FieldProps({ f, locked, onChange }: { f: FormField; locked: boolean; onChange: (p: Partial<FormField>) => void }) {
  const [autoName, setAutoName] = useState(() => f.name === toName(f.label));
  const num = (v: string) => (v === '' ? null : Number(v));
  if (f.type === 'paragraph') return <>
    <label htmlFor="fp-text">Text</label>
    <textarea id="fp-text" rows={4} disabled={locked} value={f.label} onChange={e => onChange({ label: e.target.value })} />
  </>;
  return (
    <div className="fp">
      <label htmlFor="fp-type">Type</label>
      <select id="fp-type" disabled={locked} value={f.type} onChange={e => {
        const t = e.target.value as FieldType;
        onChange({ type: t, ...(hasOptions(t) && !f.options?.length ? { options: [{ value: 'option1', label: 'Option 1' }] } : {}) });
      }}>{FIELD_TYPES.filter(x => x[0] !== 'paragraph').map(([t, l]) => <option key={t} value={t}>{l}</option>)}</select>

      <label htmlFor="fp-label">Label</label>
      <input id="fp-label" disabled={locked} value={f.label} onChange={e => onChange({ label: e.target.value, ...(autoName ? { name: toName(e.target.value) } : {}) })} />
      <label htmlFor="fp-name">Name <small className="muted">(column in submissions and the key front ends post)</small></label>
      <input id="fp-name" disabled={locked} value={f.name} onChange={e => { setAutoName(false); onChange({ name: e.target.value }); }} />

      <label className="row"><input type="checkbox" disabled={locked} checked={!!f.required} onChange={e => onChange({ required: e.target.checked })} /> Required</label>
      <label htmlFor="fp-width">Width</label>
      <select id="fp-width" disabled={locked} value={f.width ?? 'full'} onChange={e => onChange({ width: e.target.value as 'full' | 'half' })}>
        <option value="full">Full row</option><option value="half">Half row</option>
      </select>

      {!['checkbox', 'checkboxes', 'radio', 'select'].includes(f.type) && <>
        <label htmlFor="fp-ph">Placeholder</label>
        <input id="fp-ph" disabled={locked} value={f.placeholder ?? ''} onChange={e => onChange({ placeholder: e.target.value })} />
      </>}
      <label htmlFor="fp-help">Help text</label>
      <input id="fp-help" disabled={locked} value={f.help ?? ''} onChange={e => onChange({ help: e.target.value })} />
      {f.type !== 'checkboxes' && <>
        <label htmlFor="fp-def">Default value</label>
        <input id="fp-def" disabled={locked} value={f.defaultValue ?? ''} onChange={e => onChange({ defaultValue: e.target.value })} />
      </>}

      {hasOptions(f.type) && <OptionsEditor options={f.options ?? []} locked={locked} onChange={options => onChange({ options })} />}

      {['text', 'textarea', 'email', 'tel'].includes(f.type) && <details className="fp-adv" open={!!(f.minLength || f.maxLength || f.pattern)}>
        <summary>Validation</summary>
        <div className="pair">
          <span><label htmlFor="fp-min">Min length</label><input id="fp-min" type="number" min={0} disabled={locked} value={f.minLength ?? ''} onChange={e => onChange({ minLength: num(e.target.value) })} /></span>
          <span><label htmlFor="fp-max">Max length</label><input id="fp-max" type="number" min={1} disabled={locked} value={f.maxLength ?? ''} placeholder="4000" onChange={e => onChange({ maxLength: num(e.target.value) })} /></span>
        </div>
        <label htmlFor="fp-re">Pattern (regular expression)</label>
        <input id="fp-re" disabled={locked} value={f.pattern ?? ''} placeholder="^[A-Z]{2}[0-9]{4}$" onChange={e => onChange({ pattern: e.target.value })} />
        <label htmlFor="fp-rem">Message when the pattern doesn't match</label>
        <input id="fp-rem" disabled={locked} value={f.patternMessage ?? ''} onChange={e => onChange({ patternMessage: e.target.value })} />
      </details>}
      {f.type === 'number' && <div className="pair">
        <span><label htmlFor="fp-lo">Minimum</label><input id="fp-lo" type="number" disabled={locked} value={f.min ?? ''} onChange={e => onChange({ min: num(e.target.value) })} /></span>
        <span><label htmlFor="fp-hi">Maximum</label><input id="fp-hi" type="number" disabled={locked} value={f.max ?? ''} onChange={e => onChange({ max: num(e.target.value) })} /></span>
      </div>}
    </div>
  );
}

function OptionsEditor({ options, locked, onChange }: { options: FormOption[]; locked: boolean; onChange: (o: FormOption[]) => void }) {
  const set = (i: number, p: Partial<FormOption>) => onChange(options.map((o, j) => (j === i ? { ...o, ...p } : o)));
  return (
    <fieldset className="fp-opts">
      <legend>Options</legend>
      <div className="opt-row head"><span>Label</span><span>Value (stored)</span><span /></div>
      {options.map((o, i) => (
        <div className="opt-row" key={i}>
          <input aria-label={`Option ${i + 1} label`} disabled={locked} value={o.label} onChange={e => {
            const auto = o.value === '' || o.value === toName(o.label).toLowerCase() || /^option\d+$/.test(o.value);
            set(i, { label: e.target.value, ...(auto ? { value: toName(e.target.value).toLowerCase() } : {}) });
          }} />
          <input aria-label={`Option ${i + 1} value`} disabled={locked} value={o.value} onChange={e => set(i, { value: e.target.value })} />
          {!locked && <button aria-label={`Remove option ${i + 1}`} onClick={() => onChange(options.filter((_, j) => j !== i))}>✕</button>}
        </div>
      ))}
      {!locked && <button onClick={() => onChange([...options, { value: 'option' + (options.length + 1), label: 'Option ' + (options.length + 1) }])}>+ Option</button>}
    </fieldset>
  );
}

// ---------------------------------------------------------------------------------------------- submissions
interface SubmissionRow { id: string; submittedUtc: string; language: string; pageRoute: string | null; data: Record<string, string> }
interface SubmissionPage { total: number; columns: { name: string; label: string }[]; items: SubmissionRow[] }
const PAGE = 50;

export function SubmissionsTab({ item }: ItemCtx) {
  const { modal } = useApp();
  const [page, setPage] = useState(0);
  const [data, setData] = useState<SubmissionPage | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [picked, setPicked] = useState<Set<string>>(new Set());
  const [tick, setTick] = useState(0);
  const { run } = useAction();

  useEffect(() => {
    let live = true;
    api.submissions(item.id, page * PAGE, PAGE).then(d => { if (live) { setData(d); setError(null); setPicked(new Set()); } }).catch(e => live && setError(e.message));
    return () => { live = false; };
  }, [item.id, page, tick]);

  if (error) return <div className="banner red">{error}</div>;
  if (!data) return <p className="muted">Loading…</p>;
  const pages = Math.max(1, Math.ceil(data.total / PAGE));
  const del = (all: boolean) => modal(<Confirm title={all ? 'Delete all submissions' : `Delete ${picked.size} submission${picked.size === 1 ? '' : 's'}`}
    text={all ? `This permanently deletes all ${data.total} submissions of ${item.name}. Export them first if you need a copy. This can't be undone.` : "This permanently deletes the selected submissions. This can't be undone."}
    action="Delete" onClose={() => modal(null)}
    onConfirm={async () => { modal(null); if (await run(() => api.deleteSubmissions(item.id, all ? null : [...picked]), 'Submissions deleted.')) { setPage(0); setTick(t => t + 1); } }} />);

  return (
    <>
      <div className="fd-bar">
        <b>{data.total}</b>&nbsp;submission{data.total === 1 ? '' : 's'}
        <span className="grow" />
        <button onClick={() => setTick(t => t + 1)}>Refresh</button>
        <a className={'btn' + (data.total === 0 ? ' disabled' : '')} href={`/api/cm/forms/${item.id}/submissions.csv`} download aria-disabled={data.total === 0}>Export CSV</a>
        {item.rights.delete && <>
          <button className="danger" disabled={picked.size === 0} onClick={() => del(false)}>Delete selected</button>
          <button className="danger" disabled={data.total === 0} onClick={() => del(true)}>Delete all</button>
        </>}
      </div>
      {data.total === 0 ? <div className="banner"><span>No submissions yet. They appear here once the form is published on a page and a visitor submits it (with the <b>Save data</b> action on).</span></div> : <>
        <div className="scroll"><table className="subs">
          <thead><tr>
            {item.rights.delete && <th><input type="checkbox" aria-label="Select all on this page" checked={picked.size === data.items.length}
              onChange={e => setPicked(e.target.checked ? new Set(data.items.map(x => x.id)) : new Set())} /></th>}
            <th>Submitted</th>{data.columns.map(c => <th key={c.name}>{c.label}</th>)}<th>Page</th><th>Lang</th>
          </tr></thead>
          <tbody>{data.items.map(s => (
            <tr key={s.id}>
              {item.rights.delete && <td><input type="checkbox" aria-label="Select submission" checked={picked.has(s.id)}
                onChange={e => setPicked(p => { const n = new Set(p); if (e.target.checked) n.add(s.id); else n.delete(s.id); return n; })} /></td>}
              <td className="nowrap">{fmtDate(s.submittedUtc)}</td>
              {data.columns.map(c => <td key={c.name}>{s.data[c.name] ?? ''}</td>)}
              <td>{s.pageRoute ?? '—'}</td><td>{s.language}</td>
            </tr>
          ))}</tbody>
        </table></div>
        {pages > 1 && <div className="fd-bar"><button disabled={page === 0} onClick={() => setPage(p => p - 1)}>← Newer</button>
          <span className="muted">Page {page + 1} of {pages}</span>
          <button disabled={page >= pages - 1} onClick={() => setPage(p => p + 1)}>Older →</button></div>}
      </>}
    </>
  );
}
