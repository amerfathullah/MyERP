import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { OperationFormComponent } from './operation-form.component';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { WorkstationTypeService } from '../../proxy/manufacturing/workstation-type.service';

describe('OperationFormComponent', () => {
  const createComponent = (routeId: string | null = null) => {
    const mfgMock = {
      getWorkstationList: vi.fn().mockReturnValue(of({ items: [] })),
      getOperationList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'op-self', name: 'Assembly' },
          { id: 'op-sub-1', name: 'Cutting' },
          { id: 'op-sub-2', name: 'Drilling' },
        ],
      })),
      getOperation: vi.fn().mockReturnValue(of({
        id: 'op-self',
        name: 'Assembly',
        description: 'Assembly',
        isActive: true,
        subOperations: [],
      })),
      createOperation: vi.fn().mockReturnValue(of({ id: 'op-new' })),
      updateOperation: vi.fn().mockReturnValue(of({ id: 'op-self' })),
    };
    const wtMock = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const routerMock = { navigate: vi.fn() };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ManufacturingService, useValue: mfgMock },
        { provide: WorkstationTypeService, useValue: wtMock },
        { provide: Router, useValue: routerMock },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => routeId } } } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new OperationFormComponent());
    comp.ngOnInit();
    return { comp, mfgMock, routerMock, toasterMock };
  };

  it('excludes current operation from availableSubOperations and defaults new row operationId to null', () => {
    const { comp } = createComponent('op-self');

    expect(comp.availableSubOperations.map(o => o.id)).toEqual(['op-sub-1', 'op-sub-2']);
    comp.addSubOperation();
    expect(comp.form.subOperations[0].operationId).toBeNull();
    expect(comp.isDirty).toBe(true);
  });

  it('blocks duplicate sub-operations and defaults blank description to trimmed name on save', () => {
    const { comp, mfgMock, toasterMock } = createComponent(null);
    comp.form.name = '  Welding  ';
    comp.form.description = '   ';
    comp.form.subOperations = [
      { operationId: 'op-sub-1', timeInMins: 10, description: '' },
      { operationId: 'op-sub-1', timeInMins: 5, description: '' },
    ];

    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::ValidationFailed');
    expect(mfgMock.createOperation).not.toHaveBeenCalled();

    comp.removeSubOperation(1);
    comp.save();
    expect(mfgMock.createOperation).toHaveBeenCalledWith(expect.objectContaining({
      name: 'Welding',
      description: 'Welding',
    }));
  });
});
