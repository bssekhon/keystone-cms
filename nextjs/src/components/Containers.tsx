import type { ComponentProps } from '@/lib/types';
import { Placeholder } from './Placeholder';

/**
 * Containers hold components in their own placeholders, which arrive inside the component as rendering.placeholders.
 * Their parameters are typed (Split is a droplist, Stack a checkbox) and always present, with the template's standard values.
 */
export function Columns({ rendering, page }: ComponentProps) {
  const split = ['33-67', '67-33'].includes(String(rendering.params.Split)) ? String(rendering.params.Split) : '50-50';
  const stack = rendering.params.Stack !== false;
  return (
    <div className={`cols s${split}${stack ? ' stack' : ''}`}>
      <div><Placeholder name="column-left" renderings={rendering.placeholders?.['column-left'] ?? []} page={page} /></div>
      <div><Placeholder name="column-right" renderings={rendering.placeholders?.['column-right'] ?? []} page={page} /></div>
    </div>
  );
}

export function Section({ rendering, page }: ComponentProps) {
  const theme = ['dark', 'accent'].includes(String(rendering.params.Theme)) ? String(rendering.params.Theme) : 'light';
  const heading = rendering.params.Heading ? String(rendering.params.Heading) : '';
  return (
    <section className={`sec ${theme}`}>
      {heading && <h2>{heading}</h2>}
      <Placeholder name="section-content" renderings={rendering.placeholders?.['section-content'] ?? []} page={page} />
    </section>
  );
}
