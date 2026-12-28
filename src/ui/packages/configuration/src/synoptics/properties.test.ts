import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { planContent } from '../test-support/plans.tsx';
import { openDocument, type PlanDocument, type PlanElement } from './document.ts';
import { commonFields, fieldsOf, replaceElement, setField, valueOf } from './properties.ts';

const documentOf = (elements: object[]) => openDocument(planContent('p1', elements)) as PlanDocument;
interface Rule {
  enum?: unknown[];
  minimum?: number;
  maximum?: number;
  maxLength?: number;
  properties?: Record<string, Rule>;
}
const { $defs } = JSON.parse(
  readFileSync(join(import.meta.dirname, '../../../../../../schemas/synoptic.schema.json'), 'utf8'),
) as {
  $defs: Record<string, { properties: Record<string, Rule> }>;
};

describe('the properties of elements', () => {
  it('SYN-U-317 offers only what the plan format has for a type, with its choices and limits', () => {
    const types = Object.keys($defs).flatMap((name) => /^element-(.+)$/.exec(name)?.[1] ?? []);
    expect(types.length).toBeGreaterThan(10);
    for (const type of types) {
      const known = $defs[`element-${type}`]?.properties ?? {};
      for (const field of fieldsOf({ id: 'e', layer: 'l', type } as PlanElement)) {
        const rule = (field.within === undefined ? known : known[field.within]?.properties)?.[field.key];
        expect(rule, `${type}.${field.key}`).toBeDefined();
        if (field.kind === 'choice') {
          expect(rule?.enum, `${type}.${field.key}`).toEqual(expect.arrayContaining([...field.choices]));
        }
        if (field.kind === 'line') {
          expect(rule?.maxLength).toBe(field.most);
        }
        if (field.kind === 'number') {
          expect(rule?.minimum ?? -Infinity).toBeLessThanOrEqual(field.min);
          expect(rule?.maximum ?? Infinity).toBeGreaterThanOrEqual(field.max);
        }
      }
    }
  });

  it('SYN-U-079 of several elements shows what all of them have, and which values differ', () => {
    const text = { type: 'text', text: { en: 'A' }, colour: '#112233' };
    const { elements } = documentOf([
      text,
      { ...text, colour: '#445566', fontSize: 20 },
      { type: 'shape', shape: 'rect' },
    ]);
    const [a, b, shape] = elements as [PlanElement, PlanElement, PlanElement];
    const keys = (of: PlanElement[]) => commonFields(of).map((f) => f.key);
    expect(keys([a, b])).toEqual(expect.arrayContaining(['fontSize', 'colour', 'align', 'minZoom']));
    expect(keys([a, shape])).toEqual(['minZoom', 'maxZoom']);
    // A name is each one's own.
    const zones = documentOf([{ type: 'zone' }, { type: 'zone' }]).elements as PlanElement[];
    expect(keys(zones.slice(0, 1))).toContain('label');
    expect(keys(zones)).not.toContain('label');
    expect(keys(zones)).toContain('opacity');
    const field = (key: string) => commonFields([a, b]).find((f) => f.key === key);
    // Not written is the usual value: the first one has letters of 16.
    expect(valueOf([a, b], field('fontSize'))).toEqual({ mixed: true });
    expect(valueOf([a], field('fontSize'))).toEqual({ mixed: false, value: 16 });
    expect(valueOf([a, b], field('align'))).toEqual({ mixed: false, value: 'start' });
  });

  it('SYN-U-318 sets a value on every free element at once, and one that is usual is not written', () => {
    const document = documentOf([
      { type: 'text', text: { en: 'A' }, later: 'kept' },
      { type: 'text', text: { en: 'B' }, locked: true },
    ]);
    const field = fieldsOf(document.elements[0] as PlanElement).find((f) => f.key === 'weight');
    const bold = setField(['e0', 'e1'], field, 'bold')(document);
    expect(bold.elements[0]).toEqual({ ...document.elements[0], weight: 'bold' });
    expect(bold.elements[1]).toBe(document.elements[1]);
    expect(setField(['e0'], field, 'normal')(bold)).toEqual(document);
    // Nothing changes: no step to undo.
    expect(setField(['e0'], field, 'bold')(bold)).toBe(bold);
  });

  it('SYN-U-319 changing what a widget is leaves nothing of what it was, and all that nobody knows', () => {
    const document = documentOf([
      { type: 'widget', widget: 'webPage', url: 'https://a.example/', x: 5, w: 90, later: 'kept' },
    ]);
    const before = document.elements[0] as PlanElement;
    const after = replaceElement('e0', { ...before, widget: 'stateCounters', location: 'loc' })(document);
    expect(after.elements[0]).toEqual({
      id: 'e0',
      layer: 'l',
      type: 'widget',
      widget: 'stateCounters',
      location: 'loc',
      x: 5,
      w: 90,
      later: 'kept',
    });
  });
});
