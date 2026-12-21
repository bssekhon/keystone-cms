import type { Metadata } from 'next';
import { notFound, permanentRedirect } from 'next/navigation';
import { cache } from 'react';
import { Page } from '@/components/Page';
import { getDictionary, getLayout, getSite, href, splitLanguage } from '@/lib/keystone';

type Props = { params: Promise<{ path?: string[] }>; searchParams: Promise<Record<string, string | string[] | undefined>> };

// Pages render per request (so personalization and host-based sites work); their Layout JSON is cached by Next
// (KEYSTONE_REVALIDATE_SECONDS) and refreshed at once by Keystone's publish webhook (see /api/revalidate).
export const dynamic = 'force-dynamic';

const load = cache(async (segments: string[] | undefined, query: string) => {
  const site = await getSite();
  const { lang, route } = splitLanguage(site, segments);
  const result = await getLayout(site, route, lang, { query, url: href(site, lang, route) + (query ? `?${query}` : '') });
  return { site, lang, route, result };
});

function queryOf(sp: Record<string, string | string[] | undefined>) {
  const q = new URLSearchParams();
  for (const [k, v] of Object.entries(sp)) for (const x of Array.isArray(v) ? v : v === undefined ? [] : [v]) q.append(k, x);
  return q.toString();
}

export async function generateMetadata({ params, searchParams }: Props): Promise<Metadata> {
  const [{ path }, sp] = await Promise.all([params, searchParams]);
  const { site, lang, route, result } = await load(path, queryOf(sp));
  if (result.kind !== 'page') return {};
  const f = result.layout.keystone.route.fields;
  const own = result.canonicalRoute ?? route;
  return {
    title: String(f.MetaTitle?.value || f.Title?.value || result.layout.keystone.route.displayName),
    description: String(f.MetaDescription?.value ?? '') || undefined,
    metadataBase: site.url ? new URL(site.url) : undefined,
    alternates: { canonical: href(site, lang, own) },
  };
}

export default async function CatchAll({ params, searchParams }: Props) {
  const [{ path }, sp] = await Promise.all([params, searchParams]);
  const query = queryOf(sp);
  const { site, lang, route, result } = await load(path, query);
  if (result.kind === 'not-found') notFound();
  if (result.kind === 'redirect') permanentRedirect(href(site, lang, result.route) + (query ? `?${query}` : ''));
  return <Page layout={result.layout} site={site} lang={lang} route={result.canonicalRoute ?? route} dictionary={await getDictionary(lang)} />;
}
