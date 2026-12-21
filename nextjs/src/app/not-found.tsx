import type { Metadata } from 'next';
import Link from 'next/link';

export const metadata: Metadata = { title: 'Page not found', robots: { index: false } };

export default function NotFound() {
  return (
    <>
      <main id="main" className="notfound">
        <h1>Page not found</h1>
        <p>The page you asked for isn&apos;t here. It may have moved, or it hasn&apos;t been published yet.</p>
        <p>
          <Link href="/">Go to the home page</Link> or <Link href="/search">search the site</Link>.
        </p>
      </main>
    </>
  );
}
