import { useCallback, useEffect, useState } from 'react';
import { api, langName, SiteView } from '../api';
import { useAction, useApp } from '../ui';

const hostList = (s: string) => s.split(/[\s,]+/).map(h => h.trim()).filter(Boolean);

/** The site's languages (ticks; all ticked = every configured language, including ones added later) and its default. */
function LanguagePick({ all, langs, def, onChange }: { all: string[]; langs: string[]; def: string; onChange: (langs: string[], def: string) => void }) {
  return <div className="langpick">
    {all.map(l => <label key={l}><input type="checkbox" checked={langs.includes(l)} onChange={e => {
      const next = e.target.checked ? all.filter(x => x === l || langs.includes(x)) : langs.filter(x => x !== l);
      if (next.length) onChange(next, next.includes(def) ? def : next[0]);
    }} /> {langName(l)}</label>)}
    <label>Default <select value={def} onChange={e => onChange(langs, e.target.value)}>{langs.map(l => <option key={l} value={l}>{langName(l)}</option>)}</select></label>
  </div>;
}

/**
 * Sites (Admin): each site is a definition item under /keystone/sites with its host names, URL and home page. The delivery
 * server picks the site from the request's host; hosts no site claims get the default site.
 */
export function SitesView() {
  const { toast, config } = useApp();
  const { run, busy } = useAction();
  const [sites, setSites] = useState<SiteView[] | null>(null);
  const blank = () => ({ name: '', hosts: '', url: '', langs: config.languages, def: config.defaultLanguage });
  const [form, setForm] = useState(blank);
  const [edit, setEdit] = useState<{ id: string; hosts: string; url: string; langs: string[]; def: string } | null>(null);
  const load = useCallback(() => api.sites().then(setSites, () => setSites([])), []);
  useEffect(() => { load(); }, [load]);

  const publish = async (s: SiteView) => {
    if (!s.id) return;
    if (await run(() => api.publishSite(s.id!), `Publishing ${s.name}: its pages, media, forms, aliases and definition. Delivery picks it up in a few seconds.`))
      setTimeout(load, 4000);
  };

  return (
    <>
      <div className="crumb">Control Panel · Sites</div>
      <div className="title"><h1>Sites</h1></div>
      <div className="panel">
        <p className="muted">Each site has its own home page and host names. Visitors are sent to the site whose host name they used;
          any other host name gets the default site. Host names and URL changes go live when the site is published.
          For local testing, names like <code>shop.localhost</code> reach this computer with no setup.
          A site's languages decide which language prefixes (<code>/fr-ca/...</code>) it answers; URLs without a prefix are in its default language.</p>
        {sites === null ? <p className="muted">Loading…</p> :
          <div className="scroll"><table className="sites"><thead><tr><th>Site</th><th>Host names</th><th>URL</th><th>Languages</th><th>Status</th><th /></tr></thead>
            <tbody>{sites.map(s => <tr key={s.siteId}>
              <td><b>{s.name}</b>{s.isDefault && <span className="chip" style={{ marginLeft: 6 }}>default</span>}
                <br /><small className="muted">ID {s.siteId} · home {s.homeId ? <a href={'#item/' + s.homeId}>{s.homePath}</a> : <code>{s.homePath}</code>}</small></td>
              {edit?.id === s.id ? <>
                <td><textarea aria-label={`Host names for ${s.name}`} rows={3} value={edit.hosts} onChange={e => setEdit({ ...edit, hosts: e.target.value })} /></td>
                <td><input aria-label={`URL for ${s.name}`} value={edit.url} placeholder="https://www.example.com" onChange={e => setEdit({ ...edit, url: e.target.value })} /></td>
                <td><LanguagePick all={config.languages} langs={edit.langs} def={edit.def} onChange={(langs, def) => setEdit({ ...edit, langs, def })} /></td>
                <td />
                <td className="uacts">
                  <button className="mini pri" disabled={busy} onClick={async () => {
                    if (await run(() => api.updateSite(s.id!, { hosts: hostList(edit.hosts), url: edit.url,
                      languages: edit.langs.length === config.languages.length ? [] : edit.langs, defaultLanguage: edit.def }), `${s.name} saved. Publish it to make the change live.`)) { setEdit(null); load(); }
                  }}>Save</button>
                  <button className="mini" onClick={() => setEdit(null)}>Cancel</button>
                </td>
              </> : <>
                <td>{s.hosts.length ? s.hosts.map(h => <div key={h}><code>{h}</code></div>) : <span className="muted">{s.isDefault ? 'Any other host' : 'None yet'}</span>}</td>
                <td>{s.url ? <a href={s.url} target="_blank" rel="noopener">{s.url}</a> : <span className="muted">Not set</span>}</td>
                <td>{s.languages.map(l => <div key={l}>{langName(l)}{l === s.defaultLanguage && s.languages.length > 1 ? <small className="muted"> · default</small> : ''}</div>)}</td>
                <td>{s.live ? <span className="chip ok">Live</span> : <span className="chip warn">Not published</span>}</td>
                <td className="uacts">
                  {s.id ? <>
                    <button className="mini" onClick={() => setEdit({ id: s.id!, hosts: s.hosts.join('\n'), url: s.url, langs: s.languages, def: s.defaultLanguage })}>Edit</button>
                    <button className="mini" disabled={busy} onClick={() => publish(s)}>Publish site</button>
                  </> : <span className="muted">From configuration</span>}
                </td>
              </>}
            </tr>)}</tbody></table></div>}

        <h3>New site</h3>
        <p className="muted">Creates <code>/keystone/content/<i>Name</i>/Home</code> (with the default site's layout) and a Data folder, folders
          named after the site under media library, forms and aliases, and the site definition. Nothing is published until you publish the site;
          pages with workflow (such as the new Home) need approving first.</p>
        <form className="uform" onSubmit={async e => {
          e.preventDefault();
          if (await run(() => api.createSite({ name: form.name.trim(), hosts: hostList(form.hosts), url: form.url.trim(),
            languages: form.langs.length === config.languages.length ? [] : form.langs, defaultLanguage: form.def }),
            `${form.name.trim()} created. Add its pages under its Home, then publish the site.`)) {
            setForm(blank()); load();
            toast(`${form.name.trim()} created. Reload the content tree to see it.`);
          }
        }}>
          <label>Name<input required value={form.name} maxLength={40} placeholder="Globex" onChange={e => setForm(f => ({ ...f, name: e.target.value }))} /></label>
          <label>Host names<textarea rows={2} value={form.hosts} placeholder={'www.globex.com\nglobex.com'} onChange={e => setForm(f => ({ ...f, hosts: e.target.value }))} /></label>
          <label>URL<input value={form.url} placeholder="https://www.globex.com" onChange={e => setForm(f => ({ ...f, url: e.target.value }))} /></label>
          <label>Languages<LanguagePick all={config.languages} langs={form.langs} def={form.def} onChange={(langs, def) => setForm(f => ({ ...f, langs, def }))} /></label>
          <button className="pri" disabled={busy || !form.name.trim()}>Create site</button>
        </form>
      </div>
    </>
  );
}
