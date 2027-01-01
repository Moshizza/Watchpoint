import {
  Badge,
  Button,
  Card,
  Checkbox,
  ColorInput,
  ConfirmDialog,
  DateTimeInput,
  Dialog,
  DurationInput,
  Empty,
  EntityPicker,
  ErrorView,
  Field,
  FileInput,
  IconButton,
  ListBox,
  Loading,
  LocalizedNameInput,
  Menu,
  MenuItem,
  MenuSeparator,
  Message,
  type OverallState,
  PasswordInput,
  PictureRadio,
  Popover,
  PriorityBadge,
  type PriorityBand,
  RadioGroup,
  Segmented,
  Select,
  Slider,
  skinLabel,
  type SkinName,
  STATE_ICONS,
  StateBadge,
  StateDot,
  Switch,
  Tab,
  Table,
  TabList,
  TabPanel,
  Tabs,
  TextArea,
  TextInput,
} from '@watchpoint/ui';
import { Copy, List, Map, MapPin, Pencil, Pin, Plus, Save, Search, SlidersHorizontal, Trash2 } from 'lucide-react';
import { type ReactNode, useState } from 'react';
import type { Texts } from './texts.ts';

const states = Object.keys(STATE_ICONS) as OverallState[];
const bands: PriorityBand[] = ['critical', 'high', 'medium', 'low', 'info'];

interface PartProps {
  t: Texts;
}

function Row({ children }: { children: ReactNode }) {
  return <div className="flex flex-wrap items-center gap-3">{children}</div>;
}

function Buttons({ t }: PartProps) {
  const [pinned, setPinned] = useState(true);
  return (
    <Card title={t.buttons}>
      <Row>
        <Button variant="primary" icon={<Save aria-hidden="true" />}>
          {t.save}
        </Button>
        <Button>{t.details}</Button>
        <Button variant="quiet">{t.cancel}</Button>
        <Button aria-pressed={pinned} icon={<Pin aria-hidden="true" />} onClick={() => setPinned(!pinned)}>
          {t.pressed}
        </Button>
        <Button variant="primary" busy>
          {t.busy}
        </Button>
        <Button disabled>{t.disabled}</Button>
      </Row>
      <Row>
        <Button size="sm" variant="primary">
          {t.small}
        </Button>
        <Button size="sm">{t.small}</Button>
        <IconButton label={t.edit}>
          <Pencil aria-hidden="true" />
        </IconButton>
        <IconButton label={t.remove} size="sm" variant="quiet">
          <Trash2 aria-hidden="true" />
        </IconButton>
      </Row>
    </Card>
  );
}

function Fields({ t }: PartProps) {
  const [moment, setMoment] = useState(new Date('2026-05-04T10:41:00Z'));
  const [duration, setDuration] = useState('PT1H30M');
  const [name, setName] = useState({ default: t.nameValue });
  const [place, setPlace] = useState('b');
  return (
    <Card title={t.fields}>
      <div className="grid gap-4 sm:grid-cols-2">
        <Field label={t.name} hint={t.nameHint} required>
          <TextInput defaultValue={t.nameValue} />
        </Field>
        <Field label={t.openTime} error={t.openTimeError}>
          <TextInput type="number" defaultValue="0" after={<span className="pe-1.5">{t.seconds}</span>} />
        </Field>
        <Field label={t.search}>
          <TextInput type="search" placeholder={t.search} before={<Search aria-hidden="true" />} />
        </Field>
        <Field label={t.password}>
          <PasswordInput defaultValue="secret" />
        </Field>
        <Field label={t.door}>
          <Select>
            {t.doors.map((door) => (
              <option key={door}>{door}</option>
            ))}
          </Select>
        </Field>
        <Field label={t.disabled}>
          <TextInput disabled defaultValue={t.nameValue} />
        </Field>
        <Field label={t.description} className="sm:col-span-2">
          <TextArea defaultValue={t.descriptionValue} />
        </Field>
        <Field label={t.from}>
          <DateTimeInput value={moment} onChange={setMoment} />
        </Field>
        <Field label={t.openTime}>
          <DurationInput value={duration} onChange={setDuration} />
        </Field>
        <LocalizedNameInput value={name} onChange={setName} />
        <Field label={t.table}>
          <EntityPicker
            entities={t.places.map((label, index) => ({ id: 'abcd'.charAt(index), name: label, kind: 'location' }))}
            value={place}
            onChange={setPlace}
          />
        </Field>
        <Field label={t.sound}>
          <Slider min={0} max={10} defaultValue={6} />
        </Field>
        <Field label={t.colour}>
          <ColorInput defaultValue="#2f7a47" />
        </Field>
        <Field label={t.someDoors}>
          <ListBox rows={3} defaultValue={['1']}>
            {t.places.map((place, index) => (
              <option key={place} value={index}>
                {place}
              </option>
            ))}
          </ListBox>
        </Field>
        <Field label={t.file}>
          <FileInput />
        </Field>
      </div>
    </Card>
  );
}

function Choices({ t }: PartProps) {
  const [view, setView] = useState('0');
  const [who, setWho] = useState('1');
  const numbered = (labels: string[]) => labels.map((label, index) => ({ value: String(index), label }));
  const icons = [
    <List key="list" aria-hidden="true" />,
    <Map key="map" aria-hidden="true" />,
    <MapPin key="pin" aria-hidden="true" />,
  ];
  return (
    <Card title={t.choices}>
      <div className="grid items-start gap-4 sm:grid-cols-2">
        <div className="flex flex-col items-start gap-1">
          <Checkbox defaultChecked>{t.close}</Checkbox>
          <Checkbox hint={t.reportHint}>{t.report}</Checkbox>
          <Checkbox indeterminate>{t.someDoors}</Checkbox>
          <Checkbox disabled defaultChecked>
            {t.disabled}
          </Checkbox>
          <Switch defaultChecked>{t.ruleOn}</Switch>
          <Switch>{t.sound}</Switch>
        </div>
        <RadioGroup label={t.who} value={who} onChange={setWho} options={numbered(t.whoOptions)} />
      </div>
      <Row>
        <Segmented
          label={t.view}
          value={view}
          onChange={setView}
          options={numbered(t.views).map((option, index) => ({ ...option, icon: icons[index] }))}
        />
        {numbered(t.places.slice(0, 3)).map(({ value, label }, index) => (
          <PictureRadio key={value} name="picture" label={label} defaultChecked={index === 1}>
            {icons[index]}
          </PictureRadio>
        ))}
      </Row>
      <Tabs defaultValue="0">
        <TabList label={t.title}>
          {t.tabs.map((tab, index) => (
            <Tab key={tab} value={String(index)}>
              {tab}
            </Tab>
          ))}
        </TabList>
        {t.tabs.map((tab, index) => (
          <TabPanel key={tab} value={String(index)}>
            {t.tabText}
          </TabPanel>
        ))}
      </Tabs>
    </Card>
  );
}

function AllSigns() {
  return (
    <>
      <Row>
        {states.map((state) => (
          <StateBadge key={state} state={state} />
        ))}
      </Row>
      <Row>
        {states.map((state) => (
          <StateDot key={state} state={state} />
        ))}
        {bands.map((band) => (
          <PriorityBadge key={band} band={band} />
        ))}
      </Row>
    </>
  );
}

function Signs({ t }: PartProps) {
  return (
    <Card title={t.signs} actions={<Badge>{t.doorsWatched}</Badge>}>
      <AllSigns />
      {/* Without colour each must still be told apart: some people see no red, and some screens no colour. */}
      <div className="flex flex-col gap-4 grayscale">
        <AllSigns />
      </div>
      <Table aria-label={t.table}>
        <thead>
          <tr>
            {t.tableHead.map((head, index) => (
              <th key={head} scope="col" className={index === 3 ? 'text-end' : ''}>
                {head}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {t.places.map((place, index) => (
            <tr key={place} aria-selected={index === 1}>
              <td className="font-semibold">{place}</td>
              <td>
                <StateBadge state={states[index] ?? 'normal'} />
              </td>
              <td>
                <PriorityBadge band={bands[index] ?? 'info'} />
              </td>
              <td className="text-end">{`10:4${String(index)}:05`}</td>
            </tr>
          ))}
        </tbody>
      </Table>
    </Card>
  );
}

function Messages({ t }: PartProps) {
  return (
    <Card title={t.messages}>
      <Message onClose={() => undefined}>{t.info}</Message>
      <Message tone="success">{t.success}</Message>
      <Message tone="warning">{t.warning}</Message>
      <Message tone="error" title={t.error} actions={<Button size="sm">{t.again}</Button>}>
        {t.errorText}
      </Message>
      <ErrorView message={t.errorText} traceId="4bf92f3577b34da6" />
      <Empty
        icon={<MapPin />}
        title={t.empty}
        actions={
          <Button variant="primary" icon={<Plus aria-hidden="true" />}>
            {t.add}
          </Button>
        }
      >
        {t.emptyText}
      </Empty>
      <Loading />
    </Card>
  );
}

/** What opens over a page. `part=menu`, `popover`, `dialog` or `confirm` has that one open from the start, for its picture. */
function Popups({ t, part }: PartProps & { part: string }) {
  const [open, setOpen] = useState(part);
  const toggle = (name: string) => (next: boolean) => setOpen(next ? name : '');
  return (
    <Card title={t.popups}>
      <Row>
        <Popover
          label={t.filter}
          open={open === 'popover'}
          onOpenChange={toggle('popover')}
          trigger={<Button icon={<SlidersHorizontal aria-hidden="true" />}>{t.filter}</Button>}
        >
          <div className="flex w-64 flex-col gap-3">
            <Field label={t.door}>
              <Select>
                <option>{t.doors[0]}</option>
              </Select>
            </Field>
            <Checkbox defaultChecked>{t.ruleOn}</Checkbox>
          </div>
        </Popover>
        <Menu align="start" open={open === 'menu'} onOpenChange={toggle('menu')} trigger={<Button>{t.more}</Button>}>
          <MenuItem icon={<Pencil aria-hidden="true" />}>{t.edit}</MenuItem>
          <MenuItem icon={<Copy aria-hidden="true" />} disabled>
            {t.disabled}
          </MenuItem>
          <MenuSeparator />
          <MenuItem icon={<Trash2 aria-hidden="true" />} onSelect={() => setOpen('confirm')}>
            {t.remove}
          </MenuItem>
        </Menu>
        <Button onClick={() => setOpen('dialog')}>{t.form}</Button>
      </Row>
      {open === 'dialog' && (
        <Dialog
          title={t.form}
          onClose={() => setOpen('')}
          footer={
            <>
              <Button onClick={() => setOpen('')}>{t.cancel}</Button>
              <Button variant="primary" onClick={() => setOpen('')}>
                {t.save}
              </Button>
            </>
          }
        >
          <Field label={t.name}>
            <TextInput />
          </Field>
        </Dialog>
      )}
      <ConfirmDialog
        open={open === 'confirm'}
        onOpenChange={toggle('confirm')}
        onConfirm={() => undefined}
        title={t.question}
        description={t.questionText}
        confirmLabel={t.remove}
        cancelLabel={t.cancel}
        isDestructive
      />
    </Card>
  );
}

export function Showcase({
  t,
  part,
  look,
}: PartProps & { part: string; look: { skin: SkinName; theme: string; culture: string } }) {
  const popup = ['popups', 'popover', 'menu', 'dialog', 'confirm'].includes(part);
  return (
    <main className="mx-auto flex max-w-5xl flex-col gap-4 p-4">
      <h1 data-page-title tabIndex={-1} className="text-2xl font-bold">
        {t.title} · {skinLabel(look.skin, look.culture)}
      </h1>
      {popup ? (
        <Popups t={t} part={part} />
      ) : (
        <>
          <Buttons t={t} />
          <Fields t={t} />
          <Choices t={t} />
          <Signs t={t} />
          <Messages t={t} />
          <Popups t={t} part="" />
        </>
      )}
    </main>
  );
}
