// The shapes Keystone's delivery APIs return. Field values are loose on purpose: templates are defined in the CMS.

export interface SiteDetails {
  id: string;
  name: string;
  isDefault: boolean;
  url: string;
  languages: string[];
  defaultLanguage: string;
}

/** A field as Layout JSON carries it: { value } (text, rich text as HTML, checkbox, image { src, alt }, ...). */
export interface Field<T = unknown> {
  value: T;
}
export type Fields = Record<string, Field | unknown>;

export interface ImageValue {
  src: string;
  alt?: string;
}

export interface ComponentData {
  uid: string;
  componentName: string;
  dataSource: string;
  /**
   * Rendering parameters. With a parameters template they are typed (checkbox = boolean, number = number) and every
   * parameter is present (its standard value when the page sets none); otherwise text pairs as stored.
   */
  params: Record<string, string | number | boolean | null>;
  /** Datasource fields ({ value } each), or values a resolver computed (navigation items, cards, a form). */
  fields?: Record<string, unknown>;
  /** A container's own placeholders (such as Columns' column-left and column-right), rendered with <Placeholder renderings=...>. */
  placeholders?: Record<string, ComponentData[]>;
}

export interface RouteData {
  name: string;
  displayName: string;
  itemId: string;
  itemLanguage: string;
  itemVersion: number;
  templateId: string;
  templateName: string;
  layout: string;
  fields: Record<string, Field>;
  placeholders: Record<string, ComponentData[]>;
}

export interface LayoutResponse {
  keystone: {
    context: { pageEditing: boolean; site: { name: string }; language: string; itemPath: string };
    route: RouteData;
  };
}

export interface SearchHit {
  itemId: string;
  language: string;
  name: string;
  title: string;
  route: string | null;
  path: string;
  templateName: string;
  snippet: string;
  updatedUtc: string;
}
export interface SearchResult {
  total: number;
  hits: SearchHit[];
}

// ---- Forms (the public definition: never the actions)
export interface FormOption {
  value: string;
  label: string;
}
export interface FormFieldDef {
  name: string;
  type: 'text' | 'email' | 'tel' | 'number' | 'date' | 'textarea' | 'select' | 'radio' | 'checkbox' | 'checkboxes' | 'paragraph';
  label: string;
  placeholder?: string;
  help?: string;
  required?: boolean;
  defaultValue?: string;
  options?: FormOption[];
  minLength?: number;
  maxLength?: number;
  min?: number;
  max?: number;
  pattern?: string;
  patternMessage?: string;
  width?: 'full' | 'half';
}
export interface FormData {
  formId: string;
  name: string;
  language: string;
  submitUrl: string;
  submitText: string;
  successMessage: string;
  honeypot: string;
  fields: FormFieldDef[];
}
export interface FormSubmitResponse {
  ok: boolean;
  message?: string;
  errors?: Record<string, string>;
  redirectUrl?: string | null;
}

/** What every component gets: its own data plus the page (route fields, language, site) for context. */
export interface PageContext {
  route: RouteData;
  lang: string;
  site: SiteDetails;
  routePath: string;
  /** The site's dictionary in this language (see t()). */
  dictionary: Dictionary;
}

/** Keystone dictionary phrases by key (admin > Dictionary). */
export type Dictionary = Record<string, string>;

/**
 * A dictionary phrase: t(dict, 'Search.Results', '{0} results for “{1}”.', 3, 'acme').
 * The fallback is used when the key isn't in the dictionary (not published yet, or the CD is unreachable).
 * {0}, {1}... are replaced by the extra arguments.
 */
export function t(dictionary: Dictionary, key: string, fallback: string, ...args: (string | number)[]): string {
  const phrase = dictionary[key] || fallback;
  return args.length ? phrase.replace(/\{(\d+)\}/g, (m, i: string) => (Number(i) < args.length ? String(args[Number(i)]) : m)) : phrase;
}

export interface ComponentProps {
  rendering: ComponentData;
  page: PageContext;
}

/** A field's plain value, or '' when it's missing. */
export function text(fields: Record<string, unknown> | undefined, name: string): string {
  const f = fields?.[name];
  const v = f && typeof f === 'object' && 'value' in f ? (f as Field).value : f;
  return typeof v === 'string' ? v : v == null ? '' : String(v);
}
