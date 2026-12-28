import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { RoutingFormComponent } from './routing-form.component';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';

describe('RoutingFormComponent', () => {
  const createComponent = (routeId: string | null = null) => {
    const mfgMock = {
      getOperationList: vi.fn().mockReturnValue(of({
        items: [{ id: 'op-1', name: 'CNC Cut', workstationId: 'ws-1', totalOperationTime: 30 }],
      })),
      getWorkstationList: vi.fn().mockReturnValue(of({
        items: [{ id: 'ws-1', name: 'CNC-01', hourRate: 120 }],
      })),
      getRouting: vi.fn().mockReturnValue(of({
        id: 'rt-1',
        name: 'Standard',
        isDisabled: false,
        operations: [
          {
            operationId: 'op-1',
            sequenceId: 10,
            timeInMins: 30,
            workstationId: 'ws-1',
            batchSplit: true,
            weightPerPiece: 2.5,
          },
        ],
      })),
      createRouting: vi.fn().mockReturnValue(of({ id: 'rt-new' })),
      updateRouting: vi.fn().mockReturnValue(of({ id: 'rt-1' })),
    };
    const routerMock = { navigate: vi.fn() };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ManufacturingService, useValue: mfgMock },
        { provide: Router, useValue: routerMock },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => routeId } } } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new RoutingFormComponent());
    comp.ngOnInit();
    return { comp, mfgMock, routerMock, toasterMock };
  };

  it('preserves batchSplit and weightPerPiece when editing and computes operating cost preview', () => {
    const { comp, mfgMock } = createComponent('rt-1');

    expect(comp.form.operations![0].batchSplit).toBe(true);
    expect(comp.form.operations![0].weightPerPiece).toBe(2.5);
    expect(comp.totalOperatingCost()).toBe(60); // 120 * 30 / 60

    comp.save();
    expect(mfgMock.updateRouting).toHaveBeenCalledWith('rt-1', expect.objectContaining({
      operations: [expect.objectContaining({ batchSplit: true, weightPerPiece: 2.5 })],
    }));
  });

  it('auto-populates workstationId and timeInMins from selected operation and guards blank name', () => {
    const { comp, mfgMock, toasterMock } = createComponent(null);
    const row = { operationId: 'op-1', sequenceId: 10, timeInMins: 0, workstationId: null as string | null };
    comp.onOperationChange(row);

    expect(row.workstationId).toBe('ws-1');
    expect(row.timeInMins).toBe(30);
    expect(comp.rowOperatingCost(row)).toBe(60);

    comp.form.name = '   ';
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::RequiredField');
    expect(mfgMock.createRouting).not.toHaveBeenCalled();
  });
});
