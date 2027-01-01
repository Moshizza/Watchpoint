# @watchpoint/ui

The look of Watchpoint: four skins, and one set of parts that every page is made of. See all of it on one page:
`pnpm --filter @watchpoint/showcase dev`, then <http://localhost:5176/?skin=ocean&theme=light&culture=ar>.

## Which part when

| You need                                         | Take                                                                                                                                      | Not                                                  |
| ------------------------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------- |
| Something happens on a click                     | `Button`; the one main thing of a view `variant="primary"`, what is seldom needed `quiet`; `IconButton` where there is no room for a word | a red or yellow button: these colours are for states |
| A link that looks like a button                  | `className={buttonStyle({ variant })}` on the link                                                                                        | a button that navigates                              |
| A label, hint and error of a control             | `Field` around it                                                                                                                         | a `<label>` of your own                              |
| Text, number, date, search                       | `TextInput` with `type`, `before`, `after`; `PasswordInput`, `TextArea`, `DateTimeInput`, `DurationInput`, `LocalizedNameInput`           |                                                      |
| A file, a colour, a value that is about right    | `FileInput`, `ColorInput`, `Slider`                                                                                                       |                                                      |
| An entry of a list one goes somewhere with       | `NavButton`; on a link `className={navItem()}`                                                                                            |                                                      |
| A button inside something with a look of its own | `BareButton`                                                                                                                              | `Button` with everything taken off                   |
| One of many                                      | `Select`; `EntityPicker` where one must search                                                                                            | `RadioGroup` with more than about six                |
| One of a few that need words                     | `RadioGroup`                                                                                                                              |                                                      |
| One of many pictures                             | `PictureRadio`, one for each, with its word as `label`                                                                                    |                                                      |
| Some of a list that stays open                   | `ListBox`                                                                                                                                 |                                                      |
| One of two to four short words, at once          | `Segmented`                                                                                                                               | `Tabs`: these are parts of a page                    |
| Yes or no, saved later                           | `Checkbox`                                                                                                                                |                                                      |
| On or off, at once                               | `Switch`                                                                                                                                  |                                                      |
| Parts of one page                                | `Tabs`, `TabList`, `Tab`, `TabPanel`                                                                                                      |                                                      |
| Rows and columns                                 | `Table`; `DataGrid` for long lists, sorting and selection                                                                                 |                                                      |
| An area with a title                             | `Card`                                                                                                                                    |                                                      |
| The state of a device                            | `StateBadge`; `StateDot` only beside a word                                                                                               | a colour alone                                       |
| The priority of an alarm                         | `PriorityBadge`                                                                                                                           | a colour alone                                       |
| A count or a kind                                | `Badge`                                                                                                                                   |                                                      |
| Something to know, in its place                  | `Message` with a `tone`; `ErrorView` for an answer of the server                                                                          |                                                      |
| Something that has just happened                 | `ProblemToast`: it goes by itself                                                                                                         | what must be read                                    |
| Nothing to show, or not yet                      | `Empty`, `Loading`                                                                                                                        | an empty page                                        |
| A form or a question first                       | `Dialog`; `ConfirmDialog` for yes or no, `isDestructive` when something is lost                                                           |                                                      |
| Things to do at a button                         | `Menu` with `MenuItem`                                                                                                                    |                                                      |
| Anything else at a button                        | `Popover`                                                                                                                                 |                                                      |
| A word on what a sign means                      | `Tooltip`; `IconButton` has one                                                                                                           | the only place where something is said               |
| A text somebody copies (a code, a password)      | `CopyText`: where the browser allows no copying it selects the text and says so; `copyText` where the text is not shown                   | `navigator.clipboard` of your own                    |

`Menu` and `Popover` over live video or a plan: `solid`, because a see-through area over moving pictures costs too much.

The lint rule `wp/shared-parts` refuses `<button>`, `<input>`, `<select>`, `<textarea>`, `<table>` and `<dialog>` outside this package.
`src/ui/raw-controls.json` lists the files that still have some, with how many. The number only goes down.

## Colours

Only the class names of the preset (`bg-wp-surface`, `text-wp-text-muted`, `text-wp-state-alarm-fg`…, spec UIC §9.1). Red, orange and yellow
belong to states and priorities. A state always has a sign and a word beside its colour.

## How to add a skin

1. Copy a skin in `src/skins.json`, give it a name in `en`, `fr` and `ar`, and change its values. That is all: no code, no style sheet.
2. `npx vitest run packages/ui` (in `src/ui`) says which colours cannot be read, on which ground.
3. A new font: its package in `package.json`, its `@font-face` in `src/skins.css`, its licence in `THIRD-PARTY-NOTICES.md`.
4. Look at it in the showcase, dark and light, then make its pictures: `pnpm --filter @watchpoint/showcase pictures --update-snapshots`.

A skin never changes the colours of states, the arrangement or what a sign means. If a skin seems to need code, a variable is missing.
