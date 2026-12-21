// Typed client for the Keystone CM API.

export type WorkflowState = 'None' | 'Draft' | 'AwaitingApproval' | 'Approved';
export type Role = 'Author' | 'Approver' | 'Admin';

export interface Me { id: string; userName: string; name: string; role: Role }
export interface Config { languages: string[]; defaultLanguage: string; siteRoot: string; siteName: string; deliveryBaseUrl: string; mediaLibraryId: string | null; formsRootId: string | null;
  goalsRootId: string | null; campaignsRootId: string | null; goalTemplateId: string; campaignTemplateId: string }
export interface TreeNode { id: string; name: string; templateId: string; templateName: string; hasChildren: boolean; latestState: WorkflowState; hasRules: boolean }
export interface VersionInfo { number: number; state: WorkflowState; updatedBy: string; updatedUtc: string; publishable: boolean }
export interface FieldValue { section: string; name: string; type: string; source: string | null; definedOn: string; definedOnName: string; value: string; isStandardValue: boolean; standardValue: string | null;
  /** versioned (per version), unversioned (one value per language) or shared (one value for every language). */
  sharing: 'versioned' | 'unversioned' | 'shared' }
export interface NamedRef { id: string; name: string }
export interface WorkflowEvent { action: string; user: string; utc: string; version: number }
export interface RuleCondition { type: string; value: string; not: boolean }
export interface PersonalizationRule { id: string; name: string; match: 'all' | 'any'; conditions: RuleCondition[]; action: 'datasource' | 'hide'; dataSource: string | null }
export interface RenderingRef { uid: string; placeholder: string; rendering: string; dataSource: string | null; parameters: Record<string, string>; personalization?: PersonalizationRule[] }
export interface LayoutDefinition { layout: string; renderings: RenderingRef[] }
export interface ItemDetail {
  id: string; name: string; path: string; parentId: string | null; templateId: string; templateName: string; language: string;
  version: number | null; versions: VersionInfo[]; fields: FieldValue[]; workflow: boolean; state: WorkflowState | null;
  history: WorkflowEvent[]; rights: { read: boolean; write: boolean; create: boolean; delete: boolean }; readOnlyReason: string | null;
  insertOptions: NamedRef[]; layout: LayoutDefinition | null; route: string | null;
  publish: { liveVersion: number | null; publishableVersion: number | null; summary: string }; hasRules: boolean;
  languagesWithVersions: string[]; breadcrumb: NamedRef[];
  /** The shared layout (template + the item's shared changes); layout = that + this version's final changes. */
  sharedLayout?: LayoutDefinition | null;
  /** Where each rendering comes from: template, shared or version (by uid). */
  layoutOrigins?: Record<string, LayoutOrigin> | null; sharedOrigins?: Record<string, LayoutOrigin> | null;
}
export type LayoutOrigin = 'template' | 'shared' | 'version';
/** Which layout a save changes: the shared one (every language and version) or one version's final layout. */
export interface LayoutTarget { shared: boolean; lang?: string; version?: number | null }
export interface RenderingDef { itemId: string; name: string; componentName: string; datasourceTemplate: string | null;
  /** A container's own placeholders (keys on the page are name-{uid}). */
  placeholders: string[]; parametersTemplate: string | null; datasourceLocation: string | null }
export interface ParameterField { name: string; type: string; source: string | null; standardValue: string | null }
export interface DatasourceOptions { location: string | null; locationExists: boolean; template: string | null; templateId: string | null; canCreate: boolean;
  items: { id: string; name: string; path: string; inLocation: boolean }[] }
export interface PlaceholderRule { itemId: string | null; key: string; allowed: string[]; max: number; editable: boolean }
export interface LayoutMeta { renderings: RenderingDef[]; placeholders: PlaceholderRule[]; layouts: string[]; parameters?: Record<string, ParameterField[]> }
export interface UserView { id: string; userName: string; fullName: string; email: string; role: Role; enabled: boolean; createdUtc: string; sites: string[] }
export interface SiteView { id: string | null; name: string; siteId: string; homeId: string | null; homePath: string; hosts: string[]; url: string; isDefault: boolean; live: boolean;
  languages: string[]; defaultLanguage: string; allLanguages: boolean }
export interface StructureResult { id: string; name: string; path: string; redirects: string[]; notes: string[] }
export interface ScheduleView { id: string; itemId: string; itemName: string; itemPath: string | null; action: 'publish' | 'unpublish'; runAtUtc: string; deep: boolean;
  languages: string[]; createdBy: string; createdUtc: string }
export interface ScheduleRun { id: string; itemId: string; itemName: string; action: string; runAtUtc: string; ranUtc: string; outcome: string }

/** A route key for people: "/about" stays, "globex:/about" becomes "globex · /about" (or just "/about" on the site being shown). */
export const routeLabel = (key: string | null | undefined, site?: string | null) => {
  if (!key) return '';
  const m = /^([a-z0-9-]+):(\/.*)$/.exec(key);
  if (!m) return key;
  return site && m[1] === site ? m[2] : `${m[1]} · ${m[2]}`;
};
export interface PublishJob { id: string; status: string; results: { itemId: string; name: string; language: string; outcome: string; message: string }[]; error: string | null }
export interface RuleDto { account: string; read: boolean | null; write: boolean | null; create: boolean | null; delete: boolean | null }
export interface Effective { allowed: boolean; from: string | null; via: string | null }
export interface SecurityRow { account: string; label: string; role: Role; rule: RuleDto | null; effective: Record<'read' | 'write' | 'create' | 'delete', Effective> }
export interface SecurityView { rows: SecurityRow[]; users: { id: string; fullName: string; role: Role }[] }
export interface TemplateView {
  id: string; name: string; baseTemplates: string[]; workflow: boolean; insertOptions: string[]; standardValues: Record<string, string>;
  fields: { section: string; name: string; type: string; source: string | null; definedOn: string; definedOnName: string; sharing: string }[]; usedBy: number;
  layout: LayoutDefinition | null;
}
export interface AliasView { id: string; alias: string; redirect: boolean; live: boolean; folder: string }
export interface AliasFolder { id: string; path: string }
export interface PageRef { id: string; name: string; path: string; route: string | null; site: string | null; siteId: string | null; sitePath: string | null; isDefaultSite: boolean | null }
export interface SearchHit { itemId: string; name: string; title: string; path: string; templateName: string; snippet: string }

export interface ApiKeyView { id: string; name: string; userId: string; userName: string; scope: 'read' | 'draft'; prefix: string; createdUtc: string; createdBy: string;
  expiresUtc: string | null; lastUsedUtc: string | null; expired: boolean }
export interface WebhookView { id: string; name: string; url: string; events: string[]; enabled: boolean; createdUtc: string }
export interface WebhookDelivery { id: string; webhookId: string; event: string; utc: string; attempt: number; status: number | null; error: string | null; ok: boolean }
export interface AiStatus { enabled: boolean; model: string; tasks: string[] }
export interface SemanticStatus { enabled: boolean; model: string; endpoint: string; lastRunUtc: string | null; lastError: string | null }

export class ApiError extends Error {
  constructor(public status: number, message: string) { super(message); }
}

async function request<T>(method: string, url: string, body?: unknown, form?: FormData): Promise<T> {
  const headers: Record<string, string> = { 'X-Keystone-Request': '1' };
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const res = await fetch('/api/cm' + url, {
    method, headers, credentials: 'same-origin',
    body: form ?? (body !== undefined ? JSON.stringify(body) : undefined),
  });
  if (res.status === 204) return undefined as T;
  const text = await res.text();
  const data = text ? JSON.parse(text) : undefined;
  if (!res.ok) {
    const message = data?.detail || data?.title || (res.status === 401 ? 'Please sign in.' : `Request failed (${res.status}).`);
    if (res.status === 401) window.dispatchEvent(new Event('keystone:unauthorized'));
    throw new ApiError(res.status, message);
  }
  return data as T;
}

const q = (o: Record<string, string | number | undefined | null>) =>
  '?' + Object.entries(o).filter(([, v]) => v !== undefined && v !== null && v !== '').map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');

export const api = {
  login: (userName: string, password: string) => request<UserView>('POST', '/auth/login', { userName, password }),
  logout: () => request<void>('POST', '/auth/logout', {}),
  me: () => request<Me>('GET', '/auth/me'),
  config: () => request<Config>('GET', '/config'),

  tree: (parentId: string | null, lang: string, db: 'master' | 'web' = 'master') =>
    request<TreeNode[]>('GET', '/tree' + q({ parentId, lang, db: db === 'web' ? 'web' : null })),
  item: (id: string, lang: string, version?: number | null, db: 'master' | 'web' = 'master') =>
    request<ItemDetail>('GET', `/items/${id}` + q({ lang, version, db: db === 'web' ? 'web' : null })),
  create: (parentId: string, templateId: string, name: string, language: string) =>
    request<{ id: string }>('POST', '/items', { parentId, templateId, name, language }),
  remove: (id: string) => request<{ deleted: number }>('DELETE', `/items/${id}`),
  rename: (id: string, name: string, keepUrls: boolean) => request<StructureResult>('PUT', `/items/${id}/name`, { name, keepUrls }),
  move: (id: string, parentId: string, index: number | null, keepUrls: boolean) => request<StructureResult>('POST', `/items/${id}/move`, { parentId, index, keepUrls }),
  sortChildren: (id: string, order: string[]) => request<void>('PUT', `/items/${id}/children/order`, { order }),
  unpublish: (id: string) => request<{ removed: number }>('POST', `/items/${id}/unpublish`, {}),
  schedules: (itemId?: string) => request<ScheduleView[]>('GET', '/schedules' + q({ itemId })),
  scheduleHistory: () => request<ScheduleRun[]>('GET', '/schedules/history'),
  createSchedule: (s: { itemId: string; action: 'publish' | 'unpublish'; runAtUtc: string; deep: boolean; languages: string[] }) => request<ScheduleView>('POST', '/schedules', s),
  cancelSchedule: (id: string) => request<void>('DELETE', `/schedules/${id}`),
  saveFields: (id: string, language: string, version: number, fields: Record<string, string | null>) =>
    request<{ version: number }>('PUT', `/items/${id}/fields`, { language, version, fields }),
  addVersion: (id: string, language: string, empty: boolean) => request<{ version: number }>('POST', `/items/${id}/versions`, { language, empty }),
  setPublishable: (id: string, language: string, n: number, publishable: boolean) => request<void>('PUT', `/items/${id}/versions/${n}/publishable`, { language, publishable }),
  publishVersion: (id: string, language: string, n: number) => request<PublishJob>('POST', `/items/${id}/versions/${n}/publish`, { language }),
  deleteVersion: (id: string, language: string, n: number) => request<{ left: number }>('DELETE', `/items/${id}/versions/${n}` + q({ lang: language })),
  restoreVersion: (id: string, language: string, from: number) => request<{ version: number }>('POST', `/items/${id}/versions`, { language, empty: false, restoreFrom: from }),
  workflow: (id: string, language: string, version: number, action: string) =>
    request<{ state: WorkflowState }>('POST', `/items/${id}/workflow`, { language, version, action }),
  saveLayout: (id: string, layout: LayoutDefinition, t: LayoutTarget = { shared: true }) =>
    request<{ version: number | null }>('PUT', `/items/${id}/layout` + q({ shared: String(t.shared), lang: t.shared ? null : t.lang, version: t.shared ? null : t.version }), layout),
  datasources: (id: string, rendering: string) => request<DatasourceOptions>('GET', `/items/${id}/datasources` + q({ rendering })),
  createDatasource: (id: string, rendering: string, name: string, lang: string) =>
    request<{ id: string; name: string; path: string }>('POST', `/items/${id}/datasources`, { rendering, name, lang }),
  render: (id: string, lang: string, db: 'master' | 'web', version?: number | null) =>
    request<any>('GET', `/items/${id}/render` + q({ lang, db, version })),
  pages: () => request<PageRef[]>('GET', '/items/pages'),
  aliases: (pageId: string) => request<{ rootId: string; aliases: AliasView[]; folders: AliasFolder[] }>('GET', `/items/${pageId}/aliases`),
  addAlias: (pageId: string, alias: string, redirect: boolean, folderId?: string) =>
    request<AliasView>('POST', `/items/${pageId}/aliases`, { alias, redirect, folderId: folderId || null }),
  removeAlias: (aliasId: string) => request<void>('DELETE', `/aliases/${aliasId}`),
  byTemplate: (template: string) => request<{ id: string; name: string; path: string }[]>('GET', '/items/by-template' + q({ template })),
  search: (text: string, lang: string) => request<{ total: number; hits: SearchHit[] }>('GET', '/search' + q({ q: text, lang })),
  layoutMeta: () => request<LayoutMeta>('GET', '/layout/meta'),

  templates: () => request<TemplateView[]>('GET', '/templates'),
  createTemplate: (t: { name: string; baseTemplates: string[]; workflow: boolean; insertOptions: string[]; allowedUnder: string[] }) =>
    request<{ id: string; name: string }>('POST', '/templates', t),
  templateSettings: (id: string, s: { baseTemplates: string[]; workflow: boolean; insertOptions: string[] }) =>
    request<{ id: string }>('PUT', `/templates/${id}/settings`, s),
  addField: (templateId: string, f: { section: string; name: string; type: string; source?: string; standardValue?: string; sharing?: string }) =>
    request<void>('POST', `/templates/${templateId}/fields`, f),
  updateField: (templateId: string, name: string, f: { type: string; source: string | null; sharing: string; standardValue: string | null }) =>
    request<void>('PUT', `/templates/${templateId}/fields/${encodeURIComponent(name)}`, f),
  templateLayout: (templateId: string, layout: LayoutDefinition | null) => request<{ layout: LayoutDefinition | null }>('PUT', `/templates/${templateId}/layout`, { layout }),
  publishTemplate: (templateId: string) => request<{ rebuilt: number }>('POST', `/templates/${templateId}/publish`, {}),

  security: (itemId: string) => request<SecurityView>('GET', `/security/${itemId}`),
  saveSecurity: (itemId: string, rules: RuleDto[]) => request<void>('PUT', `/security/${itemId}`, { rules }),

  users: () => request<UserView[]>('GET', '/users'),
  sites: () => request<SiteView[]>('GET', '/sites'),
  createSite: (s: { name: string; hosts: string[]; url: string; languages?: string[]; defaultLanguage?: string }) => request<SiteView>('POST', '/sites', s),
  updateSite: (id: string, s: { hosts: string[]; url: string; languages?: string[]; defaultLanguage?: string }) => request<SiteView>('PUT', `/sites/${id}`, s),
  publishSite: (id: string) => request<{ jobs: string[] }>('POST', `/sites/${id}/publish`),
  dictionary: (site?: string) => request<DictionaryData>('GET', '/dictionary' + q({ site })),
  createDictionaryEntry: (site: string, key: string, phrases: Record<string, string>) =>
    request<DictionaryEntry>('POST', '/dictionary', { site, key, phrases }),
  updateDictionaryEntry: (id: string, phrases: Record<string, string>) => request<DictionaryEntry>('PUT', `/dictionary/${id}`, { phrases }),
  publishDictionary: (site: string) => request<{ jobs: string[] }>('POST', '/dictionary/publish', { site }),
  createUser: (u: { userName: string; fullName: string; email: string; role: Role; password: string }) => request<UserView>('POST', '/users', u),
  updateUser: (id: string, u: Partial<{ fullName: string; email: string; role: Role; enabled: boolean; password: string; sites: string[] }>) =>
    request<UserView>('PUT', `/users/${id}`, u),
  deleteUser: (id: string) => request<void>('DELETE', `/users/${id}`),

  publish: (itemId: string, deep: boolean, related: boolean, languages: string[]) =>
    request<PublishJob>('POST', '/publish', { itemId, deep, related, languages }),
  job: (id: string) => request<PublishJob>('GET', `/publish/${id}`),
  rebuild: () => request<{ routes: number }>('POST', '/publish/rebuild', {}),

  analytics: (from: string, to: string, itemId?: string, site?: string) =>
    request<import('./components/AnalyticsView').AnalyticsReportData>('GET', '/analytics' + q({ from, to, itemId, site })),
  analyticsGoals: (from: string, to: string, site?: string) =>
    request<import('./components/Marketing').GoalsReportData>('GET', '/analytics/goals' + q({ from, to, site })),
  analyticsCampaigns: (from: string, to: string, site?: string) =>
    request<import('./components/Marketing').CampaignsReportData>('GET', '/analytics/campaigns' + q({ from, to, site })),
  testPersonalization: (body: { rendering: string; rules: PersonalizationRule[]; visitor: Record<string, unknown> }) =>
    request<{ winner: number | null; timeZone: string; rules: { matched: boolean; conditions: boolean[] }[] }>('POST', '/personalization/test', body),
  analyticsPersonalization: (from: string, to: string, itemId?: string, goalId?: string) =>
    request<import('./components/VariantReport').PersonalizationReportData>('GET', '/analytics/personalization' + q({ from, to, itemId, goalId })),
  analyticsPages: (from: string, to: string, site?: string) =>
    request<import('./components/AnalyticsView').PagesReportData>('GET', '/analytics/pages' + q({ from, to, site })),
  submissions: (formId: string, skip: number, take: number) =>
    request<{ total: number; columns: { name: string; label: string }[]; items: { id: string; submittedUtc: string; language: string; pageRoute: string | null; data: Record<string, string> }[] }>(
      'GET', `/forms/${formId}/submissions` + q({ skip, take })),
  deleteSubmissions: (formId: string, ids: string[] | null) =>
    request<{ deleted: number }>('POST', `/forms/${formId}/submissions/delete`, { ids, all: ids === null }),

  apiKeys: () => request<ApiKeyView[]>('GET', '/apikeys'),
  createApiKey: (k: { name: string; userId: string; scope: string; expiresInDays: number | null }) =>
    request<{ key: ApiKeyView; secret: string }>('POST', '/apikeys', k),
  revokeApiKey: (id: string) => request<void>('DELETE', `/apikeys/${id}`),
  webhooks: () => request<{ hooks: WebhookView[]; deliveries: WebhookDelivery[]; events: string[] }>('GET', '/webhooks'),
  createWebhook: (w: { name: string; url: string; events: string[] }) => request<{ hook: WebhookView; secret: string }>('POST', '/webhooks', w),
  updateWebhook: (id: string, w: { name: string; url: string; events: string[]; enabled: boolean }) => request<WebhookView>('PUT', `/webhooks/${id}`, w),
  deleteWebhook: (id: string) => request<void>('DELETE', `/webhooks/${id}`),
  pingWebhook: (id: string) => request<void>('POST', `/webhooks/${id}/ping`, {}),
  aiStatus: () => request<AiStatus>('GET', '/ai/status'),
  aiAssist: (r: { itemId: string; language: string; field: string; task: string; instruction?: string; current?: string; sourceLanguage?: string }) =>
    request<{ text: string }>('POST', '/ai/assist', r),
  aiApplied: (r: { itemId: string; language: string; field: string; task: string }) => request<void>('POST', '/ai/applied', r),
  semanticStatus: () => request<SemanticStatus>('GET', '/semantic/status'),
  semanticRebuild: () => request<{ passages: number }>('POST', '/semantic/rebuild', {}),

  upload: (parentId: string, file: File, alt: string) => {
    const f = new FormData();
    f.append('file', file); f.append('parentId', parentId); f.append('alt', alt);
    return request<{ id: string; name: string }>('POST', '/media', undefined, f);
  },
};

export const WF: Record<WorkflowState, string> = { None: '', Draft: 'Draft', AwaitingApproval: 'Awaiting approval', Approved: 'Approved' };
export const LANG_NAMES: Record<string, string> = { en: 'English', 'fr-CA': 'French (Canada)' };
export const langName = (l: string) => LANG_NAMES[l] ?? l;
export const fmtDate = (s: string) => new Date(s).toLocaleString([], { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' });

/** A dictionary entry: the key is the item's name, with a phrase per language (latest version in master). */
export interface DictionaryEntry { id: string; key: string; folder: string; phrases: Record<string, string>; live: boolean }
export interface DictionaryData {
  site: string; rootId: string | null; languages: string[]; entries: DictionaryEntry[];
  sites: { id: string; name: string; isDefault: boolean }[];
}
