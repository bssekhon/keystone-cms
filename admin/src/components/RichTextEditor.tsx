import { useEffect, useMemo, useRef, useState } from 'react';
import { api, PageRef } from '../api';

// Rich text fields hold a small, safe subset of HTML. The server sanitizes on save (RichText.Sanitize); this mirrors its
// allowlist so pasted Word or web content is cleaned while editing, and so the editor shows what will be stored.
const TAGS: Record<string, string> = {
  P: 'p', DIV: 'p', BR: 'br', STRONG: 'strong', B: 'strong', EM: 'em', I: 'em', U: 'u', S: 's', STRIKE: 's', DEL: 's',
  H1: 'h2', H2: 'h2', H3: 'h3', H4: 'h4', H5: 'h4', H6: 'h4', UL: 'ul', OL: 'ol', LI: 'li', A: 'a', BLOCKQUOTE: 'blockquote', CODE: 'code', PRE: 'pre',
};
const DROP = new Set(['SCRIPT', 'STYLE', 'IFRAME', 'OBJECT', 'EMBED', 'NOSCRIPT', 'TEMPLATE', 'SVG', 'MATH', 'HEAD', 'TITLE', 'TEXTAREA', 'SELECT', 'BUTTON', 'FORM', 'META', 'LINK']);
const BLOCK = new Set(['p', 'h2', 'h3', 'h4', 'ul', 'ol', 'blockquote', 'pre']);

/** True when a stored value is HTML from this editor; older values are plain text with blank lines between paragraphs. */
export const isHtml = (v: string) => /<\s*\/?\s*(p|br|strong|b|em|i|u|s|h[1-6]|ul|ol|li|a|blockquote|code|pre|div|span)\b/i.test(v);
const esc = (s: string) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
export const fromPlain = (t: string) => t.replace(/\r\n?/g, '\n').split(/\n\s*\n/).map(p => p.trim()).filter(Boolean)
  .map(p => '<p>' + esc(p).replace(/\n/g, '<br>') + '</p>').join('');
/** Safe HTML for any stored value. */
export const toHtml = (v: string) => isHtml(v) ? cleanHtml(v) : fromPlain(v);

/** http(s), mailto, tel, site-relative paths and #anchors only (same rule as the server). */
export function safeHref(href: string | null | undefined): string | null {
  const h = (href ?? '').trim();
  if (!h || /[\u0000-\u001f]/.test(h)) return null;
  if (h.startsWith('/') && !h.startsWith('//')) return h;
  if (h.startsWith('#')) return h;
  if (/^item:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(h)) return h.toLowerCase();
  try { return ['http:', 'https:', 'mailto:', 'tel:'].includes(new URL(h).protocol) ? h : null; } catch { return null; }
}

export function cleanHtml(html: string): string {
  const src = new DOMParser().parseFromString(`<body>${html}</body>`, 'text/html').body;
  const out = document.implementation.createHTMLDocument('');
  const walk = (from: Node, to: Node) => from.childNodes.forEach(n => {
    if (n.nodeType === Node.TEXT_NODE) { to.appendChild(out.createTextNode(n.textContent ?? '')); return; }
    if (n.nodeType !== Node.ELEMENT_NODE) return;
    const el = n as Element, name = el.tagName.toUpperCase();
    if (DROP.has(name)) return;
    const tag = TAGS[name];
    if (!tag) { walk(el, to); return; }                    // unknown tag (span, font…): keep its text
    if (tag === 'a') {
      const href = safeHref(el.getAttribute('href'));
      if (!href) { walk(el, to); return; }
      const a = out.createElement('a'); a.setAttribute('href', href); walk(el, a); to.appendChild(a); return;
    }
    const e = out.createElement(tag);
    if (tag !== 'br') walk(el, e);
    to.appendChild(e);
  });
  const root = out.createElement('div');
  walk(src, root);
  // Text typed straight into an empty editor sits outside any block: wrap runs of inline content in paragraphs.
  const wrapped = out.createElement('div');
  let para: HTMLElement | null = null;
  [...root.childNodes].forEach(n => {
    const block = n.nodeType === Node.ELEMENT_NODE && BLOCK.has((n as Element).tagName.toLowerCase());
    if (block) { para = null; wrapped.appendChild(n); return; }
    if (!para) {
      if (n.nodeType === Node.TEXT_NODE && !(n.textContent ?? '').trim()) return;
      para = out.createElement('p'); wrapped.appendChild(para);
    }
    para.appendChild(n);
  });
  // Lists may only hold list items.
  wrapped.querySelectorAll('ul,ol').forEach(list => [...list.childNodes].forEach(c => {
    if (c.nodeType === Node.ELEMENT_NODE && (c as Element).tagName === 'LI') return;
    if (c.nodeType === Node.TEXT_NODE && !(c.textContent ?? '').trim()) { c.remove(); return; }
    const li = out.createElement('li'); list.replaceChild(li, c); li.appendChild(c);
  }));
  // Empty wrappers left behind by editing (lists in Chrome leave an empty paragraph around them).
  wrapped.querySelectorAll('strong,em,u,s,code,a,p,h2,h3,h4').forEach(e => { if (!e.childNodes.length) e.remove(); });
  const s = wrapped.innerHTML.trim();
  return /^(?:<p>(?:\s|<br>|&nbsp;)*<\/p>|<br>|\s)*$/.test(s) ? '' : s;
}

const BLOCKS: [string, string][] = [['p', 'Paragraph'], ['h2', 'Heading 2'], ['h3', 'Heading 3'], ['h4', 'Heading 4'], ['blockquote', 'Quote'], ['pre', 'Code block']];
const MARKS: [string, string, string, string][] = [
  ['bold', 'B', 'Bold (Ctrl+B)', 'b'], ['italic', 'I', 'Italic (Ctrl+I)', 'i'], ['underline', 'U', 'Underline (Ctrl+U)', 'u'], ['strikeThrough', 'S', 'Strikethrough', 's'],
];
const exec = (cmd: string, arg?: string) => document.execCommand(cmd, false, arg);

/**
 * Rich text editor: contentEditable with a toolbar. It reports cleaned HTML through onChange; when the text is back to what
 * it was loaded with, it reports the original value, so an unchanged field (even an old plain-text one) isn't marked unsaved.
 * In inline mode (Experience Editor) the toolbar shows while editing and onCommit runs when focus leaves the editor.
 */
export function RichTextEditor({ id, value, disabled, onChange, inline, onCommit, label }: {
  id?: string; value: string; disabled?: boolean; onChange?: (v: string) => void; inline?: boolean; onCommit?: (v: string) => void; label?: string;
}) {
  const box = useRef<HTMLDivElement>(null);
  const ed = useRef<HTMLDivElement>(null);
  const shown = useRef<string | null>(null);   // the value currently in the editor
  const base = useRef(value);                   // the value it was loaded with
  const saved = useRef<Range | null>(null);
  const reloadOnly = useRef(false);            // reload after the HTML view, keeping `base`
  const [source, setSource] = useState<string | null>(null);
  const [link, setLink] = useState<string | null>(null);     // the link box is open, with this starting address
  const [linkHref, setLinkHref] = useState<string | null>(null);   // where the link at the cursor points
  const [state, setState] = useState<{ marks: Record<string, boolean>; block: string; ul: boolean; ol: boolean; a: boolean }>({ marks: {}, block: 'p', ul: false, ol: false, a: false });
  const [focused, setFocused] = useState(false);

  // Load the value, and reload it whenever it changes from outside (Discard, Reset to standard value, AI suggestion…).
  useEffect(() => {
    if (shown.current === value || !ed.current) return;
    ed.current.innerHTML = toHtml(value);
    if (!reloadOnly.current) base.current = value;
    reloadOnly.current = false;
    shown.current = value;
  }, [value, source]);

  const report = (html: string) => {
    const clean = cleanHtml(html);
    const v = clean === toHtml(base.current) ? base.current : clean;
    if (v === shown.current) return;
    shown.current = v;
    onChange?.(v);
  };
  const input = () => { if (ed.current) report(ed.current.innerHTML); refresh(); };

  const inside = () => {
    const sel = document.getSelection();
    return !!(sel && sel.rangeCount && ed.current?.contains(sel.getRangeAt(0).commonAncestorContainer));
  };
  const refresh = () => {
    if (!inside()) return;
    const raw = String(document.queryCommandValue('formatBlock') || 'p').toLowerCase().replace(/[<>]/g, '');
    const anchor = document.getSelection()?.anchorNode;
    setState({
      marks: Object.fromEntries(MARKS.map(([c]) => [c, document.queryCommandState(c)])),
      block: BLOCKS.some(([t]) => t === raw) ? raw : raw === 'h1' ? 'h2' : 'p',
      ul: document.queryCommandState('insertUnorderedList'), ol: document.queryCommandState('insertOrderedList'),
      a: !!(anchor && (anchor.nodeType === 1 ? anchor as Element : anchor.parentElement)?.closest('a')),
    });
    setLinkHref((anchor && (anchor.nodeType === 1 ? anchor as Element : anchor.parentElement)?.closest('a')?.getAttribute('href')) ?? null);
  };
  useEffect(() => {
    document.addEventListener('selectionchange', refresh);
    return () => document.removeEventListener('selectionchange', refresh);
  });

  const run = (cmd: string, arg?: string) => {
    if (disabled) return;
    ed.current?.focus();
    // Focusing moves the caret, so put back the selection saved before the link box or style menu took focus.
    if (saved.current) { const sel = document.getSelection(); sel?.removeAllRanges(); sel?.addRange(saved.current); saved.current = null; }
    exec(cmd, arg);
    input();
  };
  const block = (tag: string) => {
    // Toggling a quote or code block off goes back to a paragraph.
    run('formatBlock', `<${tag === state.block && tag !== 'p' ? 'p' : tag}>`);
  };
  const openLink = () => {
    const sel = document.getSelection();
    if (!inside() || !sel || sel.isCollapsed && !state.a) return;
    const a = (sel.anchorNode?.nodeType === 1 ? sel.anchorNode as Element : sel.anchorNode?.parentElement)?.closest('a');
    const range = sel.getRangeAt(0).cloneRange();
    if (a && sel.isCollapsed) range.selectNodeContents(a);   // the cursor is in a link: change the whole link
    // Double-click selects the word and the space after it: keep the space out of the link.
    while (!a && range.endContainer.nodeType === Node.TEXT_NODE && range.endOffset > 0 && range.toString().length > 1
      && /\s/.test(range.endContainer.textContent![range.endOffset - 1])) range.setEnd(range.endContainer, range.endOffset - 1);
    saved.current = range;
    setLink(a?.getAttribute('href') ?? '');
  };
  const applyLink = (h: string) => {
    const href = safeHref(h);
    if (!href) return;
    setLink(null);
    run('createLink', href);
  };

  const leave = (e: React.FocusEvent) => {
    if (box.current?.contains(e.relatedTarget as Node)) return;   // focus moved to the toolbar
    setFocused(false); setLink(null);
    if (inline && onCommit && shown.current !== null && shown.current !== base.current) onCommit(shown.current);
  };

  const keep = (e: React.MouseEvent) => e.preventDefault();       // toolbar clicks keep the text selection
  const toolbar = (!inline || focused) && !disabled && (
    <div className="rte-bar" role="toolbar" aria-label={`${label ?? 'Text'} formatting`} onMouseDown={e => { if ((e.target as HTMLElement).tagName !== 'INPUT' && (e.target as HTMLElement).tagName !== 'SELECT') keep(e); }}>
      <select aria-label="Paragraph style" value={source !== null ? 'p' : state.block} disabled={source !== null}
        onMouseDown={() => { const s = document.getSelection(); if (inside() && s?.rangeCount) saved.current = s.getRangeAt(0).cloneRange(); }}
        onChange={e => block(e.target.value)}>
        {BLOCKS.map(([t, l]) => <option key={t} value={t}>{l}</option>)}
      </select>
      <span className="rte-sep" />
      {MARKS.map(([c, t, title, cls]) => <button key={c} type="button" className={`rte-${cls}${state.marks[c] ? ' on' : ''}`} title={title} aria-label={title}
        aria-pressed={!!state.marks[c]} disabled={source !== null} onClick={() => run(c)}>{t}</button>)}
      <span className="rte-sep" />
      <button type="button" title="Bulleted list" aria-label="Bulleted list" aria-pressed={state.ul} className={state.ul ? 'on' : ''} disabled={source !== null} onClick={() => run('insertUnorderedList')}>• List</button>
      <button type="button" title="Numbered list" aria-label="Numbered list" aria-pressed={state.ol} className={state.ol ? 'on' : ''} disabled={source !== null} onClick={() => run('insertOrderedList')}>1. List</button>
      <span className="rte-sep" />
      <button type="button" title="Add or change a link (Ctrl+K)" aria-label="Link" className={state.a ? 'on' : ''} disabled={source !== null} onClick={openLink}>Link</button>
      {state.a && <button type="button" title="Remove link" aria-label="Remove link" disabled={source !== null} onClick={() => run('unlink')}>Unlink</button>}
      {state.a && linkHref && link === null && <LinkTarget href={linkHref} />}
      <button type="button" title="Clear formatting" aria-label="Clear formatting" disabled={source !== null} onClick={() => { run('removeFormat'); run('formatBlock', '<p>'); }}>Clear</button>
      {!inline && <><span className="rte-sep" />
      <button type="button" title="Undo (Ctrl+Z)" aria-label="Undo" disabled={source !== null} onClick={() => run('undo')}>↶</button>
      <button type="button" title="Redo (Ctrl+Y)" aria-label="Redo" disabled={source !== null} onClick={() => run('redo')}>↷</button></>}
      {!inline && <><span className="gap" />
        <button type="button" className={source !== null ? 'on' : ''} title="Edit the HTML" aria-pressed={source !== null} onClick={() => {
          if (source === null) setSource(toHtml(shown.current ?? value));
          else { report(source); reloadOnly.current = true; shown.current = null; setSource(null); }   // reloads the cleaned HTML
        }}>HTML</button></>}
      {link !== null && <LinkBox initial={link} onApply={applyLink} onCancel={() => { setLink(null); saved.current = null; ed.current?.focus(); }} />}
    </div>
  );

  return (
    <div ref={box} className={`rte${inline ? ' inline' : ''}${disabled ? ' off' : ''}`} onBlur={leave}>
      {toolbar}
      {source !== null
        ? <textarea className="rte-src" aria-label={`${label ?? 'Text'} HTML`} rows={10} value={source} onChange={e => { setSource(e.target.value); report(e.target.value); }} />
        : <div ref={ed} id={id} className="rte-body rt" role="textbox" aria-multiline="true" aria-label={label} contentEditable={!disabled}
            suppressContentEditableWarning spellCheck
            onFocus={() => { setFocused(true); exec('defaultParagraphSeparator', 'p'); refresh(); }}
            onInput={input}
            onKeyDown={e => {
              if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') { e.preventDefault(); openLink(); }
              if (inline && e.key === 'Escape') { if (ed.current) ed.current.innerHTML = toHtml(base.current); shown.current = base.current; ed.current?.blur(); }
            }}
            onPaste={e => {
              e.preventDefault();
              const html = e.clipboardData.getData('text/html');
              if (html) exec('insertHTML', cleanHtml(html.replace(/^[\s\S]*<!--StartFragment-->|<!--EndFragment-->[\s\S]*$/g, '')));
              else exec('insertText', e.clipboardData.getData('text/plain'));
              input();
            }} />}
    </div>
  );
}

// ---------------------------------------------------------------- links
let pagesCache: Promise<PageRef[]> | null = null;
/** Pages the user can see, loaded once per admin session (refreshed when the link box opens after 60 s). */
function loadPages(): Promise<PageRef[]> {
  if (!pagesCache) { pagesCache = api.pages().catch(e => { pagesCache = null; throw e; }); setTimeout(() => { pagesCache = null; }, 60_000); }
  return pagesCache;
}
const itemId = (href: string) => /^item:/i.test(href) ? href.slice(5).toLowerCase() : null;
const shortPath = (p: string) => p.replace(/^\/keystone\/content/i, '') || '/';

/** Shows where the link at the cursor goes: a page name, or the web address. */
function LinkTarget({ href }: { href: string }) {
  const [pages, setPages] = useState<PageRef[] | null>(null);
  const id = itemId(href);
  useEffect(() => { if (id) loadPages().then(setPages, () => setPages([])); }, [id]);
  const page = id ? pages?.find(p => p.id.toLowerCase() === id) : null;
  const text = id ? (pages === null ? 'Page…' : page ? `Page: ${page.name}` : 'Page not found (deleted?)') : href;
  return <span className={`rte-target${id && pages && !page ? ' bad' : ''}`} title={id ? (page ? shortPath(page.path) : href) : href}>→ {text}</span>;
}

/** Link editor: a page on this site (stored by ID, so it survives URL changes) or a web address. */
function LinkBox({ initial, onApply, onCancel }: { initial: string; onApply: (href: string) => void; onCancel: () => void }) {
  const startId = itemId(initial);
  const [mode, setMode] = useState<'page' | 'web'>(initial && !startId ? 'web' : 'page');
  const [url, setUrl] = useState(initial && !startId ? initial : 'https://');
  const [pages, setPages] = useState<PageRef[] | null>(null);
  const [error, setError] = useState('');
  const [q, setQ] = useState('');
  const [pick, setPick] = useState<string | null>(startId);
  useEffect(() => { loadPages().then(setPages, e => setError(e instanceof Error ? e.message : String(e))); }, []);
  const list = useMemo(() => {
    const words = q.toLowerCase().split(/\s+/).filter(Boolean);
    return (pages ?? []).filter(p => words.every(w => (p.name + ' ' + p.path).toLowerCase().includes(w))).slice(0, 50);
  }, [pages, q]);
  const keys = (e: React.KeyboardEvent, apply: () => void) => {
    if (e.key === 'Enter') { e.preventDefault(); apply(); }
    if (e.key === 'Escape') { e.preventDefault(); onCancel(); }
  };
  const pageHref = pick ? `item:${pick}` : null;
  const applyPage = () => { if (pageHref) onApply(pageHref); };
  return (
    <div className="rte-link" onKeyDown={e => { if (e.key === 'Escape') { e.preventDefault(); onCancel(); } }}>
      <div className="seg light" role="tablist" aria-label="Link to">
        <button type="button" role="tab" aria-selected={mode === 'page'} className={mode === 'page' ? 'on' : ''} onClick={() => setMode('page')}>Page on this site</button>
        <button type="button" role="tab" aria-selected={mode === 'web'} className={mode === 'web' ? 'on' : ''} onClick={() => setMode('web')}>Web address</button>
      </div>
      {mode === 'page' ? <>
        <input aria-label="Find a page" autoFocus placeholder="Find a page by name or path…" value={q} onChange={e => setQ(e.target.value)}
          onKeyDown={e => keys(e, () => { if (!pick && list.length === 1) onApply(`item:${list[0].id.toLowerCase()}`); else applyPage(); })} />
        <ul className="rte-pages" role="listbox" aria-label="Pages">
          {error && <li className="muted">{error}</li>}
          {!error && pages === null && <li className="muted">Loading pages…</li>}
          {pages !== null && list.length === 0 && <li className="muted">No page matches.</li>}
          {list.map(p => { const id = p.id.toLowerCase(); return (
            <li key={id} role="option" aria-selected={pick === id} className={pick === id ? 'on' : ''} tabIndex={0}
              onClick={() => setPick(id)} onDoubleClick={() => onApply(`item:${id}`)} onKeyDown={e => keys(e, () => onApply(`item:${id}`))}>
              <b>{p.name}</b> <small className="muted">{p.sitePath != null ? (p.isDefaultSite || !p.site ? p.sitePath : `${p.site} · ${p.sitePath}`) : shortPath(p.path)}</small></li>); })}
        </ul>
        <div className="row">
          <small className="muted">Links follow the page if its URL changes. Unpublished pages show as plain text on the site.</small>
          <span className="gap" />
          <button type="button" onClick={onCancel}>Cancel</button>
          <button type="button" className="pri" disabled={!pageHref} onClick={applyPage}>Link to page</button>
        </div>
      </> : <>
        <input aria-label="Web address" autoFocus value={url} placeholder="https://…, mailto:…, tel:…, /a-path or #section" onChange={e => setUrl(e.target.value)}
          onKeyDown={e => keys(e, () => onApply(url))} />
        <div className="row">
          {url && url !== 'https://' && !safeHref(url) ? <small className="bad">Use https://, mailto:, tel:, /a-path or #section.</small>
            : <small className="muted">For other sites, email (mailto:) and phone (tel:) links.</small>}
          <span className="gap" />
          <button type="button" onClick={onCancel}>Cancel</button>
          <button type="button" className="pri" disabled={!safeHref(url) || url === 'https://'} onClick={() => onApply(url)}>Apply</button>
        </div>
      </>}
    </div>
  );
}
