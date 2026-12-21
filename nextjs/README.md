# Keystone Next.js starter

A Next.js 16 (App Router) + React 19 front end for Keystone CMS. It renders published pages from the delivery (CD)
server's Layout Service, the way a JSS / Next.js head renders Layout Service JSON.

## Run it

1. Start Keystone (`.\run-local.ps1` in the repository root), so CD answers on http://localhost:5080.
2. In this folder:

```powershell
npm install
```

```powershell
Copy-Item .env.example .env.local
```

```powershell
npm run dev
```

3. Open http://localhost:3000. Edit and publish in the admin (http://localhost:5070). Changes show here within
   `KEYSTONE_REVALIDATE_SECONDS`, or at once with the publish webhook (below).

For production: `npm run build`, then `npm start`.

## How it works

| Piece | Where |
|---|---|
| Every page URL | `src/app/[[...path]]/page.tsx`: splits the language prefix (`/fr-ca/about`), fetches `/api/layout/render`, sets title, description and canonical |
| Site, languages | `GET /api/site` on CD: the site's ID, languages and default language (`src/lib/keystone.ts`) |
| Layout → components | `src/components/Placeholder.tsx` renders each placeholder (`header`, `main`, `footer`); `registry.ts` maps rendering names to React components |
| Components | `Navigation`, `Hero`, `RichText`, `CardList`, `Form`, `ArticleMeta`, the renderings Keystone seeds |
| Forms | `Form.tsx` / `FormClient.tsx` render the public definition; submits go to this app's `/api/forms/[id]`, which passes them to CD |
| Analytics | `Analytics.tsx` sends cookie-free page views to CD on load and on client-side navigation; `trackGoal('Name')` records goals |
| Search | `/search` uses CD's `/api/search` |
| Media, sitemap, robots, llms.txt | proxied from CD (`next.config.ts`), so visitors only see this site's address |
| Publish webhook | `src/app/api/revalidate/route.ts` |

### Adding a component

1. In the admin, add a rendering under `/keystone/layout/Renderings` (and its datasource template if it has one), and
   allow it in a placeholder setting.
2. Create `src/components/MyThing.tsx`:

```tsx
import { text, type ComponentProps } from '@/lib/types';

export function MyThing({ rendering, page }: ComponentProps) {
  return <section><h2>{text(rendering.fields, 'Heading')}</h2></section>;
}
```

3. Add `MyThing` to `src/components/registry.ts` under the rendering's name. Until you do, development shows a
   dashed box naming the missing component; production renders nothing for it.

`rendering.fields` holds the datasource's fields (`{ value }` each) or what a resolver computed (navigation items,
cards, a form). `page.route.fields` holds the page item's own fields. `rendering.params` holds its parameters; with a
parameters template they are typed (`true`, numbers) and all present.

**Containers.** A rendering with placeholders of its own gets them in `rendering.placeholders`; render each with
`<Placeholder name="column-left" renderings={rendering.placeholders?.['column-left'] ?? []} page={page} />` (see
`Containers.tsx`: Columns and Section). Components inside can be containers too.

## Caching and publishing

* Pages render per request; their Layout JSON is cached by Next for `KEYSTONE_REVALIDATE_SECONDS` (default 300), tagged per
  route and language.
* **Publish webhook (recommended):** in the admin, go to Integrations > Webhooks and add `https://<this site>/api/revalidate`
  for `publish.completed`. Put its secret in `KEYSTONE_WEBHOOK_SECRET`. Each publish then refreshes exactly the pages Keystone
  rebuilt, including every page that shows a changed navigation title. Full rebuilds and unpublishes refresh everything.
  Requests without a valid signature (HMAC-SHA256, at most 5 minutes old) get 401.
* **Personalized pages** (CD marks them `private, no-store`) are fetched again for each visitor and never cached. Set
  `KEYSTONE_CONTEXT_KEY` to CD's `Keystone:Personalization:ContextKey`, so CD picks variants for the real visitor (IP,
  browser, today's history) instead of for this server.
* Aliases: an alias marked *Redirect* answers 308 to the page's own URL; other aliases serve the page with a canonical link to it.

## Sites and languages

* With `KEYSTONE_SITE` empty, CD picks the site from the visitor's host name (sent as `X-Forwarded-Host`). CD only trusts that
  header from addresses in `Keystone:Proxies:KnownProxies`; loopback is trusted by default. Or set `KEYSTONE_SITE=globex`
  to make a deployment serve one site.
* Language prefixes are the site's languages (Sites page in the admin): no prefix = the site's default language,
  `/fr-ca/...` = French (Canada). The footer links to the current page in each language.
* Set each site's **URL** (Sites page) to this app's public address: canonical links, the sitemap and `llms.txt` use it.

## Dictionary

Texts the starter writes itself (the Search link and page, "Sending…", the footer's language label) come from Keystone's
dictionary (admin > Dictionary), so editors can change and translate them. In a server component:

```tsx
import { getDictionary } from '@/lib/keystone';
import { t } from '@/lib/types';

const d = await getDictionary(lang);
t(d, 'Search.Results', '{0} results for “{1}”.', total, query);   // fallback used until the key is published
```

Components get the page's dictionary as `page.dictionary`. Client components can't fetch it themselves, so pass them the
phrases they need as props (see `Form.tsx` → `FormClient.tsx`). The dictionary is cached with the tag
`keystone:dictionary`, which the publish webhook clears whenever a publish includes a dictionary entry.

## Forms and analytics

* Form submits pass through `/api/forms/[id]` with the visitor's IP in `X-Forwarded-For`. CD's per-visitor rate limit
  and form goals use it when this server is a trusted proxy (loopback by default; add the address to
  `Keystone:Proxies:KnownProxies` in production).
* Keystone validates every submit against the published form and runs its actions (save, email, webhook, redirect).
  The browser only ever gets the public definition.
* Analytics posts straight from the browser to `KEYSTONE_PUBLIC_CD_URL/api/analytics/collect` (text/plain beacons, no
  cookies). Visitors with Do Not Track or Global Privacy Control on aren't counted, and server renders aren't counted.

## Known limits

* Not supported yet: the Experience Editor and draft previews. Those stay in the admin, which renders master content itself.
* Next.js sends a 404 (with `noindex`) for unknown pages, and the page content fills in on the client; that's how this
  Next.js version renders `notFound()`.
* `/search` is reserved here, so a Keystone page named `search` would be hidden behind it. Rename the folder if you need that URL.
