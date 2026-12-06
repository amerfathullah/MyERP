import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { QiTemplateListComponent } from './qi-template-list.component';
import { QualityInspectionTemplateService } from '../../proxy/inventory/quality-inspection-template.service';

describe('QiTemplateListComponent', () => {
  it('surfaces toaster errors when loading or toggling templates fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        {
          provide: QualityInspectionTemplateService,
          useValue: {
            getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'QI templates failed' } } }))),
            toggle: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Toggle failed' } } }))),
          },
        },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new QiTemplateListComponent());
    comp.ngOnInit();
    comp.toggle('tpl-1');

    expect(toaster.error).toHaveBeenCalledWith('QI templates failed');
    expect(toaster.error).toHaveBeenCalledWith('Toggle failed');
  });
});
