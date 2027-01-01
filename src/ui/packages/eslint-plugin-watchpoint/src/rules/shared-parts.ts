import { AST_NODE_TYPES, type TSESTree } from '@typescript-eslint/utils';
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

type Options = [allowed: number];

export const sharedParts = createRule<Options, 'raw' | 'fewer'>({
  name: 'shared-parts',
  meta: {
    type: 'problem',
    docs: {
      description:
        'Forbid hand-made controls: they do not follow the skins, the focus ring and the sizes of the product.',
    },
    messages: {
      raw: 'Do not write <{{element}}> here: use {{parts}} of @watchpoint/ui (its README says which when).',
      fewer:
        'This file has {{count}} hand-made controls, raw-controls.json still allows {{allowed}}: lower the number there (0: remove the line).',
    },
    schema: [{ type: 'integer', minimum: 0 }],
  },
  defaultOptions: [0],
  create(context, [allowed]) {
    const found: { node: TSESTree.JSXOpeningElement; element: string }[] = [];
    return {
      JSXOpeningElement(node) {
        if (node.name.type === AST_NODE_TYPES.JSXIdentifier && Object.hasOwn(parts, node.name.name)) {
          found.push({ node, element: node.name.name });
        }
      },
      'Program:exit'(program) {
        if (found.length > allowed) {
          for (const { node, element } of found) {
            context.report({ node, messageId: 'raw', data: { element, parts: parts[element] ?? '' } });
          }
        } else if (found.length < allowed) {
          context.report({ node: program, messageId: 'fewer', data: { count: found.length, allowed } });
        }
      },
    };
  },
});
