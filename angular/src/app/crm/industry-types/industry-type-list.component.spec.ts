import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { IndustryTypeListComponent } from './industry-type-list.component';
import { IndustryTypeService } from '../../proxy/crm/industry-type.service';

describe('IndustryTypeListComponent', () => {
  it('shows error toast when loading industry types fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Industry types load failed' } } }))),
      delete: vi.fn(),
    };

    const injector = Injector.create({
      providers: [
        { provide: IndustryTypeService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const component = runInInjectionContext(injector, () => new IndustryTypeListComponent());
    component.load();

    expect(toaster.error).toHaveBeenCalledWith('Industry types load failed');
  });
});
