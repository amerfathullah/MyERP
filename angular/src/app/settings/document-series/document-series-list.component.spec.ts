import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { DocumentSeriesListComponent } from './document-series-list.component';
import { DocumentSeriesService } from '../../proxy/core/document-series.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('DocumentSeriesListComponent', () => {
  it('surfaces error toasts when loading or creating a document series fails', () => {
    const seriesMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Series load failed' } } }))),
      create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Duplicate prefix' } } }))),
    };
    const toasterMock = { success: vi.fn(), warn: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: DocumentSeriesService, useValue: seriesMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DocumentSeriesListComponent());
    comp.ngOnInit();
    expect(toasterMock.error).toHaveBeenCalledWith('Series load failed');

    comp.newItem = { name: 'Sales Inv', documentType: 'SalesInvoice', prefix: 'SI-', numberPadding: 5 };
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('Duplicate prefix');
  });
});
