import Link from 'next/link';
import { href } from '@/lib/keystone';
import { t, type ComponentProps } from '@/lib/types';

interface NavItem {
  title: string;
  url: string;
  isHome?: boolean;
  active?: boolean;
}

/** Site name and the pages marked "show in navigation" (computed by Keystone when the page is published). */
export function Navigation({ rendering, page }: ComponentProps) {
  const f = rendering.fields as { siteName?: string; items?: NavItem[] } | undefined;
  const items = (f?.items ?? []).filter(i => !i.isHome);
  return (
    <header className="nav">
      <Link className="brand" href={href(page.site, page.lang, '/')}>
        {f?.siteName ?? page.site.name}
      </Link>
      <nav aria-label="Main">
        {items.map(i => (
          <Link key={i.url} href={href(page.site, page.lang, i.url)} aria-current={i.active ? 'page' : undefined}>
            {i.title}
          </Link>
        ))}
        <Link href={page.lang === page.site.defaultLanguage ? '/search' : `/search?lang=${page.lang}`} className="search-link">
          {t(page.dictionary, 'Nav.Search', 'Search')}
        </Link>
      </nav>
    </header>
  );
}
