import { createHmac, timingSafeEqual } from 'node:crypto';
import { revalidateTag } from 'next/cache';
import { type NextRequest, NextResponse } from 'next/server';
import { allTag, dictionaryTag, routeTag } from '@/lib/keystone';

/**
 * Keystone's publish webhook. In the admin: Integrations > Webhooks > add https://<this site>/api/revalidate for
 * "publish.completed", and put its secret in KEYSTONE_WEBHOOK_SECRET. Each publish then refreshes the pages it rebuilt
 * (Keystone tracks which pages read which items, so a changed nav title refreshes every page that shows it).
 */
interface PublishEvent {
  items: { path: string }[];
  rebuild: boolean;
  routes: { route: string; language: string }[];
  removed: string[];
}

export async function POST(req: NextRequest) {
  const secret = process.env.KEYSTONE_WEBHOOK_SECRET;
  if (!secret) return NextResponse.json({ ok: false, message: 'Set KEYSTONE_WEBHOOK_SECRET first.' }, { status: 503 });

  const body = await req.text();
  const ts = req.headers.get('x-keystone-timestamp') ?? '';
  const signature = req.headers.get('x-keystone-signature') ?? '';
  if (!/^\d+$/.test(ts) || Math.abs(Date.now() / 1000 - Number(ts)) > 300 || !verify(secret, ts, body, signature))
    return NextResponse.json({ ok: false, message: 'Bad signature.' }, { status: 401 });

  const event = req.headers.get('x-keystone-event');
  if (event !== 'publish.completed') return NextResponse.json({ ok: true, ignored: event });

  const data = (JSON.parse(body) as { data: PublishEvent }).data;
  const expire = { expire: 0 };
  // A full rebuild or removed items (unpublish, deletes) can touch any page: refresh everything.
  if (data.rebuild || data.removed.length > 0 || data.routes.length > 200) {
    revalidateTag(allTag, expire);
    return NextResponse.json({ ok: true, refreshed: 'all' });
  }
  revalidateTag('keystone:site', expire);
  if (data.items.some(i => i.path.toLowerCase().startsWith('/keystone/dictionary/'))) revalidateTag(dictionaryTag, expire);
  for (const r of data.routes) revalidateTag(routeTag(r.route, r.language), expire);
  return NextResponse.json({ ok: true, refreshed: data.routes.length });
}

function verify(secret: string, ts: string, body: string, signature: string) {
  const expected = Buffer.from('sha256=' + createHmac('sha256', secret).update(`${ts}.${body}`).digest('hex'));
  const given = Buffer.from(signature);
  return given.length === expected.length && timingSafeEqual(given, expected);
}
