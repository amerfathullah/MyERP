import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { StatementOfAccountsComponent, buildBatchStatementCsvRows } from './statement-of-accounts.component';
import { StatementOfAccountsService } from '../../proxy/accounting/statement-of-accounts.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { DocumentEmailService } from '../../proxy/sales/document-email.service';
import type { PartyStatementSummaryDto, StatementOfAccountsDto } from '../../proxy/accounting/models';
import type { SendStatementEmailDto } from '../../proxy/sales/models';

describe('StatementOfAccountsComponent', () => {
  it('formats batch statement rows with aging buckets for CSV export', () => {
    const rows: PartyStatementSummaryDto[] = [
      {
        partyId: 'c1',
        partyName: 'Alpha Trading Sdn Bhd',
        partyType: 'Customer',
        openingBalance: 100,
        invoicedAmount: 500,
        paidAmount: 200,
        closingBalance: 400,
        aging: {
          current_0_30: 250,
          age_31_60: 150,
          age_61_90: 0,
          age_91_120: 0,
          age_120_Plus: 0,
        },
      },
    ];

    const csv = buildBatchStatementCsvRows(rows);
    expect(csv).toHaveLength(1);
    expect(csv[0]['Party']).toBe('Alpha Trading Sdn Bhd');
    expect(csv[0]['Closing']).toBe('400.00');
    expect(csv[0]['0-30']).toBe('250.00');
    expect(csv[0]['31-60']).toBe('150.00');
  });

  it('auto-selects party and generates statement from customerId or partyType/partyId query params', () => {
    const statementService = {
      getCustomerStatement: vi.fn().mockReturnValue(of({ closingBalance: 100 })),
      getSupplierStatement: vi.fn().mockReturnValue(of({ closingBalance: 50 })),
    };

    const injector = Injector.create({
      providers: [
        { provide: StatementOfAccountsService, useValue: statementService },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: DocumentEmailService, useValue: {} },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParams: { customerId: 'cust-99' } } } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StatementOfAccountsComponent());
    comp.ngOnInit();

    expect(comp.partyType).toBe('Customer');
    expect(comp.partyId).toBe('cust-99');
    expect(statementService.getCustomerStatement).toHaveBeenCalledWith('cust-99', 'co-1', comp.fromDate, comp.toDate);
  });

  describe('emailing the statement', () => {
    const statement: StatementOfAccountsDto = {
      customerId: 'cust-1',
      companyId: 'co-1',
      fromDate: '2026-01-01T00:00:00',
      toDate: '2026-06-30T00:00:00',
      closingBalance: 100,
      entries: [],
    };

    function setup(sendStatementEmail = vi.fn().mockReturnValue(of(undefined))) {
      const toaster = { success: vi.fn(), error: vi.fn() };
      const injector = Injector.create({
        providers: [
          { provide: StatementOfAccountsService, useValue: {} },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
          { provide: CustomerService, useValue: {} },
          { provide: SupplierService, useValue: {} },
          { provide: DocumentEmailService, useValue: { sendStatementEmail } },
          { provide: ToasterService, useValue: toaster },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        ],
      });
      const comp = runInInjectionContext(injector, () => new StatementOfAccountsComponent());
      comp.customers.set([{ id: 'cust-1', name: 'Acme', email: 'acme@example.com' }]);
      comp.partyId = 'cust-1';
      comp.customerResult.set(statement);
      return { comp, toaster, sendStatementEmail };
    }

    it('sends the statement on screen in the shape the endpoint reads', () => {
      const { comp, toaster, sendStatementEmail } = setup();
      comp.fromDate = '2020-01-01'; // edited after the statement was generated

      comp.openEmailDialog();
      comp.emailCc = ' a@example.com, ,b@example.com ';
      comp.attachPdf = false;
      comp.sendEmail();

      const expected: SendStatementEmailDto = {
        companyId: 'co-1',
        customerId: 'cust-1',
        fromDate: '2026-01-01T00:00:00',
        toDate: '2026-06-30T00:00:00',
        recipientEmail: 'acme@example.com',
        ccEmails: ['a@example.com', 'b@example.com'],
        attachPdf: false,
      };
      expect(sendStatementEmail).toHaveBeenCalledExactlyOnceWith(expected);
      expect(toaster.success).toHaveBeenCalledOnce();
      expect(comp.showEmailDialog()).toBe(false);
    });

    it('sends no copies when the CC field is blank', () => {
      const { comp, sendStatementEmail } = setup();

      comp.openEmailDialog();
      comp.sendEmail();

      expect(sendStatementEmail.mock.calls[0][0].ccEmails).toEqual([]);
    });

    it('shows a failed send and keeps the dialog open', () => {
      const failure = { error: { error: { message: 'The email could not be sent.' } } };
      const { comp, toaster } = setup(vi.fn().mockReturnValue(throwError(() => failure)));

      comp.openEmailDialog();
      comp.sendEmail();

      expect(toaster.error).toHaveBeenCalledExactlyOnceWith('The email could not be sent.');
      expect(toaster.success).not.toHaveBeenCalled();
      expect(comp.showEmailDialog()).toBe(true);
      expect(comp.isSendingEmail()).toBe(false);
    });

    it('is offered for a generated customer statement only', () => {
      const { comp } = setup();
      expect(comp.canEmailStatement()).toBe(true);

      comp.switchPartyType('Supplier');
      comp.supplierResult.set({ supplierId: 'sup-1', entries: [] });
      expect(comp.canEmailStatement()).toBe(false);
    });
  });
});
