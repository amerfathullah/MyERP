import { Injector, runInInjectionContext } from '@angular/core';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BatchPaymentComponent } from './batch-payment.component';
import { BatchPaymentService } from '../../proxy/accounting/batch-payment.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('BatchPaymentComponent', () => {
  function createComponent() {
    const batchPaymentService = {
      getOutstandingInvoices: vi.fn().mockReturnValue(of([
        { invoiceId: 'pi-1', invoiceNumber: 'PI-001', invoiceType: 'PurchaseInvoice', partyId: 'sup-1', grandTotal: 200, outstanding: 100, currencyCode: 'USD', exchangeRate: 4.5 },
      ])),
      getPayableInvoices: vi.fn(),
      createBatchPayment: vi.fn().mockReturnValue(of({ successCount: 1, totalAmount: 100 })),
    };
    const toaster = { success: vi.fn(), warn: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: BatchPaymentService, useValue: batchPaymentService },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BatchPaymentComponent());
    return { comp, batchPaymentService, toaster };
  }

  it('forwards invoice exchangeRate when creating batch payment', () => {
    const { comp, batchPaymentService } = createComponent();
    comp.selectedPartyId = 'sup-1';
    comp.loadOutstanding();
    comp.invoices.update(list => list.map(i => ({ ...i, selected: true })));
    comp.updateSelection();

    comp.createBatchPayment();

    expect(batchPaymentService.createBatchPayment).toHaveBeenCalledWith(
      expect.objectContaining({
        items: [expect.objectContaining({ invoiceId: 'pi-1', exchangeRate: 4.5 })],
      })
    );
  });

  it('surfaces toaster errors when loadOutstanding or createBatchPayment fails', () => {
    const { comp, batchPaymentService, toaster } = createComponent();
    batchPaymentService.getOutstandingInvoices.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Load failed' } } }))
    );
    comp.selectedPartyId = 'sup-1';
    comp.loadOutstanding();
    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Load failed');

    comp.selectedInvoices.set([{ invoiceId: 'pi-1', partyId: 'sup-1', invoiceType: 'PurchaseInvoice', grandTotal: 100, outstanding: 100, payAmount: 100, exchangeRate: 4.5 }]);
    batchPaymentService.createBatchPayment.mockReturnValueOnce(throwError(() => ({})));
    comp.createBatchPayment();
    expect(comp.processing()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('::OperationFailed');
  });
});
