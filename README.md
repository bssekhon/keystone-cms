# Keystone CMS

A Sitecore-style headless CMS on ASP.NET Core (.NET 10) and React: content tree, templates with inheritance and
standard values, versions and languages, workflow, item security, master → web publishing, a Layout Service,
an Experience Editor page builder, placeholder settings, and Solr search.

```
                 editors                                         visitors
                    │                                               │
           ┌────────▼────────┐                              ┌───────▼────────┐
           │  Keystone.Cm    │  React admin + CM API        │      CDN       │  purged by surrogate key
           │  (1 node)       │  publish worker, indexer     └───────┬────────┘
           └───┬────────┬────┘                                      │ cache misses
               │        │ publish: copy approved versions   ┌───────▼────────┐
               │        │ to web, prebuild route JSON,      │  Keystone.Cd   │  N stateless nodes
               │        │ bump generation                   │  Layout JSON,  │  memory cache keyed by
               │        ▼                                   │  HTML, search, │  publish generation
           ┌───▼──────────────────┐     reads web tables    │  media         │
           │ SQL Server           │◄────────────────────────┤                │
           │ master + web tables  │                         └───────┬────────┘
           └──────────────────────┘                                 │
           ┌──────────────────────┐   web index ◄───────────────────┘
           │ Solr: keystone_master│◄── CM indexes on save / publish
           │       keystone_web   │
           └──────────────────────┘
```

## Projects

| Folder | What it is |
|---|---|
| `src/Keystone.Core` | Domain, services (content, workflow, security, templates, users), publishing, Layout Service builder, search. Depends only on the ASP.NET Core shared framework. |
| `src/Keystone.Data.SqlServer` | Production store on EF Core 10 + SQL Server. |
| `src/Keystone.Cm` | Authoring app: CM API, cookie sign-in, publish worker, master indexer. Serves the React admin from `wwwroot`. |
| `src/Keystone.Cd` | Delivery app: Layout Service, search API, media, and a server-rendered reference site. |
| `src/Keystone.Cli` | `keystone ser pull/push/diff`: content serialization between environments. |
| `admin` | React + TypeScript admin (Vite). Builds into `src/Keystone.Cm/wwwroot`. |
| `nextjs` | Next.js 16 + React starter front end that renders pages from the Layout Service; see [nextjs/README.md](nextjs/README.md). |
| `tests/Keystone.Tests` | 93 tests covering security inheritance, workflow, placeholder rules, publishing and dependency rebuilds, users, the Solr client, serialization, the web-database view, forms, analytics, personalization, the AI integrations (keys, MCP, Markdown/JSON-LD, webhooks, semantic search), aliases, folders, multi-site, trusted proxies, move/rename/sort, scheduled publishing and the dictionary. |

## Run it locally (no Docker)

Needs the .NET 10 SDK and Node 20+. On Windows, one command builds everything and starts CM plus two CD nodes,
each in its own window:

```powershell
$env:KEYSTONE_ADMIN_PASSWORD = 'pick-a-password'   # optional; first run only
.\run-local.ps1                 # SQL Server LocalDB if installed, else the file store
.\run-local.ps1 -Store File -CdNodes 1
.\run-local.ps1 -ConnectionString 'Server=.\SQLEXPRESS;Database=Keystone;Trusted_Connection=True;TrustServerCertificate=True'
.\run-local.ps1 -Stop
```

Admin: http://localhost:5070. Site: http://localhost:5080 (and :5081). Search uses the in-memory index, so no Solr
is needed. LocalDB data lives in the `Keystone` database (`-Database` to change it); file-store data in `./data`.
Add `-RebuildAdmin` after changing the React admin. If scripts are blocked, run
`powershell -ExecutionPolicy Bypass -File .\run-local.ps1`.

By hand on any OS (file store):

```bash
cd admin && npm install && npm run build && cd ..
export Keystone__Seed__AdminPassword='pick-a-password'   # PowerShell: $env:Keystone__Seed__AdminPassword='...'
export Keystone__Seed__DemoPassword='pick-another-one'
dotnet run --project src/Keystone.Cm      # http://localhost:5070  (admin)
dotnet run --project src/Keystone.Cd      # http://localhost:5080  (live site + APIs), in a second terminal
```

Sign in as `admin` (Admin). The demo users are `maria` (Approver) and `dev` (Author). If you don't set the
passwords, random ones are generated and written to the CM log once. Data goes to `./data`; delete it to start over.

For admin development with hot reload: run CM, then `cd admin && npm run dev` (http://localhost:5173, proxies `/api`).

## Run the full stack (SQL Server + Solr + CM + 2 CD nodes)

```bash
cp .env.example .env   # set real passwords
docker compose up --build
```

CM creates the schema on first start (EF Core `EnsureCreated`, or migrations if you add them; see below),
seeds content and publishes it. Admin: http://localhost:5070. Site: http://localhost:5080 and :5081.

## Content serialization (sync between environments)

Like Sitecore Content Serialization: pull items and templates from a master database into `serialization/`,
commit the folder, and push it into another environment's master database.

```powershell
.\ser.ps1 pull                       # local database → serialization/
.\ser.ps1 diff -Database KeystoneTest # what a push would change
.\ser.ps1 push -ConnectionString 'Server=tcp:test-sql;Database=Keystone;...'
```

Anywhere else (CI, Linux): `dotnet run --project src/Keystone.Cli -- ser push --connection "<connection string>"`
(or `--store-folder <dir>`, or the `ConnectionStrings__Keystone` environment variable). Exit code 1 on errors.

* **Module file** `serialization/keystone.module.json` (created by the first pull): includes with `path`, `scope`
  (`SingleItem`, `ItemAndChildren`, `ItemAndDescendants`), `exclude` paths and `allowedPushOperations`
  (`CreateOnly`, `CreateAndUpdate`, `CreateUpdateAndDelete`), plus `security` (true/false) and `templates`:
  `true` (all, the default), `false`, or a list of names where a trailing `*` matches the start
  (`"templates": ["Page", "Event*"]`). Template files not in the list are skipped on push with a warning.
* **Files**: one JSON file per item under `items/<include>/`, mirroring the tree, with every language and version
  (and each version's final layout changes), the shared layout (as changes over the template's layout), shared and
  unversioned field values, security rules and media (bytes in a `.media` file next to it). Templates go in
  `templates/`. Files written before layout inheritance hold whole layouts; push reads them as changes over the template.
  Output is stable (sorted, LF), so git diffs show real changes only.
* **Push** makes items match disk: creates, updates (including versions), and deletes items in scope that aren't on
  disk when the include allows it. It runs a preview first and writes nothing if any file has a problem. It
  doesn't publish: publish afterwards. Workflow history isn't serialized; pushed versions note "serialization push".
* **Security** rules for users are written by user name and matched by name on push (user IDs differ per
  environment). Users themselves aren't serialized.
* **Running CM** notices a push within ~5 s (the `master-generation` setting), clears its caches and reindexes master.
* **Same IDs everywhere**: the seeder derives system item, template and rendering IDs from their paths and names, so
  freshly seeded environments line up. A database seeded before this existed has random IDs; recreate it, or treat it
  as the source and seed the others by pushing into them.

## Forms

Forms work like Sitecore Forms: a form is an item, authors design it in the admin, and a **Form** rendering puts it on a page.

* **Forms are items** under `/keystone/forms` (template **Form**; insert a new one from the Forms folder, or create one
  from the Experience Editor when you add the Form component). The definition (fields, validation, submit text,
  success message, actions) is JSON in the item's `Definition` field, versioned per language like any field.
* **Form Designer tab.** Add fields (text, email, phone, number, date, multi-line, dropdown, radio buttons, checkbox,
  checkbox list, text block), reorder them, set label, name, required, width (full or half row), placeholder, help, default,
  options, length limits, number range and a regular-expression pattern. The preview updates as you type.
  The server checks the definition on save (unique names, options present, valid patterns and actions).
* **Submit actions,** run in order: **Save data** (stored submissions), **Send email** (to a list of addresses, with
  reply-to set from an email field), **Call webhook** (POST of the submission as JSON to an https:// URL, 10 s timeout),
  **Redirect to page**. Email and webhook failures are logged and don't lose the visitor's submission.
* **Publishing.** Visitors only ever see and submit the *published* form. Changing a form in master changes nothing
  live until the form is published; pages that use it are rebuilt automatically.
* **Layout Service output.** The Form component's `fields` hold the public definition (fields, options, limits,
  `submitUrl`, `submitText`, `successMessage`, `honeypot`). Actions (addresses, webhook URLs) are never sent.
* **Submitting.** `POST /api/forms/{formId}/submit` on CD accepts a normal HTML form post (the reference site
  re-renders the page with errors or the thank-you message, so it works without JavaScript) or JSON for headless
  front ends: `{ "lang": "en", "page": "/contact", "values": { "Email": "a@b.co", "Topics": ["x", "y"] } }` →
  `200 { ok, message, redirectUrl }` or `422 { ok: false, errors: { field: message } }`.
  Every value is validated on the server against the published definition; unknown fields are dropped.
* **Spam and abuse.** A hidden honeypot field (filled-in posts are accepted and silently dropped), a per-IP rate
  limit (`Keystone:Forms:SubmissionsPerMinute`, default 10) and a 64 KB request limit. Behind a CDN or load balancer,
  configure forwarded headers so the rate limit sees the visitor's IP.
* **Submissions tab.** Newest first, 50 per page, export to CSV (formula-looking values are defused for Excel), delete
  selected or all. Reading submissions needs **Write** on the form; deleting needs **Delete**. Submissions hold personal
  data, so lock down `/keystone/forms` with item security if not every author should see them.
* **Email.** Set `Keystone:Forms:Smtp:Host` (and port, SSL, credentials, From) on the CD servers. `run-local.ps1`
  sets `PickupDirectory` to `data\mail`, so in development each email is written there as an `.eml` file.
* **Serialization** includes `/keystone/forms` in new module files. Submissions are data, not content: they are not
  serialized or published.
* Stores created before forms existed get the Form templates, `/keystone/forms`, the Form rendering, "Form" on the
  `main` placeholder and a sample **Contact** form once, at CM startup (remembered in the `upgrade:forms` setting).
  New demo stores also get a **Contact** page at `/contact` that uses it.

## Personalization

Like Sitecore's component personalization: any rendering on a page can show other content, or be hidden, for
particular visitors. Open the page's **Presentation** tab and click **Personalize** on a rendering.

* **Rules** are tried from the top; the first match wins, otherwise the default shows. Each rule has conditions
  (**all** or **any** must be true, each can be negated with NOT) and an action: **show** other content (another
  datasource of the rendering's datasource template) or **hide this component**.
* **Conditions:** arrived from a campaign (its `utm_campaign` on this visit or earlier today), completed a goal today,
  viewed a page today, came from a site (referrer, subdomains count), device (Desktop / Mobile / Tablet), country
  (needs `Keystone:Analytics:CountryHeader`), page URL query (`name` or `name=value`), date range, day of week, time of
  day (spans midnight if the end is earlier). Dates and times use `Keystone:Personalization:TimeZone`.
* **Try it** in the dialog runs the rules, saved or not, against a made-up visitor and shows which rule wins and
  which conditions matched.
* **Privacy:** still no cookies. "Today" conditions use the same anonymous daily visitor ID as analytics (IP + user
  agent hashed with a daily salt), read from today's analytics events; they never match visitors who send Do Not Track
  or Global Privacy Control, and a new goal or page view counts within a few seconds.
* **Publishing:** rules are part of the page's layout, so publish the page to put them live. Publishing prebuilds every
  variant into the route JSON (variant content is a route dependency, so publishing it rebuilds the page). Goal and
  campaign conditions are resolved at publish time; after changing a goal's triggers or a campaign's tag, republish
  pages that use them.
* **Delivery:** CD picks the variant for each request and strips the rules, so visitors never see them. Pages with
  rules are sent as `Cache-Control: private, no-store` and skip the output cache (the answer depends on the visitor);
  every other page stays CDN-cacheable. Keep rules to the pages that need them on high-traffic sites.
* **Headless front ends:** a browser calling the Layout API gets its own visitor's variant. Pass the page's query
  string and referrer: `GET /api/layout/render?item=/&lang=en&query=utm_campaign%3Dwinter&referrer=https%3A%2F%2Fwww.google.com%2F`.
  A server-side front end (Next.js) sets `Keystone:Personalization:ContextKey` to a shared secret and sends it as
  `X-Keystone-Context-Key` with the visitor's `X-Visitor-IP`, `X-Visitor-User-Agent`, `X-Visitor-Referrer`,
  `X-Visitor-Url`, `X-Visitor-Country` and `X-Visitor-DNT`/`X-Visitor-GPC`. Without the key those headers are ignored,
  so nobody can look up another visitor's history.

### Variant reporting

CD records which variant each visitor got (an analytics event of type `personalization`; same privacy rules as page
views, so nothing for Do Not Track visitors or bots). **Analytics → Personalization** lists every personalized
rendering, and the page's **Analytics** tab shows its own. For each variant (every rule, plus the default):

* **Visitors** and **Views** that got it,
* **Converted**: visitors who completed a goal *after* seeing it, the same day (visitor IDs are daily). Measure any
  active goal, or pick one,
* **Conversion** rate, and **vs default**: the relative change against the default. This is shown only when both
  have at least 30 visitors.

The Personalize dialog shows each rule's last 30 days next to it. Rules removed later stay in the report as
**Removed rule**. Variants aren't assigned at random (each reaches a different kind of visitor), so read the
comparison as a guide rather than an A/B test. API: `GET /api/cm/analytics/personalization?from=&to=&itemId=&goalId=`.

## Rich text

`rich` fields (such as Body) are edited with a formatting toolbar: paragraph style (Heading 2–4, Quote, Code block), bold, italic,
underline, strikethrough, bulleted and numbered lists, links (Ctrl+K), clear formatting, undo/redo and an **HTML** view.
In the Experience Editor the toolbar floats above the text while you edit; leaving the text asks to save, Esc cancels.

* **What's stored:** a small, safe subset of HTML: `p br strong em u s h2 h3 h4 ul ol li a blockquote code pre`. Links keep
  only `href`, and only http(s), mailto, tel, `/site-paths` and `#anchors`. Everything else is removed on save
  (`RichText.Sanitize` in Core): attributes, styles, scripts, iframes, images. Pasted Word or web content is cleaned the same way
  while you edit.
* **Links:** the link box (Link or Ctrl+K) has two tabs. **Page on this site** lists the pages you can see; type to filter,
  Enter or double-click to link. Page links are stored by item ID (`item:{id}`), so they keep working if the page's URL changes,
  and are turned into the page's URL when Layout JSON is built. If the target isn't published (or was deleted), the text shows
  without a link; publishing the target rebuilds the pages that link to it. **Web address** takes https://, mailto:, tel:,
  /a-path or #section. With the cursor in a link, the toolbar shows where it goes. On the CD site, links to pages get the
  language prefix (`/fr-ca/about`) like navigation links. CM `GET /api/cm/items/pages` lists pages for the picker.
* **Older values** saved as plain text (paragraphs split by a blank line) still work: they show as paragraphs and only become
  HTML once someone edits them. API clients may send either.
* **Output:** Layout JSON delivers rich fields as HTML (sanitized again on the way out), the CD site renders it, `.md` pages and
  llms.txt get Markdown, search and AI prompts get plain text. AI writing help on a rich field returns formatted HTML.

## Sites (multi-site)

Several sites in one Keystone, each with its own home page, host names and URL (**Sites** in the left sidebar, Admins only).

* **Site definitions** are items under `/keystone/sites` (template **Site**: `Hostnames` one per line, `SiteUrl`, `Home`).
  Upgrading an existing database adds one for the configured site (`Keystone:SiteRoot` / `SiteName` / `DeliveryBaseUrl`).
  That one is the **default site**: its routes are stored as before (`/about`), and it answers any host no other site claims.
* **New site** creates `/keystone/content/<Name>/Home` (with the default home's layout) and a Data folder, folders named
  after the site under media library, forms and aliases, and the definition. Nothing is published: approve the new Home
  (Pages use workflow), then **Publish site** (publishes `/keystone/sites`, the site's folders and its definition).
* **Domains:** point DNS for every host name at the CDN or load balancer, which forwards the original `Host` header to the
  CD nodes. CD picks the site by exact host name, then wildcards (`*.example.com`); unknown hosts get the default site.
  Secondary host names get a 301 to the host in the site's URL. Behind a proxy, configure forwarded headers so the real host
  arrives. For local testing, `name.localhost` reaches your machine with no setup, e.g. `http://globex.localhost:5080`.
* **Routes** of other sites are stored as `<site-id>:/path` (`globex:/about`). The admin shows them as *Site: globex · Route:
  /about*. Layout JSON gives the page's own site name, navigation starts at that site's home, and links to a page on another
  site become that site's full URL (or no link when that site has no URL).
* **Delivery:** pages, Markdown, `llms.txt`, `robots.txt`, `sitemap.xml` (with `hreflang` alternates), search and semantic search answer for the request's site; the output cache varies
  by host. Headless front ends pass `?site=<id>` to `/api/layout/render` and `/api/search`.
* **Aliases** work per site: the same alias can exist on two sites (another site's aliases go in its own folder under
  aliases), and an alias only resolves on its target's site.
* **Keeping sites apart:** on **Users**, tick the sites a person may work on (none ticked = every site; Admins always see all).
  They then can't see or change another site's content, media, forms and aliases folders or its definition; shared items
  (templates, layout, shared folders) follow item security as usual. The link picker only offers pages they can see.
* Publishing a site definition rebuilds every route, so a new home or host takes effect at once. Site definitions can't be
  renamed (the site ID comes from the name); create a new site instead.
* **Languages per site:** tick a site's languages and its default on the Sites page (all ticked = every language in
  `Keystone:Languages`, including ones added later). Delivery answers only those language prefixes on that site (others are
  404), URLs without a prefix are in the site's default language, and the footer, sitemap and `llms.txt` list only its
  languages. A new site's Home starts in its default language. Authoring still offers every configured language.
* **Analytics** has a Site filter (shown when there's more than one site) on Overview, All pages, Goals and Campaigns
  (`?site=<id>` on the report APIs). Other sites' pages show as `globex · /about`; the link picker shows the site name too.

## Moving, renaming and sorting

On an item's toolbar: **Rename…**, **Move…** (pick the new parent in a tree), and **↑ / ↓** to change its place among its
siblings. Changes happen in master at once and go live when published:

* **Rename / move:** the item's branch moves with it. Publishing the item (just the item is enough) moves its published
  subitems on the live site too, in every language; the old parent no longer lists it.
* **Keep old URLs working** (ticked by default) adds a redirect alias (301) from each live URL in the branch to its new
  address, in `/keystone/aliases/Redirects` (another site's go in its own aliases folder). Aliases cover the pages below, so
  one redirect per moved page is enough. Publish the redirects with the page. No redirect is made across sites.
* **Sort:** publish the parent to change the live order (publishing an item applies master's order to its published children).
* Rights: rename needs Write on the item, move needs Delete where it is and Create where it goes, sort needs Write on the
  parent. Moving needs the new parent to offer the item's template, except for Admins. System items, the site root and site
  definitions can't be renamed or moved. Renames and moves are noted in the item's History.

## Scheduled publishing

* **Publish…** has a *When* choice: now, or at a date and time (your time zone). **Unpublish…** on an item's toolbar takes it
  and its subitems off the live site now or at a time.
* Unpublishing unticks *Publishable* on all the item's versions, so publishing its parent doesn't bring it back; tick a
  version and publish to put it back. The site root can't be unpublished.
* **Scheduled publishing** in the sidebar (Approvers and Admins) lists what's waiting, with Cancel, and the last 50 runs with
  their results. Waiting schedules also show as chips on the item.
* CM checks every 30 seconds and runs each schedule with its creator's rights at that time (a disabled account's schedules are
  skipped). A scheduled publish still follows workflow: approve the version before its time. Schedules are stored in the
  `publish-schedules` setting; with several CM nodes, set `Keystone:Schedules:Enabled=false` on all but one.

## Dictionary

Translatable phrases that front ends look up by key: button texts, labels, messages (`Nav.Search` → "Search" / "Recherche").
Open **Dictionary** in the admin sidebar to add entries, edit each language's phrase in a table, rename, delete and publish.

* Each entry is an item under `/keystone/dictionary`: the **key is the item name** (letters, digits, dots, dashes and
  underscores; no spaces) and the **Phrase** field holds the text in each language version. Versions, history, security,
  serialization and publishing work as for any item; folders (Insert → Dictionary Folder) only group entries.
* Keys are unique within a dictionary, ignoring case. This is checked on create, rename and move, from the Dictionary page
  and the content tree alike.
* **Per-site phrases:** pick a site at the top of the Dictionary page. Its entries live in `/keystone/dictionary/<site name>`
  and override global entries with the same key on that site only.
* **Fallback:** a missing phrase falls back to the site's default language, then the global default language. Within one
  language a site entry beats a global one, so a site's English never hides the global French.
* `GET /api/dictionary?lang=fr-CA&site=globex` on CD returns the published phrases as `{ language, site, phrases: { key: text } }`.
  It is cached per publish generation (ETag), carries the `keystone-dictionary` surrogate key for CDN purges, and allows any origin.
* **Publish dictionary** (Approver and Admin) publishes the chosen dictionary with its entries; deleted entries leave the
  live site at the next publish. Publish webhooks list the item paths, so front ends can refresh only their dictionary.
* New databases get eight starter entries used by the Next.js starter (search, form and footer texts, English and French).
  Existing databases get them once on the next CM start (setting `upgrade:dictionary`).

## Folders

**Insert → Folder** works under every item. A folder has no fields and allows what the nearest item above it (that isn't a
folder) allows, so a folder under News holds articles and one under aliases holds aliases. Outside aliases a folder is part of
the path like any item, so pages inside it get the folder name in their URL (`/news/archive/old-story`).

## Aliases

Extra URLs for a page, such as `/promo` for `/services/summer-offer` (**Presentation** tab → **Aliases**).

* **Pages below it work too:** with `/promo` → `/services`, `/promo/consulting` shows `/services/consulting`, and so on down.
  The longest matching alias wins, aliases match whole segments only (`/promotion` isn't `/promo`), and real pages always win
  over aliases. Language prefixes work as usual: `/fr-ca/promo`.
* **Show or redirect:** by default the page is shown at the alias address, with `<link rel="canonical">` pointing at its own
  URL. Tick **Redirect to the page's URL** to send a 301 instead (cached for an hour, so removing it later takes effect soon).
* **Publishing:** aliases are items under `/keystone/aliases` (template **Alias**: `LinkedItem` = the page, `Redirect`), so they
  go live, and stop working after removal, only when published. Approvers and Admins get a **Publish aliases** button. An
  alias only works while its page is published.
* **Folders:** group aliases in folders under `/keystone/aliases` (Insert → Folder), then pick the folder when adding an
  alias. Folders only organize: `aliases/Campaigns/2026/spring` is still `/spring`.
* **Rules:** lower-case letters, digits and dashes, up to 5 parts (`summer/sale`); not `api`, `-`, `media`, `healthz`,
  `llms.txt`, a language code, or a URL a page already uses.
* **Headless front ends:** `/api/layout/render?item=/promo/consulting` returns the page's JSON with `X-Keystone-Route` (the
  page's own route) and `X-Keystone-Alias: serve|redirect`, so the front end can redirect or set a canonical link.
* Markdown (`/promo.md`) and analytics follow aliases too; visits count for the page under its own route.
* CM API: `GET|POST /api/cm/items/{id}/aliases` (`{alias, redirect}`), `DELETE /api/cm/aliases/{aliasId}`. Aliases are in the
  default serialization module. New field type **droplink** (one item; source `pages` or `template:A,B`) is used for `LinkedItem`.

## Versions

Pick a version in the **Version** dropdown on an item to see it. Each version has a **Publishable** box (shown next to
the version; the Content tab's version table lists it too). Publishing sends the newest version that is publishable
and, in workflow, approved. New versions are publishable.

* **⇪ Publish this version** (Approvers and Admins) rolls back without creating a version: it unticks Publishable on
  every newer version and publishes the item, so later publishes, including deep publishes of a parent, keep using it.
  To go forward again, tick Publishable on a newer version and publish. Changes are logged in the item's history.
* **↺ Restore this version** copies an older version's fields into the latest version, replacing what it has. It never
  creates a version; in workflow the latest must be a Draft (to put approved older content live, use Publish this
  version). Restoring never publishes.
* If no version is publishable, publishing skips the item and what's live stays live.
* **Delete version** removes the version you're viewing (after a confirm; it can't be undone, and the history keeps a
  note). The live version can't be deleted: publish another one first. Authors can delete draft versions only.
* **Clean-up:** `Keystone:Versions:MaxPerLanguage` (CM; `appsettings.json` sets 20) deletes the oldest versions past
  that number whenever a new one is saved. The latest, live, next-to-publish (newest publishable) and
  awaiting-approval versions are always kept, and the workflow history stays. `0` turns it off.
* Serialization writes `"publishable": false` for unticked versions; publishable versions' files don't change.

## Layouts: template, shared and final

A page's presentation is built in three layers, the way standard values work for fields:

1. **The template's layout** (Templates → *Layout*): every page made from the template, or from one that inherits from
   it, starts from it. Changing it changes those pages at once in master.
2. **The shared layout** (Presentation tab → *Shared layout*): the page's own changes, shared by every language and
   version. Only the changes are stored (renderings added, changed, removed, reordered), so later template changes
   still reach the page.
3. **The final layout** (Presentation tab → *This version*, and the Experience Editor): changes for one language
   version. Like a field change, editing an approved version first creates a new draft, so it goes through workflow.

The Presentation tab marks each rendering *From template*, *Shared* or *This version*. Shared layout changes skip
workflow and go live with the next publish of the page (the publish status says "shared changes not published" until
then). A template change goes live with **Publish template changes** on the Templates page, which rebuilds the live
pages that use it (or with any rebuild). Stores created before this were upgraded once at CM startup
(`upgrade:layouts`): whole page layouts became changes over their template's layout.

**Containers (nested placeholders).** A rendering can have placeholders of its own (its *Placeholders* field, such as
`column-left, column-right`). On the page they're keyed `column-left-{rendering uid}`; placeholder settings are set
per name (`column-left`). Layout JSON puts them inside the component: `"placeholders": { "column-left": [ ... ] }`.
Removing a container removes what it holds. Seeded: **Columns** (`column-left`, `column-right`), **Section**
(`section-content`) and **Text Block** (a heading and rich text, datasource in the page's `Data` folder).

**Typed parameters.** A rendering's *ParametersTemplate* names a template whose fields are its parameters (droplist,
checkbox, number, text). The Presentation tab shows a control per field, saves are checked (unknown names and values
outside a droplist are refused), and Layout JSON outputs every parameter typed (`"Stack": true`), with the template's
standard value when the page sets none. Columns has *Split* (50-50 | 33-67 | 67-33) and *Stack*; Section has
*Heading* and *Theme* (light | dark | accent).

**Datasource location and template.** A rendering's *DatasourceTemplate* says what content it uses and
*DatasourceLocation* where it lives: an absolute path (`/keystone/forms`) or a path under the page (`./Data`). The
content picker lists that template's items, those in the location first, and **Create new** makes one there (creating
`./Data` under the page if needed); the template is allowed there whatever the insert options say.

## Templates

Admins manage templates from **Templates** in the left sidebar (Analytics is there too; the content tree is below them).

* **+ New template**: give it a name and choose
  * **Inherits from**: base templates whose fields, standard values and layout it gets (pick *Page* for a new kind
    of page; nothing for data items such as datasources),
  * **Can be created under**: templates that get it as an insert option, so authors see it in **+ Insert** there,
  * **Children it allows**: its own insert options,
  * **Use workflow** (Draft → Awaiting approval → Approved).
* Then **Add a field** (section, name, type, sharing, optional standard value; a multilist can list renderings or the
  items of a template; a droplist takes its values as `a|b|c`). **Edit** on a field changes its type, source, sharing
  and standard value. **Settings** changes base templates, insert options and workflow later; loops and field-name
  clashes between inherited templates are refused.
* **Field sharing**: *Versioned* (the default: a value per version), *Unversioned* (one value per language, the same in
  every version) or *Shared* (one value for every language and version). Shared and unversioned values live on the
  item: changing them creates no version and skips workflow; they go live with the next publish of the item (any
  language, for shared). Changing a field's sharing moves its values: to shared, the default language's latest value;
  to unversioned, each language's latest value; back to versioned, the value is copied into every version.
* **Standard values** are read live: items without their own value show a new standard value at once in master.
* Template IDs come from the name (StableId), so the same template made in two environments matches, and
  `keystone ser pull/push` carries templates across. Templates can't be renamed or deleted from the admin yet.
* After changing standard values, the layout or fields, **Publish template changes** rebuilds the live pages made
  from the template (and from templates inheriting from it). **Rebuild web routes** rebuilds every route.

## AI integration

Admins find all of this under **Integrations** in the sidebar.

### API keys and the authoring API

Programs and AI agents call the CM API with `Authorization: Bearer ksk_...` instead of the admin cookie (and without the
`X-Keystone-Request` header). A key always acts as one **Author** account, so item security and workflow apply as
they would to that person, and its scope narrows it further:

* **read**: GET calls for the tree, items, previews, search, templates (`/api/cm/schema/templates`) and analytics.
* **draft**: also create items, edit fields, add versions and submit for approval.

No key can approve, publish, delete, change layout, or reach users, security, templates, form submissions, keys or
webhooks, whatever its account's rights. If the account is promoted to Approver or Admin, its keys stop working.
Only a SHA-256 hash of each key is stored; a revoked key stops working within about 10 seconds. Each key is limited to
300 requests a minute. The OpenAPI description is at `/api/cm/openapi.json` (signed-in or key).

### MCP server

CM serves the Model Context Protocol at `/mcp` (Streamable HTTP, one JSON response per request; API keys only, so a
browser cookie can't drive it). Tools: `get_tree`, `get_item`, `search_content`, `list_templates`, `get_template`, and
with a draft key `create_item`, `update_fields`, `add_language_version`, `submit_for_approval`. Writes always land in a
draft version (editing an approved version creates a new draft), so a person reviews, approves and publishes.
For templates without workflow, an agent's edit goes live the next time a person publishes that item.

```bash
claude mcp add --transport http keystone http://localhost:5070/mcp --header "Authorization: Bearer <key>"
```

### AI-readable delivery

* `GET /llms.txt` lists every published page with its description and a link to its Markdown.
* `GET /about.md` (`/index.md` for home, `/fr-ca/about.md`) returns a page as Markdown. Personalized components show
  their default content.
* Every HTML page has schema.org JSON-LD (`Article` for article/news templates, else `WebPage`) and a
  `<link rel="alternate" type="text/markdown">`.

### Publish webhooks

Admins add webhook addresses; after each publish that changes something (and after a Rebuild) Keystone POSTs
`{"id","event":"publish.completed","data":{jobId, requestedBy, rebuild, languages, items, routes, removed, generation, utc}}`.
Headers: `X-Keystone-Event`, `X-Keystone-Delivery`, `X-Keystone-Timestamp`, and
`X-Keystone-Signature: sha256=<hex HMAC-SHA256(secret, timestamp + "." + body)>`. Up to 3 attempts (now, +10 s, +60 s);
4xx answers other than 408/429 aren't retried. "Send test" posts a `ping`. The last 100 deliveries show on the page.

### AI writing help

With an Anthropic API key on CM (`Keystone:Ai:ApiKey` or `ANTHROPIC_API_KEY`), text fields get a **Write with AI**
button: draft, improve, shorten, summarize the page, SEO title/description, translate from another language version,
and alt text for an image (sent to the model as a picture). It uses the official Anthropic SDK with `claude-opus-5-5` at
low effort, and server-side refusal fallbacks are on. Suggestions are shown first and only applied when the editor picks
**Use this**; then the field saves as usual and the item's history notes "Used AI writing help". The page's text is
sent to Anthropic's API.

### Search by meaning

With an embeddings key (`Keystone:Semantic:ApiKey` or `VOYAGE_API_KEY`, on CM and CD), CM embeds each published
page's Markdown in passages after every publish (only changed passages), stored in the `ContentVectors` table.
CD answers `GET /api/search/semantic?q=...&lang=en&top=5` with the best passage per page (rate limited per IP).
**Integrations → Rebuild** embeds every published page. Anthropic has no embeddings API; the default is Voyage AI, and
any service with the same request shape works by changing `Endpoint`, `Model` and `SendInputType`.

## Analytics

Cookie-free traffic analytics, in the spirit of Sitecore's analytics reports, built so no consent banner is needed
for it in most setups (check with your own privacy adviser).

* **What's tracked:** page views of *published* pages and **goals**. Every successful form submission is the goal
  `Form: <form name>`. Other goals come from `data-ks-goal="Download brochure"` on any link or button, or from
  `keystone.track('Download brochure')` in your own script.
* **Privacy:** no cookies, no local storage, and IP addresses are never stored. A visitor is a hash of IP + user agent
  with a random salt that changes every UTC day and is deleted two days later, so visitors can't be followed across days
  or traced back. Visitors sending **Do Not Track** or **Global Privacy Control** aren't tracked (the script doesn't
  even send). Referrers are kept as the host only. Bots and unknown URLs are ignored. Events are deleted after
  `RetentionDays` (13 months by default).
* **Reference site:** each page loads `/-/analytics.js` (same origin, so the strict CSP still holds), which sends one
  page view per load with `navigator.sendBeacon`.
* **Headless front ends:** send the same call from the browser (so the visitor's own IP and user agent are used):
  `POST {CD}/api/analytics/collect` with body `{"type":"pageview","url":"/about?utm_source=x","lang":"en","referrer":document.referrer}`
  or `{"type":"goal","url":"/about","name":"Download brochure"}`, as `text/plain` (no CORS preflight; add the front
  end's origin to `Keystone:Analytics:AllowedOrigins` if you send JSON). It always answers `202`.
* **Scale:** CD queues events in memory and writes them in batches of up to 1000 every 2 s, so tracking never waits on
  the database; each node is rate limited per IP. Reports run as SQL `GROUP BY` / `COUNT(DISTINCT)` queries over the
  `AnalyticsEvents` table (indexed by time and page). For very high traffic, add daily roll-ups or move events to a
  dedicated store.
* **Reports** (admin → **Analytics**, and an **Analytics** tab on every page): visitors, page views, views per visitor,
  goals and conversion rate with the change against the previous period; a daily chart (click a figure to chart it,
  hover or use the arrow keys for each day, or switch to a table); top pages (click to open in the editor), goals,
  referring sites, campaigns (`utm_source / utm_medium / utm_campaign`), devices, browsers, operating systems, languages,
  and countries when your CDN sends a country header (`Keystone:Analytics:CountryHeader`, e.g. `CF-IPCountry`).
  Days are UTC. Every signed-in user can see reports (they hold no personal data).
* **All pages** (admin → Analytics → **All pages**, or `#analytics/pages`): every live page in one table, including
  pages nobody visited, with visitors, page views, change against the previous period, goals and conversion rate.
  Sort by any column, filter by name or URL, hide pages with no visits, and export the rows to CSV. Pages that were
  visited in the range but aren't live any more are listed as **Not live**. API: `GET /api/cm/analytics/pages?from=&to=`.
* Behind a CDN or load balancer, configure forwarded headers so CD sees the visitor's IP; otherwise every visitor on
  the same browser version looks like one person and the rate limit applies to the proxy.

### Goal and campaign definitions

Like the Marketing Control Panel, goals and campaigns are items under `/keystone/marketing` (versioned, secured and
serialized like any item; no publishing needed, because reports run on CM and read the latest version).

* **Goal** (`/keystone/marketing/Goals`): *Points* (engagement value), *Active*, and triggers: **Pages** (a visit to
  any of them), **Forms** (a successful submission) and **EventName** (a `data-ks-goal` / `keystone.track()` name).
  Any trigger completes the goal. Definitions are applied when a report runs, so a new goal counts past traffic too.
* **Campaign** (`/keystone/marketing/Campaigns`): **UtmCampaign** (the `utm_campaign` value; case-insensitive; the item
  name if empty), *Channel*, *StartDate*/*EndDate* (status Scheduled / Running / Ended) and *Active*.
* **Analytics → Goals**: completions, visitors who converted, conversion rate and value (completions × points) per goal,
  plus goal events the site sends that no goal defines yet. **Analytics → Campaigns**: visitors who arrived with each
  campaign's tag, their page views, the goals they completed and the value; tags seen in traffic with no campaign;
  and **Build link** to make a tagged URL for any live page. A goal counts for a campaign when it happens the same UTC
  day as the campaign visit, because visitor IDs change daily. Both have **+ New goal** / **+ New campaign**.
* Samples: goals *Contact enquiry* (Contact form, 50 points), *Download brochure* (event, 20) and *Visited contact page*
  (page, 5); campaign *Winter newsletter* (`winter`). Existing databases get them once at CM startup (`upgrade:marketing`).
* API: `GET /api/cm/analytics/goals?from=&to=` and `/api/cm/analytics/campaigns?from=&to=`.

## How the Sitecore ideas map

| Sitecore | Keystone |
|---|---|
| Templates, base templates, standard values, `$name` | `Template` + `TemplateDefinition`; `TemplateService` resolves inheritance and standard values |
| Items, versions, languages | `Item` (shared: name, path, shared layout, shared/unversioned values) + `ItemVersion` (per language and number, field values and final layout as JSON) |
| Insert options | `TemplateDefinition.InsertOptions`, enforced on create |
| Workflow (Draft → Awaiting Approval → Approved) | `ContentService.WorkflowAsync`; editing an approved version creates a new draft |
| Security Editor (read/write/create/delete, inheritance) | `AccessService`; nearest rule wins, a user rule beats its role's rule, hidden parents hide branches |
| Presentation details (standard values, shared and final layout) | Template `DefaultLayout`, `Item.Layout` and `ItemVersion.FinalLayout` as `LayoutDelta`s, merged by `LayoutMerge` |
| Dynamic placeholders, rendering parameters templates, datasource location/template | `name-{uid}` keys (`PlaceholderKeys`), the rendering's ParametersTemplate, DatasourceTemplate and DatasourceLocation fields |
| Shared and unversioned fields | `FieldDefinition.Sharing`, values in `Item.SharedFields` / `Item.UnversionedFields` |
| Placeholder Settings | Items under `/keystone/layout/Placeholder Settings` (allowed renderings, max components, editable) |
| Renderings, Rendering Contents Resolvers | Items under `/keystone/layout/Renderings`; `IComponentResolver` (Navigation, CardList) |
| master and web databases, publishing | Master tables + `Published*` tables; `PublishService` (smart publish, related items, parent checks) |
| Layout Service / Experience Edge | Route JSON is **prebuilt at publish** and served as-is by CD |
| Content Editor, Experience Editor | React admin: Content tab, Experience Editor tab (inline editing, drag and drop, devices, undo) |
| Solr indexes (master, web) | `SolrSearchIndex`, cores `keystone_master` and `keystone_web` |
| Personalization rules on renderings (rules engine, conditions, actions) | `RenderingReference.Personalization`, `PersonalizationEngine` on CD, Personalize dialog |
| Marketing Control Panel goals and campaigns | Goal and Campaign items under `/keystone/marketing`; Analytics → Goals / Campaigns |
| Sitecore Analytics / xDB reports, goals | Cookie-free `AnalyticsCollector` on CD, `AnalyticsReportService`, Analytics view and page tab; form submissions are goals |
| Sitecore Forms (designer, submit actions, Forms data) | Form items under `/keystone/forms`, Form Designer and Submissions tabs, `FormService`, `FormResolver` |

## Why it scales

* **Delivery does no assembly.** Publishing renders each page's Layout Service JSON once and stores it with an ETag.
  CD looks it up by route and language.
* **Incremental rebuilds.** While building a route, the builder records every item it read (the page, datasources,
  navigation and card-list children). Publishing an item rebuilds only the routes that depend on it.
* **Cheap cache invalidation.** Each publish bumps a generation number. CD nodes poll that one row every few
  seconds and key their caches by it, so they scale out with no shared cache server.
* **CDN friendly.** Responses carry `Cache-Control` (with `s-maxage` and `stale-while-revalidate`), `ETag` and
  `Surrogate-Key` headers. Set `Keystone:Cdn:PurgeWebhook` to receive `{"keys": [...]}` after each publish and
  forward it to Cloudflare, Fastly or Azure Front Door.
* **Search off the request path.** Saves are indexed to the master core by a background queue; publishing updates
  the web core. Search failures never block publishing.
* **Data model.** One row per item version with fields as JSON (no row-per-field tables), indexed `Path` and
  `ParentId`, and `READPAST` job claiming so several CM nodes could share the publish queue.

## Configuration (appsettings or environment variables)

| Key | Default | Notes |
|---|---|---|
| `Keystone:Store:Provider` | `File` | `File` or `SqlServer` |
| `Keystone:Store:Folder` | `../../data` | File store location |
| `ConnectionStrings:Keystone` | | SQL Server connection string |
| `Keystone:Search:Provider` | `Memory` | `Memory` or `Solr` |
| `Keystone:Search:Solr:BaseUrl` | `http://localhost:8983/solr` | Cores: `MasterCore`, `WebCore` |
| `Keystone:Languages` / `DefaultLanguage` | `en`, `fr-CA` / `en` | |
| `Keystone:SiteRoot` | `/keystone/content/Home` | Routes are relative to this item |
| `Keystone:DeliveryBaseUrl` | `http://localhost:5080` | Used for absolute media URLs in JSON |
| `Keystone:Delivery:PollSeconds` | `3` | How often CD checks the publish generation |
| `Keystone:Delivery:CacheControl` | `public, max-age=60, s-maxage=300, stale-while-revalidate=600` | |
| `Keystone:Schedules:Enabled` | `true` | Runs scheduled publishing on this CM node; keep it on one node only |
| `Keystone:Delivery:AllowIndexing` | `true` | `false` on staging/test: `robots.txt` disallows everything, no sitemap, `X-Robots-Tag: noindex` on every response (CD) |
| `Keystone:Proxies:KnownProxies` / `KnownNetworks` | (local machine only) | IPs / CIDR ranges of your CDN, load balancer or ingress; only they may send `X-Forwarded-For/-Proto/-Host` (CM and CD) |
| `Keystone:Proxies:ForwardLimit` / `TrustAll` / `AllowedHosts` | `1` / `false` / any | Proxies in a row (CDN → load balancer = 2); trust any sender (only when the app is reachable solely through the proxy); host names `X-Forwarded-Host` may carry, wildcards allowed |
| `Keystone:Cdn:PurgeWebhook` | | Optional purge endpoint |
| `Keystone:Seed:AdminPassword` / `DemoPassword` / `DemoContent` | | First run only |
| `Keystone:DataProtection:KeysFolder` | `../../data/keys` | Share it between CM nodes |
| `Keystone:Forms:SubmissionsPerMinute` | `10` | Per-IP limit on form posts (CD) |
| `Keystone:Forms:AllowedOrigins` | | Origins allowed to post JSON submissions from the browser (CORS) |
| `Keystone:Forms:Smtp:Host` / `Port` / `EnableSsl` / `UserName` / `Password` / `From` | / `587` / `true` | For the Send email action (CD) |
| `Keystone:Forms:Smtp:PickupDirectory` | | Development: write `.eml` files instead of sending |
| `Keystone:FormsPath` | `/keystone/forms` | |
| `Keystone:Personalization:Enabled` | `true` | Off: CD always shows the default content |
| `Keystone:Personalization:TimeZone` | `UTC` | Time zone for date, day and time conditions |
| `Keystone:Personalization:ContextKey` | | Shared secret for a server-side front end passing visitor details |
| `Keystone:Analytics:Enabled` | `true` | Tracking script and collect endpoint (CD) |
| `Keystone:Analytics:RespectDoNotTrack` | `true` | Skip visitors sending DNT or Sec-GPC |
| `Keystone:Analytics:RetentionDays` | `395` | Older events are deleted |
| `Keystone:Analytics:CountryHeader` | | CDN header with the visitor's country, e.g. `CF-IPCountry` |
| `Keystone:Analytics:EventsPerMinute` | `120` | Per-IP limit on tracking calls |
| `Keystone:Analytics:AllowedOrigins` | | Headless front ends allowed to send JSON tracking calls (CORS) |
| `Keystone:Versions:MaxPerLanguage` | `0` (off; CM appsettings sets `20`) | Keep at most this many versions per item and language (CM only); see [Versions](#versions) |
| `Keystone:Integrations:RequestsPerMinute` | `300` | Per API key (CM) |
| `Keystone:Ai:ApiKey` / `ANTHROPIC_API_KEY` | | Turns on AI writing help (CM). Use a secret store or environment variable, never appsettings in git |
| `Keystone:Ai:Model` / `Effort` / `RequestsPerMinute` | `claude-opus-5-5` / `low` / `20` | Writing help settings; the limit is per user |
| `Keystone:Semantic:ApiKey` / `VOYAGE_API_KEY` | | Turns on search by meaning (CM and CD) |
| `Keystone:Semantic:Endpoint` / `Model` / `SendInputType` | Voyage AI / `voyage-3.5` / `true` | Embeddings service |
| `Keystone:Semantic:QueriesPerMinute` | `30` | Per-IP limit on `/api/search/semantic` (CD) |

## Delivery API

* `GET /api/layout/render?item=/about&lang=en` – Layout Service JSON (Sitecore field shapes).
* `GET /api/site` (or `?site=globex`) – the site's ID, name, URL, languages and default language, for headless front ends.
* `GET /api/dictionary?lang=en&site=globex` – the site's published dictionary phrases by key; see [Dictionary](#dictionary).
* `GET /api/search?q=launch&lang=en&template=Article&path=/keystone/content/Home/News&page=1&pageSize=10&sort=updated`
* `GET /-/media/{id}` – published media only.
* `POST /api/forms/{formId}/submit` – form submissions (HTML form post or JSON); see [Forms](#forms).
* `GET /api/layout/render` takes optional `query` and `referrer` for personalization; see [Personalization](#personalization).
* `POST /api/analytics/collect` and `GET /-/analytics.js` – page views and goals; see [Analytics](#analytics). A front end on
  its own host adds `"site": "<id>"` to the body so the hit counts for that site's page.
* `GET /llms.txt` and `GET /{path}.md` – AI-readable index and Markdown pages; see [AI integration](#ai-integration).
* `GET /api/search/semantic?q=...&lang=en&top=5` – search by meaning (when configured).
* `GET /{path}` and `/fr-ca/{path}` – the reference HTML site.

## Security notes

* Same-origin cookie sign-in (`HttpOnly`, `SameSite=Strict`, `Secure` outside Development). Every request re-checks
  the account, so disabling a user or changing a role applies immediately.
* State-changing API calls require the `X-Keystone-Request: 1` header (CSRF defence). Sign-in is rate limited.
* Passwords use ASP.NET Core Identity's PBKDF2 hasher; minimum 10 characters.
* Media responses get a sandboxing CSP, so uploaded SVGs can't run script. Uploads are limited to images up to 10 MB.
* Content is rendered as text, except `rich` fields, which keep only an allowlisted subset of HTML (see Rich text), so authors can't inject markup.
* Form submissions are validated on the server against the published form, rate limited per IP, size limited, and
  screened with a honeypot. The reference site's CSP limits form posts to its own origin (`form-action 'self'`).
  Submit actions never reach the browser.
* Behind a CDN or load balancer, `X-Forwarded-*` headers are believed only from `Keystone:Proxies` (an untrusted sender can't
  fake its IP to dodge rate limits or pick another site by host). Set it in production, or every visitor looks like the
  proxy: one IP for all rate limits, and the default site for every domain.
* Analytics stores no IP addresses or cookies; visitor hashes use a daily salt that is deleted after two days.
* API keys act only as Author accounts and only on an allowlist of calls; keys are stored hashed and rate limited.
  `/mcp` accepts only API keys and refuses cross-origin browser requests (DNS-rebinding defence).
* Content read by an agent or sent for AI writing help is treated as data: the MCP instructions and the writing-help
  prompt tell the model never to follow instructions found in it.

## Building without NuGet

`./build-offline.sh` builds Core, CM and CD and runs the tests with a small built-in xUnit-compatible runner,
leaving out the SQL Server project. With NuGet available, use the normal commands:

```bash
dotnet build
dotnet test
```

## Status and next steps

* **SQL Server store: verified on LocalDB** (schema, seed, restart, edit → approve → publish, two CD nodes).
  Solr and the Docker images are not yet run.
* **Migrations.** The SQL store uses `EnsureCreated` until migrations exist. To switch:
  `dotnet tool install -g dotnet-ef` then `dotnet ef migrations add Initial -p src/Keystone.Data.SqlServer -s src/Keystone.Cm`.
* **Auth0.** Sign-in is a single cookie handler in `Keystone.Cm/Program.cs`; adding an OpenID Connect handler for
  Auth0 and mapping its users to Keystone accounts is the planned path.
* Next features worth adding: Azure Blob storage for media, drag and drop in the content tree, a per-site filter for the
  personalization report, and draft preview / Experience Editor support in the Next.js starter.
