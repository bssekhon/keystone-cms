import { t, type ComponentProps, type FormData as KeystoneForm } from '@/lib/types';
import { FormClient } from './FormClient';

/** The Form rendering: Keystone's public form definition (fields, texts; never its actions) goes to the browser. */
export function Form({ rendering, page }: ComponentProps) {
  const form = rendering.fields as unknown as KeystoneForm | undefined;
  if (!form?.formId) return null;
  return <FormClient form={form} lang={page.lang} routePath={page.routePath} sendingText={t(page.dictionary, 'Form.Sending', 'Sending…')} />;
}
