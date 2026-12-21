'use client';

import { usePathname, useSearchParams } from 'next/navigation';
import { useEffect, useRef } from 'react';

type Hit = { type: 'pageview' | 'goal'; url: string; lang: string; referrer?: string; name?: string; site: string };

let config: { endpoint: string; lang: string; site: string } | null = null;

function optedOut() {
  const n = navigator as Navigator & { globalPrivacyControl?: boolean };
  return n.doNotTrack === '1' || n.globalPrivacyControl === true;
}

function send(hit: Hit) {
  if (!config || optedOut()) return;
  // text/plain: no CORS preflight, and sendBeacon survives the page closing. Keystone stores no cookies or IPs.
  const body = new Blob([JSON.stringify(hit)], { type: 'text/plain' });
  if (!navigator.sendBeacon?.(config.endpoint, body))
    fetch(config.endpoint, { method: 'POST', body, keepalive: true, mode: 'no-cors' }).catch(() => {});
}

/** Records a goal (e.g. trackGoal('Downloaded brochure')); define it under /keystone/marketing to report on it. */
export function trackGoal(name: string) {
  if (config) send({ type: 'goal', name, url: location.pathname + location.search, lang: config.lang, site: config.site });
}

/** Sends a page view to Keystone analytics on the first load and on every client-side navigation. */
export function Analytics({ cdUrl, lang, site }: { cdUrl: string; lang: string; site: string }) {
  const pathname = usePathname();
  const search = useSearchParams();
  const last = useRef<string | null>(null);
  config = { endpoint: `${cdUrl}/api/analytics/collect`, lang, site };

  useEffect(() => {
    const url = pathname + (search.size ? `?${search}` : '');
    if (last.current === url) return;
    const referrer = last.current ? location.origin + last.current : document.referrer;
    last.current = url;
    send({ type: 'pageview', url, lang, referrer: referrer || undefined, site });
  }, [pathname, search, lang, site]);

  return null;
}
