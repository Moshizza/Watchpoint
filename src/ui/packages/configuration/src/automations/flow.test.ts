import { describe, expect, it } from 'vitest';
import {
  changeOutcomes,
  changeStep,
  freeId,
  insertStep,
  listFlow,
  moveStep,
  removeStep,
  setExit,
  stepsBefore,
  stepsUnder,
  type Block,
  type FlowDocument,
  type StepNode,
} from './flow.ts';

function defined<T>(value: T | undefined): T {
  if (value === undefined) {
    throw new Error('expected a value');
  }
  return value;
}
const node = (id: string, type = 'wait', more: Record<string, unknown> = {}): StepNode => ({ id, type, ...more });
/** `a>b` or `a.then>b`, with a member the editor does not know on each edge. */
const flowOf = (nodes: StepNode[], ...edges: string[]): FlowDocument => ({
  nodes,
  edges: edges.map((edge) => {
    const [from = '', to = ''] = edge.split('>');
    const [id = '', branch] = from.split('.');
    return { from: id, to, ...(branch === undefined ? {} : { branch }), later: edge };
  }),
});
const edgesIn = (flow: FlowDocument | undefined) =>
  (flow?.['edges'] as { from: string; to: string; branch?: string }[] | undefined)
    ?.map((e) => `${e.from}${e.branch === undefined ? '' : `.${e.branch}`}>${e.to}`)
    .sort();
/** `check(then: a b | else: >c) c`: the exits other than `next` are shown. */
const shown = (block: Block | undefined): string | undefined => {
  if (block === undefined) {
    return undefined;
  }
  const exit = block.exit === 'next' ? [] : [block.exit === 'stop' ? '■' : `>${block.exit.at}`];
  return [
    ...block.steps.map((step) =>
      step.ways.length === 0
        ? step.id
        : `${step.id}(${step.ways.map((way) => `${way.branch}: ${shown(way.block) ?? ''}`.trim()).join(' | ')})`,
    ),
    ...exit,
  ].join(' ');
};

describe('the steps of an automation as a list', () => {
  const branch = node('check', 'if');
  it.each<[string, FlowDocument, string]>([
    ['no step', { nodes: [] }, ''],
    ['steps in a row, whatever their order in the document', flowOf([node('b'), node('a')], 'a>b'), 'a b'],
    [
      'ways that meet again',
      flowOf([branch, node('a'), node('b'), node('c')], 'check.then>a', 'check.else>b', 'a>c', 'b>c'),
      'check(then: a | else: b) c',
    ],
    [
      'a way without a step, beside one that ends',
      flowOf([branch, node('a'), node('end', 'end'), node('c')], 'check.then>end', 'check.else>c', 'c>a'),
      'check(then: end | else: c a)',
    ],
    ['both ways straight on', flowOf([branch, node('c')], 'check.then>c', 'check.else>c'), 'check(then: | else:) c'],
    ['an outcome after which the run ends', flowOf([branch, node('a')], 'check.then>a'), 'check(then: a | else:)'],
    [
      'an outcome that ends inside of another decision, before the ways meet',
      flowOf(
        [node('outer', 'if'), branch, node('a'), node('c')],
        'outer.then>check',
        'outer.else>c',
        'check.then>a',
        'a>c',
      ),
      'outer(then: check(then: a | else: ■) | else:) c',
    ],
    [
      'a way that jumps over the step the others meet at',
      flowOf(
        [
          node('sw', 'switch', {
            cases: [
              { branch: 'one', equals: 1 },
              { branch: 'two', equals: 2 },
            ],
          }),
          node('c'),
          node('d'),
        ],
        'sw.one>c',
        'sw.two>d',
        'sw.default>c',
        'c>d',
      ),
      'sw(one: c | two: | default: >c) d',
    ],
    [
      'the outcomes of a step this version does not know',
      flowOf([node('new', 'later'), node('a'), node('b')], 'new.yes>a', 'new.no>b'),
      'new(yes: a | no: b)',
    ],
    [
      'steps that wait or hold others have outcomes too',
      flowOf([node('w', 'waitUntil'), node('t', 'try'), node('a')], 'w.met>t', 'w.timeout>a', 't.failed>a'),
      'w(met: t(done: ■ | failed:) | timeout:) a',
    ],
  ])('AUT-U-061 %s', (_, flow, expected) => {
    const before = structuredClone(flow);
    const text = shown(listFlow(flow));
    expect(text).toBe(expected);
    expect(flow).toEqual(before);
  });

  it.each<[string, FlowDocument]>([
    ['two beginnings', flowOf([node('a'), node('b')])],
    ['a way back', flowOf([node('a'), node('b'), node('c')], 'a>b', 'b>c', 'c>b')],
    ['an outcome with two next steps', flowOf([node('a'), node('b'), node('c')], 'a>b', 'a>c')],
    ['an edge to nowhere', flowOf([node('a')], 'a>gone')],
    ['an outcome the step does not have', flowOf([node('a', 'if'), node('b')], 'a.maybe>b')],
    ['an edge after the end', flowOf([node('a', 'end'), node('b')], 'a>b')],
    ['one id twice', flowOf([node('a'), node('a')])],
    ['a step without an id', { nodes: [{ type: 'wait' }], edges: [] }],
    ['no steps at all', { nodes: 'x' }],
  ])('AUT-U-061 %s is no list', (_, flow) => {
    expect(listFlow(flow)).toBeUndefined();
    expect(insertStep(flow, {}, 0, node('new'))).toBeUndefined();
    expect(moveStep(flow, 'a', 1)).toBeUndefined();
  });
});

describe('a change touches only what it is about', () => {
  const flow = (): FlowDocument => ({
    ...flowOf(
      [
        node('first', 'command', { position: { x: 1, y: 2 }, later: { deep: [1] } }),
        node('check', 'if', { condition: 'true' }),
        node('a'),
        node('b', 'somethingNew', { with: 'members' }),
        node('last', 'end'),
      ],
      'first>check',
      'check.then>a',
      'check.else>b',
      'a>last',
      'b>last',
    ),
    unknownMember: ['kept'],
  });

  it('AUT-U-062 puts a step in the middle, at the end of a way, and after a decision', () => {
    const start = flow();
    const middle = insertStep(start, {}, 1, node('new'));
    expect(shown(listFlow(defined(middle)))).toBe('first new check(then: a | else: b) last');
    expect(edgesIn(middle)).toEqual(
      ['first>new', 'new>check', 'check.then>a', 'check.else>b', 'a>last', 'b>last'].sort(),
    );
    // Everything else is what it was, word for word.
    expect(defined(middle)['unknownMember']).toEqual(['kept']);
    expect((defined(middle)['nodes'] as unknown[]).slice(0, 5)).toEqual(start['nodes']);
    expect((defined(middle)['edges'] as unknown[]).slice(0, 4)).toEqual((start['edges'] as unknown[]).slice(1));

    expect(shown(listFlow(defined(insertStep(start, { step: 'check', branch: 'else' }, 1, node('new')))))).toBe(
      'first check(then: a | else: b new) last',
    );
    expect(shown(listFlow(defined(insertStep(start, {}, 2, node('new')))))).toBe(
      'first check(then: a | else: b) new last',
    );
  });

  it('AUT-U-062 a new decision goes on both ways with what comes after it', () => {
    const more = insertStep(flow(), {}, 1, node('new', 'if'));
    expect(shown(listFlow(defined(more)))).toBe('first new(then: | else:) check(then: a | else: b) last');
    const only = insertStep({ nodes: [] }, {}, 0, node('new', 'if'));
    expect(only).toEqual({ nodes: [node('new', 'if')] });
    const both = insertStep(defined(only), {}, 1, node('after'));
    expect(edgesIn(both)).toEqual(['new.else>after', 'new.then>after']);
  });

  it('AUT-U-062 nothing can stand after the end', () => {
    expect(insertStep(flow(), {}, 3, node('new'))).toBeUndefined();
    expect(insertStep(flow(), {}, 0, node('new', 'end'))).toBeUndefined();
    expect(moveStep(flow(), 'last', -1)).toBeUndefined();
  });

  it('AUT-U-062 takes a step out, and a decision with its ways', () => {
    expect(shown(listFlow(defined(removeStep(flow(), 'a'))))).toBe('first check(then: | else: b) last');
    expect(stepsUnder(flow(), 'check')).toEqual(['check', 'a', 'b']);
    const without = removeStep(flow(), 'check');
    expect(shown(listFlow(defined(without)))).toBe('first last');
    expect(defined(without)['nodes']).toHaveLength(2);
    // What an insert added, a remove takes away again.
    expect(removeStep(defined(insertStep(flow(), {}, 1, node('new'))), 'new')).toEqual({
      ...flow(),
      edges: expect.arrayContaining([
        ...(flow()['edges'] as unknown[]).slice(1),
        { from: 'first', to: 'check' },
      ]) as unknown,
    });
  });

  it('AUT-U-062 a way that goes on at a step goes on after it when that step is taken out', () => {
    const cases = [
      { branch: 'one', equals: 1 },
      { branch: 'two', equals: 2 },
    ];
    const jump = flowOf(
      [node('sw', 'switch', { cases }), node('c'), node('d')],
      'sw.one>c',
      'sw.two>d',
      'sw.default>c',
      'c>d',
    );
    expect(edgesIn(removeStep(jump, 'c'))).toEqual(['sw.default>d', 'sw.one>d', 'sw.two>d']);
    expect(edgesIn(removeStep(jump, 'd'))).toEqual(['sw.default>c', 'sw.one>c']);
  });

  it('AUT-U-062 moves a step inside its list, a decision with its ways', () => {
    expect(shown(listFlow(defined(moveStep(flow(), 'check', -1))))).toBe('check(then: a | else: b) first last');
    expect(moveStep(flow(), 'first', -1)).toBeUndefined();
    expect(moveStep(flow(), 'a', 1)).toBeUndefined();
  });

  it('AUT-U-062 a way ends the run or goes on', () => {
    const stopped = setExit(flow(), { step: 'check', branch: 'then' }, 'stop');
    expect(edgesIn(stopped)).not.toContain('a>last');
    // The other way alone goes on: what follows stands in it. Said again, the ways meet again.
    expect(shown(listFlow(defined(stopped)))).toBe('first check(then: a | else: b last)');
    const again = setExit(defined(stopped), { step: 'check', branch: 'then' }, { at: 'last' });
    expect(shown(listFlow(defined(again)))).toBe('first check(then: a | else: b) last');
    expect(edgesIn(again)).toEqual(edgesIn(flow()));
  });

  it('AUT-U-062 another content keeps the id, the edges and the other steps', () => {
    const changed = changeStep(flow(), 'a', node('ignored', 'wait', { duration: 'PT5S' }));
    expect((changed['nodes'] as unknown[])[2]).toEqual({ id: 'a', type: 'wait', duration: 'PT5S' });
    expect(changed['edges']).toEqual(flow()['edges']);
  });

  it('AUT-U-062 an id is free in the whole document, also in what steps hold', () => {
    const holding = {
      nodes: [
        node('wait'),
        node('loop', 'repeat', { body: { nodes: [node('wait2')] } }),
        node('all', 'parallel', { branches: [{ name: 'x', nodes: [node('wait3')] }] }),
      ],
    };
    expect(freeId(holding, 'wait')).toBe('wait4');
    expect(freeId(holding, 'command')).toBe('command');
  });
});

describe('any flow', () => {
  /** Always the same numbers: a failure can be repeated. */
  const numbers = (seed: number) => () => {
    seed = (seed * 1103515245 + 12345) % 2147483648;
    return seed / 2147483648;
  };

  it('AUT-U-063 what is shown says what the document says, and stays so through a hundred changes', () => {
    for (let seed = 1; seed <= 60; seed += 1) {
      const random = numbers(seed);
      const pick = <T>(list: readonly T[]) => list[Math.floor(random() * list.length)] as T;
      let flow: FlowDocument = { nodes: [], edges: [] };
      for (let step = 0; step < 100; step += 1) {
        const ids = (flow['nodes'] as StepNode[]).map((n) => n.id);
        const list = listFlow(flow);
        expect(list, `seed ${seed}, step ${step}`).toBeDefined();
        const places = [
          {},
          ...(flow['nodes'] as StepNode[])
            .filter((n) => n.type === 'if')
            .flatMap((n) => [
              { step: n.id, branch: 'then' },
              { step: n.id, branch: 'else' },
            ]),
        ];
        const what = random();
        const next =
          what < 0.45 || ids.length === 0
            ? insertStep(
                flow,
                pick(places),
                Math.floor(random() * 3),
                node(`n${seed}x${step}`, pick(['wait', 'if', 'end', 'comment'])),
              )
            : what < 0.6 && ids.length > 12
              ? removeStep(flow, pick(ids))
              : what < 0.75
                ? moveStep(flow, pick(ids), pick([-1, 1]))
                : setExit(flow, pick(places), pick(['next', 'stop', { at: pick(ids) }] as const));
        if (next === undefined) {
          continue;
        }
        const kept = new Map((flow['nodes'] as StepNode[]).map((n) => [n.id, n]));
        for (const after of next['nodes'] as StepNode[]) {
          expect(kept.get(after.id) ?? after).toBe(after);
        }
        flow = next;
      }
    }
  });

  it('AUT-U-188 another value of a switch gets a way of its own, and one that goes takes its way with it', () => {
    const cases = (...names: string[]) => names.map((branch) => ({ branch, equals: branch }));
    const flow = flowOf(
      [node('s', 'switch', { cases: cases('a', 'b') }), node('x'), node('y'), node('z')],
      's.a>x',
      's.b>y',
      's.default>z',
      'x>z',
      'y>z',
    );
    const more = changeOutcomes(flow, 's', node('s', 'switch', { cases: cases('a', 'b', 'c') }));
    expect(shown(listFlow(defined(more)))).toBe(
      's(a: x | b: y | c:  | default: ) z'.replace(':  |', ': |').replace(': )', ':)'),
    );
    expect(edgesIn(more)).toContain('s.c>z');
    const less = defined(changeOutcomes(flow, 's', node('s', 'switch', { cases: cases('b') })));
    expect((less['nodes'] as StepNode[]).map((step) => step.id)).toEqual(['s', 'y', 'z']);
    expect(edgesIn(less)).toEqual(['s.b>y', 's.default>z', 'y>z']);
    // The edges that stay are the ones it had, with what the editor does not know.
    expect((less['edges'] as { later?: string }[]).every((edge) => edge.later !== undefined)).toBe(true);
  });

  it('AUT-U-188 the steps that may have run before one: not those of another way, and with what they hold', () => {
    const inner = flowOf([node('in1'), node('in2')], 'in1>in2');
    const flow = flowOf(
      [node('first'), node('check', 'if'), node('a'), node('b'), node('loop', 'repeat', { body: inner }), node('last')],
      'first>check',
      'check.then>a',
      'check.else>b',
      'a>loop',
      'b>loop',
      'loop>last',
    );
    const before = (id: string) =>
      stepsBefore(flow, id)
        .map((step) => step.id)
        .sort();
    expect(before('first')).toEqual([]);
    expect(before('a')).toEqual(['check', 'first']);
    expect(before('in2')).toEqual(['a', 'b', 'check', 'first', 'in1']);
    expect(before('last')).toEqual(['a', 'b', 'check', 'first', 'in1', 'in2', 'loop']);
    expect(stepsUnder(flow, 'loop')).toEqual(['loop', 'in1', 'in2']);
  });
});
