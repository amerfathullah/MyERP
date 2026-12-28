import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { PromotionalSchemeListComponent } from './promotional-scheme-list.component';
import { PromotionalSchemeService } from '../../proxy/sales/promotional-scheme.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PromotionalSchemeListComponent', () => {
  function setup(serviceMock: any) {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };
    const injector = Injector.create({
      providers: [
        { provide: PromotionalSchemeService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: toaster },
      ],
    });
    const comp = runInInjectionContext(injector, () => new PromotionalSchemeListComponent());
    return { comp, toaster, confirmation };
  }

  it('loads schemes with filter, status, and pagination', () => {
    const service = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'ps-1', title: 'Holiday', isDisabled: false }], totalCount: 25 })),
    };
    const { comp } = setup(service);
    comp.ngOnInit();

    expect(comp.schemes).toHaveLength(1);
    expect(comp.totalCount).toBe(25);

    comp.searchTerm = 'Holiday';
    comp.statusFilter = 'Active';
    comp.onFilterChange();
    expect(service.getList).toHaveBeenLastCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      filter: 'Holiday',
      status: 'Active',
      skipCount: 0,
      maxResultCount: 20,
    }));
  });

  it('toggles disabled status and deletes after confirmation', () => {
    const service = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      setDisabled: vi.fn().mockReturnValue(of({ id: 'ps-1', isDisabled: true })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const { comp, toaster } = setup(service);

    comp.toggleDisabled({ id: 'ps-1', isDisabled: false });
    expect(service.setDisabled).toHaveBeenCalledWith('ps-1', true);
    expect(toaster.success).toHaveBeenCalledWith('::SuccessfullyDisabled');

    comp.remove({ id: 'ps-1', title: 'Holiday' });
    expect(service.delete).toHaveBeenCalledWith('ps-1');
    expect(toaster.success).toHaveBeenCalledWith('::SuccessfullyDeleted');
  });

  it('surfaces error toast when loading fails', () => {
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Failed to load' } } }))),
    };
    const { comp, toaster } = setup(service);
    comp.ngOnInit();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Failed to load');
  });
});
