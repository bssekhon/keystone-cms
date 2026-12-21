import { type NextRequest, NextResponse } from 'next/server';
import { cdUrl, visitorHeaders } from '@/lib/keystone';

/**
 * Passes a form submit on to Keystone (POST /api/forms/{id}/submit on the CD), so the browser only talks to this site.
 * The visitor's address goes along in X-Forwarded-For: list this server in the CD's Keystone:Proxies:KnownProxies
 * (loopback is trusted by default) so its per-visitor rate limit and goals see the visitor, not this server.
 */
export async function POST(req: NextRequest, { params }: { params: Promise<{ id: string }> }) {
  const { id } = await params;
  if (!/^[0-9a-f]{32}$|^[0-9a-f-]{36}$/i.test(id)) return NextResponse.json({ ok: false, message: 'Unknown form.' }, { status: 404 });
  const body = await req.text();
  if (body.length > 64 * 1024) return NextResponse.json({ ok: false, message: 'That is too much to send.' }, { status: 413 });

  const res = await fetch(`${cdUrl}/api/forms/${id}/submit`, {
    method: 'POST',
    headers: { ...visitorHeaders(req.headers), 'Content-Type': 'application/json' },
    body,
    cache: 'no-store',
  });
  const answer = await res.text();
  return new NextResponse(answer, {
    status: res.status,
    headers: { 'Content-Type': res.headers.get('content-type') ?? 'application/json', 'Cache-Control': 'no-store' },
  });
}
