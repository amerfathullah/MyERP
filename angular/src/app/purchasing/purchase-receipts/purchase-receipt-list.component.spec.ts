import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext, signal } from '@angular/core';
import { Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { PurchaseReceiptListComponent } from './purchase-receipt-list.component';
import { PurchaseReceiptStore } from '../store/purchase-receipt.store';
import { PurchaseConversionService } from '../../proxy/purchasing/purchase-conversion.service';
import { PurchaseReceiptService } from '../../proxy/purchasing/purchase-receipt.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PurchaseReceiptListComponent error surfacing', () => {
  it('surfaces nested ABP error details on bulk submit and invoice conversion failures', () => {
    const toaster = { success: vi.fn(), warn: vi.fn(), error: vi.fn(), info: vi.fn() };
    const store = {
      entities: signal([{ id: 'pr-1', status: 'Draft' }]),
      load: vi.fn(),
    };
    const receiptService = {
      bulkSubmit: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Warehouse is a group node' } } } }))),
    };
    const conversionService = {
      convertPurchaseReceiptToInvoice: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Receipt already billed' } } }))),
    };

    const injector = Injector.create({
      providers: [
        { provide: PurchaseReceiptStore, useValue: store },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1') } },
        { provide: PurchaseConversionService, useValue: conversionService },
        { provide: PurchaseReceiptService, useValue: receiptService },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PurchaseReceiptListComponent());
    comp.selectedIds.set(new Set(['pr-1']));

    comp.bulkSubmitSelected();
    expect(toaster.error).toHaveBeenLastCalledWith('Warehouse is a group node');
    expect(comp.isSubmitting()).toBe(false);

    comp.createInvoiceFromSelected();
    expect(toaster.error).toHaveBeenLastCalledWith('Receipt already billed');
    expect(comp.isCreatingInvoice()).toBe(false);
  });
});
