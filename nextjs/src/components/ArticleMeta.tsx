import { text, type ComponentProps } from '@/lib/types';

/** Author and date of an article page (the page's own Author and PublishDate fields). */
export function ArticleMeta({ page }: ComponentProps) {
  const author = text(page.route.fields, 'Author');
  const date = text(page.route.fields, 'PublishDate');
  if (!author && !date) return null;
  return (
    <p className="meta">
      {author && <>By {author}</>}
      {author && date && ' · '}
      {date && <time dateTime={date}>{formatDate(date, page.lang)}</time>}
    </p>
  );
}

function formatDate(value: string, lang: string) {
  const d = new Date(value);
  return isNaN(d.getTime()) ? value : d.toLocaleDateString(lang, { year: 'numeric', month: 'long', day: 'numeric', timeZone: 'UTC' });
}
