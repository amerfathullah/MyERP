import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { DepartmentTreeComponent } from './department-tree.component';
import { DepartmentService } from '../../proxy/human-resources/department.service';
import { CompanyService } from '../../proxy/core/company.service';

describe('DepartmentTreeComponent', () => {
  it('requires confirmation before deleting a department node', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };

    const injector = Injector.create({
      providers: [
        { provide: DepartmentService, useValue: serviceMock },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DepartmentTreeComponent());
    comp.deleteNode('dept-1');
    expect(serviceMock.delete).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.deleteNode('dept-1');
    expect(serviceMock.delete).toHaveBeenCalledWith('dept-1');
  });
});
