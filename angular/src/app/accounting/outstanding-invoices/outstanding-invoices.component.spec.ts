import { Injector, runInInjectionContext } from '@angular/core';
import { Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { OutstandingInvoicesComponent } from './outstanding-invoices.component';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { PurchaseInvoiceService } from '../../proxy/purchasing/purchase-invoice.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('OutstandingInvoicesComponent', () => {
  function createComponent(salesList$: any) {
    const toaster = { success: vi.fn(), error: vi.fn(), info: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: SalesInvoiceService, useValue: { getList: vi.fn().mockReturnValue(salesList$) } },
        { provide: PurchaseInvoiceService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new OutstandingInvoicesComponent());
    return { comp, toaster };
  }

  it('deducts write-offs and advances, excludes returns, and accepts numeric Posted status', () => {
    const { comp } = createComponent(of({
      items: [
        {
          id: 'si-1',
          invoiceNumber: 'SI-001',
          customerName: 'Acme',
          status: 3,
          isReturn: false,
          issueDate: '2026-01-01',
          dueDate: '2026-01-15',
          grandTotal: 100,
          amountPaid: 20,
          writeOffAmount: 10,
          totalAdvance: 15,
        },
        {
          id: 'si-ret',
          invoiceNumber: 'CN-001',
          customerName: 'Acme',
          status: 'Posted',
          isReturn: true,
          issueDate: '2026-01-01',
          dueDate: '2026-01-15',
          grandTotal: 50,
          amountPaid: 0,
        },
      ],
    }));

    comp.loadData();

    expect(comp.invoices().length).toBe(1);
    expect(comp.invoices()[0].outstandingAmount).toBe(55);
    expect(comp.totalOutstanding()).toBe(55);
  });

  it('surfaces toaster error and resets isLoading when loadData fails', () => {
    const { comp, toaster } = createComponent(
      throwError(() => ({ error: { error: { message: 'Invoices load failed' } } }))
    );

    comp.loadData();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Invoices load failed');
  });
});
