import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ApprovalInboxComponent } from './approval-inbox.component';
import { ApprovalWorkflowService } from '../../proxy/workflow/approval-workflow.service';

describe('ApprovalInboxComponent', () => {
  it('surfaces error toasts when loading, approving, or rejecting pending approvals fails', () => {
    const serviceMock = {
      getPendingApprovals: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Inbox load failed' } } }))),
      approve: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Approve failed' } } }))),
      reject: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Reject failed' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ApprovalWorkflowService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ApprovalInboxComponent());
    comp.ngOnInit();
    expect(comp.loading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Inbox load failed');

    comp.approve({ id: 'req-1' } as any);
    expect(toasterMock.error).toHaveBeenCalledWith('Approve failed');

    comp.reject({ id: 'req-1' } as any);
    expect(toasterMock.error).toHaveBeenCalledWith('Reject failed');
  });

  it('prefers nested ABP data.detail and data.reason over generic message', () => {
    const serviceMock = {
      getPendingApprovals: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { reason: 'Approver role revoked' }, message: 'Failed' } } }))
      ),
      approve: vi.fn(),
      reject: vi.fn(),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ApprovalWorkflowService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ApprovalInboxComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Approver role revoked');
  });
});
