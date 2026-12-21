import { headers } from 'next/headers';
import type { ReactNode } from 'react';
import { getSite, splitLanguage } from '@/lib/keystone';
import './globals.css';

/** The page language comes from the URL's language prefix (/fr-ca/...), or ?lang= on the search page. */
async function pageLanguage() {
  const h = await headers();
  try {
    const site = await getSite();
    const path = h.get('x-keystone-path') ?? '/';
    const segments = path.split('/').filter(Boolean);
    if (segments[0] === 'search') return site.languages.find(l => l.toLowerCase() === h.get('x-keystone-lang')?.toLowerCase()) ?? site.defaultLanguage;
    return splitLanguage(site, segments).lang;
  } catch {
    return 'en';
  }
}

export default async function RootLayout({ children }: { children: ReactNode }) {
  return (
    <html lang={await pageLanguage()}>
      <body>
        <a className="skip" href="#main">
          Skip to content
        </a>
        {children}
      </body>
    </html>
  );
}
