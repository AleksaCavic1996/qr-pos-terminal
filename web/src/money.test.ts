import { describe, expect, it } from 'vitest';
import { formatAmount, normalizeAmount } from './money';

describe('normalizeAmount', () => {
  it.each([
    ['450', '450.00'],
    ['450,5', '450.50'],
    ['450.50', '450.50'],
    ['1.250,00', '1250.00'],
    [' 12 ', '12.00'],
    ['007', '7.00'],
    ['0,01', '0.01'],
  ])('%s -> %s', (input, expected) => {
    expect(normalizeAmount(input)).toBe(expected);
  });

  it.each(['', '0', '0,00', 'abc', '-5', '1,234', '1,2,3', '12e3', '1234567890'])('rejects %j', (input) => {
    expect(normalizeAmount(input)).toBeNull();
  });
});

describe('formatAmount', () => {
  it.each([
    ['450.00', '450,00'],
    ['1250.50', '1.250,50'],
    ['1000000.00', '1.000.000,00'],
    ['0.01', '0,01'],
  ])('%s -> %s', (input, expected) => {
    expect(formatAmount(input)).toBe(expected);
  });
});
