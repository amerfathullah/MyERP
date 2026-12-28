import { describe, expect, it, vi } from 'vitest';
import { isAwaitingLhdnValidation, notifyLhdnSubmission } from './lhdn-submission.util';

describe('LHDN submission outcome', () => {
  const notify = (submission: any) => {
    const toaster = { success: vi.fn(), info: vi.fn(), warn: vi.fn(), error: vi.fn() };
    notifyLhdnSubmission(toaster as any, submission);
    return Object.entries(toaster).flatMap(([kind, fn]) => fn.mock.calls.map(c => [kind, c[0]]));
  };

  it('claims success only once LHDN validated the document', () => {
    expect(notify({ status: 'Valid' })).toEqual([['success', '::LhdnSubmissionValidated']]);
    for (const status of ['Submitted', 'Pending', 'InProgress']) {
      expect(isAwaitingLhdnValidation(status)).toBe(true);
      expect(notify({ status })).toEqual([['info', '::LhdnSubmissionAwaitingValidation']]);
    }
  });

  it('shows why LHDN refused the document or could not be reached', () => {
    expect(notify({ status: 'Invalid', reason: 'Buyer TIN mismatch' })).toEqual([['error', 'Buyer TIN mismatch']]);
    expect(notify({ status: 'Failed' })).toEqual([['error', '::LhdnSubmissionFailed']]);
    expect(notify(null)).toEqual([['warn', '::LhdnSubmissionSkipped']]);
  });
});
