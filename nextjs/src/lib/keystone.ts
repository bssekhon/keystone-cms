// Talks to the Keystone delivery (CD) server: site details, prebuilt Layout JSON and search.
// Server-only: it reads secrets (the personalization context key) from the environment.
import 'server-only';
import { headers } from 'next/headers';
import type { Dictionary, LayoutResponse, SearchResult, SiteDetails } from './types';

export const cdUrl = (process.env.KEYSTONE_CD_URL ?? 'http://localhost:5080').replace(/\/$/, '');
export const publicCdUrl = (process.env.KEYSTONE_PUBLIC_CD_URL ?? cdUrl).replace(/\/$/, '');
const fixedSite = process.env.KEYSTONE_SITE?.trim() || undefined;
const revalidate = Number(process.env.KEYSTONE_REVALIDATE_SECONDS ?? 300) || 300;
const contextKey = process.env.KEYSTONE_CONTEXT_KEY?.trim() || undefined;

/** Every cached CD response carries this tag; a publish webhook with a full rebuild clears it. */
export const allTag = 'keystone';
/** The tag of one page's Layout JSON: route key ("/about", or "globex:/about" on other sites) + language. */
export const routeTag = (key: string, lang: string) => `keystone:${lang.toLowerCase()}:${key.toLowerCase()}`;

// This server isn't a visitor: the "bot" in its name keeps cached fetches out of analytics and variant reports.
const serverAgent = 'Keystone-Next-Starter/1.0 (server render; bot)';

/** Where a request goes: ?site= when this app serves one site, else the visitor's host name (CD picks the site). */
async function siteRouting(): Promise<{ query: Record<string, string>; headers: Record<string, string> }> {
  if (fixedSite) return { query: { site: fixedSite }, headers: {} };
  const h = await headers();
  const host = h.get('x-forwarded-host') ?? h.get('host');
  return { query: {}, headers: host ? { 'X-Forwarded-Host': host.split(',')[0].trim() } : {} };
}

function url(path: string, query: Record<string, string | undefined>) {
  const u = new URL(cdUrl + path);
  for (const [k, v] of Object.entries(query)) if (v !== undefined && v !== '') u.searchParams.set(k, v);
  return u.toString();
}

/** The site this request is for: its ID, languages and default language. */
export async function getSite(): Promise<SiteDetails> {
  const r = await siteRouting();
  const res = await fetch(url('/api/site', r.query), {
    headers: { ...r.headers, 'User-Agent': serverAgent },
    next: { revalidate, tags: [allTag, 'keystone:site'] },
  });
  if (!res.ok) throw new Error(`Keystone /api/site answered ${res.status}. Is the CD server running at ${cdUrl}?`);
  return res.json();
}

/** Splits "/fr-ca/about" into the language and the site route, using the site's languages. */
export function splitLanguage(site: SiteDetails, segments: string[] | undefined) {
  const parts = (segments ?? []).map(decodeURIComponent);
  const lang = parts.length > 0 ? site.languages.find(l => l.toLowerCase() === parts[0].toLowerCase()) : undefined;
  const rest = lang ? parts.slice(1) : parts;
  return { lang: lang ?? site.defaultLanguage, route: '/' + rest.join('/'), prefixed: !!lang };
}

/** A page's URL in a language: no prefix in the site's default language, "/fr-ca/..." in others. */
export function href(site: SiteDetails, lang: string, route: string | undefined) {
  const r = route && route.startsWith('/') ? route : '/' + (route ?? '');
  return lang.toLowerCase() === site.defaultLanguage.toLowerCase() ? r : `/${lang.toLowerCase()}${r === '/' ? '' : r}`;
}

/** The route key Keystone uses in publish webhooks. */
export const routeKey = (site: SiteDetails, route: string) => (site.isDefault ? route : `${site.id}:${route}`);

export type LayoutResult =
  | { kind: 'page'; layout: LayoutResponse; personalized: boolean; canonicalRoute?: string }
  | { kind: 'redirect'; route: string }
  | { kind: 'not-found' };

/**
 * A page's Layout JSON. Most pages are cached here (tagged per route) and refreshed by publish webhooks.
 * Personalized pages (the CD marks them private) are fetched again for this visitor, never cached.
 */
export async function getLayout(site: SiteDetails, route: string, lang: string, page: { query?: string; url?: string }): Promise<LayoutResult> {
  const r = await siteRouting();
  const base = url('/api/layout/render', { ...r.query, item: route, lang });
  let res = await fetch(base, {
    headers: { ...r.headers, 'User-Agent': serverAgent },
    next: { revalidate, tags: [allTag, routeTag(routeKey(site, route), lang)] },
  });
  if (res.status === 404) return { kind: 'not-found' };
  if (!res.ok) throw new Error(`Keystone Layout Service answered ${res.status} for ${route} (${lang}).`);

  // Reached through an alias: redirect, or serve with a canonical link to the page's own route.
  const aliasRoute = res.headers.get('x-keystone-route') ?? undefined;
  if (res.headers.get('x-keystone-alias') === 'redirect' && aliasRoute) return { kind: 'redirect', route: aliasRoute };

  const personalized = /\bprivate\b|no-store/.test(res.headers.get('cache-control') ?? '');
  if (personalized) res = await fetchForVisitor(base, r.headers, page);
  if (!res.ok) return { kind: 'not-found' };
  return { kind: 'page', layout: await res.json(), personalized, canonicalRoute: aliasRoute };
}

/** Asks the CD to pick this visitor's variants. With the context key it sees the real visitor; without, this server. */
async function fetchForVisitor(base: string, routing: Record<string, string>, page: { query?: string; url?: string }) {
  const h = await headers();
  const u = new URL(base);
  if (page.query) u.searchParams.set('query', page.query);
  const referrer = h.get('referer') ?? undefined;
  if (referrer) u.searchParams.set('referrer', referrer);
  const visitor: Record<string, string> = { ...routing, 'User-Agent': h.get('user-agent') ?? serverAgent };
  if (contextKey) {
    visitor['X-Keystone-Context-Key'] = contextKey;
    const ip = (h.get('x-forwarded-for') ?? h.get('x-real-ip') ?? '').split(',')[0].trim();
    if (ip) visitor['X-Visitor-IP'] = ip;
    visitor['X-Visitor-User-Agent'] = h.get('user-agent') ?? '';
    if (h.get('dnt') === '1') visitor['X-Visitor-DNT'] = '1';
    if (h.get('sec-gpc') === '1') visitor['X-Visitor-GPC'] = '1';
    if (referrer) visitor['X-Visitor-Referrer'] = referrer;
    if (page.url) visitor['X-Visitor-Url'] = page.url;
  }
  return fetch(u, { headers: visitor, cache: 'no-store' });
}

/** Tag of every dictionary response; the publish webhook clears it when a publish touches /keystone/dictionary. */
export const dictionaryTag = 'keystone:dictionary';

/**
 * The site's dictionary in one language: key → phrase (Keystone falls back to the site's default language, then the
 * global default). Empty when the CD can't be reached, so pages still render with their built-in texts.
 */
export async function getDictionary(lang: string): Promise<Dictionary> {
  const r = await siteRouting();
  try {
    const res = await fetch(url('/api/dictionary', { ...r.query, lang }), {
      headers: { ...r.headers, 'User-Agent': serverAgent },
      next: { revalidate, tags: [allTag, dictionaryTag] },
    });
    if (!res.ok) return {};
    return ((await res.json()) as { phrases: Dictionary }).phrases ?? {};
  } catch {
    return {};
  }
}

/** Full-text search over the site's published pages. */
export async function search(q: string, lang: string, page = 1): Promise<SearchResult> {
  const r = await siteRouting();
  const res = await fetch(url('/api/search', { ...r.query, q, lang, page: String(page), pageSize: '10' }), {
    headers: { ...r.headers, 'User-Agent': serverAgent },
    next: { revalidate: 30, tags: [allTag] },
  });
  if (!res.ok) return { total: 0, hits: [] };
  return res.json();
}

/** The visitor's address, forwarded to the CD so its per-visitor rate limits and goals see the real visitor. */
export function visitorHeaders(h: Headers): Record<string, string> {
  const out: Record<string, string> = { 'User-Agent': h.get('user-agent') ?? '' };
  const ip = (h.get('x-forwarded-for') ?? h.get('x-real-ip') ?? '').split(',')[0].trim();
  if (ip) out['X-Forwarded-For'] = ip;
  const host = h.get('x-forwarded-host') ?? h.get('host');
  if (host && !fixedSite) out['X-Forwarded-Host'] = host.split(',')[0].trim();
  for (const k of ['dnt', 'sec-gpc', 'accept-language']) { const v = h.get(k); if (v) out[k] = v; }
  return out;
}
