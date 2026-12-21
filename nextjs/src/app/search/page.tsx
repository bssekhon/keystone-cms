import type { Metadata } from 'next';
import Link from 'next/link';
import { getDictionary, getSite, href, search } from '@/lib/keystone';
import { t } from '@/lib/types';

export const dynamic = 'force-dynamic';
export const metadata: Metadata = { title: 'Search', robots: { index: false } };

type Props = { searchParams: Promise<{ q?: string; lang?: string; page?: string }> };

/** Search over the site's published pages (Keystone's /api/search: Solr in production, in-memory in development). */
export default async function SearchPage({ searchParams }: Props) {
  const sp = await searchParams;
  const site = await getSite();
  const lang = site.languages.find(l => l.toLowerCase() === sp.lang?.toLowerCase()) ?? site.defaultLanguage;
  const q = (sp.q ?? '').trim().slice(0, 200);
  const pageNo = Math.max(1, Number(sp.page) || 1);
  const [result, d] = await Promise.all([q ? search(q, lang, pageNo) : null, getDictionary(lang)]);
  const pages = result ? Math.ceil(result.total / 10) : 0;
  const more = (n: number) => `/search?${new URLSearchParams({ q, lang, page: String(n) })}`;

  return (
    <>
      <header className="nav">
        <Link className="brand" href={href(site, lang, '/')}>
          {site.name}
        </Link>
      </header>
      <main id="main" className="search">
        <h1>{t(d, 'Search.Title', 'Search')}</h1>
        <form role="search" action="/search">
          <label htmlFor="q" className="sr-only">
            {t(d, 'Search.Placeholder', 'Search the site')}
          </label>
          <input id="q" name="q" type="search" defaultValue={q} placeholder={t(d, 'Search.Placeholder', 'Search the site')} autoFocus />
          {lang !== site.defaultLanguage && <input type="hidden" name="lang" value={lang} />}
          <button type="submit">{t(d, 'Search.Button', 'Search')}</button>
        </form>
        {result && (
          <>
            <p aria-live="polite">
              {result.total === 0 ? t(d, 'Search.NoResults', 'Nothing found for “{0}”.', q) : t(d, 'Search.Results', '{0} results for “{1}”.', result.total, q)}
            </p>
            <ol className="hits">
              {result.hits
                .filter(h => h.route)
                .map(h => (
                  <li key={h.itemId}>
                    <Link href={href(site, lang, h.route!)}>{h.title || h.name}</Link>
                    {h.snippet && <p>{h.snippet}</p>}
                  </li>
                ))}
            </ol>
            {pages > 1 && (
              <nav aria-label="Result pages" className="pager">
                {pageNo > 1 && <Link href={more(pageNo - 1)}>Previous</Link>}
                <span>
                  Page {pageNo} of {pages}
                </span>
                {pageNo < pages && <Link href={more(pageNo + 1)}>Next</Link>}
              </nav>
            )}
          </>
        )}
      </main>
    </>
  );
}
