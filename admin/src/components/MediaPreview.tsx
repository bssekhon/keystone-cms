import { useEffect, useState } from 'react';
import { api, TreeNode } from '../api';
import { useApp } from '../ui';

/** The CM serves the master copy of an image to signed-in users who can read the item. */
export const mediaUrl = (id: string) => `/api/cm/media/${id}`;

const kb = (n: number) => (n < 1024 ? `${n} B` : n < 1024 * 1024 ? `${(n / 1024).toFixed(1)} KB` : `${(n / 1024 / 1024).toFixed(1)} MB`);

/** Large preview with dimensions, type and size. Shown on Image items. */
export function MediaPreview({ id }: { id: string }) {
  const [state, setState] = useState<{ url: string; size: number; type: string } | 'loading' | 'none' | 'error'>('loading');
  const [dims, setDims] = useState<string | null>(null);

  useEffect(() => {
    let url = '';
    let live = true;
    setState('loading'); setDims(null);
    fetch(mediaUrl(id), { credentials: 'same-origin' })
      .then(async r => {
        if (r.status === 404) { if (live) setState('none'); return; }
        if (!r.ok) throw new Error(String(r.status));
        const blob = await r.blob();
        url = URL.createObjectURL(blob);
        if (live) setState({ url, size: blob.size, type: blob.type || r.headers.get('content-type') || '' });
      })
      .catch(() => { if (live) setState('error'); });
    return () => { live = false; if (url) URL.revokeObjectURL(url); };
  }, [id]);

  if (state === 'loading') return <div className="mediapv"><p className="muted">Loading preview…</p></div>;
  if (state === 'none') return <div className="banner warn"><span>No file is attached to this item.</span></div>;
  if (state === 'error') return <div className="banner red"><span>The preview couldn't be loaded.</span></div>;
  return (
    <figure className="mediapv">
      <div className="checker">
        <img src={state.url} alt="" onLoad={e => { const i = e.currentTarget; if (i.naturalWidth) setDims(`${i.naturalWidth} × ${i.naturalHeight}`); }} />
      </div>
      <figcaption className="muted">
        {[dims, state.type, kb(state.size)].filter(Boolean).join(' · ')} · <a href={mediaUrl(id)} target="_blank" rel="noopener">Open full size</a>
      </figcaption>
    </figure>
  );
}

/** Small thumbnail, e.g. beside an image field. */
export function Thumb({ id, size = 48 }: { id: string; size?: number }) {
  const [broken, setBroken] = useState(false);
  useEffect(() => setBroken(false), [id]);
  return <span className="thumb checker" style={{ width: size, height: size }}>
    {broken ? <span className="muted">?</span> : <img src={mediaUrl(id)} alt="" loading="lazy" onError={() => setBroken(true)} />}
  </span>;
}

/** Thumbnails of the images and folders in a media folder. */
export function MediaGrid({ folderId, stamp }: { folderId: string; stamp: unknown }) {
  const { lang, db, select } = useApp();
  const [kids, setKids] = useState<TreeNode[] | null>(null);
  useEffect(() => {
    let live = true;
    api.tree(folderId, lang, db).then(k => { if (live) setKids(k); }).catch(() => { if (live) setKids([]); });
    return () => { live = false; };
  }, [folderId, lang, db, stamp]);

  if (!kids) return <p className="muted">Loading…</p>;
  if (kids.length === 0) return <div className="banner"><span>{db === 'web' ? 'Nothing in this folder has been published.' : <>This folder is empty. Use <b>Upload images</b> above to add some.</>}</span></div>;
  return (
    <div className="mediagrid">
      {kids.map(k => (
        <button key={k.id} className="tile" onClick={() => select(k.id)} title={k.name}>
          {k.templateName === 'Image' ? <Thumb id={k.id} size={120} /> : <span className="thumb folder" style={{ width: 120, height: 120 }}>📁</span>}
          <span className="tname">{k.name}</span>
        </button>
      ))}
    </div>
  );
}
