import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ProductionPlanListComponent } from './production-plan-list.component';
import { ProductionPlanStore } from '../store/production-plan.store';

describe('ProductionPlanListComponent', () => {
  function createComponent() {
    const storeMock = {
      load: vi.fn(),
      entities: vi.fn().mockReturnValue([]),
      totalCount: vi.fn().mockReturnValue(0),
      isLoading: vi.fn().mockReturnValue(false),
    };
    const injector = Injector.create({
      providers: [{ provide: ProductionPlanStore, useValue: storeMock }],
    });
    const comp = runInInjectionContext(injector, () => new ProductionPlanListComponent());
    return { comp, storeMock };
  }

  it('maps all ProductionPlanStatus enum values including MaterialRequested (5) and Closed (6)', () => {
    const { comp } = createComponent();
    expect(comp.getStatusLabel(0)).toBe('Draft');
    expect(comp.getStatusLabel(1)).toBe('Submitted');
    expect(comp.getStatusLabel(2)).toBe('In Progress');
    expect(comp.getStatusLabel(3)).toBe('Completed');
    expect(comp.getStatusLabel(4)).toBe('Cancelled');
    expect(comp.getStatusLabel(5)).toBe('Material Requested');
    expect(comp.getStatusLabel(6)).toBe('Closed');
  });

  it('passes numeric status filter to store.load for MaterialRequested and Closed', () => {
    const { comp, storeMock } = createComponent();
    comp.statusFilter = '5';
    comp.onStatusChange();
    expect(storeMock.load).toHaveBeenCalledWith(expect.objectContaining({ status: 5 }));

    comp.statusFilter = '6';
    comp.onStatusChange();
    expect(storeMock.load).toHaveBeenCalledWith(expect.objectContaining({ status: 6 }));
  });
});
