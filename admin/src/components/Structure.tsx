import { useEffect, useState } from 'react';
import { api, ItemDetail, langName, ScheduleView, StructureResult, TreeNode } from '../api';
import { Modal, useAction, useApp } from '../ui';

// ---------------------------------------------------------------------------------------------- rename and move

/** What a rename or move did: redirects added for old URLs, and notes (e.g. "publish to make it live"). */
function ResultNote({ r }: { r: StructureResult }) {
  if (r.redirects.length === 0 && r.notes.length === 0) return null;
  return <div className="banner">
    <div>
      {r.redirects.length > 0 && <><b>Old URLs redirect to the new ones:</b><ul>{r.redirects.map(x => <li key={x}><code>{x}</code></li>)}</ul></>}
      {r.notes.map(n => <p key={n}>{n}</p>)}
    </div>
  </div>;
}

function KeepUrls({ value, onChange }: { value: boolean; onChange: (v: boolean) => void }) {
  return <label title="Adds a redirect alias from each live URL in this branch to its new address (published pages only)">
    <input type="checkbox" checked={value} onChange={e => onChange(e.target.checked)} /> Keep old URLs working (add redirects)</label>;
}

export function RenameDialog({ item, onClose, onDone }: { item: ItemDetail; onClose: () => void; onDone: () => void }) {
  const [name, setName] = useState(item.name);
  const [keep, setKeep] = useState(true);
  const [result, setResult] = useState<StructureResult | null>(null);
  const { run, busy } = useAction();
  if (result) return <Modal title={`Renamed to ${result.name}`} onClose={onClose}>
    <p>The new name is in master now. <b>Publish the item{result.redirects.length ? ' and the redirects' : ''}</b> to change the live site; its published subitems follow.</p>
    <ResultNote r={result} />
    <div className="acts"><button className="pri" onClick={onClose}>Done</button></div>
  </Modal>;
  return (
    <Modal title={`Rename ${item.name}`} onClose={onClose}>
      <form onSubmit={e => {
        e.preventDefault();
        run(async () => { setResult(await api.rename(item.id, name.trim(), keep)); onDone(); });
      }}>
        <label className="muted" htmlFor="rename-name">New name</label>
        <input id="rename-name" required maxLength={100} value={name} onChange={e => setName(e.target.value)} />
        {item.layout && <p className="muted">Page names are part of their URL: renaming changes this page's URL and its subpages'.</p>}
        <KeepUrls value={keep} onChange={setKeep} />
        <div className="acts"><button type="button" onClick={onClose}>Cancel</button><button className="pri" disabled={busy || !name.trim() || name.trim() === item.name}>Rename</button></div>
      </form>
    </Modal>
  );
}

/** A lazily loaded tree to pick a new parent; the item being moved (and its branch) can't be picked. */
function TreePick({ parentId, depth, exclude, value, onPick }: { parentId: string | null; depth: number; exclude: string; value: string | null; onPick: (n: TreeNode) => void }) {
  const { lang } = useApp();
  const [nodes, setNodes] = useState<TreeNode[] | null>(null);
  const [open, setOpen] = useState<Record<string, boolean>>({});
  useEffect(() => { api.tree(parentId, lang).then(setNodes).catch(() => setNodes([])); }, [parentId, lang]);
  if (!nodes) return <p className="muted" style={{ marginLeft: depth * 16 }}>Loading…</p>;
  return <ul className="pick">
    {nodes.filter(n => n.id !== exclude).map(n => <li key={n.id}>
      <span style={{ paddingLeft: depth * 16 }}>
        {n.hasChildren ? <button type="button" className="tw" aria-label={(open[n.id] ? 'Collapse ' : 'Expand ') + n.name} onClick={() => setOpen(o => ({ ...o, [n.id]: !o[n.id] }))}>{open[n.id] ? '▾' : '▸'}</button> : <span className="tw" />}
        <button type="button" className={'nm' + (value === n.id ? ' on' : '')} aria-pressed={value === n.id} onClick={() => onPick(n)}>{n.name}</button>
        <small className="muted"> {n.templateName}</small>
      </span>
      {open[n.id] && <TreePick parentId={n.id} depth={depth + 1} exclude={exclude} value={value} onPick={onPick} />}
    </li>)}
  </ul>;
}

export function MoveDialog({ item, onClose, onDone }: { item: ItemDetail; onClose: () => void; onDone: (id: string) => void }) {
  const [target, setTarget] = useState<TreeNode | null>(null);
  const [keep, setKeep] = useState(true);
  const [result, setResult] = useState<StructureResult | null>(null);
  const { run, busy } = useAction();
  if (result) return <Modal title={`${item.name} moved`} onClose={onClose}>
    <p>It's now at <code>{result.path}</code> in master. <b>Publish it{result.redirects.length ? ' and the redirects' : ''}</b> to move it on the live site; its published subitems follow.</p>
    <ResultNote r={result} />
    <div className="acts"><button className="pri" onClick={onClose}>Done</button></div>
  </Modal>;
  return (
    <Modal title={`Move ${item.name}`} onClose={onClose}>
      <form onSubmit={e => {
        e.preventDefault();
        if (target) run(async () => { setResult(await api.move(item.id, target.id, null, keep)); onDone(item.id); });
      }}>
        <p className="muted">Pick the new parent. {item.name} and everything under it move there, at the end of its items.</p>
        <div className="pickbox"><TreePick parentId={null} depth={0} exclude={item.id} value={target?.id ?? null} onPick={setTarget} /></div>
        {target && <p>Move under <b>{target.name}</b>.</p>}
        <KeepUrls value={keep} onChange={setKeep} />
        <div className="acts"><button type="button" onClick={onClose}>Cancel</button><button className="pri" disabled={busy || !target || target.id === item.parentId}>Move</button></div>
      </form>
    </Modal>
  );
}

// ---------------------------------------------------------------------------------------------- scheduling

const pad = (n: number) => String(n).padStart(2, '0');
/** A datetime-local value (the browser's time zone) an hour from now, on the hour. */
export const inAnHour = () => {
  const d = new Date(Date.now() + 3600_000);
  d.setMinutes(0, 0, 0);
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:00`;
};
export const fmtWhen = (utc: string) => new Date(utc).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' });

export function UnpublishDialog({ item, onClose, onDone }: { item: ItemDetail; onClose: () => void; onDone: () => void }) {
  const [when, setWhen] = useState<'now' | 'later'>('now');
  const [at, setAt] = useState(inAnHour());
  const { run, busy } = useAction();
  return (
    <Modal title={`Unpublish ${item.name}?`} onClose={onClose}>
      <form onSubmit={e => {
        e.preventDefault();
        run(async () => {
          if (when === 'now') { const r = await api.unpublish(item.id); onDone(); onClose(); return r; }
          await api.createSchedule({ itemId: item.id, action: 'unpublish', runAtUtc: new Date(at).toISOString(), deep: false, languages: [] });
          onDone(); onClose();
        }, when === 'now' ? `${item.name} was taken off the site.` : `${item.name} will be unpublished ${fmtWhen(new Date(at).toISOString())}.`);
      }}>
        <p>This takes {item.name} and everything under it off the live site, in every language. Master keeps it all.
          Its versions are marked not publishable, so publishing its parent won't bring it back; tick Publishable on a version and publish to put it back.</p>
        <fieldset><legend>When</legend>
          <label><input type="radio" name="when" checked={when === 'now'} onChange={() => setWhen('now')} /> Now</label>
          <label><input type="radio" name="when" checked={when === 'later'} onChange={() => setWhen('later')} /> At
            <input type="datetime-local" value={at} disabled={when !== 'later'} onChange={e => setAt(e.target.value)} style={{ marginLeft: 6 }} /></label>
        </fieldset>
        <div className="acts"><button type="button" onClick={onClose}>Cancel</button>
          <button className="pri danger" disabled={busy || (when === 'later' && !at)}>{when === 'now' ? 'Unpublish now' : 'Schedule'}</button></div>
      </form>
    </Modal>
  );
}

/** Chips for an item's waiting schedules, each with a cancel button (Approvers and Admins). */
export function ScheduleChips({ itemId, tick }: { itemId: string; tick: number }) {
  const { me } = useApp();
  const [list, setList] = useState<ScheduleView[]>([]);
  const { run } = useAction();
  const load = () => api.schedules(itemId).then(setList).catch(() => setList([]));
  useEffect(() => { load(); }, [itemId, tick]); // eslint-disable-line react-hooks/exhaustive-deps
  return <>{list.map(s => <span key={s.id} className="chip sched" title={`Scheduled by ${s.createdBy} · ${s.languages.map(langName).join(', ')}${s.deep ? ' · with subitems' : ''}`}>
    ⏱ {s.action === 'publish' ? 'Publish' : 'Unpublish'} {fmtWhen(s.runAtUtc)}
    {me.role !== 'Author' && <button className="x" aria-label="Cancel this schedule" title="Cancel"
      onClick={async () => { if (await run(() => api.cancelSchedule(s.id), 'Schedule cancelled.')) load(); }}>×</button>}
  </span>)}</>;
}

/** Waiting and recent schedules, for the Publishing page. */
export function SchedulesView() {
  const { select } = useApp();
  const [list, setList] = useState<ScheduleView[] | null>(null);
  const [runs, setRuns] = useState<import('../api').ScheduleRun[]>([]);
  const [tick, setTick] = useState(0);
  const { run } = useAction();
  useEffect(() => {
    api.schedules().then(setList).catch(() => setList([]));
    api.scheduleHistory().then(setRuns).catch(() => setRuns([]));
  }, [tick]);
  return (
    <div className="panel">
      <div className="crumb">Control Panel · Publishing</div>
      <h1>Scheduled publishing</h1>
      <p className="muted">Publishes and unpublishes waiting for their time (shown in your time zone). The CM server checks every 30 seconds and runs each one
        with its creator's current rights; a publish still follows workflow, so a version that isn't approved by then is skipped.
        Schedule from an item's Publish… dialog or its Unpublish button.</p>
      <div className="bar"><span className="gap" /><button onClick={() => setTick(t => t + 1)}>Refresh</button></div>
      {!list ? <p className="muted">Loading…</p> : list.length === 0 ? <p>Nothing is scheduled.</p> :
        <div className="scroll"><table><thead><tr><th>When</th><th>Action</th><th>Item</th><th>Languages</th><th>By</th><th /></tr></thead><tbody>
          {list.map(s => <tr key={s.id}>
            <td>{fmtWhen(s.runAtUtc)}</td><td>{s.action === 'publish' ? (s.deep ? 'Publish with subitems' : 'Publish') : 'Unpublish'}</td>
            <td><a href={'#item/' + s.itemId} onClick={e => { e.preventDefault(); select(s.itemId); }}>{s.itemName}</a><br /><small className="muted">{s.itemPath}</small></td>
            <td>{s.languages.map(langName).join(', ')}</td><td>{s.createdBy}</td>
            <td><button onClick={async () => { if (await run(() => api.cancelSchedule(s.id), 'Schedule cancelled.')) setTick(t => t + 1); }}>Cancel</button></td>
          </tr>)}
        </tbody></table></div>}
      <h2>Recently run</h2>
      {runs.length === 0 ? <p className="muted">None yet.</p> :
        <div className="scroll"><table><thead><tr><th>Ran</th><th>Action</th><th>Item</th><th>Result</th></tr></thead><tbody>
          {runs.map(r => <tr key={r.id}><td>{fmtWhen(r.ranUtc)}</td><td>{r.action}</td><td>{r.itemName}</td>
            <td className={r.outcome.startsWith('Failed') || r.outcome.startsWith('Skipped') ? 'skip' : 'ok'}>{r.outcome}</td></tr>)}
        </tbody></table></div>}
    </div>
  );
}
