import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PartyLedgerComponent } from './party-ledger.component';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { PurchaseInvoiceService } from '../../proxy/purchasing/purchase-invoice.service';

describe('PartyLedgerComponent', () => {
  it('surfaces toaster errors when loadParties or loadLedger fails', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Customer scope denied' }, message: 'Parties failed' } } }))) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: SalesInvoiceService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { reason: 'Ledger query timeout' }, message: 'Ledger failed' } } }))) } },
        { provide: PurchaseInvoiceService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PartyLedgerComponent());
    comp.loadParties();
    expect(toaster.error).toHaveBeenCalledWith('Customer scope denied');

    comp.selectedPartyId = 'cust-1';
    comp.loadLedger();
    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Ledger query timeout');
  });

  it('prefills partyType, partyId, fromDate, toDate from query params and loads ledger on init', () => {
    const purchaseMock = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const injector = Injector.create({
      providers: [
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: SalesInvoiceService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PurchaseInvoiceService, useValue: purchaseMock },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParams: { partyType: 'Supplier', partyId: 'sup-7', fromDate: '2026-01-01', toDate: '2026-06-30' } } } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PartyLedgerComponent());
    comp.ngOnInit();

    expect(comp.partyType).toBe('Supplier');
    expect(comp.selectedPartyId).toBe('sup-7');
    expect(comp.dateFrom).toBe('2026-01-01');
    expect(comp.dateTo).toBe('2026-06-30');
    expect(purchaseMock.getList).toHaveBeenCalled();
  });
});
