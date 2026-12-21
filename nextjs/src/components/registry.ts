import type { ComponentType } from 'react';
import type { ComponentProps } from '@/lib/types';
import { ArticleMeta } from './ArticleMeta';
import { CardList } from './CardList';
import { Columns, Section } from './Containers';
import { Form } from './Form';
import { Hero } from './Hero';
import { Navigation } from './Navigation';
import { RichText } from './RichText';
import { TextBlock } from './TextBlock';

/**
 * Rendering name (as set up under /keystone/layout/Renderings) → React component.
 * Add a rendering in the CMS, then add its component here with the same name.
 */
export const components: Record<string, ComponentType<ComponentProps>> = {
  Navigation,
  Hero,
  RichText,
  CardList,
  Form,
  ArticleMeta,
  TextBlock,
  Columns,
  Section,
};
