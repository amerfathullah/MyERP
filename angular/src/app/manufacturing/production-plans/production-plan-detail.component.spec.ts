import { ProductionPlanDetailComponent } from './production-plan-detail.component';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { ProductionPlanStore } from '../store/production-plan.store';
import { ProductionPlanService } from '../../proxy/manufacturing/production-plan.service';
import { of, Subject, throwError } from 'rxjs';
import { vi } from 'vitest';

describe('ProductionPlanDetailComponent', () => {
  function createComponent(downloadObs = of([{
    itemCode: 'RM-01',
    itemName: 'Steel "Plate"',
    description: 'Raw steel',
    stockUom: 'Nos',
    warehouse: 'Main Stores',
    requiredBomQty: 10,
    projectedQty: 5,
    actualQty: 2,
    orderedQty: 0,
    plannedQty: 8,
    reservedQtyForProduction: 1,
    safetyStock: 2,
    requiredQty: 8,
    uom: 'Nos',
  }])) {
    const planServiceMock = {
      getSummaryReport: vi.fn().mockReturnValue(of({ rows: [] })),
      getVisualizerData: vi.fn().mockReturnValue(of({
        planId: 'plan-1',
        totalPlannedQty: 10,
        totalProducedQty: 5,
        completionPercentage: 50,
        finishedGoods: [],
        rawMaterials: [],
      })),
      downloadRawMaterials: vi.fn().mockReturnValue(downloadObs),
      getPooledBinDetails: vi.fn().mockReturnValue(of({ actualQty: 25, projectedQty: 40 })),
      submit: vi.fn().mockReturnValue(of({ id: 'plan-1' })),
      calculateMaterialRequirements: vi.fn().mockReturnValue(of({ id: 'plan-1' })),
      generateWorkOrders: vi.fn().mockReturnValue(of({ id: 'plan-1' })),
      generateMaterialRequests: vi.fn().mockReturnValue(of({ id: 'plan-1' })),
      close: vi.fn().mockReturnValue(of({ id: 'plan-1' })),
      reopen: vi.fn().mockReturnValue(of({ id: 'plan-1' })),
      cancel: vi.fn().mockReturnValue(of({ id: 'plan-1' })),
    };
    const storeMock = {
      selectedPlan: vi.fn().mockReturnValue({ id: 'plan-1', planNumber: 'PP-001', companyId: 'comp-1', forWarehouseId: 'wh-1', status: 1 }),
      isLoading: vi.fn().mockReturnValue(false),
      loadOne: vi.fn(),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: ProductionPlanStore, useValue: storeMock },
        { provide: ProductionPlanService, useValue: planServiceMock },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'plan-1' } } } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProductionPlanDetailComponent());
    return { comp, planServiceMock, toasterMock, storeMock, confirmationMock };
  }

  it('calls downloadRawMaterials proxy and exports CSV', () => {
    const { comp, planServiceMock } = createComponent();
    const clickMock = vi.fn();
    const origCreateElement = document.createElement.bind(document);
    const createElementSpy = vi.spyOn(document, 'createElement').mockImplementation((tag: string) => {
      if (tag === 'a') {
        return { href: '', download: '', click: clickMock } as unknown as HTMLAnchorElement;
      }
      return origCreateElement(tag);
    });
    const origCreateObjectUrl = URL.createObjectURL;
    const origRevokeObjectUrl = URL.revokeObjectURL;
    URL.createObjectURL = vi.fn().mockReturnValue('blob:mock');
    URL.revokeObjectURL = vi.fn();

    try {
      comp.downloadRawMaterials();
      expect(planServiceMock.downloadRawMaterials).toHaveBeenCalledWith('plan-1');
      expect(clickMock).toHaveBeenCalled();
      expect(comp.downloadingMaterials()).toBe(false);
    } finally {
      createElementSpy.mockRestore();
      URL.createObjectURL = origCreateObjectUrl;
      URL.revokeObjectURL = origRevokeObjectUrl;
    }
  });

  it('loads pooled bin details for material requirement row', () => {
    const { comp, planServiceMock } = createComponent();
    comp.checkPooledBin({ itemId: 'rm-1' });

    expect(planServiceMock.getPooledBinDetails).toHaveBeenCalledWith('comp-1', 'rm-1', 'wh-1');
    expect(comp.pooledBins()['rm-1']).toEqual({ actualQty: 25, projectedQty: 40 });
    expect(comp.loadingBinItemId()).toBeNull();
  });

  it('shows toaster error when downloadRawMaterials fails', () => {
    const { comp, toasterMock } = createComponent(throwError(() => new Error('boom')));
    comp.downloadRawMaterials();
    expect(toasterMock.error).toHaveBeenCalled();
    expect(comp.downloadingMaterials()).toBe(false);
  });

  it('surfaces toaster error when summary or visualizer loading fails', () => {
    const { comp, planServiceMock, toasterMock } = createComponent();
    planServiceMock.getSummaryReport.mockReturnValue(throwError(() => ({ error: { error: { message: 'Summary load failed' } } })));
    planServiceMock.getVisualizerData.mockReturnValue(throwError(() => ({ error: { error: { message: 'Visualizer load failed' } } })));

    comp.ngOnInit();

    expect(comp.loadingSummary()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Summary load failed');
    expect(toasterMock.error).toHaveBeenCalledWith('Visualizer load failed');
  });

  it('requires confirmation before cancelling a production plan', () => {
    const { comp, planServiceMock, confirmationMock } = createComponent();
    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.reject));
    comp.cancel();
    expect(planServiceMock.cancel).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.cancel();
    expect(planServiceMock.cancel).toHaveBeenCalledWith('plan-1');
  });

  it('maps MaterialRequested (5) and Closed (6) status labels and workflow actions', () => {
    const { comp, storeMock } = createComponent();

    expect(comp.getStatusLabel(5)).toBe('::MaterialRequested');
    expect(comp.getStatusLabel(6)).toBe('::Closed');

    storeMock.selectedPlan.mockReturnValue({ id: 'plan-1', status: 5 });
    expect(comp.workflowActions.map(a => a.name)).toEqual([
      'generateWorkOrders',
      'generateMaterialRequests',
      'close',
      'cancel',
    ]);

    storeMock.selectedPlan.mockReturnValue({ id: 'plan-1', status: 3 });
    expect(comp.workflowActions.map(a => a.name)).toEqual(['close']);

    storeMock.selectedPlan.mockReturnValue({ id: 'plan-1', status: 6 });
    expect(comp.workflowActions.map(a => a.name)).toEqual(['reopen']);
  });

  it('requires confirmation before closing or reopening a production plan', () => {
    const { comp, planServiceMock, confirmationMock } = createComponent();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.reject));
    comp.onWorkflowAction('close');
    expect(planServiceMock.close).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.onWorkflowAction('close');
    expect(planServiceMock.close).toHaveBeenCalledWith('plan-1');

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.reject));
    comp.onWorkflowAction('reopen');
    expect(planServiceMock.reopen).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.onWorkflowAction('reopen');
    expect(planServiceMock.reopen).toHaveBeenCalledWith('plan-1');
  });

  // Workflow action -> service method behind it.
  const actions = {
    submit: 'submit',
    calculateMaterials: 'calculateMaterialRequirements',
    generateWorkOrders: 'generateWorkOrders',
    generateMaterialRequests: 'generateMaterialRequests',
    cancel: 'cancel',
    close: 'close',
    reopen: 'reopen',
  } as const;

  for (const [action, method] of Object.entries(actions) as [string, (typeof actions)[keyof typeof actions]][]) {
    describe(`${action} action`, () => {
      it('reloads the plan and its summary once, only after the request succeeds', () => {
        const { comp, planServiceMock, storeMock, toasterMock } = createComponent();
        const pending = new Subject<any>();
        planServiceMock[method].mockReturnValue(pending);

        comp.onWorkflowAction(action);
        expect(planServiceMock[method]).toHaveBeenCalledWith('plan-1');
        expect(comp.actionLoading()).toBe(true);
        expect(planServiceMock.getSummaryReport).not.toHaveBeenCalled();
        expect(storeMock.loadOne).not.toHaveBeenCalled();
        expect(toasterMock.success).not.toHaveBeenCalled();

        pending.next({ id: 'plan-1' });
        pending.complete();
        expect(comp.actionLoading()).toBe(false);
        expect(planServiceMock.getSummaryReport).toHaveBeenCalledTimes(1);
        expect(planServiceMock.getSummaryReport).toHaveBeenCalledWith('plan-1');
        expect(storeMock.loadOne).toHaveBeenCalledTimes(1);
        expect(storeMock.loadOne).toHaveBeenCalledWith('plan-1');
        expect(toasterMock.success).toHaveBeenCalledTimes(1);
      });

      it('ignores a second click while the request is pending', () => {
        const { comp, planServiceMock } = createComponent();
        planServiceMock[method].mockReturnValue(new Subject<any>());

        comp.onWorkflowAction(action);
        comp.onWorkflowAction(action);
        expect(planServiceMock[method]).toHaveBeenCalledTimes(1);
      });

      it('shows a failure without reloading, and can be tried again', () => {
        const { comp, planServiceMock, storeMock, toasterMock } = createComponent();
        const pending = new Subject<any>();
        planServiceMock[method].mockReturnValueOnce(pending);

        comp.onWorkflowAction(action);
        expect(comp.actionLoading()).toBe(true);

        pending.error({ error: { error: { message: 'Refused by server' } } });
        expect(comp.actionLoading()).toBe(false);
        expect(toasterMock.error).toHaveBeenCalledWith('Refused by server');
        expect(toasterMock.success).not.toHaveBeenCalled();
        expect(planServiceMock.getSummaryReport).not.toHaveBeenCalled();
        expect(storeMock.loadOne).not.toHaveBeenCalled();

        comp.onWorkflowAction(action);
        expect(planServiceMock[method]).toHaveBeenCalledTimes(2);
        expect(planServiceMock.getSummaryReport).toHaveBeenCalledTimes(1);
        expect(storeMock.loadOne).toHaveBeenCalledTimes(1);
      });
    });
  }

  it('does not send an action confirmed while another one is pending', () => {
    const { comp, planServiceMock, confirmationMock } = createComponent();
    const answer = new Subject<Confirmation.Status>();
    confirmationMock.warn.mockReturnValue(answer);
    planServiceMock.generateWorkOrders.mockReturnValue(new Subject<any>());

    comp.onWorkflowAction('close');
    comp.onWorkflowAction('generateWorkOrders');
    answer.next(Confirmation.Status.confirm);

    expect(planServiceMock.close).not.toHaveBeenCalled();
  });

  it('leaves the shared store alone when the action ends after the page is closed', () => {
    const { comp, planServiceMock, storeMock } = createComponent();
    const pending = new Subject<any>();
    planServiceMock.submit.mockReturnValue(pending);

    comp.onWorkflowAction('submit');
    comp.ngOnDestroy();
    pending.next({ id: 'plan-1' });
    pending.complete();

    expect(storeMock.loadOne).not.toHaveBeenCalled();
    expect(planServiceMock.getSummaryReport).not.toHaveBeenCalled();
  });
});
