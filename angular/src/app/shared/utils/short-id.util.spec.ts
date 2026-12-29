import { describe, it, expect } from 'vitest';
import { shortId } from './short-id.util';

describe('shortId', () => {
  it('tells apart ids created in the same minute', () => {
    expect(shortId('3a25ceb7-93b4-875f-35e2-22a7440c0d71')).toBe('875F35E2');
    expect(shortId('3a25ceb7-b2fd-5758-252b-3ad6ba51e137')).toBe('5758252B');
  });

  it('is empty without an id', () => {
    expect(shortId(undefined)).toBe('');
    expect(shortId(null)).toBe('');
  });
});
