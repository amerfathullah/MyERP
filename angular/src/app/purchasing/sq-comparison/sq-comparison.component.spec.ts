import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { SupplierQuotationComparisonComponent } from './sq-comparison.component';
import { SupplierQuotationService } from '../../proxy/purchasing/supplier-quotation.service';
import { SupplierQuotationComparisonService } from '../../proxy/purchasing/supplier-quotation-comparison.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SupplierQuotationComparisonComponent error surfacing and guards', () => {
  function setup(rfqId: string | null = null) {
    const toaster = { success: vi.fn(), warn: vi.fn(), error: vi.fn(), info: vi.fn() };
    const sqService = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Company access denied' } } } }))),
    };
    const sqComparisonService = {
      getComparisonByRfq: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'RFQ has no submitted quotations' } } } }))),
      getComparisonByIds: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Quotations span multiple companies' } } }))),
    };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => rfqId } } } },
        { provide: SupplierQuotationService, useValue: sqService },
        { provide: SupplierQuotationComparisonService, useValue: sqComparisonService },
        { provide: SupplierService, useValue: {} },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1') } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SupplierQuotationComparisonComponent());
    return { comp, toaster, sqComparisonService };
  }

  it('surfaces nested ABP error details on quotation list, RFQ comparison, and IDs comparison failures', () => {
    const { comp, toaster, sqComparisonService } = setup(null);
    comp.ngOnInit();
    expect(toaster.error).toHaveBeenLastCalledWith('Company access denied');

    // Guard: empty selection skips API call and clears loading
    comp.loadComparison();
    expect(sqComparisonService.getComparisonByIds).not.toHaveBeenCalled();
    expect(comp.isLoading()).toBe(false);

    comp.selectedIds.set(new Set(['sq-1', 'sq-2']));
    comp.loadComparison();
    expect(toaster.error).toHaveBeenLastCalledWith('Quotations span multiple companies');
    expect(comp.isLoading()).toBe(false);

    const rfqSetup = setup('rfq-1');
    rfqSetup.comp.ngOnInit();
    expect(rfqSetup.toaster.error).toHaveBeenLastCalledWith('RFQ has no submitted quotations');
    expect(rfqSetup.comp.isLoading()).toBe(false);
  });
});
