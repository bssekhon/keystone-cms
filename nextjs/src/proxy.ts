import { type NextRequest, NextResponse } from 'next/server';

// Hands the path to the root layout, which sets <html lang> from it (layouts can't see the URL otherwise).
export function proxy(req: NextRequest) {
  const headers = new Headers(req.headers);
  headers.set('x-keystone-path', req.nextUrl.pathname);
  headers.set('x-keystone-lang', req.nextUrl.searchParams.get('lang') ?? '');
  return NextResponse.next({ request: { headers } });
}

export const config = { matcher: ['/((?!api/|_next/|-/media/|favicon.ico|sitemap.xml|robots.txt|llms.txt).*)'] };
