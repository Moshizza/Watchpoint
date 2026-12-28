import 'vitest-canvas-mock';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { describe, expect, it } from 'vitest';
import { problem } from '@watchpoint/operation/testing';
import { cameraType } from '../test-support/alarms.tsx';
import { planContent, planServer, renderPlans } from '../test-support/plans.tsx';
import { device } from '../test-support/registry.tsx';

const type = {
  ...cameraType,
  properties: {
    ...cameraType.properties,
    'measurement.value': { valueType: 'decimal', unit: '°C', history: { mode: 'everyChange' } },
    'occupancy.count': { valueType: 'integer', history: { mode: 'none' } },
  },
};
const devices = [
  device('d1', 'Sensor 1'),
  device('d2', 'Camera 2', { geometry: { azimuth: 225, fieldOfView: 60, range: 30 } }),
];
const open = async (elements: object[] = [], more: object = {}) => {
  const server = planServer({ p1: { ...planContent('p1', elements), ...more } });
  const app = await renderPlans(server, '/config/synoptics/p1', {
    routes: {
      'GET /api/v1/devices': ({ url }) => ({
        items: devices.filter((d) => d.displayName.includes(url.searchParams.get('text') ?? '')),
        nextCursor: null,
      }),
      'GET /api/v1/devices/{id}': ({ params }) =>
        devices.find((d) => d.id === params['id']) ?? problem(404, 'registry.device.not_found'),
      'GET /api/v1/types/{id}/versions/{version}': () => type,
    },
  });
  await waitFor(() => expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('true'));
  return {
    app,
    async saved() {
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));
      await waitFor(() => expect(screen.getByTestId('save-status').dataset['status']).toBe('saved'));
      return (server.writes.at(-1)?.content as { elements: Record<string, unknown>[] }).elements;
    },
  };
};
const dialog = () => within(screen.getByRole('dialog'));
const put = (tool: string) => {
  fireEvent.click(screen.getByRole('button', { name: tool }));
  fireEvent.keyDown(screen.getByTestId('editor-canvas'), { key: 'Enter' });
  return dialog();
};
const choose = async (name: string, label = 'Device') => {
  fireEvent.change(dialog().getByLabelText(label), { target: { value: name } });
  fireEvent.click(await dialog().findByRole('button', { name }));
};
const pick = (label: string, value: string) => fireEvent.change(dialog().getByLabelText(label), { target: { value } });
const options = (label: string) =>
  [...dialog().getByLabelText<HTMLSelectElement>(label).options].map((o) => o.value).filter((v) => v !== '');
const submit = (name = 'Add') => fireEvent.click(dialog().getByRole('button', { name }));
const select = async (id: string) => {
  const list = await screen.findByRole<HTMLSelectElement>('listbox', { name: /^Elements/ });
  [...list.options].forEach((option) => {
    option.selected = option.value === id;
  });
  fireEvent.change(list);
};
const panel = () => within(screen.getByTestId('properties'));
const write = (field: HTMLElement, value: string) => {
  fireEvent.change(field, { target: { value } });
  fireEvent.blur(field);
};

describe('device data on a plan', () => {
  it('SYN-U-083 puts a property of a device as value, gauge, bar or trend, each with the properties it can show', async () => {
    const { app, saved } = await open();
    const form = put('Device data');
    const add = form.getByRole('button', { name: 'Add' });
    expect(add).toHaveProperty('disabled', true);
    await choose('Sensor 1');
    await waitFor(() => expect(options('Property')).toHaveLength(4));
    expect((await axe.run(screen.getByRole('dialog'))).violations).toEqual([]);
    pick('Property', 'doorPosition.position');
    expect(add).toHaveProperty('disabled', false);
    // What is no number has no place between two ends, and what is not recorded has no trend.
    pick('Shown as', 'gauge');
    expect(options('Property')).toEqual(['occupancy.count', 'measurement.value']);
    expect(add).toHaveProperty('disabled', true);
    pick('Shown as', 'sparkline');
    expect(options('Property')).toEqual(['measurement.value']);
    pick('Shown as', 'value');
    pick('Property', 'measurement.value');
    submit();
    for (const [as, property] of [
      ['gauge', 'occupancy.count'],
      ['bar', 'measurement.value'],
      ['sparkline', 'measurement.value'],
    ] as const) {
      put('Device data');
      pick('Shown as', as);
      await choose('Sensor 1');
      await waitFor(() => expect(options('Property')).toContain(property));
      pick('Property', property);
      submit();
    }
    const box = { layer: 'l', device: 'd1', w: 120, h: 80 };
    const elements = await saved();
    expect(elements).toEqual([
      // A number without its unit says little.
      expect.objectContaining({ ...box, type: 'value', property: 'measurement.value', suffix: ' °C' }),
      expect.objectContaining({ ...box, type: 'gauge', property: 'occupancy.count' }),
      expect.objectContaining({ ...box, type: 'bar', property: 'measurement.value' }),
      expect.objectContaining({ ...box, type: 'sparkline', property: 'measurement.value' }),
    ]);
    expect(elements[2]).not.toHaveProperty('suffix');
    app.unmount();
  });

  it('SYN-U-345 a camera view asks for its camera, with the angle and, when asked, the direction it has in the registry', async () => {
    const scaled = { canvas: { width: 1000, height: 800, scaleMetersPerUnit: 0.5 } };
    const { app, saved } = await open([], scaled);
    put('Camera view');
    await choose('Camera 2', 'Camera');
    const own = await dialog().findByLabelText('Direction and range as in the registry');
    // As it was drawn, unless told otherwise: up on the plan need not be north.
    expect(own).toHaveProperty('checked', false);
    expect(dialog().getByText(/later change in the registry does not reach the plan/)).toBeDefined();
    submit();
    put('Camera view');
    await choose('Camera 2', 'Camera');
    fireEvent.click(await dialog().findByLabelText('Direction and range as in the registry'));
    submit();
    put('Camera view');
    await choose('Sensor 1', 'Camera');
    await waitFor(() => expect(dialog().getByRole('button', { name: 'Add' })).toHaveProperty('disabled', false));
    expect(dialog().queryByLabelText('Direction and range as in the registry')).toBeNull();
    expect(dialog().queryByText(/registry/)).toBeNull();
    submit();
    const [drawn, known, bare] = await saved();
    expect(drawn).toMatchObject({ type: 'cameraCone', device: 'd2', azimuth: 90, range: 120, fov: 60 });
    expect(known).toMatchObject({ device: 'd2', azimuth: 225, range: 60, fov: 60 });
    expect(bare).toMatchObject({ device: 'd1', azimuth: 90, range: 120 });
    expect(bare).not.toHaveProperty('fov');
    app.unmount();
  });

  it('SYN-U-346 changes device, property and form of what is on the plan; what the new form has not is taken off', async () => {
    const { app, saved } = await open([
      {
        type: 'value',
        device: 'd1',
        property: 'measurement.value',
        suffix: ' °C',
        format: { decimals: 1 },
        label: { en: 'Hall' },
        x: 5,
      },
      { type: 'device', device: 'd1', symbol: 'ac.door', x: 9 },
    ]);
    await select('e0');
    fireEvent.click(panel().getByRole('button', { name: 'Change…' }));
    await waitFor(() => expect(options('Property')).toHaveLength(4));
    expect(dialog().getByLabelText('Property')).toHaveProperty('value', 'measurement.value');
    pick('Shown as', 'bar');
    submit('Apply');
    await select('e1');
    fireEvent.click(panel().getByRole('button', { name: 'Change…' }));
    await choose('Camera 2');
    submit('Apply');
    expect(await saved()).toEqual([
      { id: 'e0', layer: 'l', type: 'bar', device: 'd1', property: 'measurement.value', label: { en: 'Hall' }, x: 5 },
      { id: 'e1', layer: 'l', type: 'device', device: 'd2', symbol: 'ac.door', x: 9 },
    ]);
    app.unmount();
  });

  it('SYN-U-347 sets ends that make a way, whole decimals, and limits with their colours', async () => {
    const { app, saved } = await open([
      { type: 'gauge', device: 'd1', property: 'measurement.value' },
      { type: 'value', device: 'd1', property: 'measurement.value', format: { unit: true } },
    ]);
    await select('e0');
    const [from, to] = [panel().getByLabelText('From'), panel().getByLabelText('To')];
    expect([from, to].map((f) => (f as HTMLInputElement).value)).toEqual(['0', '100']);
    write(to, '-5');
    expect(panel().getByText('This must be higher than the lower end.')).toBeDefined();
    write(from, '-10');
    write(to, '50');
    const limits = within(screen.getByTestId('limits'));
    fireEvent.click(limits.getByRole('button', { name: 'Add a limit' }));
    write(limits.getByLabelText('Limit 1 from'), '30');
    fireEvent.change(limits.getByLabelText('Colour of limit 1'), { target: { value: '#ff0000' } });
    fireEvent.click(limits.getByRole('button', { name: 'Add a limit' }));
    fireEvent.click(limits.getByRole('button', { name: 'Remove limit 2' }));

    await select('e1');
    const decimals = panel().getByLabelText('Decimals');
    write(decimals, '1.5');
    expect(panel().getByText(/whole number/)).toBeDefined();
    write(decimals, '2');
    write(panel().getByLabelText('Text before it'), 'T: ');
    const [gauge, value] = await saved();
    expect(gauge).toMatchObject({ min: -10, max: 50, thresholds: [{ value: 30, colour: '#ff0000' }] });
    // What else is written of the form stays.
    expect(value).toMatchObject({ format: { unit: true, decimals: 2 }, prefix: 'T: ' });
    app.unmount();
  });
});
