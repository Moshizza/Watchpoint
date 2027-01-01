import { act, cleanup, fireEvent, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { DeviceCommands } from './DeviceCommands.tsx';
import { CommandButton, statusLingerMs } from './CommandButton.tsx';
import { decodeCommandItem, type AvailableCommand, type CommandItem } from './model.ts';
import { numericArgs } from './text.ts';
import { available, commandItem, fakeServer, json, problem, renderOperation, type FakeServer } from './test-utils.tsx';
import { requirementsFor } from './CommandPrompt.tsx';

afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

function serverWith(commands: AvailableCommand[], accepted = 'cmd-42'): FakeServer {
  const server = fakeServer();
  server.on('GET /api/v1/devices/:id/commands', () => json(commands));
  server.on('POST /api/v1/commands', () =>
    json({ id: accepted, isGroup: false, state: 'requested', targetCount: 1 }, 202),
  );
  return server;
}

async function renderDevice(server: FakeServer) {
  const view = await renderOperation(<DeviceCommands deviceId="dev-1" deviceName="Door 1" />, { server });
  await screen.findByTestId('device-commands');
  return view;
}

function sent(server: FakeServer) {
  return server.calls('POST', '/api/v1/commands').map((r) => r.body as Record<string, unknown>);
}

/** Pushes a state of the tracked command on the `commands` topic. */
function push(view: Awaited<ReturnType<typeof renderOperation>>, item: CommandItem, sequence: number) {
  act(() => view.live.emitDelta('commands', item, sequence));
}

describe('command buttons', () => {
  it('UIO-U-071 command buttons only for available commands from API', async () => {
    const server = serverWith([
      available('openable.open'),
      available('armable.disarm', { effectiveRisk: 'sensitive' }),
    ]);
    await renderDevice(server);
    const buttons = screen.getAllByTestId('command-button');
    expect(buttons.map((b) => b.textContent)).toEqual(['Open', 'Disarm']);
    expect(buttons.map((b) => b.dataset['risk'])).toEqual(['normal', 'sensitive']);
    expect(server.calls('GET', '/api/v1/devices/dev-1/commands')).toHaveLength(1);
  });

  it('UIO-U-071 no buttons when the server confirms none', async () => {
    const server = serverWith([]);
    await renderOperation(<DeviceCommands deviceId="dev-1" deviceName="Door 1" />, { server });
    expect(await screen.findByText('No commands available')).toBeTruthy();
    expect(screen.queryByTestId('command-button')).toBeNull();
  });

  it('UIO-U-072 parameters form with defaults', async () => {
    const release = available('openable.release', {
      parameters: {
        type: 'object',
        properties: {
          duration: { type: 'integer', default: 5 },
          mode: { type: 'string', enum: ['a', 'b'], default: 'b' },
        },
        required: ['duration'],
      },
    });
    const server = serverWith([release]);
    await renderDevice(server);
    fireEvent.click(screen.getByTestId('command-button'));
    expect(screen.getByTestId('command-parameters')).toBeTruthy();
    expect(screen.getByText('Duration')).toBeTruthy();
    expect((screen.getByLabelText(/Duration/) as HTMLInputElement).value).toBe('5');
    fireEvent.click(screen.getByTestId('command-parameters-send'));
    await waitFor(() => expect(sent(server)).toHaveLength(1));
    expect(sent(server)[0]).toMatchObject({ command: 'openable.release', arguments: { duration: 5, mode: 'b' } });
  });

  it('UIO-U-073 normal risk sends immediately', async () => {
    const server = serverWith([available('openable.open')]);
    await renderDevice(server);
    fireEvent.click(screen.getByTestId('command-button'));
    await waitFor(() => expect(sent(server)).toHaveLength(1));
    expect(screen.queryByTestId('confirm-dialog')).toBeNull();
    expect(sent(server)[0]).toMatchObject({ target: { deviceId: 'dev-1' }, command: 'openable.open', arguments: {} });
    expect(typeof sent(server)[0]?.['clientCommandId']).toBe('string');
  });

  it('UIO-U-124 the same command again after an unsure outcome is the same request', async () => {
    const server = serverWith([available('openable.open')]);
    const answers = [
      () => problem(503, 'pipeline.operation.not_confirmed'),
      () => problem(403, 'common.forbidden'),
      () => json({ id: 'cmd-1', isGroup: false, state: 'queued', targetCount: 1 }, 202),
      () => problem(409, 'commands.key_reused'),
      () => json({ id: 'cmd-2', isGroup: false, state: 'queued', targetCount: 1 }, 202),
    ];
    server.on('POST /api/v1/commands', () => answers[sent(server).length - 1]?.() ?? json({}));
    for (let i = 1; i <= answers.length; i++) {
      await renderDevice(server);
      fireEvent.click(screen.getByTestId('command-button'));
      await waitFor(() => expect(sent(server)).toHaveLength(i));
      await (i === 3 || i === 5 ? screen.findByTestId('command-status') : screen.findByTestId('command-error'));
      cleanup();
    }

    const ids = sent(server).map((body) => body['clientCommandId']);
    expect(ids[1]).toBe(ids[0]);
    expect(ids[2]).toBe(ids[0]);
    // Accepted: the next click is another command, and so is one after a refusal.
    expect(new Set(ids).size).toBe(3);
  });

  it('UIO-U-180 a node that cannot take the command yet: the text says so, and the request before keeps its id', async () => {
    const server = serverWith([available('openable.open')]);
    const answers = [
      () => problem(503, 'pipeline.operation.not_confirmed'),
      () => problem(503, 'pipeline.operation.not_yet'),
      () => json({ id: 'cmd-1', isGroup: false, state: 'queued', targetCount: 1 }, 202),
    ];
    server.on('POST /api/v1/commands', () => answers[sent(server).length - 1]?.() ?? json({}));
    for (let i = 1; i <= answers.length; i++) {
      await renderDevice(server);
      fireEvent.click(screen.getByTestId('command-button'));
      await waitFor(() => expect(sent(server)).toHaveLength(i));
      const shown = await screen.findByTestId(i === 3 ? 'command-status' : 'command-error');
      if (i === 2) {
        expect(shown.textContent).toContain('Nothing was changed; try again in a few seconds');
      }
      cleanup();
    }

    expect(new Set(sent(server).map((body) => body['clientCommandId'])).size).toBe(1);
  });

  it.each([
    [
      'a server that starts or stops',
      () => problem(503, 'api.node.not_ready'),
      'Nothing was done; try again in a moment',
    ],
    [
      'a proxy between',
      () => new Response('<html>Bad Gateway</html>', { status: 502 }),
      'Check whether your last action was done',
    ],
  ])('UIO-U-181 a command refused by %s says what became of it', async (_who, answer, text) => {
    const server = serverWith([available('openable.open')]);
    server.on('POST /api/v1/commands', answer);
    await renderDevice(server);
    fireEvent.click(screen.getByTestId('command-button'));

    const shown = (await screen.findByTestId('command-error')).textContent;
    expect(shown).toContain(text);
    expect(shown).not.toContain('50');
  });

  it('UIO-U-074 sensitive risk shows confirm with device and effect', async () => {
    const server = serverWith([available('openable.open', { effectiveRisk: 'sensitive' })]);
    await renderDevice(server);
    fireEvent.click(screen.getByTestId('command-button'));
    const dialog = await screen.findByTestId('confirm-dialog');
    expect(dialog.textContent).toContain('Door 1');
    expect(dialog.textContent).toContain('Open this door?');
    expect(sent(server)).toHaveLength(0);
    // The reason is optional for a sensitive command.
    expect((screen.getByTestId('dialog-confirm') as HTMLButtonElement).disabled).toBe(false);
    fireEvent.click(screen.getByTestId('dialog-confirm'));
    await waitFor(() => expect(sent(server)).toHaveLength(1));
    expect(sent(server)[0]?.['reason']).toBeUndefined();
  });

  it('SYN-U-360 says what a button fixes in the words of the form, and chooses by the same words', async () => {
    const setMode = available('doorMode.setMode', {
      effectiveRisk: 'sensitive',
      parameters: {
        type: 'object',
        properties: {
          mode: { type: 'string', enum: ['unlocked', 'lockedDown', 'other'] },
          silent: { type: 'boolean' },
          wait: { type: 'duration' },
          level: { type: 'number' },
        },
      },
    });
    const preset = { mode: 'lockedDown', silent: true, wait: 'PT1M30S', level: 1234.5 };
    const server = serverWith([setMode]);
    await renderOperation(<CommandButton deviceId="dev-1" deviceName="Door 1" available={setMode} preset={preset} />, {
      server,
    });
    fireEvent.click(screen.getByTestId('command-button'));
    const told = [...(await screen.findByTestId('confirm-dialog')).querySelectorAll('li')].map((li) => li.textContent);
    expect(told).toEqual(['Mode: Locked down', 'Silent: Yes', 'wait: 1m 30s', 'level: 1,234.5']);
    fireEvent.click(screen.getByTestId('dialog-confirm'));
    // What is sent stays as it was written.
    await waitFor(() => expect(sent(server)[0]?.['arguments']).toEqual(preset));
    cleanup();

    await renderOperation(<CommandButton deviceId="dev-1" deviceName="Door 1" available={setMode} />, { server });
    fireEvent.click(screen.getByTestId('command-button'));
    const options = [...screen.getByLabelText<HTMLSelectElement>(/Mode/).options].map((o) => [o.value, o.textContent]);
    // One without a word of its own is shown as it is.
    expect(options.slice(1)).toEqual([
      ['unlocked', 'Unlocked'],
      ['lockedDown', 'Locked down'],
      ['other', 'other'],
    ]);
  });

  it('SYN-U-360 keeps what the schema says of a choice, and its words go before those of the texts', async () => {
    const mode = {
      type: 'string',
      enum: ['unlocked', 'lockedDown'],
      'x-wp-ui': { advanced: true, enumLabels: { lockedDown: 'Shut' } },
    };
    const setMode = available('doorMode.setMode', { parameters: { type: 'object', properties: { mode } } });
    const server = serverWith([setMode]);
    await renderOperation(<CommandButton deviceId="dev-1" deviceName="Door 1" available={setMode} />, { server });
    fireEvent.click(screen.getByTestId('command-button'));
    // It is still one of the advanced settings.
    fireEvent.click(screen.getByText('Advanced settings'));
    const options = [...screen.getByLabelText<HTMLSelectElement>(/Mode/).options].map((o) => o.textContent);
    expect(options.slice(1)).toEqual(['Unlocked', 'Shut']);
    cleanup();
    await renderOperation(
      <CommandButton
        deviceId="dev-1"
        deviceName="Door 1"
        available={{ ...setMode, effectiveRisk: 'sensitive' }}
        preset={{ mode: 'lockedDown' }}
      />,
      { server },
    );
    fireEvent.click(screen.getByTestId('command-button'));
    expect((await screen.findByTestId('confirm-dialog')).querySelector('li')?.textContent).toBe('Mode: Shut');
  });

  it('UIO-U-074 cancelling the confirmation sends nothing', async () => {
    const server = serverWith([available('openable.open', { effectiveRisk: 'sensitive' })]);
    await renderDevice(server);
    fireEvent.click(screen.getByTestId('command-button'));
    fireEvent.click(await screen.findByTestId('dialog-cancel'));
    await waitFor(() => expect(screen.queryByTestId('confirm-dialog')).toBeNull());
    expect(sent(server)).toHaveLength(0);
  });

  it('UIO-U-075 critical risk requires reason', async () => {
    const server = serverWith([available('armable.disarm', { effectiveRisk: 'critical', requiresReason: true })]);
    await renderDevice(server);
    fireEvent.click(screen.getByTestId('command-button'));
    await screen.findByTestId('confirm-dialog');
    const confirm = screen.getByTestId('dialog-confirm') as HTMLButtonElement;
    expect(confirm.disabled).toBe(true);
    expect(screen.getByText('A reason is required.')).toBeTruthy();
    fireEvent.change(screen.getByTestId('command-reason'), { target: { value: '   ' } });
    expect(confirm.disabled).toBe(true);
    fireEvent.change(screen.getByTestId('command-reason'), { target: { value: 'Night patrol request' } });
    expect(confirm.disabled).toBe(false);
    fireEvent.click(confirm);
    await waitFor(() => expect(sent(server)).toHaveLength(1));
    expect(sent(server)[0]).toMatchObject({ command: 'armable.disarm', reason: 'Night patrol request' });
  });

  it('UIO-U-076 step-up authentication dialog when required', async () => {
    const server = serverWith([
      available('armable.disarm', { effectiveRisk: 'critical', requiresReason: true, requiresStepUp: true }),
    ]);
    let attempts = 0;
    server.on('POST /api/v1/auth/step-up', () => {
      attempts += 1;
      return attempts === 1
        ? problem(401, 'identity.stepup.invalid')
        : json({ stepUpToken: 'proof-1', expiresAt: '2026-12-09T10:05:00Z' });
    });
    await renderDevice(server);
    fireEvent.click(screen.getByTestId('command-button'));
    fireEvent.change(await screen.findByTestId('command-reason'), { target: { value: 'Maintenance' } });
    fireEvent.click(screen.getByTestId('dialog-confirm'));

    // The step-up dialog replaces the confirmation; a wrong password keeps it open with the error.
    const secret = await screen.findByTestId('step-up-secret');
    expect((secret as HTMLInputElement).type).toBe('password');
    fireEvent.change(secret, { target: { value: 'wrong' } });
    fireEvent.click(screen.getByTestId('dialog-confirm'));
    expect(await screen.findByTestId('step-up-error')).toBeTruthy();
    expect(sent(server)).toHaveLength(0);

    // Switch to an authenticator code and pass.
    fireEvent.click(screen.getByTestId('step-up-factor'));
    fireEvent.change(screen.getByTestId('step-up-secret'), { target: { value: '123456' } });
    fireEvent.click(screen.getByTestId('dialog-confirm'));
    await waitFor(() => expect(sent(server)).toHaveLength(1));
    expect(server.calls('POST', '/api/v1/auth/step-up').map((r) => r.body)).toEqual([
      { password: 'wrong' },
      { totp: '123456' },
    ]);
    expect(sent(server)[0]).toMatchObject({ reason: 'Maintenance', stepUpToken: 'proof-1' });
  });

  it('UIO-U-076 a command made critical by an argument asks for the reason and step-up before sending', async () => {
    const server = serverWith([
      available('doorMode.setMode', {
        parameters: {
          type: 'object',
          properties: { mode: { type: 'string', enum: ['normal', 'lockedDown'], default: 'lockedDown' } },
        },
        byArgument: [
          {
            argument: 'mode',
            value: 'lockedDown',
            effectiveRisk: 'critical',
            requiresReason: true,
            requiresStepUp: true,
            requiresApproval: false,
          },
        ],
      }),
    ]);
    server.on('POST /api/v1/auth/step-up', () => json({ stepUpToken: 'proof-1', expiresAt: '2026-12-09T10:05:00Z' }));
    await renderDevice(server);
    fireEvent.click(screen.getByTestId('command-button'));
    fireEvent.click(await screen.findByTestId('command-parameters-send'));

    const confirm = screen.getByTestId<HTMLButtonElement>('dialog-confirm');
    expect(confirm.disabled).toBe(true);
    fireEvent.change(screen.getByTestId('command-reason'), { target: { value: 'Intrusion' } });
    fireEvent.click(confirm);
    fireEvent.change(await screen.findByTestId('step-up-secret'), { target: { value: 'secret' } });
    fireEvent.click(screen.getByTestId('dialog-confirm'));

    await waitFor(() => expect(sent(server)).toHaveLength(1));
    expect(sent(server)[0]).toMatchObject({
      arguments: { mode: 'lockedDown' },
      reason: 'Intrusion',
      stepUpToken: 'proof-1',
    });
  });

  it('UIO-U-076 the highest risk of the arguments counts, whatever their order', () => {
    const raised = (argument: string, effectiveRisk: 'sensitive' | 'critical') => ({
      argument,
      value: 'x',
      effectiveRisk,
      requiresReason: false,
      requiresStepUp: false,
      requiresApproval: false,
    });
    const command = available('doorMode.setMode', { byArgument: [raised('a', 'critical'), raised('b', 'sensitive')] });

    expect(requirementsFor(command, { a: 'x', b: 'x' }).effectiveRisk).toBe('critical');
    expect(requirementsFor({ ...command, effectiveRisk: 'critical' }, { b: 'x' }).effectiveRisk).toBe('critical');
  });

  it('UIO-U-077 four-eyes waiting state and cancel', async () => {
    const server = serverWith(
      [available('armable.disarm', { effectiveRisk: 'critical', requiresReason: true, requiresApproval: true })],
      'cmd-77',
    );
    server.on('POST /api/v1/commands/:id/cancel', () => new Response(null, { status: 204 }));
    const view = await renderDevice(server);
    act(() => view.live.emitSnapshot('commands', [], 1));
    fireEvent.click(screen.getByTestId('command-button'));
    fireEvent.change(await screen.findByTestId('command-reason'), { target: { value: 'Alarm test' } });
    fireEvent.click(screen.getByTestId('dialog-confirm'));
    await waitFor(() => expect(sent(server)).toHaveLength(1));

    push(view, commandItem({ id: 'cmd-77', state: 'awaitingApproval', approvalExpiresAt: '2026-12-09T10:10:00Z' }), 2);
    const status = await screen.findByTestId('command-status');
    expect(status.dataset['state']).toBe('awaitingApproval');
    expect(status.textContent).toContain('Waiting for approval');
    expect(screen.getByTestId('approval-hint').textContent).toContain('Another authorised operator');

    fireEvent.click(screen.getByTestId('command-cancel'));
    await waitFor(() => expect(server.calls('POST', '/api/v1/commands/cmd-77/cancel')).toHaveLength(1));
    push(view, commandItem({ id: 'cmd-77', state: 'cancelled' }), 3);
    await waitFor(() => expect(screen.getByTestId('command-status').dataset['state']).toBe('cancelled'));
    expect(screen.queryByTestId('command-cancel')).toBeNull();
  });

  it('UIO-U-078 inline status progression to verified', async () => {
    const server = serverWith([available('openable.open')], 'cmd-78');
    const view = await renderDevice(server);
    act(() => view.live.emitSnapshot('commands', [], 1));
    fireEvent.click(screen.getByTestId('command-button'));
    await waitFor(() => expect(sent(server)).toHaveLength(1));
    const steps: [CommandItem['state'], string][] = [
      ['queued', 'Queued'],
      ['dispatched', 'Sent'],
      ['succeeded', 'Succeeded ✓'],
      ['verified', 'Verified ✓✓'],
    ];
    let sequence = 2;
    for (const [state, text] of steps) {
      push(view, commandItem({ id: 'cmd-78', state }), sequence++);
      await waitFor(() => expect(screen.getByTestId('command-status').dataset['state']).toBe(state));
      expect(screen.getByTestId('command-status').textContent).toBe(text);
    }
  });

  it('UIO-U-079 failed status shows translated reason', async () => {
    const server = serverWith([available('openable.open')], 'cmd-79');
    const view = await renderDevice(server);
    act(() => view.live.emitSnapshot('commands', [], 1));
    fireEvent.click(screen.getByTestId('command-button'));
    await waitFor(() => expect(sent(server)).toHaveLength(1));
    push(
      view,
      commandItem({
        id: 'cmd-79',
        state: 'failed',
        failure: { category: 'deviceOffline', messageKey: 'errors.unknown.code', args: {}, vendorCode: null },
      }),
      2,
    );
    // No text for the failure's own key: its category is named instead of a raw key.
    const status = await screen.findByTestId('command-status');
    await waitFor(() => expect(status.dataset['state']).toBe('failed'));
    expect(status.textContent?.replace(/[\u2068\u2069]/g, '')).toBe('Failed: Failure (deviceOffline) ✗');
    expect(status.textContent).not.toContain('⟦');
  });

  it('UIO-U-188 a failure of the runtime of the connections says what happened', async () => {
    const server = serverWith([available('openable.open')], 'cmd-188');
    const view = await renderDevice(server);
    act(() => view.live.emitSnapshot('commands', [], 1));
    fireEvent.click(screen.getByTestId('command-button'));
    await waitFor(() => expect(sent(server)).toHaveLength(1));
    const failure = {
      category: 'timeout',
      messageKey: 'packages.vendor.x.deadlineExceeded',
      args: {},
      vendorCode: null,
    };
    push(view, commandItem({ id: 'cmd-188', state: 'failed', failure }), 2);
    const status = await screen.findByTestId('command-status');
    await waitFor(() => expect(status.textContent).toContain('look at the device before you send it again'));
  });

  it('UIO-U-079 failure arguments stored as text format numbers as numbers (plural count)', () => {
    expect(numericArgs({ count: '1', zones: 'Zone 001-01', code: '0012', level: '-2.5', none: null })).toEqual({
      count: 1,
      zones: 'Zone 001-01',
      code: '0012',
      level: -2.5,
      none: null,
    });
  });

  it('UIO-U-079 refused request shows the translated error', async () => {
    const server = serverWith([available('openable.open')]);
    server.on('POST /api/v1/commands', () => problem(403, 'common.forbidden'));
    await renderDevice(server);
    fireEvent.click(screen.getByTestId('command-button'));
    const error = await screen.findByTestId('command-error');
    expect(error.textContent).not.toBe('');
    expect(error.textContent).not.toContain('⟦');
  });

  it('UIO-U-080 timed out / rejected / not verified states', async () => {
    const cases: [CommandItem['state'], string][] = [
      ['timedOut', 'Timed out ✗'],
      ['rejected', 'Rejected ✗'],
      ['unverified', 'Not verified ⚠'],
    ];
    for (const [state, text] of cases) {
      const server = serverWith([available('openable.open')], `cmd-${state}`);
      const view = await renderDevice(server);
      act(() => view.live.emitSnapshot('commands', [], 1));
      fireEvent.click(screen.getByTestId('command-button'));
      await waitFor(() => expect(sent(server)).toHaveLength(1));
      push(view, commandItem({ id: `cmd-${state}`, state }), 2);
      await waitFor(() => expect(screen.getByTestId('command-status').dataset['state']).toBe(state));
      expect(screen.getByTestId('command-status').textContent).toBe(text);
      cleanup();
    }
  });

  it('UIO-U-081 status collapses after 10 s into journal', async () => {
    const server = serverWith([available('openable.open')], 'cmd-81');
    const view = await renderDevice(server);
    act(() => view.live.emitSnapshot('commands', [], 1));
    fireEvent.click(screen.getByTestId('command-button'));
    await waitFor(() => expect(sent(server)).toHaveLength(1));
    vi.useFakeTimers();
    push(view, commandItem({ id: 'cmd-81', state: 'dispatched' }), 2);
    act(() => vi.advanceTimersByTime(statusLingerMs * 2));
    // Not ended yet: the status stays.
    expect(screen.getByTestId('command-status').dataset['state']).toBe('dispatched');
    push(view, commandItem({ id: 'cmd-81', state: 'verified' }), 3);
    act(() => vi.advanceTimersByTime(statusLingerMs - 1));
    expect(screen.getByTestId('command-status').dataset['state']).toBe('verified');
    act(() => vi.advanceTimersByTime(1));
    expect(screen.queryByTestId('command-status')).toBeNull();
    // The button is available again for the next command.
    expect((screen.getByTestId('command-button') as HTMLButtonElement).disabled).toBe(false);
  });
});

describe('command live items', () => {
  it('UIO-U-078 CommandLiveItem positional keys decode', () => {
    const at = new Date('2026-12-09T10:00:00Z');
    const raw = [
      'c1',
      null,
      null,
      'd1',
      'openable.open',
      'verified',
      'u1',
      '{"type":"user"}',
      '{"duration":{"k":"i32","v":5}}',
      'why',
      'sensitive',
      'normal',
      [at, 0],
      [at, 0],
      null,
      null,
      [at, 60],
      [at, 0],
      null,
      null,
      2,
      '{"category":"timeout","messageKey":"errors.x","args":{},"vendorCode":null}',
    ];
    const item = decodeCommandItem(raw);
    expect(item).toMatchObject({
      id: 'c1',
      deviceId: 'd1',
      command: 'openable.open',
      state: 'verified',
      arguments: { duration: { k: 'i32', v: 5 } },
      reason: 'why',
      effectiveRisk: 'sensitive',
      requestedAt: '2026-12-09T10:00:00.000Z',
      dispatchedAt: null,
      verifiedAt: '2026-12-09T10:00:00.000Z',
      attempt: 2,
      failure: { category: 'timeout' },
    });
  });
});
