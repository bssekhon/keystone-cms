import { useCallback, useEffect, useRef, useState } from 'react';
import { api, ItemDetail, langName, PublishJob, WF } from '../api';
import { Confirm, confirmLeave, useAction, useApp } from '../ui';
import { InsertDialog } from './Dialogs';
import { MoveDialog, RenameDialog, ScheduleChips, UnpublishDialog } from './Structure';
import { ContentTab, HistoryTab, loadImages, VersionsTab } from './ContentTab';
import { ExperienceEditor } from './ExperienceEditor';
import { PresentationTab, PreviewTab, JsonTab } from './Presentation';
import { SecurityTab } from './SecurityTab';
import { FormDesignerTab, SubmissionsTab } from './FormDesigner';
import { AnalyticsReport } from './AnalyticsView';

type Tab = 'content' | 'versions' | 'history' | 'ee' | 'pres' | 'preview' | 'json' | 'security' | 'form' | 'subs' | 'analytics';

export function ItemView({ id }: { id: string }) {
  const { me, lang, db, modal, refreshTree, select, toast } = useApp();
  const [item, setItem] = useState<ItemDetail | null>(null);
  const [version, setVersion] = useState<number | null>(null);
  const [tab, setTab] = useState<Tab>('content');
  const [error, setError] = useState<string | null>(null);
  const { run } = useAction();
  const uploadInput = useRef<HTMLInputElement>(null);
  const [uploading, setUploading] = useState(false);
  const [schedTick, setSchedTick] = useState(0);


  const reload = useCallback(async (v: number | null = version) => {
    try { setItem(await api.item(id, lang, db === 'web' ? null : v, db)); setError(null); }
    catch (e) { setError((e as Error).message); }
  }, [id, lang, version, db]);
  useEffect(() => { reload(version); }, [id, lang, version, db]); // eslint-disable-line react-hooks/exhaustive-deps
  // Forms open on the designer; the Content tab still shows the raw definition.
  useEffect(() => { if (item?.templateName === 'Form') setTab('form'); }, [item?.id]); // eslint-disable-line react-hooks/exhaustive-deps

  if (error) return <div className="panel"><div className="banner red">{error}</div></div>;
  if (!item) return <p className="muted">Loading…</p>;

  const v = item.versions.find(x => x.number === item.version);
  const isPage = !!item.layout;
  const isForm = item.templateName === 'Form';
  const tabs: [Tab, string][] = [...(isForm ? [['form', 'Form Designer'], ...(db === 'master' && item.rights.write ? [['subs', 'Submissions']] : [])] as [Tab, string][] : []),
    ['content', 'Content'], ...(isPage ? [['ee', 'Experience Editor'], ['pres', 'Presentation'], ['preview', 'Preview'], ['json', 'Layout JSON'], ['analytics', 'Analytics']] as [Tab, string][] : []),
    ...(me.role === 'Admin' ? [['security', 'Security']] as [Tab, string][] : []),
    ['versions', `Versions (${item.versions.length})`], ['history', 'History']];
  const activeTab = tabs.some(t => t[0] === tab) ? tab : tabs[0][0];
  const editable = db === 'master' && item.rights.write;
  // Rolls publishing back to version n (newer versions become not publishable), publishes the item, refreshes when done.
  const latest = item.versions.length ? item.versions[item.versions.length - 1] : null;
  const canPublish = db === 'master' && me.role !== 'Author';
  const publishVersion = async (n: number) => {
    let job: PublishJob | null = null;
    if (!await run(async () => { job = await api.publishVersion(item.id, lang, n); })) return;
    for (let i = 0; i < 30 && job && (job as PublishJob).status !== 'Completed' && (job as PublishJob).status !== 'Failed'; i++) {
      await new Promise(r => setTimeout(r, 500));
      job = await api.job((job as PublishJob).id);
    }
    const row = (job as PublishJob | null)?.results.find(r => r.itemId === item.id);
    toast(row ? `${item.name}: ${row.message}` : 'Publish started.');
    reload();
  };
  const ctx = { item, reload: (nv?: number | null) => { if (nv !== undefined && nv !== version) setVersion(nv); else reload(nv ?? version); } };

  // Media folders: upload one or more images straight into this folder.
  const upload = async (files: File[]) => {
    if (!item || files.length === 0) return;
    setUploading(true);
    const done: { id: string; name: string }[] = [];
    const failed: string[] = [];
    for (const file of files) {
      try { done.push(await api.upload(item.id, file, file.name.replace(/\.[^.]+$/, ''))); }
      catch (e) { failed.push(`${file.name}: ${(e as Error).message}`); }
    }
    setUploading(false);
    if (done.length) { loadImages(true); refreshTree(); reload(); }
    if (failed.length) toast(`${done.length} uploaded. Failed: ${failed.join('; ')}`);
    else toast(done.length === 1 ? `${done[0].name} uploaded to ${item.name}.` : `${done.length} images uploaded to ${item.name}.`);
    if (done.length === 1 && !failed.length) select(done[0].id);
  };

  // Moves the item one place up or down among its siblings.
  const nudge = async (by: -1 | 1) => {
    if (!item.parentId) return;
    const sibs = await api.tree(item.parentId, lang);
    const i = sibs.findIndex(s => s.id === item.id);
    const to = i + by;
    if (i < 0 || to < 0 || to >= sibs.length) { toast(by < 0 ? 'Already first.' : 'Already last.'); return; }
    const order = sibs.map(s => s.id);
    order.splice(i, 1);
    order.splice(to, 0, item.id);
    if (await run(() => api.sortChildren(item.parentId!, order), `${item.name} moved ${by < 0 ? 'up' : 'down'}. Publish ${item.breadcrumb.length > 1 ? item.breadcrumb[item.breadcrumb.length - 2].name : 'the parent'} to change the live order.`)) refreshTree();
  };

  const wf = async (action: string) => {
    if (!await confirmLeave()) return;
    if (await run(() => api.workflow(item.id, lang, item.version!, action), `${item.name} v${item.version}: ${action === 'submit' ? 'submitted for approval' : action === 'approve' ? 'approved. Publish to make it live' : 'rejected'}.`)) {
      reload(); refreshTree();
    }
  };

  return (
    <>
      <div className="crumb">
        {item.breadcrumb.map((b, i) => <span key={b.id}>{i > 0 && ' / '}<button onClick={() => select(b.id)}>{b.name}</button></span>)} · <code>{item.id}</code>
      </div>
      <div className="title"><h1>{item.name}</h1>{db === 'web' && <span className="chip">Web database · read only</span>}</div>
      <div className="chips">
        <span className="chip">Template: <b>{item.templateName}</b></span>
        {item.versions.length > 0
          ? <span className="chip">Version
              <select aria-label="Version" value={item.version ?? ''} onChange={async e => { const n = Number(e.target.value); if (await confirmLeave()) setVersion(n); }}>
                {item.versions.map(x => <option key={x.number} value={x.number}>{x.number}{x.publishable ? '' : ' (not publishable)'}</option>)}
              </select> of {item.versions.length} · {langName(lang)}</span>
          : <span className="chip">No {langName(lang)} version</span>}
        {item.workflow && v && <span className={'chip ' + v.state}>{WF[v.state]}</span>}
        {v && <label className="chip" title={canPublish ? 'Only publishable versions are sent to the web database' : 'Approvers and Admins can change this'}>
          <input type="checkbox" checked={v.publishable} disabled={!canPublish}
            onChange={async e => { const on = e.target.checked;
              if (await run(() => api.setPublishable(item.id, lang, v.number, on), `Version ${v.number} is ${on ? '' : 'not '}publishable. Publish the item to apply it.`)) reload(); }} /> Publishable</label>}
        <span className="chip"><span className={item.publish.liveVersion ? 'ok' : 'skip'}>●</span> {item.publish.summary}</span>
        <ScheduleChips itemId={item.id} tick={schedTick} />
        {item.route && <span className="chip">{/^[a-z0-9-]+:\//.test(item.route) ? <>Site: <b>{item.route.split(':')[0]}</b> · Route: <code>{item.route.slice(item.route.indexOf(':') + 1)}</code></>
          : <>Route: <code>{item.route}</code></>}</span>}
      </div>
      <div className="bar">
        {db === 'master' && <>
          {item.rights.create && item.insertOptions.length > 0 && <button onClick={() => modal(<InsertDialog item={item} onClose={() => modal(null)}
            onCreated={nid => { modal(null); refreshTree(); select(nid); }} />)}>+ Insert</button>}
          {item.templateName === 'Media Folder' && item.rights.create && <>
            <input ref={uploadInput} type="file" multiple accept=".png,.jpg,.jpeg,.gif,.webp,.svg" hidden
              onChange={e => { const files = [...(e.target.files ?? [])]; e.target.value = ''; upload(files); }} />
            <button className="pri" disabled={uploading} title="PNG, JPEG, GIF, WebP or SVG, up to 10 MB each"
              onClick={() => uploadInput.current?.click()}>{uploading ? 'Uploading…' : '⬆ Upload images'}</button>
          </>}
          {editable && item.versions.length > 0 && <button onClick={async () => {
            let nv = 0;
            if (await run(async () => { nv = (await api.addVersion(item.id, lang, false)).version; }, 'Version added.')) setVersion(nv);
          }}>+ Version</button>}
          {editable && v && v.number !== item.publish.liveVersion && (me.role !== 'Author' || !item.workflow || v.state === 'Draft') &&
            <button title="Deletes this version. The item's history keeps a record of it." onClick={async () => {
              if (!await confirmLeave()) return;
              modal(<Confirm title={`Delete version ${v.number}?`}
                text={`This permanently deletes version ${v.number} (${langName(lang)}) of ${item.name}. It can't be undone; the history keeps a note that it was deleted.` +
                  (item.versions.length === 1 ? ` It's the only ${langName(lang)} version, so the item will have no ${langName(lang)} content.` : '')}
                action="Delete version" onClose={() => modal(null)} onConfirm={async () => {
                  modal(null);
                  if (await run(() => api.deleteVersion(item.id, lang, v.number), `Version ${v.number} deleted.`)) { refreshTree(); setVersion(null); reload(null); }
                }} />);
            }}>Delete version</button>}
          {editable && v && latest && v.number !== latest.number && (!item.workflow || latest.state === 'Draft') &&
            <button title={`Copies this version's fields into version ${latest.number}. No version is created.`}
              onClick={() => modal(<Confirm title={`Restore version ${v.number}?`}
                text={`This copies version ${v.number}'s fields into version ${latest.number}` + (item.workflow ? ' (the latest draft)' : ' (the latest version)') +
                  ', replacing what it has now. No version is created. Publish the item to put it live.'}
                action="Restore" onClose={() => modal(null)} onConfirm={async () => {
                  modal(null);
                  if (await run(() => api.restoreVersion(item.id, lang, v.number), `Version ${v.number} restored into version ${latest.number}.`)) setVersion(latest.number);
                }} />)}>↺ Restore this version</button>}
          {canPublish && v && latest && v.number !== latest.number && v.number !== item.publish.liveVersion && (!item.workflow || v.state === 'Approved') &&
            <button title="Puts this version live without creating a version"
              onClick={() => modal(<Confirm title={`Publish version ${v.number}?`}
                text={`This publishes version ${v.number} (${langName(lang)}) and unticks Publishable on newer versions, so later publishes keep using version ${v.number}. ` +
                  'No version is created. To go forward again, tick Publishable on a newer version and publish.'}
                action="Publish" onClose={() => modal(null)} onConfirm={() => { modal(null); publishVersion(v.number); }} />)}>⇪ Publish this version</button>}
          {item.rights.write && item.parentId && <button title="Rename this item (its URL changes if it's a page)" onClick={async () => {
            if (await confirmLeave()) modal(<RenameDialog item={item} onClose={() => modal(null)} onDone={() => { refreshTree(); reload(); }} />);
          }}>Rename…</button>}
          {item.rights.delete && item.parentId && <button title="Move this item and its subitems under another item" onClick={async () => {
            if (await confirmLeave()) modal(<MoveDialog item={item} onClose={() => modal(null)} onDone={() => { refreshTree(); reload(); }} />);
          }}>Move…</button>}
          {item.parentId && <span className="seg light" role="group" aria-label="Order">
            <button title="Move up among its siblings" aria-label="Move up" onClick={() => nudge(-1)}>↑</button>
            <button title="Move down among its siblings" aria-label="Move down" onClick={() => nudge(1)}>↓</button>
          </span>}
          {canPublish && item.parentId && <button title="Take it off the live site, now or at a set time" onClick={() =>
            modal(<UnpublishDialog item={item} onClose={() => modal(null)} onDone={() => { setSchedTick(t => t + 1); refreshTree(); reload(); }} />)}>Unpublish…</button>}
          {item.rights.delete && item.parentId && <button onClick={() => modal(<Confirm title={`Delete ${item.name}?`}
            text="This deletes the item and everything under it from master. Publish its parent to remove it from the live site."
            action="Delete" onClose={() => modal(null)} onConfirm={async () => {
              modal(null);
              if (await run(() => api.remove(item.id), `${item.name} deleted.`)) { refreshTree(); select(item.parentId!); }
            }} />)}>Delete</button>}
          {item.workflow && v?.state === 'Draft' && me.role !== 'Approver' && item.rights.write && <button className="pri" onClick={() => wf('submit')}>Submit for approval</button>}
          {item.workflow && v?.state === 'AwaitingApproval' && me.role !== 'Author' && <>
            <button className="pri" onClick={() => wf('approve')}>Approve</button><button onClick={() => wf('reject')}>Reject</button>
          </>}
        </>}
        <span className="gap" />
        <button onClick={() => { reload(); setSchedTick(t => t + 1); toast('Reloaded.'); }}>Refresh</button>
      </div>
      <div className="tabs" role="tablist">
        {tabs.map(([k, l]) => <button key={k} role="tab" aria-selected={activeTab === k} className={activeTab === k ? 'on' : ''} onClick={async () => { if (k !== activeTab && await confirmLeave()) setTab(k); }}>{l}</button>)}
      </div>
      <div className="body">
        {activeTab === 'form' && <FormDesignerTab {...ctx} />}
        {activeTab === 'subs' && <SubmissionsTab {...ctx} />}
        {activeTab === 'analytics' && <AnalyticsReport itemId={item.id} />}
        {activeTab === 'content' && <ContentTab {...ctx} />}
        {activeTab === 'versions' && <VersionsTab {...ctx} />}
        {activeTab === 'history' && <HistoryTab {...ctx} />}
        {activeTab === 'ee' && <ExperienceEditor {...ctx} />}
        {activeTab === 'pres' && <PresentationTab {...ctx} />}
        {activeTab === 'preview' && <PreviewTab {...ctx} />}
        {activeTab === 'json' && <JsonTab {...ctx} />}
        {activeTab === 'security' && <SecurityTab item={item} onChange={() => { reload(); refreshTree(); }} />}
      </div>
    </>
  );
}

export interface ItemCtx { item: ItemDetail; reload: (version?: number | null) => void }
