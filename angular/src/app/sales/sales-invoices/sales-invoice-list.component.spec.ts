import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext, signal } from '@angular/core';
import { Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { SalesInvoiceListComponent } from './sales-invoice-list.component';
import { SalesInvoiceStore } from '../store/sales-invoice.store';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { EInvoiceService } from '../../proxy/einvoice/einvoice.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SalesInvoiceListComponent error surfacing', () => {
  function setup(overrides?: {
    entities?: any[];
    invoiceService?: any;
    eInvoiceService?: any;
  }) {
    const toaster = { success: vi.fn(), warn: vi.fn(), error: vi.fn(), info: vi.fn() };
    const store = {
      entities: signal(overrides?.entities ?? []),
      loadInvoices: vi.fn(),
    };
    const invoiceService = overrides?.invoiceService ?? {
      getListSummary: vi.fn().mockReturnValue(of(null)),
      bulkSubmit: vi.fn().mockReturnValue(of({ succeeded: 1, failed: 0 })),
      bulkPost: vi.fn().mockReturnValue(of({ succeeded: 1, failed: 0 })),
    };
    const eInvoiceService = overrides?.eInvoiceService ?? {
      batchSubmit: vi.fn().mockReturnValue(of({ succeededCount: 1, failedCount: 0, skippedCount: 0 })),
      consolidateInvoices: vi.fn().mockReturnValue(of(['cons-1'])),
    };

    const router = { navigate: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: SalesInvoiceStore, useValue: store },
        { provide: Router, useValue: router },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of('cancel')) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: SalesInvoiceService, useValue: invoiceService },
        { provide: EInvoiceService, useValue: eInvoiceService },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalesInvoiceListComponent());
    return { comp, toaster, router, invoiceService, eInvoiceService };
  }

  it('deducts redeemed loyalty points from the outstanding amount', () => {
    const { comp } = setup();

    expect(comp.getOutstanding({ grandTotal: 500, amountPaid: 100, loyaltyRedemptionAmount: 40 })).toBe(360);
    expect(comp.getOutstanding({ grandTotal: 200, loyaltyRedemptionAmount: 200 })).toBe(0);
  });

  it('surfaces nested ABP error details for bulkSubmit, bulkPost, batchSubmitToLhdn, and consolidatePosInvoices', () => {
    const entities = [
      { id: 'si-draft', status: 'Draft' },
      { id: 'si-sub', status: 'Submitted' },
      { id: 'si-post-1', status: 'Posted', eInvoiceStatus: 'NotSubmitted' },
      { id: 'si-post-2', status: 'Posted', eInvoiceStatus: 'NotSubmitted' },
    ];
    const invoiceService = {
      getListSummary: vi.fn().mockReturnValue(of(null)),
      bulkSubmit: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Credit limit exceeded' } } } }))),
      bulkPost: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Period is closed' } } }))),
    };
    const eInvoiceService = {
      batchSubmit: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Company mismatch on invoice' } } } }))),
      consolidateInvoices: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'B2B invoices cannot be consolidated' } } }))),
    };

    const { comp, toaster } = setup({ entities, invoiceService, eInvoiceService });
    comp.selectedIds = new Set(['si-draft', 'si-sub', 'si-post-1', 'si-post-2']);

    comp.bulkSubmit();
    expect(toaster.error).toHaveBeenLastCalledWith('Credit limit exceeded');
    expect(comp.isBulkProcessing).toBe(false);

    comp.bulkPost();
    expect(toaster.error).toHaveBeenLastCalledWith('Period is closed');
    expect(comp.isBulkProcessing).toBe(false);

    comp.batchSubmitToLhdn();
    expect(toaster.error).toHaveBeenLastCalledWith('Company mismatch on invoice');
    expect(comp.isBulkProcessing).toBe(false);

    comp.consolidatePosInvoices();
    expect(toaster.error).toHaveBeenLastCalledWith('B2B invoices cannot be consolidated', '::ConsolidateInvoices');
    expect(comp.isBulkProcessing).toBe(false);
  });

  it('blocks mixed-customer bulk payment and forwards partyId, currency, and batchInvoiceIds for single customer', () => {
    const entities = [
      { id: 'si-1', status: 'Posted', customerId: 'cust-1', currencyCode: 'USD', grandTotal: 100, amountPaid: 0 },
      { id: 'si-2', status: 'Posted', customerId: 'cust-1', currencyCode: 'USD', grandTotal: 250, amountPaid: 50 },
      { id: 'si-3', status: 'Posted', customerId: 'cust-2', currencyCode: 'USD', grandTotal: 80, amountPaid: 0 },
    ];
    const { comp, toaster, router } = setup({ entities });

    comp.selectedIds = new Set(['si-1', 'si-3']);
    comp.bulkCreatePayment();
    expect(toaster.warn).toHaveBeenCalledWith('::SelectInvoicesForSameParty');
    expect(router.navigate).not.toHaveBeenCalled();

    comp.selectedIds = new Set(['si-1', 'si-2']);
    comp.bulkCreatePayment();
    expect(router.navigate).toHaveBeenCalledWith(['/accounting/payments/new'], {
      queryParams: {
        partyType: 'Customer',
        partyId: 'cust-1',
        currency: 'USD',
        amount: '300.00',
        batchInvoiceIds: 'si-1,si-2',
        batchInvoiceType: 'SalesInvoice',
        companyId: 'comp-1',
      },
    });
  });
});
