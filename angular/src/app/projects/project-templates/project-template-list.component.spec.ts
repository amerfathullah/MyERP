import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { ProjectTemplateListComponent } from './project-template-list.component';
import { ProjectTemplateService } from '../../proxy/projects/project-template.service';

describe('ProjectTemplateListComponent', () => {
  it('surfaces error toast when loading project templates fails', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Templates failed' } } })),
      ),
      delete: vi.fn(),
    };
    const injector = Injector.create({
      providers: [
        { provide: ProjectTemplateService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProjectTemplateListComponent());
    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Templates failed');
  });
});
