import Link from 'next/link';
import { href } from '@/lib/keystone';
import { mediaSrc } from '@/lib/media';
import { text, type ComponentProps, type ImageValue } from '@/lib/types';

/** Datasource fields Heading, Subheading, CtaText, CtaLink; the image is the page's HeroImage field. */
export function Hero({ rendering, page }: ComponentProps) {
  const f = rendering.fields;
  if (!f) return null;
  const image = page.route.fields.HeroImage?.value as ImageValue | undefined;
  const link = text(f, 'CtaLink');
  const cta = text(f, 'CtaText');
  return (
    <section className="hero">
      {image?.src && (
        // eslint-disable-next-line @next/next/no-img-element -- media is served by Keystone; no Next image optimizer needed
        <img src={mediaSrc(image.src)} alt={image.alt ?? ''} />
      )}
      <div>
        <h1>{text(f, 'Heading')}</h1>
        <p>{text(f, 'Subheading')}</p>
        {cta &&
          (link.startsWith('/') && !link.startsWith('//') ? (
            <Link className="cta" href={href(page.site, page.lang, link)}>
              {cta}
            </Link>
          ) : /^https?:\/\//.test(link) ? (
            <a className="cta" href={link}>
              {cta}
            </a>
          ) : null)}
      </div>
    </section>
  );
}
