import 'vitest-canvas-mock';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { planContent, planServer, renderPlans } from '../test-support/plans.tsx';
import { planType } from './planStore.ts';

const site = () => ({
  p1: planContent('p1', [{ type: 'text', x: 10, y: 10, text: { en: 'Hall' }, later: 'kept' }]),
});

describe('the plans of the site', () => {
  it('SYN-U-231 lists the published plans and those the draft holds, with the names of the draft', async () => {
    const server = planServer(site());
    server.change('p2', planContent('p2', [], 'Roof'), 'create');
    server.change('p1', planContent('p1', [], 'Entrance'));
    const app = await renderPlans(server, '/config/synoptics');
    expect(await screen.findByRole('link', { name: /Roof/ })).toBeDefined();
    expect(screen.getByRole('link', { name: /Entrance/ })).toBeDefined();
    expect(screen.queryByRole('link', { name: /Ground floor/ })).toBeNull();
    // Only what is published can be exported.
    expect(screen.getByRole('checkbox', { name: /^Choose .?Roof/ })).toHaveProperty('disabled', true);
    app.unmount();
  });

  it('SYN-U-232 makes a new plan in the draft and opens it', async () => {
    const server = planServer({});
    const app = await renderPlans(server, '/config/synoptics');
    fireEvent.click(await screen.findByRole('button', { name: 'New plan' }));
    const dialog = await screen.findByTestId('plan-dialog');
    const create = within(dialog).getByRole('button', { name: 'Create' });
    expect(create).toHaveProperty('disabled', true);
    fireEvent.change(within(dialog).getByLabelText('Name in English'), { target: { value: 'Cellar' } });
    fireEvent.change(within(dialog).getByLabelText('Width'), { target: { value: '500' } });
    fireEvent.click(create);
    expect(await screen.findByRole('heading', { name: 'Cellar' })).toBeDefined();
    expect(server.writes).toHaveLength(1);
    expect(server.writes[0]).toMatchObject({
      operation: 'create',
      content: { schemaVersion: 1, kind: 'plan', name: { en: 'Cellar' }, canvas: { width: 500 }, elements: [] },
    });
    expect((server.writes[0]?.content as { id: string }).id).toBe(server.writes[0]?.id);
    app.unmount();
  });

  it('SYN-U-233 copies the whole plan as another one, and the original stays', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics');
    fireEvent.click(await screen.findByRole('button', { name: /^Copy .?Ground floor/ }));
    const dialog = await screen.findByTestId('plan-dialog');
    expect(within(dialog).getByLabelText('Name in English')).toHaveProperty('value', 'Ground floor (copy)');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Create' }));
    await screen.findByRole('heading', { name: /^Ground floor \(copy\)$/ });
    const [copy] = server.writes;
    expect(copy?.id).not.toBe('p1');
    expect(copy?.content).toEqual({ ...site().p1, id: copy?.id, name: { en: 'Ground floor (copy)' } });
    app.unmount();
  });

  it('SYN-U-234 deletes a plan in the draft after a question, and exports the chosen ones with their files', async () => {
    const server = planServer(site());
    const asked: unknown[] = [];
    const app = await renderPlans(server, '/config/synoptics', {
      routes: {
        'POST /api/v1/config/export': async ({ request }) => {
          asked.push(await request.json());
          return new Response(new Blob(['zip']), { headers: { 'Content-Type': 'application/zip' } });
        },
      },
    });
    fireEvent.click(await screen.findByRole('checkbox', { name: /^Choose .?Ground floor/ }));
    fireEvent.click(screen.getByRole('button', { name: 'Export with files (1)' }));
    await waitFor(() =>
      expect(asked).toEqual([{ objects: [{ type: planType, id: 'p1' }], includeDependencies: false }]),
    );
    fireEvent.click(await screen.findByRole('button', { name: /^Delete .?Ground floor/ }));
    expect(server.writes).toEqual([]);
    const question = await screen.findByRole('dialog');
    fireEvent.click(within(question).getByRole('button', { name: 'Delete' }));
    await waitFor(() => expect(server.writes).toMatchObject([{ id: 'p1', operation: 'delete' }]));
    app.unmount();
  });
});
