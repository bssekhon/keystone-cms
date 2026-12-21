import { useEffect, useState } from 'react';
import { AliasFolder, AliasView, api, ItemDetail, PublishJob } from '../api';
import { choose, useAction, useApp } from '../ui';

/**
 * Aliases of a page (Presentation tab): extra URLs for it, such as /promo for /services/summer-offer. Pages below it work
 * through the alias too. Aliases are items under /keystone/aliases and go live when they're published.
 */
export function AliasesPanel({ item }: { item: ItemDetail }) {
  const { me, config, toast } = useApp();
  const { run } = useAction();
  const [list, setList] = useState<AliasView[] | null>(null);
  const [rootId, setRootId] = useState<string | null>(null);
  const [folders, setFolders] = useState<AliasFolder[]>([]);
  const [folderId, setFolderId] = useState('');
  const [alias, setAlias] = useState('');
  const [redirect, setRedirect] = useState(false);
  const [publishing, setPublishing] = useState(false);
  const canPublish = me.role !== 'Author';
  const route = item.route ?? '/';
  const site = config.deliveryBaseUrl.replace(/\/$/, '');

  const load = () => api.aliases(item.id).then(r => { setList(r.aliases); setRootId(r.rootId); setFolders(r.folders ?? []); }, () => setList([]));
  useEffect(() => { setList(null); load(); }, [item.id]);   // eslint-disable-line react-hooks/exhaustive-deps

  const typed = alias.trim().replace(/^\/+|\/+$/g, '').toLowerCase().replace(/ /g, '-');
  const add = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!typed) return;
    if (await run(() => api.addAlias(item.id, typed, redirect, folderId), `/${typed} added. ${canPublish ? 'Publish aliases to make it live.' : 'It goes live when an Approver publishes aliases.'}`)) {
      setAlias(''); setRedirect(false); load();
    }
  };
  const remove = async (a: AliasView) => {
    if (!await choose('Remove alias?', `${a.alias} will stop working once aliases are published.`, [{ label: 'Remove alias', value: true, primary: true }])) return;
    if (await run(() => api.removeAlias(a.id), `${a.alias} removed. ${canPublish ? 'Publish aliases to take it off the site.' : 'It stays on the site until aliases are published.'}`)) load();
  };
  const publish = async () => {
    if (!rootId) return;
    setPublishing(true);
    try {
      let job: PublishJob | null = null;
      if (!await run(async () => { job = await api.publish(rootId, true, false, [config.defaultLanguage]); })) return;
      for (let i = 0; i < 30 && job && (job as PublishJob).status !== 'Completed' && (job as PublishJob).status !== 'Failed'; i++) {
        await new Promise(r => setTimeout(r, 500));
        job = await api.job((job as PublishJob).id);
      }
      toast((job as PublishJob | null)?.status === 'Failed' ? 'Publishing aliases failed. See Publishing for details.' : 'Aliases published.');
      load();
    } finally { setPublishing(false); }
  };

  return (
    <section className="aliases">
      <h3>Aliases</h3>
      <p className="muted">Other addresses for this page. Pages below it work through an alias too: with <code>/promo</code>,{' '}
        <code>/promo/<i>child</i></code> shows <code>{route === '/' ? '' : route}/<i>child</i></code>. Pages always win over aliases. To group aliases, add folders under <i>aliases</i> in the content tree (Insert → Folder); folders aren't part of the URL.</p>
      {list === null ? <p className="muted">Loading…</p> : list.length === 0 ? <p className="muted">No aliases yet.</p> :
        <div className="scroll"><table><thead><tr><th>Alias</th>{folders.length > 0 && <th>Folder</th>}<th>What it does</th><th>Status</th><th /></tr></thead>
          <tbody>{list.map(a => <tr key={a.id}>
            <td>{a.live && site ? <a href={site + a.alias} target="_blank" rel="noopener">{a.alias}</a> : <code>{a.alias}</code>}</td>
            {folders.length > 0 && <td className="muted">{a.folder || '—'}</td>}
            <td>{a.redirect ? <>Redirects to <code>{route}</code> (301)</> : 'Shows this page at the alias address'}</td>
            <td>{a.live ? <span className="chip ok">Live</span> : <span className="chip warn">Not published</span>}</td>
            <td><button type="button" disabled={!item.rights.write} onClick={() => remove(a)}>Remove</button></td>
          </tr>)}</tbody></table></div>}
      {item.rights.read && <form className="row alias-add" onSubmit={add}>
        <span className="alias-prefix">
          <span className="muted">/</span>
          <input aria-label="New alias" placeholder="promo or summer/sale" value={alias} maxLength={200} onChange={e => setAlias(e.target.value)} />
        </span>
        {folders.length > 0 && <select aria-label="Alias folder" title="Folders only organize aliases; they aren't part of the URL" value={folderId} onChange={e => setFolderId(e.target.value)}>
          <option value="">Top level</option>
          {folders.map(f => <option key={f.id} value={f.id}>In folder: {f.path}</option>)}
        </select>}
        <label className="muted" title="Off: the page is shown at the alias address, with a canonical link to its own URL.">
          <input type="checkbox" checked={redirect} onChange={e => setRedirect(e.target.checked)} /> Redirect to the page's URL</label>
        <button className="pri" disabled={!typed}>Add alias</button>
      </form>}
      {canPublish && <div className="row" style={{ marginTop: 8 }}>
        <span className="muted">Aliases, and removing them, take effect when the aliases folder is published.</span>
        <span className="gap" />
        <button type="button" disabled={publishing || !rootId} onClick={publish}>{publishing ? 'Publishing…' : 'Publish aliases'}</button>
      </div>}
    </section>
  );
}
