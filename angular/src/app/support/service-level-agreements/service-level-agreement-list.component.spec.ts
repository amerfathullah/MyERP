import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ServiceLevelAgreementListComponent } from './service-level-agreement-list.component';
import { ServiceLevelAgreementService } from '../../proxy/support/service-level-agreement.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ServiceLevelAgreementListComponent', () => {
  it('passes entityType, isActive, and filter params to getList and deletes after confirmation', () => {
    const slaMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'sla-1', name: 'Standard' }], totalCount: 1 })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ServiceLevelAgreementService, useValue: slaMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ServiceLevelAgreementListComponent());
    comp.filterEntityType = 'Customer';
    comp.filterIsActive = true;
    comp.searchTerm = 'Std';
    comp.load();

    expect(slaMock.getList).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      entityType: 'Customer',
      isActive: true,
      filter: 'Std',
    }));

    comp.delete({ id: 'sla-1', name: 'Standard' });
    expect(slaMock.delete).toHaveBeenCalledWith('sla-1');
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyDeleted');
  });
});
