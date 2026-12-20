import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { FinancialReportExecuteComponent } from './financial-report-execute.component';
import { FinancialReportTemplateService } from '../../proxy/accounting/financial-report-template.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('FinancialReportExecuteComponent', () => {
  it('loads filtered accounts when toggling accounts preview and applies root type / category filters', () => {
    const accounts = [
      { id: 'acc-1', accountCode: '1100', accountName: 'Cash', rootType: 'Asset', currency: 'MYR' },
    ];
    const svcMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [{ id: 'tpl-1', name: 'Balance Sheet', isEnabled: true, rows: [{ accountCategoryFilter: 'Current Assets' }] }],
      })),
      getFilteredAccounts: vi.fn().mockReturnValue(of(accounts)),
    };
    const injector = Injector.create({
      providers: [
        { provide: FinancialReportTemplateService, useValue: svcMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: { warn: vi.fn(), error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new FinancialReportExecuteComponent());
    comp.ngOnInit();
    comp.selectedTemplateId = 'tpl-1';

    expect(comp.templateCategories()).toEqual(['Current Assets']);

    comp.accountRootTypeFilter = 'Asset';
    comp.accountCategoryFilter = 'Current Assets';
    comp.toggleAccountsPreview();

    expect(comp.showAccountsPreview()).toBe(true);
    expect(svcMock.getFilteredAccounts).toHaveBeenCalledWith({
      companyId: 'comp-1',
      accountRows: [
        { field: 'root_type', operator: '=', value: 'Asset' },
        { field: 'account_category', operator: '=', value: 'Current Assets' },
      ],
    });
    expect(comp.filteredAccounts()).toEqual(accounts);
  });

  it('rejects inverted date range and surfaces nested ABP error details on load/execute failure', () => {
    const toaster = { warn: vi.fn(), error: vi.fn() };
    const svcMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Template load blocked' } } } }))),
      execute: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Formula cycle detected' } } } }))),
    };
    const injector = Injector.create({
      providers: [
        { provide: FinancialReportTemplateService, useValue: svcMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new FinancialReportExecuteComponent());
    comp.ngOnInit();
    expect(toaster.error).toHaveBeenCalledWith('Template load blocked');

    comp.selectedTemplateId = 'tpl-1';
    comp.fromDate = '2026-12-31';
    comp.toDate = '2026-01-01';
    comp.run();
    expect(toaster.warn).toHaveBeenCalledWith('::InvalidDateRange');
    expect(svcMock.execute).not.toHaveBeenCalled();

    comp.fromDate = '2026-01-01';
    comp.toDate = '2026-12-31';
    comp.run();
    expect(toaster.error).toHaveBeenLastCalledWith('Formula cycle detected');
    expect(comp.loading()).toBe(false);
  });

  it('surfaces nested ABP error reason when filtered accounts preview fails', () => {
    const toaster = { warn: vi.fn(), error: vi.fn() };
    const svcMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      getFilteredAccounts: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { reason: 'Invalid account filter operator' } } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: FinancialReportTemplateService, useValue: svcMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new FinancialReportExecuteComponent());
    comp.loadFilteredAccounts();

    expect(toaster.error).toHaveBeenCalledWith('Invalid account filter operator');
    expect(comp.loadingAccounts()).toBe(false);
  });
});
