import { Injector, runInInjectionContext, signal } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { QualityReviewFormComponent } from './quality-review-form.component';
import { QualityManagementService } from '../../proxy/inventory/quality-management.service';
import { QualityReviewStore } from '../store/quality-review.store';
import { QualityGoalStore } from '../store/quality-goal.store';
import { QualityReviewStatus } from '../../proxy/inventory/quality-review-status.enum';

describe('QualityReviewFormComponent', () => {
  it('calls store.update when saving an existing review', () => {
    const store = {
      isLoading: signal(false),
      create: vi.fn(),
      update: vi.fn(),
      autoEvaluate: vi.fn(),
      evaluate: vi.fn(),
    };
    const goalStore = {
      entities: signal([{ id: 'goal-1', name: 'Zero Defect', objectives: [{ objective: 'Yield', target: 99 }] }]),
      load: vi.fn(),
    };
    const service = {
      getReview: vi.fn().mockReturnValue(of({
        id: 'rev-1',
        qualityGoalId: 'goal-1',
        reviewDate: '2026-04-15T00:00:00Z',
        status: QualityReviewStatus.Open,
        objectives: [{ objective: 'Yield', target: 99, actual: 99.5, status: QualityReviewStatus.Passed }],
      })),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: QualityManagementService, useValue: service },
        { provide: QualityReviewStore, useValue: store },
        { provide: QualityGoalStore, useValue: goalStore },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'rev-1' } } } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new QualityReviewFormComponent());
    comp.ngOnInit();
    comp.save();

    expect(store.update).toHaveBeenCalledWith(expect.objectContaining({ id: 'rev-1' }));
    expect(store.create).not.toHaveBeenCalled();
  });

  it('auto-populates objectives when selecting a Quality Goal on create', () => {
    const store = {
      isLoading: signal(false),
      create: vi.fn(),
      update: vi.fn(),
      autoEvaluate: vi.fn(),
      evaluate: vi.fn(),
    };
    const goalStore = {
      entities: signal([{ id: 'goal-1', name: 'Zero Defect', objectives: [{ objective: 'Yield', target: 99 }] }]),
      load: vi.fn(),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: QualityManagementService, useValue: { getReview: vi.fn() } },
        { provide: QualityReviewStore, useValue: store },
        { provide: QualityGoalStore, useValue: goalStore },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'new' } } } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new QualityReviewFormComponent());
    comp.ngOnInit();
    comp.form.patchValue({ qualityGoalId: 'goal-1' });
    comp.onGoalChange();

    expect(comp.objectivesArray.length).toBe(1);
    expect(comp.objectivesArray.at(0).value.objective).toBe('Yield');

    comp.save();
    expect(store.create).toHaveBeenCalled();
  });
});
