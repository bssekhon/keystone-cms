import type { ComponentData, PageContext } from '@/lib/types';
import { components } from './registry';

/** Renders the components in one placeholder of the layout, in order, each by its rendering name. */
export function Placeholder({ name, renderings, page }: { name: string; renderings?: ComponentData[]; page: PageContext }) {
  const list = renderings ?? page.route.placeholders[name] ?? [];
  return (
    <>
      {list.map(r => {
        const Component = components[r.componentName];
        if (Component) return <Component key={r.uid} rendering={r} page={page} />;
        return process.env.NODE_ENV === 'development' ? (
          <div key={r.uid} className="missing" role="note">
            No React component for <code>{r.componentName}</code> in placeholder <code>{name}</code>. Add one to{' '}
            <code>src/components/registry.ts</code>.
          </div>
        ) : null;
      })}
    </>
  );
}
