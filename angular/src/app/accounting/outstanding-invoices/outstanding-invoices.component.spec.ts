import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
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
    const toaster = { success: vi.fn(), error: vi.fn(), info: vi.fn(), warn: vi.fn() };
    const router = { navigate: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: SalesInvoiceService, useValue: { getList: vi.fn().mockReturnValue(salesList$) } },
        { provide: PurchaseInvoiceService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'co-1' } },
        { provide: Router, useValue: router },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new OutstandingInvoicesComponent());
    return { comp, toaster, router };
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

  it('deducts redeemed loyalty points and hides invoices they cover in full', () => {
    const base = { customerName: 'Acme', status: 3, isReturn: false, issueDate: '2026-01-01', amountPaid: 0 };
    const { comp } = createComponent(of({
      items: [
        { ...base, id: 'si-1', invoiceNumber: 'SI-001', grandTotal: 500, loyaltyRedemptionAmount: 40 },
        { ...base, id: 'si-2', invoiceNumber: 'SI-002', grandTotal: 200, loyaltyRedemptionAmount: 200 },
      ],
    }));

    comp.loadData();

    expect(comp.invoices().map(i => i.id)).toEqual(['si-1']);
    expect(comp.totalOutstanding()).toBe(460);
  });

  it('surfaces toaster error and resets isLoading when loadData fails', () => {
    const { comp, toaster } = createComponent(
      throwError(() => ({ error: { error: { message: 'Invoices load failed' } } }))
    );

    comp.loadData();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Invoices load failed');
  });

  it('passes partyId and currency on makePayment and enforces same-party batch payments', () => {
    const { comp, toaster, router } = createComponent(of({
      items: [
        { id: 'si-1', invoiceNumber: 'SI-001', customerId: 'cust-1', customerName: 'Acme', currencyCode: 'USD', status: 3, isReturn: false, issueDate: '2026-01-01', grandTotal: 100, amountPaid: 0 },
        { id: 'si-2', invoiceNumber: 'SI-002', customerId: 'cust-1', customerName: 'Acme', currencyCode: 'USD', status: 3, isReturn: false, issueDate: '2026-01-02', grandTotal: 200, amountPaid: 0 },
        { id: 'si-3', invoiceNumber: 'SI-003', customerId: 'cust-2', customerName: 'Beta', currencyCode: 'MYR', status: 3, isReturn: false, issueDate: '2026-01-03', grandTotal: 50, amountPaid: 0 },
      ],
    }));

    comp.loadData();

    // Single payment passes partyId + currency
    comp.makePayment(comp.invoices()[0]);
    expect(router.navigate).toHaveBeenCalledWith(['/accounting/payments/new'], {
      queryParams: expect.objectContaining({
        partyType: 'Customer',
        partyId: 'cust-1',
        currency: 'USD',
        againstInvoiceId: 'si-1',
      }),
    });

    // Mixed-party selection warns and does not navigate
    router.navigate.mockClear();
    comp.selectedIds.set(new Set(['si-1', 'si-3']));
    comp.createBatchPayment();
    expect(toaster.warn).toHaveBeenCalledWith('::SelectInvoicesForSameParty');
    expect(router.navigate).not.toHaveBeenCalled();

    // Same-party selection passes partyId, currency, and batchInvoiceIds
    comp.selectedIds.set(new Set(['si-1', 'si-2']));
    comp.createBatchPayment();
    expect(router.navigate).toHaveBeenCalledWith(['/accounting/payments/new'], {
      queryParams: expect.objectContaining({
        partyType: 'Customer',
        partyId: 'cust-1',
        currency: 'USD',
        amount: 300,
        batchInvoiceIds: 'si-1,si-2',
      }),
    });
  });

  it('applies type=Payables and minDays/maxDays aging query params on init', () => {
    const today = new Date();
    const daysAgo = (n: number) => new Date(today.getTime() - n * 86400000).toISOString().slice(0, 10);
    const purchaseList$ = of({
      items: [
        { id: 'pi-15', invoiceNumber: 'PI-15', supplierId: 's1', supplierName: 'S1', status: 3, isReturn: false, issueDate: daysAgo(20), dueDate: daysAgo(15), grandTotal: 100, amountPaid: 0 },
        { id: 'pi-45', invoiceNumber: 'PI-45', supplierId: 's1', supplierName: 'S1', status: 3, isReturn: false, issueDate: daysAgo(50), dueDate: daysAgo(45), grandTotal: 200, amountPaid: 0 },
      ],
    });

    const injector = Injector.create({
      providers: [
        { provide: SalesInvoiceService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PurchaseInvoiceService, useValue: { getList: vi.fn().mockReturnValue(purchaseList$) } },
        { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'co-1' } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParams: { type: 'Payables', minDays: '31', maxDays: '60' } } } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warn: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new OutstandingInvoicesComponent());
    comp.ngOnInit();

    expect(comp.partyType).toBe('Supplier');
    expect(comp.invoices().map(i => i.id)).toEqual(['pi-45']);
  });
});
