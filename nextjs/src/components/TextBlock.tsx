import { href } from '@/lib/keystone';
import { text, type ComponentProps } from '@/lib/types';

/** A heading and rich text from the rendering's datasource (a Text Block item, usually in the page's Data folder). */
export function TextBlock({ rendering, page }: ComponentProps) {
  if (!rendering.fields) return null;
  let body = text(rendering.fields, 'Text');
  if (page.lang.toLowerCase() !== page.site.defaultLanguage.toLowerCase())
    body = body.replace(/href="(\/(?!\/)[^"]*)"/g, (_, route: string) => `href="${href(page.site, page.lang, route)}"`);
  const heading = text(rendering.fields, 'Heading');
  return (
    <div className="tb">
      {heading && <h3>{heading}</h3>}
      <div dangerouslySetInnerHTML={{ __html: body }} />
    </div>
  );
}
