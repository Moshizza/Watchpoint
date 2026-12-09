/**
 * A decimal number with the semantics of .NET `System.Decimal` (spec EXP §4.3, §8): a 96-bit integer mantissa and a
 * scale of 0 to 28 decimal places. Results keep the scale .NET gives them (`1.10 + 2.2 = 3.30`) and are rounded the
 * way .NET rounds them (half to even), so both implementations print the same digits.
 */

const MAX_MANTISSA = (1n << 96n) - 1n;
const MAX_SCALE = 28;
const TEN = 10n;

/** Thrown when a result does not fit a decimal (.NET `OverflowException`). */
export class DecimalOverflowError extends Error {
  constructor() {
    super('Value was either too large or too small for a Decimal.');
    this.name = 'DecimalOverflowError';
  }
}

/** Thrown on division by zero (.NET `DivideByZeroException`). */
export class DecimalDivideByZeroError extends Error {
  constructor() {
    super('Attempted to divide by zero.');
    this.name = 'DecimalDivideByZeroError';
  }
}

function pow10(n: number): bigint {
  return TEN ** BigInt(n);
}

function abs(v: bigint): bigint {
  return v < 0n ? -v : v;
}

/** `value / divisor` rounded half to even (`value` may be negative, `divisor` > 0). */
function divRoundHalfEven(value: bigint, divisor: bigint): bigint {
  const negative = value < 0n;
  const magnitude = abs(value);
  let q = magnitude / divisor;
  const r = magnitude % divisor;
  const twice = r * 2n;
  if (twice > divisor || (twice === divisor && q % 2n === 1n)) {
    q += 1n;
  }
  return negative ? -q : q;
}

/** `value / divisor` rounded half away from zero (`divisor` > 0). */
function divRoundAway(value: bigint, divisor: bigint): bigint {
  const negative = value < 0n;
  const magnitude = abs(value);
  let q = magnitude / divisor;
  if ((magnitude % divisor) * 2n >= divisor) {
    q += 1n;
  }
  return negative ? -q : q;
}

export class Decimal {
  /** The signed mantissa: the value is `mantissa / 10^scale`. */
  readonly mantissa: bigint;
  /** Decimal places, 0 to 28. */
  readonly scale: number;

  private constructor(mantissa: bigint, scale: number) {
    this.mantissa = mantissa;
    this.scale = scale;
  }

  static readonly zero = new Decimal(0n, 0);

  /**
   * The decimal closest to `value / 10^scale` that fits: the scale is lowered (rounding half to even) until the mantissa
   * fits in 96 bits and the scale is at most 28. Throws {@link DecimalOverflowError} when even scale 0 does not fit.
   */
  static fit(value: bigint, scale: number): Decimal {
    let m = value;
    let s = scale;
    if (s > MAX_SCALE) {
      m = divRoundHalfEven(m, pow10(s - MAX_SCALE));
      s = MAX_SCALE;
    }
    while (abs(m) > MAX_MANTISSA) {
      if (s === 0) {
        throw new DecimalOverflowError();
      }
      // Lower the scale in one step from the exact value, so rounding happens once.
      let k = 1;
      while (k < s && abs(value) / pow10(scale - s + k) > MAX_MANTISSA) {
        k++;
      }
      s -= k;
      m = divRoundHalfEven(value, pow10(scale - s));
    }
    return Decimal.exact(m, s);
  }

  /** A decimal from a mantissa and scale known to fit. */
  static exact(mantissa: bigint, scale: number): Decimal {
    return new Decimal(mantissa, scale);
  }

  static fromInt(value: bigint): Decimal {
    return new Decimal(value, 0);
  }

  /**
   * Parses digits with an optional decimal point (.NET `decimal.TryParse` with `AllowDecimalPoint`, or `None` when
   * `allowPoint` is false): no sign, no spaces, no exponent. Returns undefined when the text is not a number or overflows.
   */
  static tryParse(text: string, allowPoint = true): Decimal | undefined {
    const match = allowPoint ? /^([0-9]*)(?:\.([0-9]*))?$/.exec(text) : /^([0-9]+)()$/.exec(text);
    if (match === null) {
      return undefined;
    }
    const intPart = match[1] ?? '';
    const fraction = match[2] ?? '';
    if (intPart.length + fraction.length === 0) {
      return undefined;
    }
    try {
      return Decimal.fit(BigInt((intPart || '0') + fraction), fraction.length);
    } catch (e) {
      if (e instanceof DecimalOverflowError) {
        return undefined;
      }
      throw e;
    }
  }

  get isZero(): boolean {
    return this.mantissa === 0n;
  }

  get isNegative(): boolean {
    return this.mantissa < 0n;
  }

  /** The value at a larger scale (exact). */
  private at(scale: number): bigint {
    return this.mantissa * pow10(scale - this.scale);
  }

  add(other: Decimal): Decimal {
    const s = Math.max(this.scale, other.scale);
    return Decimal.fit(this.at(s) + other.at(s), s);
  }

  sub(other: Decimal): Decimal {
    return this.add(other.neg());
  }

  mul(other: Decimal): Decimal {
    return Decimal.fit(this.mantissa * other.mantissa, this.scale + other.scale);
  }

  /** Division as .NET does it: exact at the smallest scale that holds the quotient, else rounded at the largest scale that fits. */
  div(other: Decimal): Decimal {
    if (other.isZero) {
      throw new DecimalDivideByZeroError();
    }
    const negative = this.isNegative !== other.isNegative;
    const dividend = abs(this.mantissa);
    const divisor = abs(other.mantissa);
    const base = this.scale - other.scale;
    let fitting: { q: bigint; r: bigint; s: number } | undefined;
    for (let k = 0; base + k <= MAX_SCALE; k++) {
      const scaled = dividend * pow10(k);
      const q = scaled / divisor;
      const r = scaled % divisor;
      if (q > MAX_MANTISSA) {
        break;
      }
      const s = base + k;
      if (r === 0n) {
        return Decimal.signed(Decimal.unscale(q, s), negative);
      }
      fitting = { q, r, s };
    }
    if (fitting === undefined) {
      throw new DecimalOverflowError();
    }
    let { q } = fitting;
    const twice = fitting.r * 2n;
    if (twice > divisor || (twice === divisor && q % 2n === 1n)) {
      q += 1n;
    }
    if (q === 0n) {
      // .NET gives a plain 0 when an inexact quotient rounds to nothing.
      return Decimal.zero;
    }
    if (q > MAX_MANTISSA) {
      if (fitting.s <= 0) {
        throw new DecimalOverflowError();
      }
      return Decimal.signed(Decimal.fit(q, fitting.s), negative);
    }
    return Decimal.signed(Decimal.unscale(q, fitting.s), negative);
  }

  /** Remainder with the sign of the dividend, at the larger of the two scales (exact). */
  mod(other: Decimal): Decimal {
    if (other.isZero) {
      throw new DecimalDivideByZeroError();
    }
    const s = Math.max(this.scale, other.scale);
    const a = this.at(s);
    const b = other.at(s);
    return Decimal.exact(a % b, s);
  }

  neg(): Decimal {
    return new Decimal(-this.mantissa, this.scale);
  }

  abs(): Decimal {
    return this.isNegative ? this.neg() : this;
  }

  compare(other: Decimal): number {
    const s = Math.max(this.scale, other.scale);
    const a = this.at(s);
    const b = other.at(s);
    return a < b ? -1 : a > b ? 1 : 0;
  }

  equals(other: Decimal): boolean {
    return this.compare(other) === 0;
  }

  /** The integer part (toward zero). */
  truncate(): bigint {
    return this.mantissa / pow10(this.scale);
  }

  /** `Math.Round(d, digits, MidpointRounding.AwayFromZero)`; digits must be 0 to 28. */
  roundAwayFromZero(digits: number): Decimal {
    if (digits < 0 || digits > MAX_SCALE) {
      throw new RangeError('digits');
    }
    if (this.scale <= digits) {
      return this;
    }
    return Decimal.exact(divRoundAway(this.mantissa, pow10(this.scale - digits)), digits);
  }

  /** Invariant culture text, as .NET prints it: the scale's digits, no sign on zero. */
  toString(): string {
    const digits = abs(this.mantissa)
      .toString()
      .padStart(this.scale + 1, '0');
    const text =
      this.scale === 0
        ? digits
        : `${digits.slice(0, digits.length - this.scale)}.${digits.slice(digits.length - this.scale)}`;
    return this.isNegative ? `-${text}` : text;
  }

  private static unscale(q: bigint, s: number): Decimal {
    if (s >= 0) {
      return Decimal.exact(q, s);
    }
    const m = q * pow10(-s);
    if (m > MAX_MANTISSA) {
      throw new DecimalOverflowError();
    }
    return Decimal.exact(m, 0);
  }

  private static signed(d: Decimal, negative: boolean): Decimal {
    return negative ? d.neg() : d;
  }
}

/** 64-bit integers with .NET semantics: wrap-around on `+ - *`, errors where .NET throws. */
export const Int64 = {
  min: -(1n << 63n),
  max: (1n << 63n) - 1n,
  wrap(value: bigint): bigint {
    return BigInt.asIntN(64, value);
  },
  /** `long.TryParse(text, NumberStyles.None)`: digits only. */
  tryParse(text: string): bigint | undefined {
    if (!/^[0-9]+$/.test(text)) {
      return undefined;
    }
    const v = BigInt(text);
    return v > Int64.max ? undefined : v;
  },
};
