import type { NextConfig } from 'next';

// The delivery (CD) server this app reads from. Media, the sitemap, robots.txt and llms.txt come straight from it,
// so visitors only ever see this app's own address.
const cd = (process.env.KEYSTONE_CD_URL ?? 'http://localhost:5080').replace(/\/$/, '');

const config: NextConfig = {
  poweredByHeader: false,
  async rewrites() {
    return {
      beforeFiles: [
        { source: '/-/media/:path*', destination: `${cd}/-/media/:path*` },
        { source: '/sitemap.xml', destination: `${cd}/sitemap.xml` },
        { source: '/robots.txt', destination: `${cd}/robots.txt` },
        { source: '/llms.txt', destination: `${cd}/llms.txt` },
      ],
      afterFiles: [],
      fallback: [],
    };
  },
};

export default config;
