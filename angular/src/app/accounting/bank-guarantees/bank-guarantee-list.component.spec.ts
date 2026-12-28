import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { BankGuaranteeListComponent } from './bank-guarantee-list.component';
import { BankGuaranteeStore } from '../store/bank-guarantee.store';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { BankGuaranteeType } from '../../proxy/accounting/bank-guarantee-type.enum';

describe('BankGuaranteeListComponent', () => {
  function setup() {
    const store = {
      load: vi.fn(),
      submit: vi.fn(),
      cancel: vi.fn(),
      delete: vi.fn(),
      entities: vi.fn().mockReturnValue([]),
      totalCount: vi.fn().mockReturnValue(0),
      isLoading: vi.fn().mockReturnValue(false),
    };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };
    const injector = Injector.create({
      providers: [
        { provide: BankGuaranteeStore, useValue: store },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new BankGuaranteeListComponent());
    return { comp, store };
  }

  it('loads with company, type, status, and filter params and resets page on filter change', () => {
    const { comp, store } = setup();
    comp.ngOnInit();

    expect(store.load).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      skipCount: 0,
      maxResultCount: 10,
    }));

    comp.pageIndex = 2;
    comp.bgTypeFilter = BankGuaranteeType.Providing;
    comp.statusFilter = 'Submitted';
    comp.searchTerm = 'BG-001';
    comp.onFilterChange();

    expect(comp.pageIndex).toBe(0);
    expect(store.load).toHaveBeenLastCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      bgType: BankGuaranteeType.Providing,
      status: 'Submitted',
      filter: 'BG-001',
      skipCount: 0,
    }));
  });

  it('computes Expired and ExpiringSoon badges only for Submitted guarantees', () => {
    const { comp } = setup();
    const yesterday = new Date(Date.now() - 86400000).toISOString();
    const inTenDays = new Date(Date.now() + 10 * 86400000).toISOString();
    const inNinetyDays = new Date(Date.now() + 90 * 86400000).toISOString();

    expect(comp.expiryBadge({ status: 1, endDate: yesterday })?.labelKey).toBe('::Expired');
    expect(comp.expiryBadge({ status: 1, endDate: inTenDays })?.labelKey).toBe('::ExpiringSoon');
    expect(comp.expiryBadge({ status: 1, endDate: inNinetyDays })).toBeNull();
    expect(comp.expiryBadge({ status: 0, endDate: yesterday })).toBeNull();
  });
});
