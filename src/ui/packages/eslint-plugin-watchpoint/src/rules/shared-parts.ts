import { AST_NODE_TYPES } from '@typescript-eslint/utils';
import { createRule } from '../create-rule.ts';

/** What to take from `@watchpoint/ui` instead of the element. */
const parts: Readonly<Record<string, string>> = {
  button: 'Button, IconButton, Segmented, Tab or MenuItem',
  input: 'TextInput, PasswordInput, FileInput, ColorInput, Slider, Checkbox, Radio or Switch',
  select: 'Select',
  textarea: 'TextArea',
  table: 'Table or DataGrid',
  dialog: 'Dialog or ConfirmDialog',
};

export const sharedParts = createRule<[], 'raw'>({
  name: 'shared-parts',
  meta: {
    type: 'problem',
    docs: {
      description:
        'Forbid hand-made controls: they do not follow the skins, the focus ring and the sizes of the product.',
    },
    messages: {
      raw: 'Do not write <{{element}}> here: use {{parts}} of @watchpoint/ui (its README says which when).',
    },
    schema: [],
  },
  defaultOptions: [],
  create(context) {
    return {
      JSXOpeningElement(node) {
        if (node.name.type === AST_NODE_TYPES.JSXIdentifier && Object.hasOwn(parts, node.name.name)) {
          const element = node.name.name;
          context.report({ node, messageId: 'raw', data: { element, parts: parts[element] ?? '' } });
        }
      },
    };
  },
});
