import { describe, it, expect } from 'vitest';
import { extractAbpErrorMessage, extractAbpErrorOrNull } from './abp-error.util';

describe('abp-error.util', () => {
  it('prefers nested data.detail over data.reason and message', () => {
    const err = {
      error: {
        error: {
          message: 'Generic error',
          data: { detail: 'Specific detail', reason: 'Fallback reason' },
        },
      },
    };
    expect(extractAbpErrorMessage(err, '::OperationFailed')).toBe('Specific detail');
  });

  it('prefers nested data.reason over generic message', () => {
    const err = {
      error: {
        error: {
          message: 'Generic error',
          data: { reason: 'Closed fiscal year' },
        },
      },
    };
    expect(extractAbpErrorMessage(err, '::OperationFailed')).toBe('Closed fiscal year');
  });

  it('falls back to ABP message when data fields are absent or blank', () => {
    const err = {
      error: {
        error: {
          message: 'Validation failed',
          data: { detail: '   ' },
        },
      },
    };
    expect(extractAbpErrorMessage(err, '::OperationFailed')).toBe('Validation failed');
  });

  it('falls back to top-level HTTP error.message when nested ABP error is absent', () => {
    const err = { error: { message: 'Gateway timeout' } };
    expect(extractAbpErrorMessage(err, '::OperationFailed')).toBe('Gateway timeout');
  });

  it('returns fallback when error payload has no message', () => {
    expect(extractAbpErrorMessage(null, '::OperationFailed')).toBe('::OperationFailed');
    expect(extractAbpErrorMessage({}, '::FailedToLoad')).toBe('::FailedToLoad');
    expect(extractAbpErrorOrNull({ error: {} })).toBeNull();
  });
});
