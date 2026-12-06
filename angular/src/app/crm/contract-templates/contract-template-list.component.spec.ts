import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ContractTemplateListComponent } from './contract-template-list.component';
import { ContractTemplateService } from '../../proxy/crm/contract-template.service';

describe('ContractTemplateListComponent', () => {
  it('surfaces toaster error when load fails', () => {
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load templates failed' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ContractTemplateService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ContractTemplateListComponent());
    comp.load();

    expect(toaster.error).toHaveBeenCalledWith('Load templates failed');
  });
});
