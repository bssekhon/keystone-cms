import { useEffect, useState } from 'react';
import { api, ItemDetail, langName, PublishJob } from '../api';
import { Modal, useAction, useApp } from '../ui';
import { fmtWhen, inAnHour } from './Structure';

export function PublishDialog({ itemId, onClose }: { itemId: string; onClose: () => void }) {
  const { config, lang, refreshTree } = useApp();
  const [deep, setDeep] = useState(false);
  const [related, setRelated] = useState(true);
  const [langs, setLangs] = useState<string[]>([lang]);
  const [job, setJob] = useState<PublishJob | null>(null);
  const [when, setWhen] = useState<'now' | 'later'>('now');
  const [at, setAt] = useState(inAnHour());
  const { run, busy } = useAction();

  useEffect(() => {
    if (!job || job.status === 'Completed' || job.status === 'Failed') return;
    const t = window.setTimeout(async () => setJob(await api.job(job.id)), 800);
    return () => window.clearTimeout(t);
  }, [job]);
  useEffect(() => { if (job?.status === 'Completed') refreshTree(); }, [job?.status]); // eslint-disable-line react-hooks/exhaustive-deps

  if (job) {
    const done = job.status === 'Completed' || job.status === 'Failed';
    const published = job.results.filter(r => r.outcome === 'published').length;
    return (
      <Modal title={done ? (job.status === 'Failed' ? 'Publish failed' : 'Publish finished') : 'Publishing…'} onClose={onClose}>
        {job.error && <p className="err">{job.error}</p>}
        {done && <p>{published} item version{published === 1 ? '' : 's'} published, {job.results.filter(r => r.outcome === 'skipped').length} skipped.</p>}
        <div className="scroll"><table><thead><tr><th>Item</th><th>Language</th><th>Result</th></tr></thead><tbody>
          {job.results.map((r, i) => <tr key={i}><td>{r.name}</td><td>{r.language}</td><td className={r.outcome === 'skipped' ? 'skip' : 'ok'}>{r.message}</td></tr>)}
        </tbody></table></div>
        <div className="acts"><button className="pri" onClick={onClose}>{done ? 'Done' : 'Close'}</button></div>
      </Modal>
    );
  }
  return (
    <Modal title="Publish item" onClose={onClose}>
      <form onSubmit={e => {
        e.preventDefault();
        if (when === 'now') run(async () => setJob(await api.publish(itemId, deep, related, langs)));
        else run(async () => { await api.createSchedule({ itemId, action: 'publish', runAtUtc: new Date(at).toISOString(), deep, languages: langs }); onClose(); },
          `Publish scheduled for ${fmtWhen(new Date(at).toISOString())}.`);
      }}>
        <fieldset><legend>Scope</legend>
          <label><input type="radio" name="scope" checked={!deep} onChange={() => setDeep(false)} /> This item only</label>
          <label><input type="radio" name="scope" checked={deep} onChange={() => setDeep(true)} /> This item and its subitems</label>
        </fieldset>
        <fieldset><legend>Languages</legend>
          {config.languages.map(l => <label key={l}><input type="checkbox" checked={langs.includes(l)}
            onChange={e => setLangs(s => e.target.checked ? [...s, l] : s.filter(x => x !== l))} /> {langName(l)}</label>)}
        </fieldset>
        <fieldset><legend>Options</legend>
          <label><input type="checkbox" checked={related} onChange={e => setRelated(e.target.checked)} /> Include related items (component content and images)</label>
        </fieldset>
        <fieldset><legend>When</legend>
          <label><input type="radio" name="when" checked={when === 'now'} onChange={() => setWhen('now')} /> Now</label>
          <label><input type="radio" name="when" checked={when === 'later'} onChange={() => setWhen('later')} /> At
            <input type="datetime-local" aria-label="Publish at" value={at} disabled={when !== 'later'} onChange={e => setAt(e.target.value)} style={{ marginLeft: 6 }} /></label>
        </fieldset>
        <p className="muted">Items in workflow publish their latest approved version{when === 'later' ? ' at that time (approve it before then)' : ''}. Only pages whose content changed are rebuilt.
          {when === 'later' && ' Related items are not included in scheduled publishes.'}</p>
        <div className="acts"><button type="button" onClick={onClose}>Cancel</button><button className="pri" disabled={busy || langs.length === 0 || (when === 'later' && !at)}>{when === 'now' ? 'Publish' : 'Schedule'}</button></div>
      </form>
    </Modal>
  );
}

export function InsertDialog({ item, onClose, onCreated }: { item: ItemDetail; onClose: () => void; onCreated: (id: string) => void }) {
  const { lang } = useApp();
  const [template, setTemplate] = useState(item.insertOptions[0]?.id ?? '');
  const [name, setName] = useState('');
  const { run, busy } = useAction();
  return (
    <Modal title={`Insert under ${item.name}`} onClose={onClose}>
      <form onSubmit={e => {
        e.preventDefault();
        run(async () => { const r = await api.create(item.id, template, name, lang); onCreated(r.id); }, `${name} created.`);
      }}>
        <fieldset><legend>Insert options</legend>
          {item.insertOptions.map(o => <label key={o.id}><input type="radio" name="tpl" checked={template === o.id} onChange={() => setTemplate(o.id)} /> {o.name}</label>)}
        </fieldset>
        <label className="muted" htmlFor="insert-name">Item name</label>
        <input id="insert-name" required value={name} onChange={e => setName(e.target.value)} placeholder="e.g. Careers" />
        <div className="acts"><button type="button" onClick={onClose}>Cancel</button><button className="pri" disabled={busy || !template}>Insert</button></div>
      </form>
    </Modal>
  );
}
