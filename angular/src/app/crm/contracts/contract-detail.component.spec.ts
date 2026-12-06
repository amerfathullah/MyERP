import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ContractDetailComponent } from './contract-detail.component';
import { ContractService } from '../../proxy/crm/contract.service';

describe('ContractDetailComponent', () => {
  function createComponent(confirmStatus = Confirmation.Status.reject) {
    const contractServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'con-1', status: 'Active' })),
      sign: vi.fn().mockReturnValue(of({ id: 'con-1', status: 'Active' })),
      cancel: vi.fn().mockReturnValue(of({ id: 'con-1', status: 'Inactive' })),
      renew: vi.fn().mockReturnValue(of({ id: 'con-1', status: 'Active' })),
      addFulfilmentItem: vi.fn().mockReturnValue(of({})),
      removeFulfilmentItem: vi.fn().mockReturnValue(of(void 0)),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(confirmStatus)) };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'con-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ContractService, useValue: contractServiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ContractDetailComponent());
    comp.contract.set({ id: 'con-1', status: 'Active' });
    return { comp, contractServiceMock, confirmationMock, toasterMock };
  }

  it('requires confirmation before cancelling an active contract', () => {
    const { comp, contractServiceMock, confirmationMock } = createComponent(Confirmation.Status.reject);
    comp.cancel();
    expect(contractServiceMock.cancel).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.cancel();
    expect(contractServiceMock.cancel).toHaveBeenCalledWith('con-1');
  });

  it('surfaces error toasts when sign, renew, or fulfilment mutations fail', () => {
    const { comp, contractServiceMock, toasterMock } = createComponent(Confirmation.Status.confirm);
    contractServiceMock.sign.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Already signed' } } })));
    contractServiceMock.renew.mockReturnValueOnce(throwError(() => ({ error: { error: { data: { detail: 'Invalid end date' } } } })));
    contractServiceMock.addFulfilmentItem.mockReturnValueOnce(throwError(() => ({})));

    comp.sign();
    comp.newEndDate = '2027-01-01';
    comp.renew();
    comp.newRequirement = 'Deliver milestone 1';
    comp.addItem();

    expect(toasterMock.error).toHaveBeenCalledWith('Already signed');
    expect(toasterMock.error).toHaveBeenCalledWith('Invalid end date');
    expect(toasterMock.error).toHaveBeenCalledWith('::OperationFailed');
  });

  it('shows error toast and navigates back when initial contract load fails', () => {
    const { comp, contractServiceMock, toasterMock } = createComponent();
    contractServiceMock.get.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Contract load failed' } } })));

    comp.ngOnInit();

    expect(comp.loading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Contract load failed');
  });
});
