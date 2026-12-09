import { describe, expect, it } from 'vitest';
import { Decimal, DecimalDivideByZeroError, DecimalOverflowError, Int64 } from './decimal.ts';

const d = (text: string): Decimal => {
  const negative = text.startsWith('-');
  const value = Decimal.tryParse(negative ? text.slice(1) : text);
  if (value === undefined) {
    throw new Error(`bad decimal ${text}`);
  }
  return negative ? value.neg() : value;
};
const MAX = '79228162514264337593543950335';

describe('decimal (System.Decimal semantics)', () => {
  it('EXP-U-051 adds, multiplies and keeps the scale like .NET', () => {
    expect(d('1.10').add(d('2.2')).toString()).toBe('3.30');
    expect(d('1.0').mul(d('1.0')).toString()).toBe('1.00');
    expect(d('0.000000000000001').mul(d('0.000000000000001')).toString()).toBe('0.0000000000000000000000000000');
    expect(d('-1.5').add(d('1.5')).toString()).toBe('0.0');
    expect(d(MAX).sub(d('0.5')).toString()).toBe('79228162514264337593543950334');
    expect(() => d(MAX).add(d('0.5'))).toThrow(DecimalOverflowError);
  });

  it('EXP-U-051 divides like .NET', () => {
    const cases: [string, string, string][] = [
      ['1', '3', '0.3333333333333333333333333333'],
      ['2', '3', '0.6666666666666666666666666667'],
      ['10', '3', '3.3333333333333333333333333333'],
      ['100', '3', '33.333333333333333333333333333'],
      ['4.00', '2', '2.00'],
      ['0.0', '0.5', '0'],
      ['1', '0.5', '2'],
      ['10', '0.5', '20'],
      ['0.0000000000000000000000000001', '3', '0'],
      ['0.0000000000000000000000000005', '10', '0'],
      ['1', MAX, '0'],
      ['0.00', '5', '0.00'],
    ];
    for (const [a, b, expected] of cases) {
      expect(d(a).div(d(b)).toString(), `${a}/${b}`).toBe(expected);
    }
    expect(() => d('1').div(d('0.0'))).toThrow(DecimalDivideByZeroError);
  });

  it('EXP-U-051 remainder, parse rounding, rounding and integers like .NET', () => {
    expect(d('-5.5').mod(d('2')).toString()).toBe('-1.5');
    expect(d('6.0').mod(d('2')).toString()).toBe('0.0');
    expect(d('7.92281625142643375935439503355').toString()).toBe('7.922816251426433759354395034');
    expect(d('021.50').toString()).toBe('21.50');
    expect(Decimal.tryParse('79228162514264337593543950336')).toBeUndefined();
    expect(d('2.5').roundAwayFromZero(0).toString()).toBe('3');
    expect(d('-2.45').roundAwayFromZero(1).toString()).toBe('-2.5');
    expect(() => d('1').roundAwayFromZero(29)).toThrow(RangeError);
    expect(d('-0.0').neg().toString()).toBe('0.0');
    expect(d('-7.9').truncate()).toBe(-7n);
    expect(Int64.wrap(Int64.max + 1n)).toBe(Int64.min);
    expect(Int64.tryParse('9223372036854775808')).toBeUndefined();
  });
});
