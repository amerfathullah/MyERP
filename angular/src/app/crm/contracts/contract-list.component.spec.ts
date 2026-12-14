import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ContractListComponent } from './contract-list.component';
import { ContractService } from '../../proxy/crm/contract.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ContractListComponent', () => {
  it('shows error toast when loading contracts fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Contracts load failed' } } }))),
      sign: vi.fn().mockReturnValue(of({})),
      cancel: vi.fn().mockReturnValue(of({})),
    };
    const confirmation = { warn: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ContractService, useValue: service },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-ct-1' } },
      ],
    });

    const component = runInInjectionContext(injector, () => new ContractListComponent());
    component.loadData();

    expect(service.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-ct-1' }));
    expect(toaster.error).toHaveBeenCalledWith('Contracts load failed');
  });
});
