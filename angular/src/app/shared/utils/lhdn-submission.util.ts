import type { ToasterService } from '@abp/ng.theme.shared';
import type { EInvoiceSubmissionDto } from '../../proxy/einvoice/models';

/** LHDN has the document but has not decided on it yet; QR code and long ID only come with the decision. */
const AWAITING_VALIDATION = ['Pending', 'Submitted', 'Accepted', 'InProgress', 'In Progress'];

export function isAwaitingLhdnValidation(status: string | null | undefined): boolean {
  return AWAITING_VALIDATION.includes(status ?? '');
}

/**
 * Tells the user what became of a submission. The call succeeds even when LHDN refuses the document or cannot
 * be reached, so the outcome is in the status, not in the HTTP result.
 */
export function notifyLhdnSubmission(
  toaster: ToasterService,
  submission: Partial<EInvoiceSubmissionDto> | null | undefined,
): void {
  const status = submission?.status;
  if (!status || status === 'NotSubmitted') {
    toaster.warn('::LhdnSubmissionSkipped');
  } else if (status === 'Valid') {
    toaster.success('::LhdnSubmissionValidated');
  } else if (isAwaitingLhdnValidation(status)) {
    toaster.info('::LhdnSubmissionAwaitingValidation');
  } else {
    toaster.error(submission?.reason || '::LhdnSubmissionFailed');
  }
}
