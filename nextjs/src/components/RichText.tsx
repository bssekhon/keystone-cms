import { href } from '@/lib/keystone';
import { text, type ComponentProps } from '@/lib/types';

/**
 * The page's Title and Body. Body is rich text: Keystone stores only allowlisted HTML (sanitized on save) and resolves
 * internal links to site routes, so it can be rendered as is. Those routes have no language; add it, as links elsewhere do.
 */
export function RichText({ page }: ComponentProps) {
  let body = text(page.route.fields, 'Body');
  if (body && !body.trimStart().startsWith('<')) body = body.split(/\n{2,}/).map(p => `<p>${escape(p)}</p>`).join('');
  if (page.lang.toLowerCase() !== page.site.defaultLanguage.toLowerCase())
    body = body.replace(/href="(\/(?!\/)[^"]*)"/g, (_, route: string) => `href="${href(page.site, page.lang, route)}"`);
  return (
    <article className="rt">
      <h2>{text(page.route.fields, 'Title')}</h2>
      <div dangerouslySetInnerHTML={{ __html: body }} />
    </article>
  );
}

const escape = (s: string) => s.replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]!);
