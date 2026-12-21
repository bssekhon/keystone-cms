/**
 * Keystone writes media URLs with the CD's address (http://cd/-/media/<id>). This app proxies /-/media/* to the CD
 * (see next.config.ts), so pages use the path and visitors only see this site's address.
 */
export function mediaSrc(src: string): string {
  const i = src.indexOf('/-/media/');
  return i > 0 && /^https?:\/\//.test(src) ? src.slice(i) : src;
}
