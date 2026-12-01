import { describe, it, expect, vi } from 'vitest';
import { of } from 'rxjs';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { PaymentLedgerRepostComponent } from './payment-ledger-repost.component';
import { PaymentLedgerRepostService } from '../../proxy/accounting/payment-ledger-repost.service';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { PurchaseInvoiceService } from '../../proxy/purchasing/purchase-invoice.service';
import { PaymentEntryService } from '../../proxy/accounting/payment-entry.service';
import { JournalEntryService } from '../../proxy/accounting/journal-entry.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PaymentLedgerRepostComponent', () => {
  it('loads vouchers per selected voucherType, resets voucherId on switch, and calls repost', () => {
    const repostSpy = vi.fn().mockReturnValue(of({ totalVouchers: 1, successCount: 1, failedCount: 0 }));

    const injector = Injector.create({
      providers: [
        { provide: PaymentLedgerRepostService, useValue: { repost: repostSpy, repostForCompany: vi.fn() } },
        { provide: SalesInvoiceService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'si-1', invoiceNumber: 'SI-001' }] })) } },
        { provide: PurchaseInvoiceService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'pi-1', invoiceNumber: 'PI-001' }] })) } },
        { provide: PaymentEntryService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'pe-1', paymentNumber: 'PE-001' }] })) } },
        { provide: JournalEntryService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'je-1', entryNumber: 'JE-001' }] })) } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PaymentLedgerRepostComponent());
    comp.ngOnInit();

    expect(comp.voucherOptions()).toEqual([{ id: 'si-1', label: 'SI-001' }]);

    comp.voucherId = 'si-1';
    comp.voucherType = 'PurchaseInvoice';
    comp.onVoucherTypeChange();

    expect(comp.voucherId).toBe('');
    expect(comp.voucherOptions()).toEqual([{ id: 'pi-1', label: 'PI-001' }]);

    comp.voucherId = 'pi-1';
    comp.repostSingle();

    expect(repostSpy).toHaveBeenCalledWith({
      companyId: 'comp-1',
      voucherType: 'PurchaseInvoice',
      voucherId: 'pi-1',
    });
  });
});
