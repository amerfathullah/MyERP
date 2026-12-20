import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { OpeningBalanceComponent } from './opening-balance.component';
import { OpeningBalanceService } from '../../proxy/accounting/opening-balance.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('OpeningBalanceComponent', () => {
  it('surfaces toaster errors and resets busy flags when opening invoices or JE creation fails', () => {
    const openingService = {
      getOpeningStatus: vi.fn().mockReturnValue(of({})),
      createOpeningSalesInvoices: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { detail: 'Temporary opening account missing' }, message: 'Opening SI failed' } } }))
      ),
      createOpeningPurchaseInvoices: vi.fn().mockReturnValue(of({})),
      createOpeningJournalEntry: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { reason: 'Fiscal year closed for opening date' }, message: 'Opening JE failed' } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: OpeningBalanceService, useValue: openingService },
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new OpeningBalanceComponent());
    comp.openingItemId = 'item-1';
    comp.invoiceRows.set([{ partyId: 'cust-1', amount: 100, dueDate: '2026-12-31' }]);
    comp.createOpeningInvoices();

    expect(comp.savingInvoices()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Temporary opening account missing');

    comp.addLine();
    comp.jeLines.at(0).patchValue({ accountId: 'acc-1', debit: 100, credit: 0 });
    comp.createJournalEntry();

    expect(comp.saving()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Fiscal year closed for opening date');
  });

  it('scopes opening balance BS accounts to non-group accounts of the active company', () => {
    const accountMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'bs-c1-leaf', accountCode: '1100', accountName: 'Cash C1', accountType: 0, companyId: 'co-1', isGroup: false },
          { id: 'bs-c1-group', accountCode: '1000', accountName: 'Assets Group', accountType: 0, companyId: 'co-1', isGroup: true },
          { id: 'pl-c1-leaf', accountCode: '4100', accountName: 'Sales C1', accountType: 3, companyId: 'co-1', isGroup: false },
          { id: 'bs-c2-leaf', accountCode: '1100', accountName: 'Cash C2', accountType: 0, companyId: 'co-2', isGroup: false },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: OpeningBalanceService, useValue: { getOpeningStatus: vi.fn().mockReturnValue(of({})) } },
        { provide: AccountService, useValue: accountMock },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), warn: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new OpeningBalanceComponent());
    comp.loadAccounts();

    expect(accountMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(comp.bsAccounts().map(a => a.id)).toEqual(['bs-c1-leaf']);
  });

  it('forwards supplierInvoiceNumber for opening purchase invoices (ERPNext PR #72107)', () => {
    const openingService = {
      getOpeningStatus: vi.fn().mockReturnValue(of({})),
      createOpeningSalesInvoices: vi.fn().mockReturnValue(of({ created: 1, failed: 0 })),
      createOpeningPurchaseInvoices: vi.fn().mockReturnValue(of({ created: 1, failed: 0, message: 'Created 1' })),
    };
    const toaster = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: OpeningBalanceService, useValue: openingService },
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new OpeningBalanceComponent());
    comp.invoiceType = 'purchase';
    comp.openingItemId = 'item-open';
    comp.invoiceRows.set([{ partyId: 'sup-1', amount: 250, dueDate: '2026-12-31', supplierInvoiceNumber: ' SUP-INV-001 ' }]);
    comp.createOpeningInvoices();

    expect(openingService.createOpeningPurchaseInvoices).toHaveBeenCalledWith(
      expect.objectContaining({
        invoices: [
          expect.objectContaining({
            supplierId: 'sup-1',
            supplierInvoiceNumber: 'SUP-INV-001',
          }),
        ],
      })
    );
  });
});
