import Link from 'next/link';
import { Suspense } from 'react';
import { href, publicCdUrl } from '@/lib/keystone';
import { t, type Dictionary, type LayoutResponse, type PageContext, type SiteDetails } from '@/lib/types';
import { Analytics } from './Analytics';
import { Placeholder } from './Placeholder';

const languageNames = (lang: string) => {
  try {
    return new Intl.DisplayNames([lang], { type: 'language' }).of(lang) ?? lang;
  } catch {
    return lang;
  }
};

/** The page shell for Keystone's layouts: header, main and footer placeholders, plus the language switcher. */
export function Page({ layout, site, lang, route, dictionary }: { layout: LayoutResponse; site: SiteDetails; lang: string; route: string; dictionary: Dictionary }) {
  const page: PageContext = { route: layout.keystone.route, lang, site, routePath: route, dictionary };
  return (
    <>
      <Placeholder name="header" page={page} />
      <main id="main">
        <Placeholder name="main" page={page} />
      </main>
      <footer className="foot">
        <Placeholder name="footer" page={page} />
        {site.languages.length > 1 && (
          <nav aria-label={t(dictionary, 'Footer.Languages', 'Languages')} className="langs">
            {site.languages.map(l => (
              <Link key={l} href={href(site, l, route)} hrefLang={l} lang={l} aria-current={l === lang ? 'true' : undefined}>
                {languageNames(l)}
              </Link>
            ))}
          </nav>
        )}
      </footer>
      <Suspense>
        <Analytics cdUrl={publicCdUrl} lang={lang} site={site.id} />
      </Suspense>
    </>
  );
}

