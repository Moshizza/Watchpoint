import { ruleTester } from '../rule-tester.ts';
import { sharedParts } from './shared-parts.ts';

ruleTester.run('shared-parts', sharedParts, {
  valid: [
    'const a = <Button>x</Button>;',
    'const a = <div><span /></div>;',
    // A part of another library that happens to have the name.
    'const a = <Radix.button />;',
  ],
  invalid: [
    ...['button', 'input', 'select', 'textarea', 'table', 'dialog'].map((element) => ({
      code: `const a = <${element} />;`,
      errors: [{ messageId: 'raw' as const }],
    })),
    { code: 'const a = <div><button /><input /></div>;', errors: [{ messageId: 'raw' }, { messageId: 'raw' }] },
  ],
});
