import Link from 'next/link';
import { href } from '@/lib/keystone';
import type { ComponentProps } from '@/lib/types';

interface Card {
  title: string;
  description?: string;
  url: string;
  itemId: string;
}

/** Cards for the pages Keystone listed (children of the page or the datasource's picks). */
export function CardList({ rendering, page }: ComponentProps) {
  const cards = ((rendering.fields as { cards?: Card[] } | undefined)?.cards ?? []).filter(c => c.url);
  if (cards.length === 0) return null;
  return (
    <section className="cards">
      {cards.map(c => (
        <Link key={c.itemId} className="card" href={href(page.site, page.lang, c.url)}>
          <h3>{c.title}</h3>
          {c.description && <p>{c.description}</p>}
        </Link>
      ))}
    </section>
  );
}
