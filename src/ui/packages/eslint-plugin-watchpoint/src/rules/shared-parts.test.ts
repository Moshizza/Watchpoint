import { ruleTester } from '../rule-tester.ts';
import { sharedParts } from './shared-parts.ts';

ruleTester.run('shared-parts', sharedParts, {
  valid: [
    'const a = <Button>x</Button>;',
    'const a = <div><span /></div>;',
    // A part of another library that happens to have the name.
    'const a = <Radix.button />;',
    { code: 'const a = <div><button /><input /></div>;', options: [2] },
  ],
  invalid: [
    ...['button', 'input', 'select', 'textarea', 'table', 'dialog'].map((element) => ({
      code: `const a = <${element} />;`,
      errors: [{ messageId: 'raw' as const }],
    })),
    // One more than the file is allowed: each is named, as nobody can say which is new.
    {
      code: 'const a = <div><button /><input /></div>;',
      options: [1],
      errors: [{ messageId: 'raw' }, { messageId: 'raw' }],
    },
    // The list only shrinks: what is gone must go there too.
    { code: 'const a = <div><button /></div>;', options: [2], errors: [{ messageId: 'fewer' }] },
  ],
});
