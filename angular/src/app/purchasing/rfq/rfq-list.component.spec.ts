import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { RfqListComponent } from './rfq-list.component';
import { RequestForQuotationService } from '../../proxy/purchasing/request-for-quotation.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('RfqListComponent', () => {
  it('surfaces error toast when loading RFQs fails', () => {
    const rfqMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'RFQ list failed' } } }))),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: RequestForQuotationService, useValue: rfqMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-rfq-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new RfqListComponent());
    comp.ngOnInit();

    expect(rfqMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-rfq-1' }));
    expect(toasterMock.error).toHaveBeenCalledWith('RFQ list failed');
  });
});
