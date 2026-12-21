# Keystone CMS – notes for Claude Code

Sitecore-style headless CMS for client projects. Owner works on Sitecore 10.4.1 professionally, so Sitecore
terms (templates, standard values, master/web, Layout Service, placeholder settings) are the shared vocabulary.

## Decisions already made
- Stack: ASP.NET Core on .NET 10, React + TypeScript admin (Vite), SQL Server via EF Core 10.0.2, Solr search.
- Sign-in: built-in accounts (cookie auth, PBKDF2 hashes) now; Auth0 (OIDC) planned later.
- Built for real client use: security, scale-out and CDN caching matter.
- Never use the word "sitecore" in the app (code, UI, data, API output). Tree root is `/keystone`
  (`/keystone/content/Home`, `/keystone/layout`, ...), Layout JSON's top key is `"keystone"`, user names are `keystone\name`.
  Sitecore terms are fine in conversation and in these notes.

## Layout
- `src/Keystone.Core` – domain, services, publishing, Layout Service builder, search. Shared framework only, no NuGet.
- `src/Keystone.Data.SqlServer` – EF Core store (`SqlServerStore`, `KeystoneDbContext`). Uses `EnsureCreated` until migrations are added.
- `src/Keystone.Cm` – authoring API + React admin from `wwwroot` (build with `cd admin && npm run build`). Port 5070.
- `src/Keystone.Cd` – delivery: prebuilt Layout JSON, search, media, reference HTML site. Port 5080.
- `src/Keystone.Cli` – `keystone ser pull|push|diff` (content serialization); `ser.ps1` wraps it with run-local's DB defaults.
- `nextjs` – Next.js 16 + React 19 starter (App Router): catch-all page → CD `/api/layout/render`, components in
  `src/components/registry.ts`, forms proxied via `/api/forms/[id]`, publish webhook → `revalidateTag` at `/api/revalidate`,
  `proxy.ts` passes the path to the root layout for `<html lang>`. Port 3000. CD `GET /api/site` gives a site's languages.
- `tests/Keystone.Tests` – xUnit, 101 tests. `build-offline.sh` runs them without NuGet via a shim.
- `docker-compose.yml` – SQL Server + Solr + CM + 2 CD replicas.
- `run-local.ps1` – no-Docker run on Windows: builds, starts CM + CD windows (LocalDB or file store, memory search); `-Stop` ends them.

## Key design points
- Publishing prebuilds each route's Layout JSON and records which items it read (RouteDependencies);
  a publish rebuilds only dependent routes and bumps a "publish-generation" setting that CD nodes poll.
- Item security: nearest rule wins up the tree; user rule beats role rule; Admin bypasses; hidden parent hides branch.
- Placeholder settings and renderings are items under /keystone/layout. Rules apply to new or moved renderings only.
- Editing an approved version creates a new Draft version.
- Admin editing: Content tab holds field changes until Save (Save/Discard bar); `confirmLeave()` in `ui.tsx` asks "Save your
  changes?" before tab/item/version/language/db changes and workflow actions; the Experience Editor asks before each inline save.
  Non-Admins on an approved (workflow) or live (no workflow) version get "Create a new version?" before they can edit.
- Versions have a `Publishable` flag (column added by SQL in `InitializeAsync`; serialized only when false). Publishing sends
  `ContentService.PickPublishable` = newest publishable (+ Approved in workflow) version. "Publish this version" =
  `RollBackToAsync` (unticks newer versions) + publish of that item, CM `POST /items/{id}/versions/{n}/publish`; checkbox =
  `SetPublishableAsync`, `PUT /items/{id}/versions/{n}/publishable`. Both Approver/Admin only. No publishable version: publish skips
  the item and the live copy stays.
- Delete version = `DeleteVersionAsync`, CM `DELETE /items/{id}/versions/{n}?lang=`: never the live version; Authors drafts only.
- "Restore this version" = `RestoreAsync`: copies an older version's fields into the latest version; never creates one; refused in
  workflow unless the latest is a Draft.
- `Keystone:Versions:MaxPerLanguage` (CM appsettings: 20) prunes oldest versions after a new one is saved; keeps latest, live,
  next-to-publish (newest publishable) and AwaitingApproval versions; workflow history stays.
- Serialization (SCS-style): module file `serialization/keystone.module.json`, one JSON file per item, push makes master
  match disk (preview first, all-or-nothing on errors), never publishes; CM's MasterChangeWatcher polls the
  "master-generation" setting to drop caches. Seeder IDs (items, templates, rendering UIDs) come from `StableId`
  so fresh environments share IDs; keep new seeded things stable too.
- Forms (Sitecore Forms-style, `src/Keystone.Core/Forms`): Form items under `/keystone/forms`, definition JSON in the
  `Definition` field (validated on save), Form rendering + `FormResolver` output the public definition only (never actions).
  CD `POST /api/forms/{id}/submit` (HTML post or JSON) validates against the *published* form, then runs actions
  (saveData, sendEmail via SMTP/pickup dir, webhook, redirect); honeypot + per-IP rate limit. Submissions live in the
  `FormSubmissions` table (created by SQL in `InitializeAsync` because `EnsureCreated` won't add tables to an existing DB).
  `FormsSetup` adds forms to pre-forms stores once at CM startup (`upgrade:forms` setting); new seeded things use StableId.
- Analytics (`src/Keystone.Core/Analytics`): cookie-free, no IPs stored. CD `POST /api/analytics/collect` + `/-/analytics.js`;
  `AnalyticsCollector` drops DNT/GPC, bots and non-published routes, hashes IP+UA with a daily salt (setting
  `analytics:salt:<date>`, deleted after 2 days); `AnalyticsQueue` + `AnalyticsWriter` (CD hosted service) batch-insert and purge.
  Reports are LINQ over `IKeystoneStore.QueryAnalyticsAsync` (SQL GROUP BY on SQL Server; `analytics.jsonl` on the file store).
  Successful form submits record the goal "Form: <name>". `AnalyticsEvents` table is created by SQL in `InitializeAsync`.
- Goals/campaigns (`Analytics/Marketing.cs`): Goal and Campaign items under `/keystone/marketing` (MarketingSetup, once via
  `upgrade:marketing`). `MarketingDefinitions` reads master (latest version), and reports apply triggers at query time
  (Pages = page views, Forms = "Form: <name>", EventName). Campaign attribution = same visitor ID, i.e. same UTC day.
  Multilist field Source `template:A,B` lists items by template and stores IDs (no source = rendering names).
- Templates: `TemplateAdminService.CreateAsync` / `UpdateSettingsAsync` (Admin only; StableId by name; refuses loops and
  inherited field-name clashes); CM `POST /templates`, `PUT /templates/{id}/settings`. Admin sidebar holds Analytics
  (with its sections) and Templates above the content tree; Users stays in the header.
- Personalization (`src/Keystone.Core/Personalization`): rules on `RenderingReference.Personalization` (validated in
  `UpdateLayoutAsync`). `LayoutServiceBuilder` prebuilds variants into the component's `"personalization"` block (goal and
  campaign resolved to event names/pages/tags by `PersonalizationCompiler`); CD's `PersonalizationEngine.ApplyAsync` picks
  one per request and strips the block. Personalized routes: `private, no-store`, no output cache. History conditions use
  `VisitorHistoryService` (today's AnalyticsEvents by the daily visitor hash; index IX_AnalyticsEvents_Visitor_Day; 5 s cache).
  X-Visitor-* headers are trusted only with `ContextKey`. CM `POST /personalization/test` powers "Try it".
  Variant reporting: `ApplyAsync` returns decisions; CD's `PersonalizeAsync` records them via `AnalyticsCollector.TrackExposuresAsync`
  (Type "personalization", Name "{uid:N}:{ruleId:N|default}"). `AnalyticsReportService.PersonalizationAsync` counts visitors and
  views per variant, and conversions = a goal event by the same visitor at or after the exposure (EXISTS query).
- AI integration (`src/Keystone.Core/Integrations`, CM `Integrations.cs`, admin **Integrations** page):
  `ApiKeyService` (setting "apikeys", SHA-256 hashes, Author accounts only, scopes read|draft, `Allows()` allowlist enforced by
  CM's `UseApiKeyLimits`; Bearer keys skip the CSRF header; policy scheme picks cookie or key); `McpServer` at CM `/mcp`
  (JSON-RPC, key-only, Origin check, tools write drafts only); `Readable` (Markdown, JSON-LD, chunks) used by CD `/llms.txt`,
  `/{path}.md` and HTML head; `IPublishListener` raised by `PublishService` after publishes and rebuilds → `WebhookDispatcher`
  (setting "webhooks", HMAC-signed, retries) and `SemanticIndexer` (ContentVectors table, Voyage-style embeddings; CD
  `/api/search/semantic`). CM-only `AiAssist.cs` uses the official Anthropic SDK (`#if !KEYSTONE_OFFLINE`; offline builds
  leave AI writing help and OpenAPI out). `Keystone:Languages` from config replaces the default list (binding used to append).
- Rich text: `rich` fields store allowlisted HTML (`Domain/RichText.cs`: Sanitize on save in `ContentService`, ToHtml in Layout JSON
  and CD, ToMarkdown for Readable/AI, ToText for search). Plain-text values from before stay valid (rendered as paragraphs).
  Admin `RichTextEditor.tsx` (contentEditable + toolbar, mirrors the allowlist in `cleanHtml`), inline mode in the Experience Editor.
  Internal links are `href="item:{id}"`; `LayoutServiceBuilder` resolves them via `RichText.ResolveLinksAsync` through the
  tracking source (so the target is a route dependency; unpublished target = text without link). CD adds the language prefix.
  Link picker uses CM `GET /items/pages` (items with a layout, visible to the user).
- Item tabs end with Versions and History; Preview and the Experience Editor share the Desktop/Tablet/Phone width (localStorage).
  CM serves index.html with `Cache-Control: no-cache` so admin rebuilds show without a hard reload.
- Aliases (`Services/Aliases.cs`): Alias items under `/keystone/aliases` (AliasSetup, once via `upgrade:aliases`; seeder too),
  item name = one URL segment, nesting = longer aliases. `AliasService.LoadAsync(source)` + static `Resolve` (longest prefix,
  rest appended to the target route). CD `DeliveryCache.FindAsync` = own route first, then alias (alias list cached per publish
  generation); pages serve with canonical or 301 (Redirect), Layout API adds X-Keystone-Route/X-Keystone-Alias, Markdown and
  `AnalyticsCollector.FindRoute` use it too. Admin panel in Presentation tab (`Aliases.tsx`); field type `droplink`.
  Folder items under aliases are skipped in alias URLs; the panel can create an alias in a folder (`FoldersAsync`).
- Folders (`Services/Folders.cs`): template "Folder" (FolderSetup, `upgrade:folders`; seeder too). `ContentService.InsertOptionsAsync`
  = template insert options + Folder everywhere; a Folder uses its nearest non-folder ancestor's options. Use it, not the raw
  template list, for insert checks.
- Multi-site (`Services/Sites.cs`): Site items under `/keystone/sites` (SiteSetup, `upgrade:sites`, seeder too; creates a
  definition for the configured site = the default site). `KeystoneOptions.Sites` is a `SiteMap` snapshot (CM: master, refreshed
  at startup, by MasterChangeWatcher, SiteService and each publish; CD: web, refreshed by GenerationWatcher). `RouteFor(path)` =
  route KEY: `/about` on the default site, `<siteId>:/about` on others (store keys need no schema change). `ParseKey` splits it.
  `LayoutServiceBuilder.RouteOf` = site-relative path, `UrlOf(target, from)` = cross-site absolute URL. CD `SiteFor(http)` =
  `ForHost` or default; `?site=` on Layout API/search; 301 from secondary hosts; output cache varies by host. Aliases carry
  `Site` and `Resolve(..., site)`. User access: `User.Sites` (comma list, SQL column in `InitializeAsync`, "sites" claim
  re-checked per request) → `AccessService.OutsideSitesAsync` via `SiteInfo.Branches`. New-site wizard uses
  `ContentService.CreateAsync(..., anyTemplate: true)` (Admin only). Publishing a Site item rebuilds every route.
- Proxies (`Hosting/Proxies.cs`): `Keystone:Proxies` (KnownProxies, KnownNetworks, ForwardLimit, TrustAll, AllowedHosts) →
  ForwardedHeadersOptions; `UseKeystoneProxies` is first in CM and CD pipelines. Nothing set = loopback only.
  CD `/robots.txt` and `/sitemap.xml` per site (BaseUrl, hreflang, cached per publish generation);
  `Keystone:Delivery:AllowIndexing=false` blocks crawlers and adds X-Robots-Tag. Both are reserved alias names.
- Structure (`ContentService.RenameAsync/MoveAsync/SortAsync`, `Services/Structure.cs`): master changes at once (descendant
  paths rewritten, History event); `StructureService` adds redirect aliases (aliases/Redirects) for the branch's live URLs.
  `PublishService.RunAsync`: a published item whose Path/ParentId changed rewrites its other languages and published
  descendants' paths in web (`RepathWebAsync`); publishing any item syncs its web children's SortOrder from master. SortOrder
  values are multiples of 10. CM `PUT /items/{id}/name`, `POST /items/{id}/move`, `PUT /items/{id}/children/order`.
- Scheduling (`Publishing/Schedules.cs`): `ScheduleService` keeps schedules in setting "publish-schedules" (history in
  "publish-schedules:history", last 50); `ScheduledPublisher` (CM hosted service, 30 s, `Keystone:Schedules:Enabled`) runs
  them as the creator (re-read from the store). `PublishService.UnpublishAsync` unticks Publishable on every version, removes
  the branch from web and rebuilds. CM `/schedules` (GET/POST/DELETE), `/schedules/history`, `POST /items/{id}/unpublish`.
- Site languages: Site template fields `Languages` ("en, fr-CA"; empty = all) and `DefaultLanguage` (added on startup by
  `SiteSetup.EnsureAsync` to existing DBs). `SiteInfo.LanguagesIn(o)` / `DefaultLanguageIn(o)`; CD `Language(site, ..)` and
  `SplitLanguage(site, ..)`, `SiteRenderer.Url` uses the request's site. Site definitions and site folders are created in
  the global default language; the new Home in the site's. Analytics reports take `site` (`OnSite` filters route keys).
- Dictionary (`Services/Dictionary.cs`): entries under `/keystone/dictionary` (DictionarySetup, `upgrade:dictionary`, seeder
  too), template "Dictionary Entry" (key = item name, `Phrase` per language) and "Dictionary Folder". A top-level folder named
  after a site = that site's dictionary (`ScopeOf`; a top-level *entry* is always global). Keys unique per scope, ignoring
  case (checked in `ContentService` create/rename/move). `LoadAsync`: per language [lang, site default, global default], site
  before global. CD `GET /api/dictionary` (cached per generation; surrogate key `keystone-dictionary`); CM `/dictionary`
  (GET/POST/PUT, `POST /dictionary/publish`); admin `DictionaryView.tsx`; Next.js `getDictionary` + `t()`.
- Layouts (`Domain/Layouts.cs`): template `DefaultLayout` → `Item.Layout` (shared `LayoutDelta`, non-null = page) →
  `ItemVersion.FinalLayout` (per version). `LayoutMerge.Apply/Diff/Effective/FromLegacy/SameContent`; a delta holds
  changed/added renderings, `Removed` uids and `Order`; Format 0 = a whole layout from before (read as is). Web rows keep
  both deltas (`PublishedItem.Layout`/`FinalLayout`) and merge with the *current* template layout, so template changes go
  live on rebuild: `PublishService.PublishTemplateAsync` (CM `POST /templates/{id}/publish`). `UpdateLayoutAsync(...,
  lang, version, shared)` (CM `PUT /items/{id}/layout?shared=&lang=&version=` → {version}); final on an approved version =
  `NewDraftAsync` first. `TemplateAdminService.SetLayoutAsync` (CM `PUT /templates/{id}/layout`). `LayoutSetup`
  (`upgrade:layouts`, seeder too) added View Rendering fields Placeholders/ParametersTemplate/DatasourceLocation, Columns,
  Section, Text Block, parameters templates, column-left/column-right/section-content settings, and migrated layouts
  (`FromLegacy` matches template renderings by rendering+placeholder in order, skips personalized ones).
- Nested placeholders: key `name-{uid}` (`PlaceholderKeys`); rules by name, max counts by full key; validation checks
  the owner exists and declares the name, depth ≤ 8, no cycles; removing a container drops its children.
  `LayoutServiceBuilder` nests `placeholders` in components and outputs typed `params` (parameters template + standard
  values). CD `SiteRenderer` and Next.js `Containers.tsx` render Columns/Section/TextBlock.
- Field sharing: `FieldDefinition.Sharing` (null = versioned, unversioned, shared); values in `Item.SharedFields` /
  `Item.UnversionedFields[lang]`; always read via `TemplateService.ValuesAsync(item, lang, version)`. Saving them makes
  no version; publishing any language syncs shared values and the shared layout into the other live languages
  (`SyncSharedAsync`). `TemplateAdminService.UpdateFieldAsync` moves values when sharing changes. Field type `droplist`
  (Source `a|b|c`). SQL columns added in `InitializeAsync` (raw SQL: escape braces as `{{}}`).
- Datasources: `ContentService.DatasourceOptionsAsync/CreateDatasourceAsync` (CM `GET/POST /items/{id}/datasources`):
  rendering's DatasourceTemplate (+derived) items, location first; create allows that template in the location.
- Serialization module `templates`: true | false | ["Name", "Prefix*"] (`TemplateSelection`). Item files hold the
  shared delta, `shared`/`unversioned` values and per-version `finalLayout`.
- The admin's Web toggle reads the web database (published tree and fields) via `db=web` on `/tree` and `/items/{id}`.

## Status
- Everything compiles; tests pass; CM/CD/admin were run end to end on the file store.
- 2026-12-20: analytics verified end to end on LocalDB (script tracking from a real browser, collect API, form goals, reports, page tab).
- 2026-12-20: forms verified end to end on LocalDB (upgrade of an existing DB, designer save, HTML and JSON submits, rate limit, submissions tab).
- 2026-12-20: verified on live SQL Server (LocalDB, `Server=(localdb)\MSSQLLocalDB;Database=KeystoneDev;Trusted_Connection=True;TrustServerCertificate=True`):
  schema create, seed, initial publish, restart without reseed, edit → submit → approve → publish, and
  publish-generation picked up by two CD nodes. Full NuGet build is clean; `dotnet test` 25/25.
- 2026-12-21: layouts verified on LocalDB: upgrade of the existing DB (7 layouts migrated, live JSON unchanged after rebuild),
  Columns + nested Text Block via the CM API, version-only change, publish, CD and Next.js HTML; admin UI not clicked through.
- 2026-12-21: dictionary verified end to end on LocalDB (upgrade of an existing DB, admin add/edit/publish, CD API on both nodes, Next.js texts refreshed by the webhook).
- Not yet verified: Solr, and the Docker images themselves (Docker isn't installed on the dev PC).
  Next step: install Docker Desktop, then `docker compose up --build` (copy .env.example to .env first).
- Known log noise: Data Protection warns keys are stored unencrypted (fine for dev; use a cert or Key Vault in prod).
- Ideas queued: EF migrations, Auth0 sign-in, Next.js draft preview/Experience Editor, Azure Blob media, tree drag and drop,
  site filter for the personalization report.
