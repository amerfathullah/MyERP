import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SupplierLedgerSummaryComponent } from './supplier-ledger-summary.component';
import { SupplierLedgerSummaryService } from '../../../proxy/purchasing/supplier-ledger-summary.service';
import { SupplierService } from '../../../proxy/purchasing/supplier.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('SupplierLedgerSummaryComponent', () => {
  it('surfaces error toast when loading supplier dropdown fails', () => {
    const ledgerMock = {
      getReport: vi.fn().mockReturnValue(of({ rows: [] })),
    };
    const suppMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Suppliers unavailable' } } }))),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: SupplierLedgerSummaryService, useValue: ledgerMock },
        { provide: SupplierService, useValue: suppMock },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => '' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SupplierLedgerSummaryComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Suppliers unavailable');
  });
});
