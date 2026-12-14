import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AccountingDimensionsComponent } from './accounting-dimensions.component';
import { AccountingDimensionService } from '../../proxy/accounting/accounting-dimension.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AccountingDimensionsComponent Filters', () => {
  function createComponent() {
    const dimensionServiceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'dim-1', documentType: 'Branch', label: 'Branch', fieldName: 'branch', isMandatory: false, isEnabled: true }] })),
      getEnabledDimensions: vi.fn().mockReturnValue(of([{ id: 'dim-1', documentType: 'Branch', label: 'Branch', fieldName: 'branch', isMandatory: true, isEnabled: true }])),
      getFilters: vi.fn().mockReturnValue(of([{ id: 'flt-1', accountingDimensionId: 'dim-1', companyId: 'comp-1', accountId: 'acc-1', isAllowList: true, dimensionValueIds: 'b-1,b-2' }])),
      createFilter: vi.fn().mockReturnValue(of({ id: 'flt-2' })),
      deleteFilter: vi.fn().mockReturnValue(of(void 0)),
      create: vi.fn().mockReturnValue(of({ id: 'dim-2' })),
      delete: vi.fn().mockReturnValue(of(void 0)),
      enable: vi.fn().mockReturnValue(of(void 0)),
      disable: vi.fn().mockReturnValue(of(void 0)),
    };
    const accountServiceMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'acc-1', accountCode: '4000', accountName: 'Sales Revenue', isGroup: false },
          { id: 'acc-grp', accountCode: '4000-G', accountName: 'Income Group', isGroup: true },
        ],
      })),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: AccountingDimensionService, useValue: dimensionServiceMock },
        { provide: AccountService, useValue: accountServiceMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AccountingDimensionsComponent());
    comp.ngOnInit();
    return { comp, dimensionServiceMock, accountServiceMock, toasterMock };
  }

  it('loads dimension filters for active company when selecting a dimension', () => {
    const { comp, dimensionServiceMock } = createComponent();
    const dim = comp.dimensions()[0];

    comp.selectDimensionForFilters(dim);

    expect(dimensionServiceMock.getFilters).toHaveBeenCalledWith('dim-1', 'comp-1');
    expect(comp.filters()).toHaveLength(1);
    expect(comp.accounts().map((a: any) => a.id)).toEqual(['acc-1']);
    expect(comp.getAccountLabel('acc-1')).toBe('4000 Sales Revenue');
  });

  it('creates and deletes dimension filters and refreshes list', () => {
    const { comp, dimensionServiceMock, toasterMock } = createComponent();
    comp.selectDimensionForFilters(comp.dimensions()[0]);
    comp.filterForm.patchValue({ accountId: 'acc-1', isAllowList: false, dimensionValueIds: 'b-9' });

    comp.createFilter();

    expect(dimensionServiceMock.createFilter).toHaveBeenCalledWith({
      accountingDimensionId: 'dim-1',
      companyId: 'comp-1',
      accountId: 'acc-1',
      isAllowList: false,
      dimensionValueIds: 'b-9',
    });
    expect(toasterMock.success).toHaveBeenCalled();

    comp.deleteFilter('flt-1');
    expect(dimensionServiceMock.deleteFilter).toHaveBeenCalledWith('flt-1');
  });

  it('loads enabled dimensions for active company on init', () => {
    const { comp, dimensionServiceMock } = createComponent();
    expect(dimensionServiceMock.getEnabledDimensions).toHaveBeenCalledWith('comp-1');
    expect(comp.enabledDimensions()).toHaveLength(1);
    expect(comp.enabledDimensions()[0].label).toBe('Branch');
  });

  it('surfaces error toast when create or toggleEnable fails', () => {
    const { comp, dimensionServiceMock, toasterMock } = createComponent();
    dimensionServiceMock.create.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Dimension exists' } } })));
    dimensionServiceMock.disable.mockReturnValueOnce(throwError(() => ({})));

    comp.form.patchValue({ documentType: 'Region', label: 'Region' });
    comp.create();
    comp.toggleEnable(comp.dimensions()[0], false);

    expect(comp.saving()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Dimension exists');
    expect(toasterMock.error).toHaveBeenCalledWith('::OperationFailed');
  });

  it('surfaces error toast when remove, loadDimensions, or loadFilters fails', () => {
    const { comp, dimensionServiceMock, toasterMock } = createComponent();
    dimensionServiceMock.delete.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Dimension in use' } } })));
    dimensionServiceMock.getList.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Load failed' } } })));
    dimensionServiceMock.getFilters.mockReturnValueOnce(throwError(() => ({})));

    comp.remove(comp.dimensions()[0]);
    comp.loadDimensions();
    comp.loadFilters('dim-1');

    expect(comp.loading()).toBe(false);
    expect(comp.loadingFilters()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Dimension in use');
    expect(toasterMock.error).toHaveBeenCalledWith('Load failed');
    expect(toasterMock.error).toHaveBeenCalledWith('::OperationFailed');
  });

  it('surfaces error toast when accounts or enabled dimensions lookup fails', () => {
    const { comp, dimensionServiceMock, accountServiceMock, toasterMock } = createComponent();
    accountServiceMock.getList.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Accounts lookup failed' } } }))
    );
    dimensionServiceMock.getEnabledDimensions.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Enabled dims failed' } } }))
    );

    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Accounts lookup failed');
    expect(toasterMock.error).toHaveBeenCalledWith('Enabled dims failed');
  });
});
