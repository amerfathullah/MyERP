import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { StatementOfAccountsComponent, buildBatchStatementCsvRows } from './statement-of-accounts.component';
import { StatementOfAccountsService } from '../../proxy/accounting/statement-of-accounts.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { DocumentEmailService } from '../../proxy/sales/document-email.service';
import type { PartyStatementSummaryDto } from '../../proxy/accounting/models';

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
});
