import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ContractDetailComponent } from './contract-detail.component';
import { ContractService } from '../../proxy/crm/contract.service';

describe('ContractDetailComponent', () => {
  it('requires confirmation before cancelling an active contract', () => {
    const contractServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'con-1', status: 'Active' })),
      cancel: vi.fn().mockReturnValue(of({ id: 'con-1', status: 'Inactive' })),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'con-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ContractService, useValue: contractServiceMock },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ContractDetailComponent());
    comp.contract.set({ id: 'con-1', status: 'Active' });
    comp.cancel();
    expect(contractServiceMock.cancel).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.cancel();
    expect(contractServiceMock.cancel).toHaveBeenCalledWith('con-1');
  });
});
