import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { problem, renderOperation, type Handler, type HarnessOptions } from '../test-support/harness.tsx';
// What a node answered (T8.02, AUT-I-024 walks the same way), not written by hand.
import answers from './answers.testdata.json';
import { automationsExtension } from './extension.tsx';
import { between, decodeRunItem } from './model.ts';

const [ended, failed, done] = answers.runs.items as [Row, Row, Row];
type Row = (typeof answers.runs.items)[number];
const gate = answers.automations.find((a) => a.key === 'gate') as (typeof answers.automations)[number];
const held = answers.held;
const running = { ...held, run: { ...held.run, status: 'running', heldAt: null, heldBy: null, heldByName: null } };
const everything = ['automations.view', 'automations.answer', 'automations.control'];

const open = (path: string, extra: Record<string, Handler> = {}, options: HarnessOptions = {}) =>
  renderOperation({
    signedIn: true,
    initialEntries: [path],
    extensions: [automationsExtension],
    ...options,
    routes: {
      'GET /api/v1/me/permissions': () => ({ permissions: everything }),
      'GET /api/v1/automations': () => answers.automations,
      'GET /api/v1/automation-runs': () => answers.runs,
      'GET /api/v1/automation-tasks': () => [],
      ...extra,
    },
  });

const empty = () => new Response(null, { status: 204 });
const rows = () => screen.findAllByTestId('automation-run');
const plain = (element: Element | undefined) => element?.textContent.replaceAll(/[\u2066-\u2069]/g, '');
const live = (id: string, status: string) => ({ id, automationId: gate.id, status, at: ['sure'] });

afterEach(() => {
  vi.useRealTimers();
});

describe('the runs of automations', () => {
  it('AUT-U-079 the runs are listed with who and why, and the filters ask the server', async () => {
    const asked: Record<string, string>[] = [];
    const app = await open('/automations', {
      'GET /api/v1/automation-runs': ({ url }) => {
        const query = Object.fromEntries(url.searchParams);
        asked.push(query);
        return query['cursor'] === undefined
          ? { items: [ended, failed], nextCursor: 'next' }
          : { items: [done], nextCursor: null };
      },
    });
    const [first, second] = await rows();
    expect(plain(first)).toMatch(/Open the gate.*Ended early.*admin.*Ended by admin$/);
    expect(plain(second)).toMatch(/Fails.*Failed.*admin.*The automation ended as failed.* · No$/);
    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));
    await waitFor(async () => expect(await rows()).toHaveLength(3));
    expect(asked.at(-1)).toEqual({ cursor: 'next' });
    expect(plain((await rows())[2])).toMatch(/Done.*admin.*4 s.*The gate was opened$/);

    const choose = (label: string, value: string) => {
      fireEvent.change(screen.getByLabelText(label), { target: { value } });
    };
    choose('Automation', gate.id);
    await waitFor(() => expect(asked.at(-1)).toEqual({ automation: gate.id }));
    choose('Status', 'open');
    await waitFor(() => expect(asked.at(-1)?.['status']).toBe('requested,queued,running,held'));
    choose('Status', 'failed');
    await waitFor(() => expect(asked.at(-1)?.['status']).toBe('failed'));
    const before = Date.now() - 3_600_000;
    choose('Time', 'hour');
    await waitFor(() => expect(asked.at(-1)?.['from']).toBeDefined());
    expect(Math.abs(Date.parse(asked.at(-1)?.['from'] ?? '') - before)).toBeLessThan(60_000);
    expect(asked.at(-1)?.['automation']).toBe(gate.id);
    app.unmount();
  });

  it('AUT-U-080 a run shows its steps in order, and says when it was ended or when something is left out', async () => {
    let detail: object = answers.done;
    const show = () => open(`/automations/runs/${done.id}`, { 'GET /api/v1/automation-runs/{id}': () => detail });
    let app = await show();
    const steps = (await screen.findAllByTestId('run-step')).map(plain);
    expect(steps.map((step) => /^[a-z]+/.exec(step ?? '')?.[0])).toEqual([
      'suredone',
      'opendone',
      'whichdone',
      'whydone',
    ]);
    expect(steps[1]).toContain('1 device did it');
    expect(screen.getByText('The gate was opened')).toBeDefined();
    // Over: nothing to pause or end.
    expect(screen.queryByRole('button', { name: 'End the run' })).toBeNull();
    app.unmount();

    // Ended by a person: the step where it was did not fail.
    const [step] = held.steps;
    detail = {
      run: { ...ended, message: null, messageLeftOut: true },
      steps: [{ ...step, error: 'aut.run.cancelled', completedAt: ended.finishedAt }],
      at: [],
    };
    app = await show();
    expect(plain(await screen.findByTestId('run-step'))).toMatch(/^surenot finished/);
    expect(screen.getByText('Not kept here, because it could be about a person.')).toBeDefined();
    app.unmount();
  });

  it('AUT-U-220 the pictures of a step are listed by name and opened there', async () => {
    const [first] = answers.films.steps[0]?.pictures ?? [];
    const file = { id: first?.fileId, name: 'Camera 0001 2026-12-29 01-13-16.jpg', contentType: 'image/jpeg' };
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:picture');
    const app = await open(`/automations/runs/${answers.films.run.id}`, {
      'GET /api/v1/automation-runs/{id}': () => answers.films,
      'GET /api/v1/files/{id}': ({ params }) =>
        params['id'] === file.id ? file : problem(404, 'files.file.not_found', {}),
      'GET /api/v1/files/{id}/content': () => new Response('x', { headers: { 'Content-Type': 'image/jpeg' } }),
    });
    const [shot, show] = await screen.findAllByTestId('run-step');
    const line = within(shot as HTMLElement);
    expect((await line.findByTestId('timeline-file-name')).textContent).toBe(file.name);
    // One that is gone, or not for this person, says so.
    expect(await line.findByTestId('timeline-file-gone')).toBeDefined();
    expect(show?.textContent).not.toContain('device');
    fireEvent.click(line.getByTestId('timeline-file-show'));
    expect((await line.findByRole('img', { name: file.name })).getAttribute('src')).toBe('blob:picture');
    app.unmount();
  });

  it('AUT-U-081 pause, go on and end are there for who may, and an end is asked about first', async () => {
    const posted: string[] = [];
    let detail: object = running;
    let mayControl = true;
    const control = (action: string, next: object) => () => {
      posted.push(action);
      detail = next;
      return empty();
    };
    const show = () =>
      open(`/automations/runs/${held.run.id}`, {
        'GET /api/v1/automations': () => [{ ...gate, id: held.run.automationId, mayControl }],
        'GET /api/v1/automation-runs/{id}': () => detail,
        'POST /api/v1/automation-runs/{id}/pause': control('pause', held),
        'POST /api/v1/automation-runs/{id}/resume': control('resume', running),
        'POST /api/v1/automation-runs/{id}/cancel': () => {
          posted.push('cancel');
          return problem(409, 'aut.run.not_open');
        },
      });
    let app = await show();
    fireEvent.click(await screen.findByRole('button', { name: 'Pause' }));
    expect(await screen.findByRole('button', { name: 'Go on' })).toBeDefined();
    expect(plain(screen.getByText(/Paused by/))).toContain('Paused by admin');
    expect(screen.queryByRole('button', { name: 'Pause' })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Go on' }));
    expect(await screen.findByRole('button', { name: 'Pause' })).toBeDefined();
    fireEvent.click(screen.getByRole('button', { name: 'End the run' }));
    const dialog = within(await screen.findByRole('dialog'));
    expect(posted).toEqual(['pause', 'resume']);
    fireEvent.click(dialog.getByRole('button', { name: 'End the run' }));
    expect(await screen.findByRole('alert')).toBeDefined();
    expect(posted).toEqual(['pause', 'resume', 'cancel']);
    app.unmount();

    mayControl = false;
    app = await show();
    expect(await screen.findByTestId('run-step')).toBeDefined();
    expect(screen.queryByRole('button', { name: 'Pause' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'End the run' })).toBeNull();
    app.unmount();
  });

  it('AUT-U-082 a start by hand asks for what the automation wants, and sends it as its type', async () => {
    const bodies: { parameters: unknown; clientKey: string }[] = [];
    const app = await open('/automations', {
      'GET /api/v1/automations': () => [
        gate,
        { ...gate, id: 'other', name: { default: 'Not mine', translations: {} }, mayStart: false },
      ],
      'POST /api/v1/automations/{id}/start': async ({ request }) => {
        bodies.push((await request.json()) as (typeof bodies)[number]);
        return { run: held.run.id };
      },
      'GET /api/v1/automation-runs/{id}': () => running,
    });
    const card = within(await screen.findByTestId('automation-start'));
    const toggle = (name: RegExp) => {
      fireEvent.click(card.getByRole('button', { name }));
    };
    toggle(/^Start .*Open the gate/);
    const start = () => card.getByRole<HTMLButtonElement>('button', { name: 'Start' });
    const type = (label: string, value: string) => {
      fireEvent.change(card.getByLabelText(label), { target: { value } });
    };
    expect(start().disabled).toBe(true);
    type('gate *', 'north');
    expect(start().disabled).toBe(false);
    // Half a minute is no whole number, and is not left out in silence.
    type('minutes', '1.5');
    expect(start().disabled).toBe(true);
    type('minutes', '5');
    type('silent', 'false');
    fireEvent.click(start());
    expect(await card.findByText('Started.')).toBeDefined();
    expect(bodies[0]?.parameters).toEqual({ gate: 'north', minutes: 5, silent: false });

    // Opened again it is another start, with empty fields; what is not set is not sent.
    toggle(/^Close/);
    toggle(/^Start .*Open the gate/);
    expect(start().disabled).toBe(true);
    type('gate *', 'south');
    fireEvent.click(start());
    await waitFor(() => expect(bodies).toHaveLength(2));
    expect(bodies[1]?.parameters).toEqual({ gate: 'south' });
    expect(bodies[1]?.clientKey).not.toBe(bodies[0]?.clientKey);
    app.unmount();
  });

  it('AUT-U-083 each kind of question is answered in its own way, once, and a refusal is said', async () => {
    const [confirm, choose, text] = answers.questions;
    let waiting: unknown[] = [confirm];
    let refuse = false;
    const sent: unknown[] = [];
    const app = await open('/automations', {
      'GET /api/v1/automation-tasks': () => waiting,
      'POST /api/v1/automation-tasks/{run}/{number}/answer': async ({ request, url }) => {
        sent.push([url.pathname.split('/').at(-2), ((await request.json()) as { answer: string }).answer]);
        if (refuse) {
          return problem(409, 'aut.task.closed');
        }
        waiting = waiting[0] === confirm ? [choose] : waiting[0] === choose ? [text] : [];
        return empty();
      },
    });
    expect((await screen.findByRole('link', { name: '1 question waits' })).getAttribute('href')).toContain(
      '/automations',
    );
    const inbox = await screen.findByRole('region', { name: 'Questions for you' });
    const yes = await within(inbox).findByRole('button', { name: 'Yes' });
    fireEvent.click(yes);
    fireEvent.click(yes);
    expect(await within(inbox).findByText('Which way?')).toBeDefined();
    fireEvent.click(within(inbox).getByRole('button', { name: 'Outwards' }));
    const box = await within(inbox).findByLabelText('Answer');
    const send = within(inbox).getByRole<HTMLButtonElement>('button', { name: 'Send' });
    fireEvent.change(box, { target: { value: '  ' } });
    expect(send.disabled).toBe(true);
    fireEvent.change(box, { target: { value: 'A delivery' } });
    refuse = true;
    fireEvent.click(send);
    expect(await within(inbox).findByRole('alert')).toBeDefined();
    refuse = false;
    const before = Date.now();
    fireEvent.click(send);
    expect(await screen.findByText('No automation asks you anything now.')).toBeDefined();
    // Read at once, not a second after the refusal.
    expect(Date.now() - before).toBeLessThan(800);
    expect(screen.queryByText(/question/, { selector: 'a' })).toBeNull();
    expect(sent).toEqual([
      ['1', 'yes'],
      ['3', 'out'],
      ['4', 'A delivery'],
      ['4', 'A delivery'],
    ]);
    app.unmount();
  });

  it('AUT-U-083 who may only answer sees the questions alone, and who may neither asks for nothing', async () => {
    const only = (...codes: string[]) => ({ 'GET /api/v1/me/permissions': () => ({ permissions: codes }) });
    let app = await open('/automations', {
      ...only('automations.answer'),
      'GET /api/v1/automation-tasks': () => answers.questions,
    });
    expect(await screen.findAllByTestId('automation-task')).toHaveLength(3);
    expect(screen.queryByRole('heading', { name: 'Runs' })).toBeNull();
    expect(app.live.subscriptions.has('automationRuns')).toBe(false);
    app.unmount();

    app = await open('/automations', only('operate.devices.view'));
    expect(await screen.findByText(/may not/i)).toBeDefined();
    expect(app.live.subscriptions.has('automationTasks')).toBe(false);
    expect(app.server.requests.filter(({ url }) => String(url).includes('/automation'))).toEqual([]);
    app.unmount();
  });

  it('AUT-U-084 a change comes by the live topics, before the rows do and without a reload', async () => {
    let row: object = running.run;
    let waiting: unknown[] = [];
    const app = await open('/automations', {
      'GET /api/v1/automation-runs': () => ({ items: [row], nextCursor: null }),
      'GET /api/v1/automation-tasks': () => waiting,
    });
    const first = async () => plain((await rows())[0]);
    await waitFor(async () => expect(await first()).toContain('Running'));
    act(() => {
      app.live.emitSnapshot('automationRuns', [live(held.run.id, 'running')], 1);
      app.live.emitSnapshot('automationTasks', [], 1);
    });
    // The row still says running.
    act(() => {
      app.live.emitDelta('automationRuns', live(held.run.id, 'held'), 2);
    });
    expect(await first()).toContain('Paused');

    // It is over: how it ended is in the row, which comes a moment later and is read again for that.
    act(() => {
      app.live.emitDelta('automationRuns', live(held.run.id, 'ended'), 3);
    });
    row = done;
    await waitFor(async () => expect(await first()).toContain('Done'), { timeout: 4000 });

    waiting = [answers.questions[0]];
    act(() => {
      app.live.emitDelta('automationTasks', [], 2);
    });
    expect(await screen.findByText('Open the gate now?', undefined, { timeout: 4000 })).toBeDefined();
    expect(screen.getByRole('link', { name: '1 question waits' })).toBeDefined();
    app.unmount();
  });

  it('AUT-U-084 the items of the topic and the time between two moments are read as they are sent', () => {
    expect(decodeRunItem(['r', 'a', 'held', ['sure']])).toEqual({
      id: 'r',
      automationId: 'a',
      status: 'held',
      at: ['sure'],
    });
    expect(between('2026-12-28T10:00:00Z', '2026-12-28T11:02:03.4Z')).toBe('PT1H2M3S');
    expect(between('2026-12-28T10:00:00Z', '2026-12-28T10:00:00.2Z')).toBe('PT0S');
    // Two clocks that differ do not give a time before zero.
    expect(between('2026-12-28T10:00:01Z', '2026-12-28T10:00:00Z')).toBe('PT0S');
  });

  it('AUT-U-085 in Arabic the page runs from right to left, with the names and questions in Arabic', async () => {
    const app = await open(
      '/automations',
      { 'GET /api/v1/automation-tasks': () => [answers.questions[0]] },
      { culture: 'ar' },
    );
    expect(await screen.findByText('هل تفتح البوابة الآن؟')).toBeDefined();
    expect(document.documentElement.dir).toBe('rtl');
    expect(plain((await rows())[0])).toContain('فتح البوابة');
    const page = screen.getByTestId('automations-page');
    // Only what names a side for itself would stand on the wrong one.
    expect(page.outerHTML).not.toMatch(
      /[\s"](?:ml|mr|pl|pr|left|right|border-l|border-r|text-left|text-right)-?[\d\s"]/,
    );
    expect(page.textContent).not.toMatch(/automations\.|⟦/);
    app.unmount();
  });
});
