import { describe, it, expect, vi } from 'vitest';

vi.mock('@angular/core', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@angular/core')>();
  return {
    ...actual,
    effect: vi.fn(),
  };
});

import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { EinvoiceStatusReportComponent } from './einvoice-status-report.component';
import { EInvoiceService } from '../../proxy/einvoice/einvoice.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('EinvoiceStatusReportComponent', () => {
  function createComponent(companyId = 'comp-1', currency = 'SGD') {
    const einvoiceServiceMock = {
      getSalesStatusReport: vi.fn().mockReturnValue(of([])),
      getPurchaseStatusReport: vi.fn().mockReturnValue(of([])),
      getVatReport: vi.fn().mockReturnValue(of({ totalOutputTax: 0, totalInputTax: 0 })),
    };
    const toasterMock = { error: vi.fn() };

    const companyContextMock = {
      load: vi.fn(),
      currentCompanyId: () => companyId,
      currentCurrency: () => currency,
    };

    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: einvoiceServiceMock },
        { provide: CompanyContextService, useValue: companyContextMock },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => null } } } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EinvoiceStatusReportComponent());
    return { comp, einvoiceServiceMock, toasterMock, companyContextMock };
  }

  it('passes active companyId to sales, purchase, and VAT report queries', () => {
    const { comp, einvoiceServiceMock } = createComponent('comp-42', 'USD');

    expect(comp.companyCurrency()).toBe('USD');

    comp.generate();
    expect(einvoiceServiceMock.getSalesStatusReport).toHaveBeenCalledWith(
      expect.objectContaining({ companyId: 'comp-42' })
    );

    comp.filters.patchValue({ reportType: 'purchase' });
    comp.generate();
    expect(einvoiceServiceMock.getPurchaseStatusReport).toHaveBeenCalledWith(
      expect.objectContaining({ companyId: 'comp-42' })
    );

    comp.filters.patchValue({ reportType: 'vat' });
    comp.generate();
    expect(einvoiceServiceMock.getVatReport).toHaveBeenCalledWith(
      expect.objectContaining({ companyId: 'comp-42' })
    );
  });

  it('blocks inverted date ranges before calling backend', () => {
    const { comp, einvoiceServiceMock, toasterMock } = createComponent('comp-42');
    comp.filters.patchValue({ fromDate: '2026-08-15', toDate: '2026-08-01' });

    comp.generate();

    expect(toasterMock.error).toHaveBeenCalledWith('::MyERP:00011');
    expect(einvoiceServiceMock.getSalesStatusReport).not.toHaveBeenCalled();
  });

  it('surfaces nested ABP data.reason error when report generation fails', () => {
    const { comp, einvoiceServiceMock, toasterMock } = createComponent('comp-42');
    einvoiceServiceMock.getSalesStatusReport.mockReturnValue(throwError(() => ({
      error: { error: { data: { reason: 'Invalid fiscal period' }, message: 'Failed' } },
    })));

    comp.generate();

    expect(toasterMock.error).toHaveBeenCalledWith('Invalid fiscal period');
    expect(comp.isLoading()).toBe(false);
  });

  it('loads company context on ngOnInit before generating report', () => {
    const { comp, einvoiceServiceMock, companyContextMock } = createComponent('comp-42');

    comp.ngOnInit();

    expect(companyContextMock.load).toHaveBeenCalledTimes(1);
    expect(einvoiceServiceMock.getSalesStatusReport).toHaveBeenCalledWith(
      expect.objectContaining({ companyId: 'comp-42' })
    );
  });

  it('applies reportType=purchase and status query params on init', () => {
    const einvoiceServiceMock = {
      getSalesStatusReport: vi.fn().mockReturnValue(of([])),
      getPurchaseStatusReport: vi.fn().mockReturnValue(of([])),
      getVatReport: vi.fn().mockReturnValue(of({})),
    };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: einvoiceServiceMock },
        { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'comp-42', currentCurrency: () => 'MYR' } },
        {
          provide: ActivatedRoute,
          useValue: {
            snapshot: {
              queryParamMap: {
                get: (k: string) => (k === 'reportType' ? 'purchase' : k === 'status' ? 'Valid' : null),
              },
            },
          },
        },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EinvoiceStatusReportComponent());
    comp.ngOnInit();

    expect(comp.filters.get('reportType')?.value).toBe('purchase');
    expect(comp.filters.get('status')?.value).toBe('Valid');
    expect(einvoiceServiceMock.getPurchaseStatusReport).toHaveBeenCalledWith(
      expect.objectContaining({ companyId: 'comp-42', status: 'Valid' })
    );
  });
});
