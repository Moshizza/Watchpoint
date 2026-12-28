import { describe, expect, it } from 'vitest';
import { listFlow, stepsOf, type FlowDocument, type FlowEdge, type StepNode } from './flow.ts';
import {
  addStep,
  connect,
  forgetPlaces,
  looseSteps,
  nextOf,
  openFlow,
  outletsOf,
  place,
  positionOf,
  stepsAfter,
  takeOut,
} from './graph.ts';
import { drawn, stepSize, wayId } from './layout.ts';

const placesOf = (flow: FlowDocument) => drawn(flow).places;

const step = (id: string, type = 'wait', more: object = {}): StepNode => ({ id, type, ...more });
const edge = (text: string): FlowEdge => {
  const [, from = '', branch, to = ''] = /^(\w+)(?:\.(\w+))?>(\w+)$/.exec(text) ?? [];
  return { from, to, ...(branch === undefined ? {} : { branch }) };
};
const flowOf = (steps: StepNode[], ...edges: string[]): FlowDocument => ({
  key: 'k',
  nodes: steps,
  edges: edges.map(edge),
  later: { kept: true },
});
const said = (flow: FlowDocument | undefined) =>
  (flow?.['edges'] as FlowEdge[] | undefined)?.map((e) => `${e.from}${e.branch ? `.${e.branch}` : ''}>${e.to}`).sort();

/** check: yes → a, no → b, both → done. */
const decision = () =>
  flowOf(
    [step('check', 'if'), step('a'), step('b'), step('done', 'end')],
    'check.then>a',
    'check.else>b',
    'a>done',
    'b>done',
  );

describe('the changes of the drawing', () => {
  it('AUT-U-201 a way leads to another step or nowhere, and only its edge changes, word for word', () => {
    const flow = decision();
    (flow['edges'] as FlowEdge[])[2] = { from: 'a', to: 'done', laterEdge: 1 };
    const next = connect(flow, { from: 'a' }, 'b');
    expect(said(next)).toEqual(['a>b', 'b>done', 'check.else>b', 'check.then>a']);
    expect((next?.['edges'] as FlowEdge[])[2]).toEqual({ from: 'a', to: 'b', laterEdge: 1 });
    expect(next?.['nodes']).toBe(flow['nodes']);
    expect(next?.['later']).toBe(flow['later']);
    expect(said(connect(flow, { from: 'check', branch: 'else' }, undefined))).toEqual([
      'a>done',
      'b>done',
      'check.then>a',
    ]);
    expect(connect(flow, { from: 'a' }, 'done')).toBe(flow);
    // A list cannot say this one, the drawing can.
    const alone = connect(flow, { from: 'check', branch: 'else' }, undefined) as FlowDocument;
    expect(listFlow(alone)).toBeUndefined();
    expect(said(connect(alone, { from: 'check', branch: 'else' }, 'b'))).toEqual(said(flow));
  });

  it('AUT-U-201 no way leads back, out of an end, from an outcome that is not there, or to a step that is not there', () => {
    const flow = decision();
    expect(connect(flow, { from: 'a' }, 'check')).toBeUndefined();
    expect(connect(flow, { from: 'a' }, 'a')).toBeUndefined();
    expect(connect(flow, { from: 'done' }, 'a')).toBeUndefined();
    expect(connect(flow, { from: 'check' }, 'a')).toBeUndefined();
    expect(connect(flow, { from: 'a', branch: 'then' }, 'b')).toBeUndefined();
    expect(connect(flow, { from: 'a' }, 'nobody')).toBeUndefined();
    expect(connect({ ...flow, edges: ['?'] }, { from: 'a' }, 'b')).toBeUndefined();
    expect([...stepsAfter(flow, 'a')].sort()).toEqual(['a', 'done']);
    // What only an edge names stays an end of its step, so that it can be seen and removed.
    const odd = flowOf([step('a'), step('b')], 'a.old>b');
    expect(outletsOf(odd, step('a'))).toEqual([
      { from: 'a', branch: undefined },
      { from: 'a', branch: 'old' },
    ]);
  });

  it('AUT-U-201 a step goes into a way with all its outcomes, or stands alone; taken out, the way closes again', () => {
    const flow = decision();
    const into = addStep(flow, step('more', 'waitUntil'), { from: 'a' });
    expect(said(into)).toEqual([
      'a>more',
      'b>done',
      'check.else>b',
      'check.then>a',
      'more.met>done',
      'more.timeout>done',
    ]);
    expect(said(takeOut(into as FlowDocument, 'more'))).toEqual(said(flow));
    // At the end of a way there is nothing to go on to.
    const last = connect(flow, { from: 'b' }, undefined) as FlowDocument;
    expect(said(addStep(last, step('tail'), { from: 'b' }))).toContain('b>tail');
    const alone = addStep(flow, step('alone'));
    expect(said(alone)).toEqual(said(flow));
    expect(stepsOf(alone as FlowDocument).at(-1)?.id).toBe('alone');
    // Its two ways go to two places: nobody can say which one follows.
    expect(said(takeOut(flow, 'check'))).toEqual(['a>done', 'b>done']);
    expect(nextOf(flow, { from: 'check', branch: 'then' })).toBe('a');
  });

  it('AUT-U-201 an end put into a way cuts off what followed, and that is said', () => {
    const flow = decision();
    expect(looseSteps(flow)).toEqual([]);
    const cut = addStep(flow, step('stop', 'end'), { from: 'check', branch: 'then' }) as FlowDocument;
    expect(said(cut)).toEqual(['a>done', 'b>done', 'check.else>b', 'check.then>stop']);
    expect(looseSteps(cut)).toEqual(['check', 'a']);
  });

  it('AUT-U-201 the steps that others hold are changed where they stand', () => {
    const inner = flowOf([step('x'), step('y')], 'x>y');
    const outer = flowOf([step('first'), step('both', 'parallel', { branches: [{ name: 'one', ...inner }, 'odd'] })]);
    const open = openFlow(outer, '', [{ step: 'both', path: 'branches/0' }]);
    expect(open.pointer).toBe('/nodes/1/branches/0');
    const next = open.put(takeOut(open.flow, 'y'));
    const both = stepsOf(next)[1] as StepNode & { branches: FlowDocument[] };
    expect(stepsOf(both.branches[0] as FlowDocument).map((s) => s.id)).toEqual(['x']);
    expect(both.branches[1]).toBe('odd');
    expect(stepsOf(next)[0]).toBe(stepsOf(outer)[0]);
    // The step was removed meanwhile: what is left is shown.
    expect(openFlow(takeOut(outer, 'both'), '', [{ step: 'both', path: 'branches/0' }]).levels).toEqual([]);
  });

  it('AUT-U-202 steps are laid out from the top down without covering each other, and those put by hand stay', () => {
    const flow = decision();
    const laid = placesOf(flow);
    const y = (id: string) => laid.get(id)?.y ?? NaN;
    expect(y('check')).toBeLessThan(y('a'));
    expect(y('a')).toBe(y('b'));
    expect(y('b')).toBeLessThan(y('done'));
    expect(place(flow, new Map())).toBe(flow);

    // One is put exactly where another is laid out: that one gives way.
    const put = place(flow, new Map([['a', { x: (laid.get('b')?.x ?? 0) + 0.4, y: y('b') }]]));
    expect(stepsOf(put)[0]).toBe(stepsOf(flow)[0]);
    const places = [...placesOf(put).values()];
    expect(placesOf(put).get('a')).toEqual({ x: Math.round((laid.get('b')?.x ?? 0) + 0.4), y: Math.round(y('b')) });
    for (const [at, one] of places.entries()) {
      for (const other of places.slice(at + 1)) {
        const covers = Math.abs(one.x - other.x) < stepSize.width && Math.abs(one.y - other.y) < stepSize.height;
        expect(covers).toBe(false);
      }
    }
    expect(forgetPlaces(put)).toEqual(flow);
  });

  it('AUT-U-202 a way that passes other steps goes beside them, and its name stands free', () => {
    const flow = flowOf(
      [step('check', 'if'), step('a'), step('b'), step('done', 'end')],
      'check.then>a',
      'a>b',
      'b>done',
      'check.else>done',
    );
    const { places, routes } = drawn(flow);
    const route = routes.get(wayId({ from: 'check', branch: 'else' }));
    const line = route?.bends ?? [];
    expect(line.length).toBeGreaterThan(3);
    const covered = ({ x, y }: { x: number; y: number }) =>
      [...places].filter(([, at]) => x > at.x && x < at.x + stepSize.width && y > at.y && y < at.y + stepSize.height);
    for (const [at, from] of line.slice(0, -1).entries()) {
      const to = line[at + 1] ?? from;
      for (let part = 0; part <= 1; part += 0.05) {
        expect(covered({ x: from.x + (to.x - from.x) * part, y: from.y + (to.y - from.y) * part })).toEqual([]);
      }
    }
    expect(covered(route?.label ?? { x: 0, y: 0 })).toEqual([]);
    // Where somebody moved an end, the way is drawn from where it stands now.
    const moved = place(flow, new Map([['done', { x: 900, y: 900 }]]));
    expect([...drawn(moved).routes.keys()].sort()).toEqual([
      wayId({ from: 'a' }),
      wayId({ from: 'check', branch: 'then' }),
    ]);
  });

  it('AUT-U-202 a position keeps what else it says; one that is none counts as none; 300 steps are laid out at once', () => {
    const flow = flowOf([
      step('a', 'wait', { position: { x: 1, y: 2, later: 3 } }),
      step('b', 'wait', { position: 'here' }),
    ]);
    const [a, b] = stepsOf(flow) as [StepNode, StepNode];
    expect(positionOf(a)).toMatchObject({ x: 1, y: 2 });
    expect(positionOf(b)).toBeUndefined();
    const next = place(flow, new Map([['a', { x: 5.6, y: 2 }]]));
    expect(stepsOf(next)[0]?.['position']).toEqual({ x: 6, y: 2, later: 3 });
    expect(stepsOf(next)[1]).toBe(b);

    const ids = Array.from({ length: 300 }, (_, at) => `s${String(at)}`);
    const long = flowOf(
      ids.map((id) => step(id)),
      ...ids.slice(1).map((id, at) => `s${String(at)}>${id}`),
    );
    const begun = performance.now();
    expect(placesOf(long).size).toBe(300);
    expect(performance.now() - begun).toBeLessThan(2000);
  });
});
