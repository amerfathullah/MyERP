import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SalesPipelineComponent } from './sales-pipeline.component';
import { SalesPipelineService } from '../../proxy/crm/sales-pipeline.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SalesPipelineComponent', () => {
  it('shows error toasts when pipeline data and top opportunities fail to load', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const pipelineService = {
      getPipelineData: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Pipeline failed' } } }))),
      getTopOpportunities: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Top opps failed' } } }))),
    };

    const injector = Injector.create({
      providers: [
        { provide: SalesPipelineService, useValue: pipelineService },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1') } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalesPipelineComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Pipeline failed');
    expect(toaster.error).toHaveBeenCalledWith('Top opps failed');
  });
});
