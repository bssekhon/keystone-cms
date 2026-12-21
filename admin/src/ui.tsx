import { createContext, ReactNode, useCallback, useContext, useEffect, useRef, useState } from 'react';
import { Config, Me } from './api';

// ---- app-wide context
export interface AppCtx {
  me: Me; config: Config; lang: string; setLang: (l: string) => void;
  db: 'master' | 'web'; setDb: (d: 'master' | 'web') => void;
  toast: (m: string) => void; modal: (node: ReactNode | null) => void;
  treeVersion: number; refreshTree: () => void;
  select: (id: string) => void;
}
export const App = createContext<AppCtx>(null!);
export const useApp = () => useContext(App);

// ---- toast
export function useToast() {
  const [msg, setMsg] = useState<string | null>(null);
  const t = useRef<number>();
  const toast = useCallback((m: string) => {
    setMsg(m);
    window.clearTimeout(t.current);
    t.current = window.setTimeout(() => setMsg(null), 4000);
  }, []);
  const node = msg ? <div className="toast" role="status">{msg}</div> : null;
  return { toast, node };
}

// ---- modal shell
export function Modal({ title, children, onClose }: { title: string; children: ReactNode; onClose: () => void }) {
  const ref = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const k = (e: KeyboardEvent) => { if (e.key === 'Escape') onClose(); };
    document.addEventListener('keydown', k);
    ref.current?.querySelector<HTMLElement>('input:not([type=hidden]),select,button')?.focus();
    return () => document.removeEventListener('keydown', k);
  }, [onClose]);
  return (
    <div className="modal" onClick={e => { if (e.target === e.currentTarget) onClose(); }}>
      <div className="dlg" role="dialog" aria-modal="true" aria-label={title} ref={ref}>
        <h2>{title}</h2>
        {children}
      </div>
    </div>
  );
}

export function Confirm({ title, text, action, onConfirm, onClose }: { title: string; text: string; action: string; onConfirm: () => void; onClose: () => void }) {
  return (
    <Modal title={title} onClose={onClose}>
      <p>{text}</p>
      <div className="acts"><button onClick={onClose}>Cancel</button><button className="pri" onClick={onConfirm}>{action}</button></div>
    </Modal>
  );
}

// ---- choices and the unsaved-changes guard
let modalFn: ((n: ReactNode | null) => void) | null = null;
/** Called once by the app shell so prompts can open from anywhere. */
export const bindModal = (m: (n: ReactNode | null) => void) => { modalFn = m; };

export interface Choice<T> { label: string; value: T; primary?: boolean }
/** Shows a dialog with buttons and resolves with the chosen value, or null when closed or cancelled. */
export function choose<T>(title: string, text: string, options: Choice<T>[]): Promise<T | null> {
  const modal = modalFn;
  if (!modal) return Promise.resolve(null);
  return new Promise(resolve => {
    const done = (v: T | null) => { modal(null); resolve(v); };
    modal(<Modal title={title} onClose={() => done(null)}>
      <p>{text}</p>
      <div className="acts"><button onClick={() => done(null)}>Cancel</button>
        {options.map(o => <button key={o.label} className={o.primary ? 'pri' : ''} onClick={() => done(o.value)}>{o.label}</button>)}</div>
    </Modal>);
  });
}

interface Unsaved { label: string; save: () => Promise<boolean>; discard: () => void }
let unsaved: Unsaved | null = null;
/** The Content tab registers its unsaved changes here (null when there are none). */
export const setUnsaved = (u: Unsaved | null) => { unsaved = u; };
export const hasUnsaved = () => unsaved !== null;
/** Resolves true when it's fine to move on: nothing unsaved, or the user saved or chose not to save. */
export async function confirmLeave(): Promise<boolean> {
  const u = unsaved;
  if (!u) return true;
  const c = await choose('Save your changes?', `${u.label} If you don't save them, they're lost.`,
    [{ label: "Don't save", value: 'discard' as const }, { label: 'Save', value: 'save' as const, primary: true }]);
  if (c === 'discard') { u.discard(); unsaved = null; return true; }
  if (c === 'save') return await u.save();
  return false;
}

/** Runs an async action, shows errors as a toast, and returns whether it succeeded. */
export function useAction() {
  const { toast } = useApp();
  const [busy, setBusy] = useState(false);
  const run = useCallback(async (f: () => Promise<unknown>, ok?: string) => {
    setBusy(true);
    try { await f(); if (ok) toast(ok); return true; }
    catch (e) { toast(e instanceof Error ? e.message : String(e)); return false; }
    finally { setBusy(false); }
  }, [toast]);
  return { run, busy };
}

export const BADGES: Record<string, [string, string]> = {
  Page: ['P', '#1f5fae'], Article: ['A', '#7a3fb0'], Hero: ['H', '#c2410c'], Folder: ['F', '#6b757d'], Image: ['M', '#0f766e'],
  'Media Folder': ['F', '#0f766e'], 'View Rendering': ['R', '#a16207'], 'Placeholder Settings': ['S', '#4b5d6e'], Node: ['N', '#111'],
  'Renderings Folder': ['F', '#a16207'], 'Placeholder Settings Folder': ['F', '#4b5d6e'], Form: ['▤', '#be185d'], 'Forms Folder': ['F', '#be185d'],
  Goal: ['G', '#15803d'], Campaign: ['C', '#b45309'], 'Goals Folder': ['F', '#15803d'], 'Campaigns Folder': ['F', '#b45309'],
  'Dictionary Entry': ['D', '#0e7490'], 'Dictionary Folder': ['F', '#0e7490'],
};
export function Badge({ template }: { template: string }) {
  const [l, c] = BADGES[template] ?? [template.slice(0, 1).toUpperCase(), '#6b757d'];
  return <span className="bd" style={{ background: c }} title={template}>{l}</span>;
}
