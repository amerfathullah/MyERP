import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ProjectTypeListComponent } from './project-type-list.component';
import { ProjectTypeService } from '../../proxy/projects/project-type.service';

describe('ProjectTypeListComponent', () => {
  it('surfaces backend errors via ToasterService on load and delete failures', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load project types failed' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Project type in use' } } }))),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ProjectTypeService, useValue: serviceMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProjectTypeListComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Load project types failed');

    comp.delete({ id: 'pt-1', name: 'Internal' } as any);
    expect(toasterMock.error).toHaveBeenCalledWith('Project type in use');
  });
});
