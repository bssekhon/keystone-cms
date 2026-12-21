import { useEffect, useMemo, useState } from 'react';
import { api, DictionaryData, DictionaryEntry, langName } from '../api';
import { choose, setUnsaved, useAction, useApp } from '../ui';

/**
 * The Dictionary page: translatable phrases front ends look up by key (Nav.Search, Form.Sending, ...).
 * Each entry is an item under /keystone/dictionary (key = item name, one phrase per language version), so the content
 * tree, serialization and publishing work on them as on any item. A site's dictionary overrides the global one there.
 */
export function DictionaryView() {
  const { me, select, refreshTree } = useApp();
  const [site, setSite] = useState('');
  const [data, setData] = useState<DictionaryData | null>(null);
  const [filter, setFilter] = useState('');
  const [edits, setEdits] = useState<Record<string, Record<string, string>>>({});   // entry id → lang → phrase
  const [tick, setTick] = useState(0);
  const { run, busy } = useAction();
  const canPublish = me.role !== 'Author';

  useEffect(() => { api.dictionary(site || undefined).then(setData).catch(() => setData(null)); }, [site, tick]);

  const dirty = Object.keys(edits).length > 0;
  const saveAll = async () => {
    const ok = await run(async () => {
      for (const [id, phrases] of Object.entries(edits)) await api.updateDictionaryEntry(id, phrases);
    }, 'Phrases saved. Publish the dictionary to make them live.');
    if (ok) { setEdits({}); setTick(t => t + 1); }
    return ok;
  };
  // Leaving the page (or the item tree) with unsaved phrases asks first, like the Content tab.
  useEffect(() => {
    setUnsaved(dirty ? { label: 'You changed dictionary phrases.', save: saveAll, discard: () => setEdits({}) } : null);
    return () => setUnsaved(null);
  });

  const shown = useMemo(() => {
    const f = filter.trim().toLowerCase();
    return (data?.entries ?? []).filter(e => !f || e.key.toLowerCase().includes(f) || Object.values(e.phrases).some(p => p.toLowerCase().includes(f)));
  }, [data, filter]);

  const phraseOf = (e: DictionaryEntry, l: string) => edits[e.id]?.[l] ?? e.phrases[l] ?? '';
  const edit = (e: DictionaryEntry, l: string, v: string) => setEdits(x => {
    const row = { ...(x[e.id] ?? {}), [l]: v };
    if (Object.entries(row).every(([k, val]) => (e.phrases[k] ?? '') === val)) { const { [e.id]: _, ...rest } = x; return rest; }
    return { ...x, [e.id]: row };
  });

  const rename = async (e: DictionaryEntry) => {
    const key = window.prompt(`New key for ${e.key} (front ends that use the old key show their own text until they're updated):`, e.key)?.trim();
    if (!key || key === e.key) return;
    if (await run(() => api.rename(e.id, key, false), `Renamed to ${key}. Publish the dictionary to make it live.`)) { setTick(t => t + 1); refreshTree(); }
  };
  const remove = async (e: DictionaryEntry) => {
    const ok = await choose(`Delete ${e.key}?`, 'The entry is deleted in master now. The live site keeps it until you publish the dictionary.',
      [{ label: 'Delete', value: true, primary: true }]);
    if (ok && await run(() => api.remove(e.id), `${e.key} deleted.`)) { setTick(t => t + 1); refreshTree(); }
  };
  const publish = async () => {
    if (dirty && !(await saveAll())) return;
    await run(() => api.publishDictionary(site), 'Publishing the dictionary…');
    window.setTimeout(() => setTick(t => t + 1), 2500);
  };

  const siteName = data?.sites.find(s => s.id === site)?.name;
  return (
    <div className="panel dictionary">
      <div className="crumb">Control Panel · Dictionary</div>
      <h1>Dictionary</h1>
      <p className="muted">Phrases that front ends look up by key, such as button and label texts, in every language. A missing phrase falls back to the
        site's default language, then the global default. A site's own dictionary overrides the global one on that site. Entries live under
        <code> /keystone/dictionary</code> and go live when published.</p>

      <div className="dict-bar">
        {data && data.sites.length > 0 && <label>Dictionary{' '}
          <select value={site} onChange={async e => { const v = e.target.value; if (!dirty || await saveAll()) { setEdits({}); setSite(v); } }}>
            <option value="">Global (all sites)</option>
            {data.sites.map(s => <option key={s.id} value={s.id}>{s.name}</option>)}
          </select></label>}
        <label className="grow">Find{' '}<input type="search" value={filter} onChange={e => setFilter(e.target.value)} placeholder="Key or phrase" /></label>
        <span className="gap" />
        {dirty && <button className="pri" disabled={busy} onClick={saveAll}>Save changes</button>}
        {dirty && <button disabled={busy} onClick={() => setEdits({})}>Discard</button>}
        {canPublish && <button disabled={busy || !data?.rootId} onClick={publish}>Publish {siteName ? `${siteName} dictionary` : 'dictionary'}</button>}
        {data?.rootId && <button onClick={() => select(data.rootId!)}>Show in tree</button>}
      </div>

      {data && <NewEntry site={site} languages={data.languages} onAdded={() => { setTick(t => t + 1); refreshTree(); }} />}

      {!data ? <p className="muted">Loading…</p> : data.entries.length === 0 ? <p>{siteName ? `${siteName} has no entries of its own yet: it uses the global dictionary.` : 'No entries yet.'}</p> :
        <div className="scroll"><table>
          <thead><tr><th>Key</th>{data.languages.map(l => <th key={l}>{langName(l)}</th>)}<th>Status</th><th><span className="sr-only">Actions</span></th></tr></thead>
          <tbody>
            {shown.map(e => <tr key={e.id} className={edits[e.id] ? 'changed' : undefined}>
              <th scope="row"><code>{e.key}</code>{e.folder && <><br /><small className="muted">{e.folder}</small></>}</th>
              {data.languages.map(l => <td key={l}>
                <textarea rows={Math.min(4, Math.max(1, Math.ceil(phraseOf(e, l).length / 26)))} aria-label={`${e.key} in ${langName(l)}`} value={phraseOf(e, l)} placeholder={e.phrases[l] === undefined ? 'No phrase (falls back)' : ''}
                  onChange={ev => edit(e, l, ev.target.value)} />
              </td>)}
              <td>{edits[e.id] ? <span className="chip">Unsaved</span> : e.live ? <span className="chip ok">Live</span> : <span className="chip">Not published</span>}</td>
              <td className="nowrap">
                <button onClick={() => rename(e)}>Rename</button>{' '}
                <button onClick={() => remove(e)}>Delete</button>{' '}
                <button onClick={() => select(e.id)} title="Open the item: versions, history, security">Open</button>
              </td>
            </tr>)}
            {shown.length === 0 && <tr><td colSpan={data.languages.length + 3} className="muted">Nothing matches “{filter}”.</td></tr>}
          </tbody>
        </table></div>}
    </div>
  );
}

function NewEntry({ site, languages, onAdded }: { site: string; languages: string[]; onAdded: () => void }) {
  const [key, setKey] = useState('');
  const [phrases, setPhrases] = useState<Record<string, string>>({});
  const { run, busy } = useAction();
  return (
    <form className="new-entry" onSubmit={async e => {
      e.preventDefault();
      if (await run(() => api.createDictionaryEntry(site, key.trim(), phrases), `${key.trim()} added. Publish the dictionary to make it live.`)) {
        setKey(''); setPhrases({}); onAdded();
      }
    }}>
      <h2>Add an entry</h2>
      <div className="row">
        <label>Key<input required value={key} onChange={e => setKey(e.target.value)} placeholder="e.g. Footer.Copyright" pattern="[A-Za-z0-9][A-Za-z0-9_.\-]{0,99}"
          title="Letters, digits, dots, dashes and underscores; no spaces" /></label>
        {languages.map(l => <label key={l}>{langName(l)}<input value={phrases[l] ?? ''} onChange={e => setPhrases(p => ({ ...p, [l]: e.target.value }))} /></label>)}
        <button className="pri" disabled={busy}>Add</button>
      </div>
    </form>
  );
}
