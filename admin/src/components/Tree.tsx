import { useCallback, useEffect, useState } from 'react';
import { api, SearchHit, TreeNode, WF } from '../api';
import { Badge, useApp } from '../ui';

/** Lazy-loading content tree. Children are fetched when a node opens, already filtered by item security. */
export function Tree({ selected }: { selected: string | null }) {
  const { lang, db, treeVersion, select, toast, config } = useApp();
  const [kids, setKids] = useState<Record<string, TreeNode[]>>({});
  const [open, setOpen] = useState<Set<string>>(() => new Set());
  const [query, setQuery] = useState('');
  const [hits, setHits] = useState<SearchHit[] | null>(null);

  const load = useCallback(async (parent: string | null) => {
    try {
      const list = await api.tree(parent, lang, db);
      setKids(k => ({ ...k, [parent ?? 'root']: list }));
      return list;
    } catch (e) { toast((e as Error).message); return []; }
  }, [lang, db, toast]);

  // Reload the root and every open node when content changes.
  useEffect(() => {
    (async () => {
      const roots = await load(null);
      const toOpen = new Set(open);
      if (toOpen.size === 0) {
        // Open the path to the selected item, or the first two levels.
        if (selected) {
          try { (await api.item(selected, lang, null, db)).breadcrumb.slice(0, -1).forEach(b => toOpen.add(b.id)); } catch { /* not readable */ }
        } else {
          // Open the path down to the site's home page.
          let level = roots;
          for (const name of config.siteRoot.split('/').filter(Boolean)) {
            const node = level.find(n => n.name.toLowerCase() === name.toLowerCase());
            if (!node) break;
            toOpen.add(node.id);
            level = await load(node.id);
          }
        }
        setOpen(toOpen);
      }
      await Promise.all([...toOpen].map(id => load(id)));
    })();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [treeVersion, lang, load]);

  // Open the path to an item selected from elsewhere (search, breadcrumbs, links).
  useEffect(() => {
    if (!selected) return;
    api.item(selected, lang, null, db).then(d => {
      const ids = d.breadcrumb.slice(0, -1).map(b => b.id).filter(id => !open.has(id));
      if (ids.length === 0) return;
      setOpen(o => new Set([...o, ...ids]));
      ids.forEach(id => load(id));
    }).catch(() => { /* not readable */ });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [selected]);

  useEffect(() => {
    if (!query.trim()) { setHits(null); return; }
    const t = window.setTimeout(async () => {
      try { setHits((await api.search(query, lang)).hits); } catch (e) { toast((e as Error).message); }
    }, 250);
    return () => window.clearTimeout(t);
  }, [query, lang, toast]);

  const toggle = (id: string) => {
    setOpen(o => {
      const n = new Set(o);
      if (n.has(id)) n.delete(id); else { n.add(id); if (!kids[id]) load(id); }
      return n;
    });
  };

  const render = (nodes: TreeNode[] | undefined, depth: number): JSX.Element[] => (nodes ?? []).flatMap(n => [
    <div key={n.id} className={'node' + (n.id === selected ? ' sel' : '')} style={{ paddingLeft: 6 + depth * 14 }} onClick={() => select(n.id)}>
      {n.hasChildren
        ? <button className="tw" aria-label={(open.has(n.id) ? 'Collapse ' : 'Expand ') + n.name} onClick={e => { e.stopPropagation(); toggle(n.id); }}>{open.has(n.id) ? '▾' : '▸'}</button>
        : <span className="sp" />}
      <Badge template={n.templateName} />{n.name}
      {n.hasRules && <span className="acl" title="Has security rules" />}
      {(n.latestState === 'Draft' || n.latestState === 'AwaitingApproval') && <span className={'dot ' + n.latestState} title={WF[n.latestState]} />}
    </div>,
    ...(open.has(n.id) ? render(kids[n.id], depth + 1) : []),
  ]);

  return (
    <>
      <input type="search" placeholder="Search content" aria-label="Search content" value={query} onChange={e => setQuery(e.target.value)} />
      {hits && (
        <div className="hits">
          {hits.length === 0 && <p className="muted">No matches.</p>}
          {hits.map(h => (
            <button key={h.itemId} className="hit" onClick={() => { select(h.itemId); setQuery(''); }}>
              <b>{h.title}</b><span className="muted">{h.path.replace('/keystone/content', '')} · {h.templateName}</span>
            </button>
          ))}
        </div>
      )}
      {render(kids.root, 0)}
      <p className="muted" style={{ padding: '8px 6px 0' }}>Dots mark versions in Draft (amber) or Awaiting approval (red).</p>
    </>
  );
}
